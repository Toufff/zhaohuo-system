using System;
using System.Collections.Generic;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BepInEx;
#if !BEPINEX5
using BepInEx.Unity.Mono;
#endif
using HarmonyLib;
using Fungus;
using Mortal.Core;
using Mortal.Free;
using Mortal.Story;
using MoonSharp.Interpreter;
using TMPro;
using UnityEngine.UI;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

namespace ZhaoHuoSystem;

[DefaultExecutionOrder(-32000)]
[BepInPlugin("local.zhaohuo.system", "赵活系统", "0.3.54")]
public sealed class Plugin : BaseUnityPlugin
{
    internal static Plugin? Instance;
    internal BepInEx.Logging.ManualLogSource Log => Logger;
    internal GameAdapter Adapter = null!;
    internal OptionHints OptionHints = null!;
    internal PracticeButtons Practice = null!;
    private RoundSkip roundSkip = null!;
    private PinballScore pinball = null!;
    internal SaveSlotSort SaveSort = null!;
    internal SaveNotes SaveNotes = null!;
    internal int SaveSlots = 20;
    /// <summary>设置/存档功能 (F105): the mod's save features (剧情中随时存档, more manual slots, the pages' order, stars and
    /// notes) on, or the game's own saving. Nothing stored is removed either way.</summary>
    internal bool SaveFeatures = true;
    private bool storySavesSetting = true;
    /// <summary>Manual slots the pages show and 跳转 offers. With 存档功能 off use the native count (20 on older builds).</summary>
    internal int ShownSlots => SaveFeatures ? SaveSlots :
        R.Property(SaveSystem.Instance, "ManualSlotCount") is int native && native > 0 ? native : ToolWindow.MinSaveSlots;
    internal BranchNotice Branches = null!;
    private CombatResult combatResult = null!;
    private DuelSpeedButtons speedButtons = null!;
    private RoundUnlimited unlimited = null!;
    internal SegmentSaves Segments = null!;
    private StoryReview Review = null!;
    private RouteMapRunner routeMap = null!;
    // 回想 (F101): a line for each branch with links back, and where the story sets the flags a branch reads.
    private StoryLog storyLog = null!;
    internal HiddenOptions HiddenOptions = null!;
    private readonly FlagSources flagSources = new();
    internal readonly Dictionary<Closure, long> LuaTokens = new();
    private ToolWindow window = null!;
    private NativeDicePresenter dicePresenter = null!;
    private readonly MapIndicators mapIndicators = new();
    private NativeInputGuard inputGuard = null!;
    private Harmony harmony = null!;
    private float nextRefresh;
    private bool wasVisible;
    private int lastToggleFrame = -1;
    private float lastToggleTime = -10;
    private readonly Dictionary<int, bool> nativeKeyDown = new();
    private bool legacyInputAvailable = true;
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    private readonly int processId = System.Diagnostics.Process.GetCurrentProcess().Id;
    private bool NativeFocused()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var foregroundId);
        return foregroundId == (uint)processId;
    }
    private string diagnostics = "", fingerprints = "";
    private readonly List<string> skippedPatches = new();
    private Diagnostics? sessionLog;
    private void Awake()
    {
        Instance = this;
#if BEPINEX5
        // F118: under BepInEx 5 the plugins live on its manager object, which this game destroys on its first scene change
        // unless BepInEx.cfg sets HideManagerGameObject; the same flags are set here so nothing has to be edited.
        gameObject.hideFlags = HideFlags.HideAndDontSave;
#endif
        // A start that fails is said in LogOutput.log: BepInEx keeps Unity's own log (where an exception thrown out of Awake
        // goes) out of that file by default. Boot is its own method so that even a type it cannot load lands here.
        try { Boot(); }
        catch (Exception ex)
        {
            failed = true;
            Logger.LogError("BOOT_FAILED " + ex);
            try { harmony?.UnpatchSelf(); } catch { }
            Instance = null;
        }
    }
    private bool failed;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Boot()
    {
        var selectBeforeAction = Config.Bind("工具", "行动前选择结果", true, "到达真实地点事件判定前等待选择；收起面板或继续会放行游戏流程。");
        Adapter = new GameAdapter(Logger, selectBeforeAction.Value, enabled => selectBeforeAction.Value = enabled);
        Adapter.RuntimeVersion = ReadRuntimeVersion();
        var lastChoices = Config.Bind("工具", "上次选择", "", "每个行动上次指定并实际触发的事件（行动=事件），供「重复上次选择」使用。");
        Adapter.LoadLastChoices(lastChoices.Value);
        Adapter.LastChoicesChanged = saved => lastChoices.Value = saved;
        var managed = Path.Combine(Paths.GameRootPath, "Mortal_Data", "Managed");
        var expected = new Dictionary<string, string>
        {
            ["Mortal.Core.dll"] = "3890E3F9C7678DADBC5D0564D9FC39C518F77D0580D66FC4C90797BB8C5C50EE",
            ["Mortal.Story.dll"] = "43AC768AE5350B46A135437610AAE94898F9B3398EA7013C718DB39E46DF0F56",
            ["Mortal.Free.dll"] = "966BCDCB3A4654E4688A2717975DD62A9FABA41BA7222BC6A99BA6A580514AA1"
            ,["Fungus.dll"] = "BCB6D47EB31DEDC5D23D0DA281E0835AF0F939F30B64A39AAE7D5F6DAB96CAD2"
        };
        // Diagnostics only. Game updates are mostly small fixes that leave the mod working, so nothing is switched off here;
        // a patch that no longer fits is skipped on its own (PatchEach) and the rest keep working.
        Adapter.TestedBuild = expected.All(entry => Hash(Path.Combine(managed, entry.Key)) == entry.Value);
        // The mod's own session log starts before anything else is logged, so BOOT and fingerprints are in it.
        diagnostics = Path.Combine(Paths.BepInExRootPath, "ZhaoHuoSystem"); Directory.CreateDirectory(diagnostics);
        Diagnostics.Scene = SceneManager.GetActiveScene().name;
        sessionLog = new Diagnostics(diagnostics, Logger.SourceName, $"ZhaoHuoSystem {typeof(Plugin).Assembly.GetName().Version} | game {Adapter.RuntimeVersion} | Unity {Application.unityVersion} | testedBuild={Adapter.TestedBuild} | started {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        BepInEx.Logging.Logger.Listeners.Add(sessionLog);
        Logger.LogInfo($"BOOT plugin={typeof(Plugin).Assembly.GetName().Version} game={Adapter.RuntimeVersion} unity={Application.unityVersion} x64={IntPtr.Size == 8} testedBuild={Adapter.TestedBuild}");
        foreach (var entry in expected) Logger.LogInfo("FINGERPRINT " + entry.Key + " " + Hash(Path.Combine(managed, entry.Key)));
        if (!Adapter.TestedBuild) Logger.LogWarning("BUILD_CHANGED game assemblies differ from the build this version was developed on; all features stay on, any patch that no longer fits is skipped and logged");
        fingerprints = string.Join("\n", expected.Select(entry => "fingerprint " + entry.Key + " " + Hash(Path.Combine(managed, entry.Key)) + (Hash(Path.Combine(managed, entry.Key)) == entry.Value ? "" : " (expected " + entry.Value + ")")));
        // F119: the community Japanese mod (LOM-JPMOD) shows the game's 简体中文 in Japanese; following the game then means Japanese.
        L.JapaneseMod = Directory.Exists(Path.Combine(Paths.PluginPath, "LOM_JP")) || File.Exists(Path.Combine(Paths.PluginPath, "LOM_Mod_Plugin.dll"));
        // The community English patch: XUnity.AutoTranslator plus the patch's own translation file. XUnity on its own (machine
        // translation into any language) has no such file and does not count.
        L.EnglishPatch = Directory.Exists(Path.Combine(Paths.PluginPath, "XUnity.AutoTranslator"))
            && File.Exists(Path.Combine(Paths.BepInExRootPath, "Translation", "en", "Text", "Translation zh-CN to en.txt"));
        var language = Config.Bind("界面", "界面语言", "", "面板的语言：留空跟随游戏（装了日文化模组且游戏为简体中文时为日文）；ChineseSimplified、ChineseTraditional、Korean、English、Japanese 覆盖游戏设置。面板标题栏「刷新」左边的下拉框也能改。");
        L.SetOverride(language.Value);
        L.RefreshLanguage();
        Logger.LogInfo($"LANGUAGE game={L.GameLanguageId} override={(L.Override.Length > 0 ? L.Override : "-")} japaneseMod={L.JapaneseMod} englishPatch={L.EnglishPatch} panel={L.LanguageId}");
        window = new ToolWindow(Adapter);
        window.LanguageChosen = id =>
        {
            language.Value = id;
            if (L.SetOverride(id)) RefreshPresentation();
            Logger.LogInfo($"LANGUAGE override={(id.Length > 0 ? id : "-")} panel={L.LanguageId}");
        };
        var launcherAnchor = Config.Bind("界面", "入口位置", "", "收起入口位置，屏幕可用区域比例 x,y；留空或无效时用默认位置。");
        if (NativeUiState.TryParseAnchor(launcherAnchor.Value, out var anchorX, out var anchorY)) window.LauncherAnchor = new Vector2(anchorX, anchorY);
        window.LauncherMoved = anchor => launcherAnchor.Value = NativeUiState.FormatAnchor(anchor.x, anchor.y);
        dicePresenter = new NativeDicePresenter(Adapter, Logger);
        OptionHints = new OptionHints(Logger);
        Practice = new PracticeButtons(Logger);
        LibraryCollections.Log = Logger;
        OptionHints.ReadyOneShots = Adapter.ReadyOneShots;
        roundSkip = new RoundSkip(Logger, () => OptionHints.ActionMenuOpen(), name => OptionHints.ScriptText(name));
        unlimited = new RoundUnlimited(Logger, () => roundSkip.Button);
        // Saving anywhere in stories (F71); on by default, with no settings row, only this entry to switch it off.
        var storySaves = Config.Bind("工具", "剧情中随时存档", true, "剧情中任何时候都能用游戏自带的存档；存下的是当前这段剧情开头的状态，读档从这段开头重播。");
        var saveFeatures = Config.Bind("工具", "存档功能", true, "剧情中随时存档、手动存档数、排序、收藏和备注。关闭后恢复游戏原有的存档格数，隐藏模组按钮。切换开关不会删除存档、收藏或备注。");
        SaveFeatures = saveFeatures.Value; storySavesSetting = storySaves.Value;
        Segments = new SegmentSaves(Logger, Path.Combine(diagnostics, "segment-save-check.txt"), Path.Combine(diagnostics, "segment-save-music.txt")) { Enabled = storySaves.Value && SaveFeatures };
        // 剧情回顾 (F84): branch scripts' copies kept as they start, written into an empty slot from the panel.
        Review = new StoryReview(Logger, Path.Combine(diagnostics, "review")) { ScriptText = name => OptionHints.ScriptText(name), ScriptMap = name => OptionHints.Map(name) };
        storyLog = new StoryLog();
        HiddenOptions = new HiddenOptions(OptionHints);
        Segments.Kept = (script, save, music, env) => { Review.Keep(script, save, music, env); storyLog.Kept(script, save, music, env); };
        window.Review = Review;
        window.ReadSlots = ReadSlots;
        window.Jump = JumpTo;
        window.JumpBase = () => Adapter.Snapshot.Title && TitleSave.Base.Length > 0 ? TitleSave.Base : L.Text("当前进度");
        storyLog.BackClicked = start => window.JumpFromLog(new JumpTarget { Title = start.Title, Script = start.Script, Save = start.Save, Music = start.Music, Env = start.Env });
        storyLog.SourceClicked = (branch, flags, start) =>
        {
            if (!flagSources.Ready && !flagSources.Building) StartCoroutine(flagSources.Build(Logger));
            window.SourcesFromLog(branch, flags, start);
        };
        window.OverrideFlag = OverrideFlag;
        window.SourcesReady = () => flagSources.Ready;
        window.SourcesProgress = () => flagSources.Progress;
        window.FindSources = SourceRows;
        window.ReviewStar = node => Review.Star(node);
        // 剧情树 (F87): the main story's segments, read from the scripts as they are opened.
        window.Tree = new StoryTree(Logger, new StoryGraph(name => OptionHints.ScriptText(name), name => OptionHints.Map(name)));
        // 剧情路线图 (F89): built from the game's data the first time its view opens, a few milliseconds a frame.
        routeMap = new RouteMapRunner(Logger);
        window.Routes = routeMap;
        window.SeriesConditions = RouteMapGame.SeriesConditions;
        pinball = new PinballScore(Logger);
        SaveSort = new SaveSlotSort(Logger);
        // Until 0.3.22 one order served both pages; the load page starts from that shared choice.
        var saveSort = Config.Bind("界面", "存档排序", 0, "存档页手动存档的显示顺序：0 编号，1 最新在前，2 最早在前，3 收藏优先，4 最早在前（排除收藏）；记住上次的选择。");
        var loadSort = Config.Bind("界面", "读档排序", saveSort.Value, "读档页手动存档的显示顺序：0 编号，1 最新在前，2 最早在前，3 收藏优先，4 最早在前（排除收藏）；记住上次的选择。");
        SaveSort.SaveMode = Mathf.Clamp(saveSort.Value, 0, SaveSlotSort.Modes.Length - 1);
        SaveSort.LoadMode = Mathf.Clamp(loadSort.Value, 0, SaveSlotSort.Modes.Length - 1);
        SaveSort.Changed = (save, mode) => { if (save) saveSort.Value = mode; else loadSort.Value = mode; };
        int defaultSlots = typeof(SaveSystem).GetProperty("ManualSlotCount") != null ? ToolWindow.MaxSaveSlots : 50;
        var saveSlots = Config.Bind("界面", "手动存档数", defaultSlots, "可直接输入 20–100，下次打开读档或存档页时生效。调小只会隐藏多出的存档，调回即可看到。");
        SaveSlots = Mathf.Clamp(saveSlots.Value, ToolWindow.MinSaveSlots, ToolWindow.MaxSaveSlots);
        // Stars and notes live beside the logs, never in a save (F50). A file that cannot be read is left alone, not overwritten.
        SaveNoteStore notes;
        try { notes = new SaveNoteStore(Path.Combine(diagnostics, "save-notes.txt")); }
        catch (Exception ex) { notes = new SaveNoteStore(null); Logger.LogWarning("SAVE_NOTE not loaded, changes this session are not kept: " + ex.GetBaseException().Message); }
        SaveNotes = new SaveNotes(Logger, notes);
        SaveSort.IsFavourite = slot => SaveNotes.IsFavourite(slot);
        SaveSort.Active = () => SaveFeatures; SaveNotes.Active = () => SaveFeatures;
        SaveNotes.StarChanged = () => SaveSort.StarsChanged();
        // After an overwrite the player allowed, an open save page reads its slots again.
        SaveNotes.Overwritten = () =>
        {
            foreach (var page in Resources.FindObjectsOfTypeAll<SaveGamePanel>())
                if (page != null && page.isActiveAndEnabled) AccessTools.Method(typeof(SaveGamePanel), "UpdateSlot")?.Invoke(page, null);
        };
        Adapter.EventConsequences = OptionHints.EventConsequences;
        OptionHints.SetValue = Adapter.SetValue;
        OptionHints.CanWrite = id => Adapter.Snapshot.Values.Exists(value => value.Id == id && value.Writable);
        Adapter.ScriptText = OptionHints.ScriptText; Adapter.EventFlagChanges = OptionHints.EventFlagChanges;
        var panelKey = Config.Bind("界面", "面板快捷键", "F8", "打开/收起面板的按键（UnityEngine.KeyCode 名称，None 为不绑定）。");
        var hideKey = Config.Bind("界面", "隐藏快捷键", "None", "切换「隐藏全部悬浮窗」的按键；默认不绑定。");
        var speedKey = Config.Bind("界面", "加速快捷键", "None", "开关「全局加速」的按键（UnityEngine.KeyCode 名称）；默认不绑定，免得和截图、录屏工具的热键冲突。");
        var globalSpeed = Config.Bind("工具", "全局加速", false, "整个游戏按倍数变快（剧情、地图、回合制决斗和即时战斗）。");
        var globalSpeedLevel = Config.Bind("工具", "全局加速倍数", 1, "全局加速的倍数：0 为 1.5 倍，1 为 2 倍，2 为 3 倍。");
        GlobalSpeed.On = globalSpeed.Value; GlobalSpeed.Level = Mathf.Clamp(globalSpeedLevel.Value, 0, GlobalSpeed.Multiples.Length - 1);
        var hidden = Config.Bind("界面", "隐藏全部悬浮窗", false, "隐藏本模组在游戏内的全部悬浮显示，便于截图；用面板或隐藏快捷键恢复。");
        var uiScale = Config.Bind("界面", "界面缩放", 1f, "在按屏幕高度自动缩放的基础上再乘的倍数（0.5–2.5）。");
        var skinStyle = Config.Bind("界面", "界面风格", 0, "0 用游戏自己的边框、按钮和字体绘制面板，1 为原来的纯色样式。");
        GameSkin.Enabled = skinStyle.Value != 1;
        UiScale.User = Mathf.Clamp(uiScale.Value, UiScale.MinUser, UiScale.MaxUser);
        var showBranches = Config.Bind("界面", "显示剧情分支小框", true, "剧情按条件分支时弹出的小框；关闭后不再弹出，回想里的分支记录另由「回想中的剧情分支」控制。");
        var logBranches = Config.Bind("界面", "回想中的剧情分支", 0, "回想里每次剧情分支的记录：0 简略（一行，鼠标移上去看完整条件），1 完整，2 不显示。");
        storyLog.Mode = Mathf.Clamp(logBranches.Value, 0, 2);
        var branchPlace = Config.Bind("界面", "剧情分支小框位置", "", "剧情分支小框拖到的位置，屏幕可用区域比例 x,y；留空为左下角。");
        var firstRun = Config.Bind("界面", "一周目提醒已处理", false, "第一次打开面板时的「先自己打一周目吧」提醒已经回应过（或汗青书里已有结局），不再出现。");
        var showHiddenOptions = Config.Bind("界面", "显示被隐藏的选项", true, "议题、走访等菜单的标题旁显示「另有N个选项未满足条件」，点开看这些选项和各自的条件；菜单本身不变。");
        var showMapCounts = Config.Bind("界面", "显示地图事件数字", true, "地图上地点旁的事件数字和悬停说明；关闭后不再显示，其他悬浮显示不受影响。");
        var showRoundButtons = Config.Bind("界面", "显示本旬按钮", true, "日期右边的「跳过本旬」和「本旬行动点无限」；关闭后两个都不显示，其他悬浮显示不受影响。");
        var statCap = Config.Bind("工具", "六维上限", 100, "体力、内力、轻功、刀剑、暗器、拳掌的上限：100（原版）、200、999。");
        StatRules.Cap = Array.IndexOf(StatRules.Caps, statCap.Value) >= 0 ? statCap.Value : 100;
        var lockedStats = Config.Bind("工具", "一直锁定的数值", "", "数值页里「一直锁定」的数值（内部名，逗号分隔）；本次锁定的不记在这里。");
        StatRules.LoadLocks(lockedStats.Value);
        StatRules.AlwaysChanged = saved => { lockedStats.Value = saved; Logger.LogInfo("STAT_LOCKS always=" + saved); };
        var directDice = Config.Bind("工具", "指定后直接出结果", true, "骰子界面点「指定」后不播转盘、不等「继续」，直接给出结果；结果仍由游戏自己结算。");
        Adapter.DirectDiceResult = directDice.Value;
        var dialogueSize = Config.Bind("界面", "对白文字大小", 100, "剧情对话框文字的大小（百分比）：100 原版，115、130、150；只在排版时放大，选 100 时不影响别的改字号模组。");
        DialogueText.Percent = dialogueSize.Value;
        var statPause = Config.Bind("工具", "数值变化停顿", 0, "剧情里数值变化弹出提示后的停顿：0 原版 0.5 秒，1 为 0.2 秒，2 不停；没有弹出提示的变化一律不停。");
        var fastFree = Config.Bind("工具", "自由行动过场加快", false, "地点行动后的停顿、转场遮罩和回到地图时的淡入快 3 倍。");
        Speedups.Log = Logger; Speedups.StatPause = Mathf.Clamp(statPause.Value, 0, 2); Speedups.FastFree = fastFree.Value;
        window.LoadSettings(ParseKey(panelKey.Value, KeyCode.F8), ParseKey(hideKey.Value, KeyCode.None), hidden.Value, ParseKey(speedKey.Value, KeyCode.None));
        window.ShowBranches = showBranches.Value; window.ShowMapCounts = showMapCounts.Value; window.ShowRoundButtons = showRoundButtons.Value; window.SaveSlots = SaveSlots; window.SaveFeatures = SaveFeatures; window.LogBranches = storyLog.Mode; window.ShowHiddenOptions = showHiddenOptions.Value;
        window.FirstRunDone = firstRun.Value;
        window.FirstRunHandled = () => { firstRun.Value = true; Logger.LogInfo("FIRST_RUN handled"); };
        window.HasEnding = () => LibrarySystem.Instance?.EndGame?.List is { } endings ? endings.Any(item => item != null && item.Count > 0) : null;
        window.StatPause = Speedups.StatPause; window.FastFreeTransitions = Speedups.FastFree;
        OptionHints.Suppressed = window.Hidden; PrimeKeys();
        window.SettingsChanged = () =>
        {
            panelKey.Value = window.PanelKey.ToString(); hideKey.Value = window.HideKey.ToString(); hidden.Value = window.Hidden;
            speedKey.Value = window.SpeedKey.ToString(); globalSpeed.Value = GlobalSpeed.On; globalSpeedLevel.Value = GlobalSpeed.Level;
            uiScale.Value = UiScale.User; showBranches.Value = window.ShowBranches; showMapCounts.Value = window.ShowMapCounts; showRoundButtons.Value = window.ShowRoundButtons; directDice.Value = Adapter.DirectDiceResult;
            SaveSlots = window.SaveSlots; saveSlots.Value = SaveSlots;
            storyLog.SetMode(window.LogBranches); logBranches.Value = storyLog.Mode; showHiddenOptions.Value = window.ShowHiddenOptions;
            SaveFeatures = window.SaveFeatures; saveFeatures.Value = SaveFeatures; Segments.Enabled = storySavesSetting && SaveFeatures;
            statCap.Value = StatRules.Cap;
            dialogueSize.Value = DialogueText.Percent;
            statPause.Value = Speedups.StatPause = window.StatPause; fastFree.Value = Speedups.FastFree = window.FastFreeTransitions;
            skinStyle.Value = GameSkin.Enabled ? 0 : 1;
            if (!window.ShowBranches) Branches?.Clear();
            OptionHints.Suppressed = window.Hidden; PrimeKeys();
            Logger.LogInfo($"SETTINGS panelKey={window.PanelKey} hideKey={window.HideKey} hidden={window.Hidden} scale={UiScale.User} branches={window.ShowBranches} mapCounts={window.ShowMapCounts} roundButtons={window.ShowRoundButtons} logBranches={storyLog.Mode} hiddenOptions={window.ShowHiddenOptions} directDice={Adapter.DirectDiceResult} saveSlots={SaveSlots} saveFeatures={SaveFeatures} statCap={StatRules.Cap} statPause={Speedups.StatPause} dialogueSize={DialogueText.Percent} fastFree={Speedups.FastFree} skin={GameSkin.Enabled} speed={(GlobalSpeed.On ? GlobalSpeed.Label(GlobalSpeed.Level) : "off")} speedKey={window.SpeedKey}");
        };
        var invincible = Config.Bind("战斗", "无敌", false, "战役中主角与友军、决斗中主角不受伤害；决斗剧情扣血仍生效但不致死。");
        var oneHit = Config.Bind("战斗", "一击必杀", false, "敌人受到伤害即倒下；剧情保底血量仍生效。");
        var keepStamina = Config.Bind("战斗", "气力不减", false, "战役与决斗中主角的气不被消耗；决斗剧情改动仍生效。");
        var noCooldown = Config.Bind("战斗", "技能无冷却", false, "战役技能用后立刻可再用。");
        var keepAlive = Config.Bind("战斗", "双方最低一血", false, "仅决斗：双方的血都不会低于 1，谁都不会被打死。");
        CombatCheats.Invincible = invincible.Value; CombatCheats.OneHit = oneHit.Value;
        CombatCheats.KeepStamina = keepStamina.Value; CombatCheats.NoCooldown = noCooldown.Value; CombatCheats.KeepAlive = keepAlive.Value;
        var duelSpeed = Config.Bind("战斗", "决斗加速倍数", 2, "决斗（回合制）里游戏自带的加速开关打开时的倍数：2（原版）、3、4。");
        CombatCheats.DuelSpeed = Array.IndexOf(CombatCheats.DuelSpeeds, duelSpeed.Value) >= 0 ? duelSpeed.Value : 2;
        window.CombatChanged = () =>
        {
            invincible.Value = CombatCheats.Invincible; oneHit.Value = CombatCheats.OneHit;
            keepStamina.Value = CombatCheats.KeepStamina; noCooldown.Value = CombatCheats.NoCooldown; keepAlive.Value = CombatCheats.KeepAlive; duelSpeed.Value = CombatCheats.DuelSpeed;
            Logger.LogInfo($"COMBAT invincible={CombatCheats.Invincible} oneHit={CombatCheats.OneHit} keepStamina={CombatCheats.KeepStamina} noCooldown={CombatCheats.NoCooldown} keepAlive={CombatCheats.KeepAlive} duelSpeed={CombatCheats.DuelSpeed}");
        };
        Branches = new BranchNotice();
        // The branch box keeps the place the player dragged it to (F68).
        if (NativeUiState.TryParseAnchor(branchPlace.Value, out var branchX, out var branchY)) Branches.Anchor = new Vector2(branchX, branchY);
        Branches.Moved = anchor => { branchPlace.Value = anchor is Vector2 a ? NativeUiState.FormatAnchor(a.x, a.y) : ""; Logger.LogInfo("BRANCH_PLACE " + (branchPlace.Value.Length > 0 ? branchPlace.Value : "corner")); };
        window.BranchPlaceReset = () => Branches.ResetPlace();
        // The note editor is modal: the whole screen's pointer and the keyboard are its own while it is open.
        combatResult = new CombatResult(Logger);
        speedButtons = new DuelSpeedButtons(Logger) { Changed = () => window.CombatChanged?.Invoke() };
        inputGuard = new NativeInputGuard(window, Logger, () => SaveNotes.Editing,
            () => SaveNotes.Editing ? new Rect(0, 0, Screen.width, Screen.height) : Branches.Rect, () => combatResult.Rect, () => storyLog.Hover, () => HiddenOptions.Rect);
        LocalizationManager.OnLanguageChanged += LanguageChanged;
        window.ExportDiagnostics = ExportDiagnostics;
        harmony = new Harmony("local.zhaohuo.system");
        PatchEach();
        try { CombatCheats.Install(harmony, Logger); }
        catch (Exception ex) { Logger.LogError("PATCH_SKIPPED CombatCheats " + ex.GetBaseException().Message); }
        SceneManager.activeSceneChanged += SceneChanged;
        MenuSignals.OnMenuEnd += MenuEnded;
        MenuSignals.OnMenuStart += MenuStarted;
        Logger.LogInfo($"READY panelKey={window.PanelKey} hideKey={window.HideKey} hidden={window.Hidden}; diagnostics=" + diagnostics);
        Logger.LogInfo($"INPUT keyboard={(Keyboard.current == null ? "none" : Keyboard.current.name)} focused={Application.isFocused}");
    }
    /// <summary>Each patch class on its own: one that no longer fits the game is skipped and logged, the others still apply.</summary>
    private void PatchEach()
    {
        foreach (var type in AccessTools.GetTypesFromAssembly(typeof(Plugin).Assembly))
        {
            try { harmony.CreateClassProcessor(type).Patch(); }
            catch (Exception ex) { skippedPatches.Add(type.Name); Logger.LogError("PATCH_SKIPPED " + type.Name + " " + ex.GetBaseException().Message); }
        }
        Logger.LogInfo("PATCHES skipped=" + skippedPatches.Count + (skippedPatches.Count > 0 ? " " + string.Join(",", skippedPatches) : ""));
    }
    private static string Hash(string path)
    {
        using var algorithm = SHA256.Create(); using var stream = File.OpenRead(path);
        return BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", "");
    }
    private string ReadRuntimeVersion()
    {
        try
        {
            var steamapps = Directory.GetParent(Paths.GameRootPath)?.Parent?.FullName;
            var manifest = steamapps == null ? "" : Path.Combine(steamapps, "appmanifest_1859910.acf");
            var build = File.Exists(manifest) ? Regex.Match(File.ReadAllText(manifest), "\"buildid\"\\s+\"(\\d+)\"").Groups[1].Value : "";
            return build.Length > 0 ? "build " + build : (string.IsNullOrWhiteSpace(Application.version) ? "本机游戏" : Application.version);
        }
        catch { return "本机游戏"; }
    }
    private void SceneChanged(Scene before, Scene after)
    {
        Diagnostics.Scene = after.name; Logger.LogInfo("SCENE " + before.name + " -> " + after.name);
        inputGuard?.Reset(); dicePresenter?.Dispose(); Branches?.Clear(); SaveNotes?.Close(); Segments?.SceneChanged(); storyLog?.Clear();
        if (after.name == "Title") RoundUnlimited.Reset();
        Adapter.Invalidate("场景已变化，旧指定已清除", true, after.name == "Free" || after.name == "Title");
    }
    private void Update()
    {
        if (failed) return;
        if (Perf.Frame() is string slow) Logger.LogWarning(slow);
        using var timing = Perf.Time("update");
        try
        {
            // First, so the rest of the frame runs on the clock the player asked for (F102).
            GlobalSpeed.Tick();
            routeMap.Update();
            // Typing in a mod field or binding a new key never fires a hotkey.
            bool typing = window.CapturingKey || window.HasTextFocus || SaveNotes.Editing;
            if (Pressed(window.PanelKey) && !typing) TogglePanel();
            if (Pressed(window.HideKey) && !typing) ToggleHidden();
            if (Pressed(window.SpeedKey) && !typing) ToggleSpeed();
            if (wasVisible && !window.Visible) Adapter.ContinueAction();
            using (Perf.Time("dice-ui")) dicePresenter.Update(window.Hidden);
            try { Practice.Update(window.Hidden); } catch (Exception ex) { Logger.LogWarning("PRACTICE_CAP " + ex.GetBaseException().Message); }
            try { roundSkip.Update(window.Hidden || !window.ShowRoundButtons); } catch (Exception ex) { Logger.LogWarning("ROUND_SKIP " + ex.GetBaseException().Message); }
            try { unlimited.Update(window.Hidden || !window.ShowRoundButtons); } catch (Exception ex) { Logger.LogWarning("ROUND_UNLIMITED " + ex.GetBaseException().Message); }
            try { pinball.Update(window.Hidden); } catch (Exception ex) { Logger.LogWarning("PINBALL_SCORE " + ex.GetBaseException().Message); }
            try { SaveSort.Update(window.Hidden); } catch (Exception ex) { Logger.LogWarning("SAVE_SORT " + ex.GetBaseException().Message); }
            try { SaveNotes.Update(window.Hidden); } catch (Exception ex) { Logger.LogWarning("SAVE_NOTE " + ex.GetBaseException().Message); }
            try { Segments.Update(); } catch (Exception ex) { Logger.LogWarning("SEGMENT_SAVE " + ex.GetBaseException().Message); }
            try { speedButtons.Update(window.Hidden); } catch (Exception ex) { Logger.LogWarning("DUEL_SPEED " + ex.GetBaseException().Message); }
            wasVisible = window.Visible; inputGuard.Tick();
            // Each scene brings its own UI sprites; the skin picks up the ones it still lacks (F99).
            GameSkin.Scan();
            // On the title the review views read the load page's 最近存档 once the panel is open (F96).
            if (window.Visible && Adapter.Snapshot.Title && TitleSave.Ensure(Logger)) { routeMap.Forget(); window.ReviewDataChanged(); }
            window.TitleSource = TitleSave.Source;
            // Opening the panel refreshes at once, with the full value list (F95).
            if (window.Visible && !wasVisible) nextRefresh = 0;
            if (Time.unscaledTime >= nextRefresh)
            {
                Adapter.PanelOpen = window.Visible;
                nextRefresh = Time.unscaledTime + .4f;
                if (L.RefreshLanguage()) RefreshPresentation();
                using (Perf.Time("refresh")) Adapter.Refresh();
                // The full state snapshot is written only when a diagnostic command asks for it, or on export.
                if (ReadCommand()) File.WriteAllText(Path.Combine(diagnostics, "status.txt"), StatusText(), Encoding.UTF8);
            }
        }
        catch (Exception ex) { Logger.LogError(ex); }
    }
    internal bool SuppressGameInput(InputAction.CallbackContext context) => inputGuard?.Suppress(context) == true;
    internal bool SuppressGameInput(InputAction action) => inputGuard?.Suppress(action) == true;
    internal bool SuppressPointer => inputGuard?.BlocksPointer == true;
    internal bool SuppressKeyboard => inputGuard?.BlocksKeyboard == true;
    /// <summary>The panel holds the arrow keys (F120): the game's UI does not navigate meanwhile.</summary>
    internal bool SuppressNavigation => window?.NavTakes(true, false) == true;
    /// <summary>The panel's focus ring shows (F120): Enter and Space press its control, not the game's text.</summary>
    internal bool SuppressSubmit => window?.NavTakes(false, true) == true;
    private void LanguageChanged() { if (L.RefreshLanguage()) RefreshPresentation(); }
    private void RefreshPresentation() { window?.RefreshPresentation(); dicePresenter?.RefreshPresentation(); }
    private void OnApplicationFocus(bool focused) { if (!focused) inputGuard?.Reset(); }
    /// <summary>The key just pressed to bind a hotkey must not also fire it on the next frame's native poll.</summary>
    private void PrimeKeys()
    {
        foreach (var key in new[] { window.PanelKey, window.HideKey, window.SpeedKey })
        {
            int vk = NativeUiState.VirtualKey(key.ToString());
            if (vk != 0) nativeKeyDown[vk] = (GetAsyncKeyState(vk) & 0x8000) != 0;
        }
    }
    private static KeyCode ParseKey(string text, KeyCode fallback) =>
        Enum.TryParse<KeyCode>(text, out var key) && (key == KeyCode.None || NativeUiState.IsBindableKey(key.ToString())) ? key : fallback;
    /// <summary>Legacy input, InputSystem and the native focus fallback; TogglePanel/ToggleHidden debounce duplicates.</summary>
    private bool Pressed(KeyCode key)
    {
        if (key == KeyCode.None) return false;
        bool pressed = false;
        if (legacyInputAvailable)
        {
            try { pressed |= Input.GetKeyDown(key); }
            catch (InvalidOperationException) { legacyInputAvailable = false; Logger.LogInfo("INPUT legacy unavailable"); }
        }
        if (Keyboard.current != null && Enum.TryParse<Key>(NativeUiState.InputSystemKeyName(key.ToString()), out var inputKey) && inputKey != Key.None)
            pressed |= Keyboard.current[inputKey].wasPressedThisFrame;
        int vk = NativeUiState.VirtualKey(key.ToString());
        if (vk != 0)
        {
            var state = GetAsyncKeyState(vk); bool down = (state & 0x8000) != 0;
            nativeKeyDown.TryGetValue(vk, out bool wasDown);
            if (((state & 1) != 0 || down && !wasDown) && NativeFocused()) pressed = true;
            nativeKeyDown[vk] = down;
        }
        return pressed;
    }
    private void OnGUI()
    {
        if (failed || window == null) return;
        using var timing = Perf.Time("gui");
        var key = Event.current;
        if (key.type == EventType.KeyDown && key.keyCode != KeyCode.None && !window.CapturingKey && !window.HasTextFocus && !SaveNotes.Editing)
        {
            if (key.keyCode == window.PanelKey) { TogglePanel(); key.Use(); }
            else if (key.keyCode == window.HideKey) { ToggleHidden(); key.Use(); }
            else if (key.keyCode == window.SpeedKey) { ToggleSpeed(); key.Use(); }
        }
        try
        {
            inputGuard.ObserveGui(Event.current);
            bool mouseDown = Event.current.type == EventType.MouseDown;
            // The note editor is drawn alone, so no other surface can take its clicks or keys.
            if (SaveNotes.Editing)
            {
                try { SaveNotes.Draw(); } catch (Exception ex) { OverlayFailed("note", ex); SaveNotes.Close(); }
                if (mouseDown) inputGuard.FocusResolved(); else inputGuard.Tick();
                return;
            }
            // Passive overlays are guarded one by one: a failure in any of them must never keep the panel from drawing,
            // because a paused action waits for the panel. The branch notice handles its clicks first, paints last.
            try { Branches.Draw(window.Hidden); } catch (Exception ex) { OverlayFailed("branch", ex); Branches.Clear(); }
            try { combatResult.Draw(window.Hidden); } catch (Exception ex) { OverlayFailed("combat-result", ex); }
            try { storyLog.Draw(window.Hidden || window.Visible && window.IsPointerOver); } catch (Exception ex) { OverlayFailed("story-log", ex); }
            try { HiddenOptions.Draw(window.Hidden || !window.ShowHiddenOptions || window.Visible && window.IsPointerOver); } catch (Exception ex) { OverlayFailed("hidden-options", ex); HiddenOptions.Clear(); }
            if (!window.Visible)
            {
                // The free map's 回想 (1.0.6001) covers the map, and its numbers with it.
                try { if (!window.Hidden && window.ShowMapCounts && !StoryLog.Open) mapIndicators.Draw(Adapter.Snapshot); } catch (Exception ex) { OverlayFailed("map", ex); }
                if (window.DrawLauncher())
                {
                    lastToggleFrame = Time.frameCount; lastToggleTime = Time.realtimeSinceStartup;
                    Logger.LogInfo($"PANEL frame={Time.frameCount} visible=True source=mouse");
                }
            }
            else
            {
                window.Draw();
            }
            try { Branches.Paint(); } catch (Exception ex) { OverlayFailed("branch", ex); Branches.Clear(); }
            try { DrawHiddenNotice(); } catch (Exception ex) { OverlayFailed("hidden-notice", ex); hiddenNoticeUntil = 0; }
            // 回想 covers the menu rows; their hover hints stay hidden under it.
            try { if (!window.Hidden) OptionHints.DrawTooltip(window.Visible && window.IsPointerOver || StoryLog.Open); } catch (Exception ex) { OverlayFailed("tooltip", ex); }
            if (mouseDown) inputGuard.FocusResolved(); else inputGuard.Tick();
        }
        catch (Exception ex)
        {
            inputGuard?.Reset(); Logger.LogError(ex);
            // Never leave the game waiting on a panel that cannot draw: the action goes on with the game's own choice.
            if (Adapter.Snapshot.ActionWaiting) { Adapter.ContinueAction(); Logger.LogWarning("PANEL_FAILED paused action released"); }
        }
    }
    // F114: 隐藏全部悬浮窗 is kept between runs, so a game started hidden shows no launcher and the mod looks gone. The
    // first title or game screen of such a run says, for a few seconds, which key brings it back.
    private bool hiddenNoticeShown;
    private float hiddenNoticeUntil;
    private GUIStyle? hiddenNoticeStyle;
    private float hiddenNoticeScale = -1;
    private void DrawHiddenNotice()
    {
        if (!hiddenNoticeShown && (Adapter.Snapshot.Title || Adapter.Snapshot.Ready))
        {
            hiddenNoticeShown = true;
            if (window.Hidden && window.PanelKey != KeyCode.None) { hiddenNoticeUntil = Time.realtimeSinceStartup + 8f; Logger.LogInfo("HIDDEN_NOTICE shown"); }
        }
        if (!window.Hidden || Time.realtimeSinceStartup >= hiddenNoticeUntil) return;
        float k = UiScale.Current;
        if (hiddenNoticeStyle == null || Mathf.Abs(hiddenNoticeScale - k) > .01f)
        {
            hiddenNoticeScale = k;
            hiddenNoticeStyle = new GUIStyle { font = OverlaySkin.Font(Font.CreateDynamicFontFromOSFont(L.FontNames, 16)), fontSize = Mathf.RoundToInt(16 * k), alignment = TextAnchor.MiddleCenter, wordWrap = false };
            hiddenNoticeStyle.normal.textColor = Palette.Text;
        }
        string text = L.Format("赵活系统已隐藏全部悬浮窗，按 {0} 恢复", window.PanelKey);
        float w = hiddenNoticeStyle.CalcSize(new GUIContent(text)).x + 40 * k, h = 40 * k;
        var r = new Rect((Screen.width - w) / 2, 12 * k, w, h);
        if (Event.current.type != EventType.Repaint) return;
        if (!OverlaySkin.Panel(r, k)) GUI.Box(r, GUIContent.none);
        GUI.Label(r, text, hiddenNoticeStyle);
    }
    /// <summary>Before a load or save page builds its slots: never fewer than the game's own.</summary>
    /// <summary>The manual slots for the jump's slot picker: what each holds, read as the save pages show it (F95's headers).</summary>
    private List<SlotLine> ReadSlots()
    {
        var lines = new List<SlotLine>();
        var system = SaveSystem.Instance;
        if (system == null) return lines;
        SlotSetupPatch.Depth++;
        try
        {
            int count = ShownSlots;
            for (int i = 1; i <= count; i++)
            {
                string slot = i.ToString("000", CultureInfo.InvariantCulture);
                var save = system.GetSaveData(slot);
                lines.Add(save == null ? new SlotLine { Slot = slot, Empty = true } : new SlotLine
                {
                    Slot = slot, Date = Conditions.TimeName(new GameTime(save.CurrentYear, save.CurrentMonth, save.CurrentStage)),
                    Saved = new DateTime(save.TimeTick).ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture), Star = SaveNotes.IsFavourite(slot), Note = SaveNotes.NoteOf(slot)
                });
            }
        }
        finally { SlotSetupPatch.Depth--; }
        return lines;
    }

    /// <summary>
    /// 跳转 / 直接跳转 (F98): the start is written into the slot as a story save (SegmentSaves, music and all), the player
    /// having already answered for an overwrite, then loaded the way the game's own load page loads a slot.
    /// </summary>
    private OperationResult JumpTo(JumpTarget target, bool direct, string slot)
    {
        var system = SaveSystem.Instance;
        var scenes = SceneController.Instance;
        if (system == null || scenes == null || !MissionCheck<MissionManagerData>.Available) return OperationResult.Fail(L.Text("存档系统未就绪"));
        if (scenes.IsPrepare || scenes.IsLoading) return OperationResult.Fail(L.Text("正在切换场景，请稍后再试"));
        GameSave? save = direct ? DirectSave(target) : target.Save != null ? Copy(target.Save) : target.Node != null ? Review.Read(target.Node) : null;
        if (save == null) return OperationResult.Fail(L.Text(direct ? "当前进度读不出来" : "节点文件读不出来"));
        string start = direct || target.Node == null ? target.Script : target.Node.Script;
        string music = direct ? "" : target.Node?.Music ?? target.Music, env = direct ? "" : target.Node?.Env ?? target.Env;
        SaveNotes.Allow(slot);
        try { Segments.Export(save, start, music, env, slot); }
        finally { SaveNotes.Allow(null); }
        if (system.GetSaveData(slot) is not GameSave written || written.TimeTick != save.TimeTick) return OperationResult.Fail(L.Text("写入失败，详见日志"));
        Logger.LogInfo($"JUMP {(direct ? "direct" : target.Save != null ? "log" : "kept")} slot={slot} start={start} title={target.Title}");
        StoryLog.CloseForJump();
        window.Visible = false;
        system.SetSlot(slot);
        SoundManager.Instance?.StopMusic();
        system.LoadGameData();
        system.SaveUniverseData();
        if (MissionManagerData.Instance is { } missions) MissionCheck<MissionManagerData>.Run(missions, fromLoad: true);
        scenes.LoadCurrentScene();
        return OperationResult.Ok(L.Format("正在进入第 {0} 格", int.Parse(slot, CultureInfo.InvariantCulture)));
    }

    /// <summary>A start kept in memory, as its own copy written now (回想's 回到这段开头, F101).</summary>
    private static GameSave? Copy(GameSave save)
    {
        var copy = JsonUtility.FromJson<GameSave>(JsonUtility.ToJson(save));
        if (copy != null) copy.TimeTick = DateTime.Now.Ticks;
        return copy;
    }

    /// <summary>按此改标记 (F109): a copy of a segment's start with one flag written as an option would have left it.</summary>
    private GameSave? OverrideFlag(GameSave start, string flag, int value)
    {
        if (Copy(start) is not GameSave copy) return null;
        copy.EventFlags ??= new List<EventFlagSave>();
        var entry = copy.EventFlags.Find(item => item != null && item.Name == flag);
        int before = entry?.State ?? 0;
        if (entry == null) copy.EventFlags.Add(entry = new EventFlagSave { Name = flag });
        entry.State = value;
        Logger.LogInfo($"FLAG_OVERRIDE start={copy.StartStoryScript} {flag} {before}->{value}");
        return copy;
    }

    /// <summary>决定它的选项 (F101): the options setting this flag, those kept by 剧情回顾 first.</summary>
    private List<SourceRow> SourceRows(string flag)
    {
        var kept = Review.Latest();
        string OptionText(string key) => Regex.Replace(L.GameText("Story/" + key, key), "<[^>]+>", "").Trim();
        var rows = new List<SourceRow>();
        foreach (var source in flagSources.Find(flag, name => OptionHints.Map(name), OptionText))
        {
            kept.TryGetValue(source.Script, out var node);
            string where = node != null ? StoryReview.Title(node) : source.Script;
            string change = source.Set ? L.Format("设为 {0}", source.Value) : source.Value >= 0 ? "+" + source.Value : source.Value.ToString(CultureInfo.InvariantCulture);
            string text = source.NoChoice ? L.Format("进入「{0}」时就会{1}（不经选择）", where, change)
                : source.Via.Length > 0 ? L.Format("「{0}」选「{1}」，进入 {2} 时{3}", where, source.Text, source.Via, change)
                : L.Format("「{0}」选「{1}」：{2}", where, source.Text, change);
            rows.Add(new SourceRow { Text = text, Node = source.NoChoice ? null : node, Title = where, Flag = flag, Value = source.Value, Set = source.Set, Script = source.Script, Via = source.Via });
        }
        return rows.OrderBy(row => row.Node == null).ToList();
    }

    /// <summary>直接跳转: the game as it stands now (on the title, its 最近存档), moved to the start, date and main mission asked for.</summary>
    private static GameSave? DirectSave(JumpTarget target)
    {
        if (SegmentSaves.Build() is not GameSave save || target.Script.Length == 0) return null;
        save.StartStoryScript = target.Script; save.CurrentScene = "Story"; save.RestoreData = ""; save.TimeTick = DateTime.Now.Ticks;
        if (target.Date is { Length: 3 } d && d[0] > 0) { save.CurrentYear = d[0]; save.CurrentMonth = d[1]; save.CurrentStage = (MonthStageType)d[2]; }
        if (target.MainMission.Length > 0 && save.MainMission != null) save.MainMission.Key = target.MainMission;
        return save;
    }

    internal void ExpandSaveSlots(MonoBehaviour panel)
    {
        if (R.Field(panel, "_slotCount") is not int count || count >= ShownSlots) return;
        R.Set(panel, "_slotCount", ShownSlots);
        Logger.LogInfo($"SAVE_SLOTS page={(panel is SaveGamePanel ? "save" : "load")} {count}->{ShownSlots}");
    }
    /// <summary>
    /// Before a page opens (F90): one built with another count than 设置 now has builds its slots again, with the game's
    /// own CreateSlot, as at its Awake. The pages are built once a session, so this is what lets a change apply without a restart.
    /// </summary>
    internal void FitSaveSlots(MonoBehaviour panel)
    {
        int count = ShownSlots;
        if (R.Field(panel, "_saveSlots") is not Array slots || slots.Length == count) return;
        try
        {
            if (R.Field(panel, "_slotCount") is int) R.Set(panel, "_slotCount", count);
            AccessTools.Method(panel.GetType(), "CreateSlot")?.Invoke(panel, null);
            AccessTools.Method(panel.GetType(), "SetButtonNavigation")?.Invoke(panel, null);
            Logger.LogInfo($"SAVE_SLOTS page={(panel is SaveGamePanel ? "save" : "load")} rebuilt {slots.Length}->{count}");
        }
        catch (Exception ex) { Logger.LogWarning("SAVE_SLOTS " + ex.GetBaseException().Message); }
    }
    private readonly HashSet<string> overlayFailures = new(StringComparer.Ordinal);
    private void OverlayFailed(string overlay, Exception ex)
    {
        if (overlayFailures.Add(overlay + ex.GetType().Name)) Logger.LogError("OVERLAY_FAILED " + overlay + " " + ex);
    }
    private void OnDestroy()
    {
        if (failed) return;
        Adapter?.ContinueAction();
        GlobalSpeed.Release();
        dicePresenter?.Dispose(); mapIndicators.Dispose(); OptionHints?.Dispose(); Branches?.Dispose(); storyLog?.Dispose(); HiddenOptions?.Dispose(); Practice?.Dispose(); roundSkip?.Dispose(); unlimited?.Dispose(); pinball?.Dispose(); SaveSort?.Dispose(); SaveNotes?.Dispose(); combatResult?.Dispose(); speedButtons?.Dispose();
        inputGuard?.Dispose(); SceneManager.activeSceneChanged -= SceneChanged; MenuSignals.OnMenuEnd -= MenuEnded; MenuSignals.OnMenuStart -= MenuStarted;
        LocalizationManager.OnLanguageChanged -= LanguageChanged;
        window?.Dispose();
        harmony?.UnpatchSelf(); Instance = null;
        if (sessionLog != null) { BepInEx.Logging.Logger.Listeners.Remove(sessionLog); sessionLog.Dispose(); }
    }
    private bool Debounced()
    {
        if (lastToggleFrame == Time.frameCount || Time.realtimeSinceStartup - lastToggleTime < .18f) return false;
        lastToggleTime = Time.realtimeSinceStartup; lastToggleFrame = Time.frameCount; return true;
    }
    private void TogglePanel()
    {
        if (!Debounced()) return;
        // The panel key also brings a hidden overlay back, so hiding can never strand the player.
        if (window.Hidden) { window.SetHidden(false); window.Visible = true; }
        else window.Visible = !window.Visible;
        if (!window.Visible) Adapter.ContinueAction();
        Logger.LogInfo($"PANEL frame={Time.frameCount} visible={window.Visible}");
    }
    private void ToggleHidden()
    {
        if (!Debounced()) return;
        window.SetHidden(!window.Hidden);
        if (window.Hidden) Adapter.ContinueAction();
        Logger.LogInfo($"OVERLAY hidden={window.Hidden}");
    }
    private void ToggleSpeed()
    {
        if (!Debounced()) return;
        GlobalSpeed.On = !GlobalSpeed.On;
        window.SettingsChanged?.Invoke();
        window.Message(GlobalSpeed.On ? L.Format("全局加速 {0} 已开启", GlobalSpeed.Label(GlobalSpeed.Level)) : L.Text("全局加速已关闭"), false);
    }
    internal void ShowForAction() { if (window.Hidden) return; window.ShowEvents(true); inputGuard.Tick(); }
    private void MenuEnded(MenuDialog menu) { Adapter?.ClearPreview(); HiddenOptions?.Clear(); }
    // A choice menu takes over from the branch that led to it.
    private void MenuStarted(MenuDialog menu) { Branches?.Clear(); OptionHints?.MenuStarted(); Logger.LogInfo("MENU start"); }
    /// <summary>Called after the game's own Switch ran; reads the same data, evaluates nothing for the game.</summary>
    private readonly HashSet<string> unreadSwitches = new(StringComparer.Ordinal);
    internal void BranchTaken(string name, int result)
    {
        using var timing = Perf.Time("branch");
        Logger.LogInfo($"BRANCH name={name} result={result}");
        // Both switched off in settings: the branch is still logged, the box is never filled and 回想 gets no line.
        if (!window.ShowBranches && storyLog.Mode == 2) return;
        try
        {
            // Not found where the game found it: said once per switch, so a box or 回想 line that never came can be traced.
            if (OptionHints.FindSwitch(name) is not object data) { if (unreadSwitches.Add(name)) Logger.LogWarning("BRANCH unread " + name); return; }
            if (window.ShowBranches) Branches.Record(data, result);
            storyLog.Branch(data, result);
        }
        catch (Exception ex) { Logger.LogWarning("BRANCH " + name + " " + ex.GetBaseException().Message); }
    }
    /// <summary>Appends a short effect line under the merchant's description; the item and shop state are untouched.</summary>
    internal void ShopItemHovered(ShopPanel panel, IGameItem item)
    {
        var description = R.Field<Text>(panel, "_dialogDesc");
        string effect = description == null || item == null ? "" : OptionHints.ItemEffect(item);
        if (effect.Length > 0) description!.text += "\n" + OptionHints.Colorize(effect, description!.color, description.supportRichText);
    }
    /// <summary>A hovered menu row that leads into a random pool previews that pool in the panel, read-only.</summary>
    internal void OptionHovered(Component row)
    {
        try
        {
            Text[]? titles = null; string? source = null;
            if (row.GetComponent<BreakOptionButton>() is BreakOptionButton rest) { source = R.Field<Text>(rest, "_source")?.text; titles = R.Field<Text[]>(rest, "_titleText"); }
            else if (row.GetComponent<NormalOptionButton>() is NormalOptionButton normal) { source = R.Field<Text>(normal, "_source")?.text; titles = R.Field<Text[]>(normal, "_text"); }
            if (source == null) return;
            var preview = OptionHints.Resolve(LuaOptions.OptionKey(source));
            if (preview == null || preview.Pool.Length == 0) { Adapter.ClearPreview(); return; }
            string title = titles != null && titles.Length > 0 && titles[0] != null ? OptionHints.StripHint(titles[0].text) : "";
            Adapter.PreviewPool(preview.Pool, title);
        }
        catch (Exception ex) { Logger.LogWarning("OPTION_PREVIEW " + ex.GetBaseException().Message); }
    }
    internal void BeginDicePresentation(DiceMenuDialog dialog) => dicePresenter.Begin(dialog);
    internal void EndDicePresentation(DiceMenuDialog dialog) => dicePresenter.End(dialog);
    internal bool GatePosition(string name, long token)
    {
        // A hidden overlay cannot offer a choice, so the game is never held for one.
        try { return !window.Hidden && Adapter.WaitForPosition(name, token); }
        catch (Exception ex) { Logger.LogError(ex); Adapter.ContinueAction(); return false; }
    }
    private bool ReadCommand()
    {
        var path = Path.Combine(diagnostics, "command.txt");
        if (!File.Exists(path)) return false;
        var parts = File.ReadAllText(path, Encoding.UTF8).Trim().Split(new[] { '\t' }, StringSplitOptions.None); File.Delete(path);
        if (parts.Length == 0) return false;
        OperationResult result;
        switch (parts[0])
        {
            case "set" when parts.Length >= 3: result = Adapter.SetValue(parts[1], parts[2]); break;
            case "event" when parts.Length >= 2: result = Adapter.SpecifyEvent(parts[1]); break;
            case "cancel-event": result = Adapter.CancelEvent(); break;
            case "continue": result = Adapter.ContinueAction(); break;
            case "selection" when parts.Length >= 2: result = Adapter.SetActionSelection(parts[1] == "true"); break;
            case "dice" when parts.Length >= 2 && int.TryParse(parts[1], out var value): result = Adapter.SpecifyDice(value); break;
            case "branch" when parts.Length >= 2: result = Adapter.SpecifyDiceBranch(parts[1]); break;
            case "cancel-dice": result = Adapter.CancelDice(); break;
            case "show": window.Visible = true; result = OperationResult.Ok("面板已打开"); break;
            case "hide": window.Visible = false; result = OperationResult.Ok("面板已收起"); break;
            default: result = OperationResult.Fail("未知诊断操作"); break;
        }
        File.WriteAllText(Path.Combine(diagnostics, "command-result.txt"), DateTime.Now.ToString("O") + "\t" + result.Success + "\t" + result.Message, Encoding.UTF8);
        return true;
    }
    /// <summary>One folder with the kept session logs, current state, settings, performance and environment; its path is copied.</summary>
    private string ExportDiagnostics()
    {
        string folder = Path.Combine(diagnostics, "reports", "report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        Logger.LogInfo("EXPORT " + folder);
        sessionLog?.CopyLogs(folder);
        File.WriteAllText(Path.Combine(folder, "status.txt"), StatusText(), Encoding.UTF8);
        File.WriteAllText(Path.Combine(folder, "performance.txt"), Perf.Report() + "\n\nrepeated warnings:\n" + (sessionLog?.RepeatSummary() ?? ""), Encoding.UTF8);
        File.WriteAllText(Path.Combine(folder, "environment.txt"), EnvironmentText(), Encoding.UTF8);
        if (File.Exists(Config.ConfigFilePath))
        {
            using var input = new FileStream(Config.ConfigFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var output = File.Create(Path.Combine(folder, Path.GetFileName(Config.ConfigFilePath)));
            input.CopyTo(output);
        }
        GUIUtility.systemCopyBuffer = folder;
        return folder;
    }
    private string EnvironmentText() => string.Join("\n", new[]
    {
        "plugin=" + typeof(Plugin).Assembly.GetName().Version, "pluginSha256=" + Hash(typeof(Plugin).Assembly.Location), "game=" + Adapter.RuntimeVersion,
        "testedBuild=" + Adapter.TestedBuild, fingerprints,
        "skippedPatches=" + string.Join(",", skippedPatches), "combatMissing=" + string.Join(",", CombatCheats.Missing), "unity=" + Application.unityVersion, "bepinex=" + typeof(Paths).Assembly.GetName().Version,
        "language=" + L.LanguageId, "screen=" + Screen.width + "x" + Screen.height + " " + Screen.fullScreenMode, "os=" + SystemInfo.operatingSystem,
        "gpu=" + SystemInfo.graphicsDeviceName, "scene=" + SceneManager.GetActiveScene().name, "panelKey=" + window.PanelKey + " hideKey=" + window.HideKey + " hidden=" + window.Hidden,
        "combat invincible=" + CombatCheats.Invincible + " oneHit=" + CombatCheats.OneHit + " keepStamina=" + CombatCheats.KeepStamina + " noCooldown=" + CombatCheats.NoCooldown,
        "exported=" + DateTime.Now.ToString("O")
    });
    private string StatusText()
    {
        var s = Adapter.Snapshot; var text = new StringBuilder();
        text.AppendLine($"time={DateTime.Now:O}\nversion={s.Version}\nready={s.Ready}\nrevision={s.Revision}\nscene={SceneManager.GetActiveScene().name}\nlocation={s.Location}\naction={s.Action}\nstatus={s.Status}\npanel={window.Visible}\nselectionEnabled={s.ActionSelectionEnabled}\nactionWaiting={s.ActionWaiting}\npointerBlocked={inputGuard.BlocksPointer}\nkeyboardBlocked={inputGuard.BlocksKeyboard}\npendingEvent={s.PendingEventId}\ntimeScale={Time.timeScale:0.####} speed={(GlobalSpeed.On ? GlobalSpeed.Label(GlobalSpeed.Level) : "off")}");
        foreach (var e in s.Events) text.AppendLine($"EVENT\t{e.Id}\t{e.Title}\teligible={e.Eligible}\tweight={e.Weight}");
        foreach (var v in s.Values) text.AppendLine($"VALUE\t{v.Id}\t{v.Name}\t{v.Value}\t{v.Min}\t{v.Max}\twritable={v.Writable}");
        text.AppendLine($"DICE\tactive={s.Dice.Active}\tmanual={s.Dice.ManualStart}\tname={s.Dice.Name}\trange={s.Dice.Min}..{s.Dice.Max}\taddition={s.Dice.Addition}\traw={s.Dice.RawValue}\tpending={s.Dice.PendingRawValue}");
        foreach (var b in s.Dice.Branches) text.AppendLine($"BRANCH\t{b.Id}\t{b.Title}\treachable={b.Reachable}\traw={b.RawValue}");
        if (s.Ready && SceneManager.GetActiveScene().name == "Free")
        {
            var camera = Camera.main;
            foreach (var position in Resources.FindObjectsOfTypeAll<PositionController>())
            {
                if (!position.gameObject.activeInHierarchy || position.gameObject.scene.name != "Free") continue;
                var point = camera != null ? camera.WorldToScreenPoint(position.transform.position) : Vector3.zero;
                text.AppendLine($"POSITION\t{R.Field(position, "_position")}\t{position.gameObject.name}\tclient=({point.x:0},{Screen.height - point.y:0})\tz={point.z:0.0}");
            }
        }
        return text.ToString();
    }
}

[HarmonyPatch(typeof(LuaEnvironment), nameof(LuaEnvironment.LoadLuaFunction))]
internal static class LuaContextPatch
{
    private static void Prefix(ref string luaString, string friendlyName, out long __state)
    {
        __state = 0;
        using var timing = Perf.Time("lua-load");
        var plugin = Plugin.Instance;
        if (plugin == null) return;
        // Option consequences are read from the original text, before instrumentation.
        plugin.OptionHints.Load(luaString, friendlyName);
        plugin.Segments?.ScriptLoaded(friendlyName);
        var token = plugin.Adapter.LuaLoaded(luaString, friendlyName);
        var instrumented = LuaGate.Instrument(luaString, token, plugin.Adapter.GatesSwitch);
        if (instrumented != luaString) __state = token;
        luaString = instrumented;
    }
    private static void Postfix(LuaEnvironment __instance, Closure __result, long __state)
    {
        if (__state != 0 && __result != null && Plugin.Instance != null) Plugin.Instance.LuaTokens[__result] = __state;
        __instance.Interpreter.Globals["__zhaohuo_wait_position"] = DynValue.NewCallback((context, args) =>
        {
            if (context.GetCallingCoroutine().State == CoroutineState.Main || args.Count < 2) return DynValue.False;
            return DynValue.NewBoolean(Plugin.Instance?.GatePosition(args[0].String, (long)args[1].Number) == true);
        });
    }
}
[HarmonyPatch(typeof(LuaEnvironment), "RunLuaCoroutine")]
internal static class LuaBoundaryPatch
{
    private static void Postfix(Closure closure, ref IEnumerator __result)
    {
        var plugin = Plugin.Instance;
        if (plugin != null && plugin.LuaTokens.TryGetValue(closure, out var token))
        {
            plugin.LuaTokens.Remove(closure);
            __result = Guard(__result, plugin.Adapter, plugin.Adapter.BoundaryEpoch, token);
        }
    }
    private static IEnumerator Guard(IEnumerator original, GameAdapter adapter, long epoch, long token)
    {
        while (epoch == adapter.BoundaryEpoch && !adapter.IsLuaCancelled(token) && original.MoveNext()) yield return original.Current;
        (original as IDisposable)?.Dispose();
    }
}
[HarmonyPatch(typeof(PlayerStatManagerData), nameof(PlayerStatManagerData.Load))]
internal static class LoadPatch { private static void Prefix() => Plugin.Instance?.Adapter.Invalidate("载入存档，旧指定已清除", true, true); }
[HarmonyPatch(typeof(PositionController), nameof(PositionController.OnPositionClick))]
internal static class MapActionPatch
{
    private static void Prefix(PositionController __instance, out bool __state)
    {
        __state = R.Field<FreeManager>(__instance, "_freeManager")?.IsProcessing ?? true;
        Plugin.Instance?.Adapter.Invalidate("等待读取本次行动", true, true);
    }
    private static void Postfix(PositionController __instance, bool __state)
    {
        if (!__state && R.Field<FreeManager>(__instance, "_freeManager")?.IsProcessing == true)
            Plugin.Instance?.Adapter.EnterLocation(__instance);
    }
}
[HarmonyPatch(typeof(LuaManager), nameof(LuaManager.ChangeScene))]
internal static class ScriptLocationPatch { private static void Prefix() => Plugin.Instance?.Adapter.ClearLocation(); }
[HarmonyPatch(typeof(CheckPointManager), nameof(CheckPointManager.Position))]
internal static class PositionTracePatch
{
    private static void Prefix(string name) => Plugin.Instance?.Adapter.ObservePosition(name);
    private static void Postfix(string name, string __result) => Plugin.Instance?.Adapter.CompletePosition(name, __result);
}
[HarmonyPatch(typeof(PositionResultData), nameof(PositionResultData.GetResult))]
internal static class EventPatch
{
    private static bool Prefix(PositionResultData __instance, ref string __result)
    {
        if (Plugin.Instance?.Adapter.TryEvent(__instance, out var result) == true) { __result = result; return false; }
        return true;
    }
}
[HarmonyPatch(typeof(DiceMenuDialog), nameof(DiceMenuDialog.ExecuteRoll))]
internal static class DiceOpenPatch
{
    private static void Prefix(DiceMenuDialog __instance, string[] options, string checkName)
    {
        var plugin = Plugin.Instance;
        if (plugin == null) return;
        plugin.Adapter.BeginDice(__instance, checkName, options);
        plugin.BeginDicePresentation(__instance);
    }
}
// 「指定后直接出结果」 (F67): the specified roll shows its result without the wheel's spin and goes on without 继续 (or
// the fate-point 重掷 prompt). The result is still CheckPointManager.Dice's, which Roll called before the spin.
[HarmonyPatch(typeof(DiceMenuDialog), "StartSpin")]
internal static class DiceFastSpinPatch
{
    private static bool Prefix(DiceMenuDialog __instance, ref IEnumerator __result)
    {
        if (Plugin.Instance?.Adapter is not GameAdapter adapter || !adapter.FastRoll(__instance)) return true;
        __result = adapter.FastSpin(__instance); return false;
    }
}
[HarmonyPatch(typeof(DiceMenuDialog), "GetNextInput")]
internal static class DiceFastContinuePatch
{
    private static void Postfix(DiceMenuDialog __instance, ref bool __result) { if (!__result && Plugin.Instance?.Adapter.FastRolled(__instance) == true) __result = true; }
}
[HarmonyPatch(typeof(DiceMenuDialog), "Roll")]
internal static class DiceRollPatch { private static void Prefix(DiceMenuDialog __instance, string checkName) => Plugin.Instance?.Adapter.BeginRoll(__instance, checkName); }
[HarmonyPatch(typeof(DiceMenuDialog), "OnDisable")]
internal static class DiceClosePatch
{
    private static void Prefix(DiceMenuDialog __instance)
    { Plugin.Instance?.EndDicePresentation(__instance); Plugin.Instance?.Adapter.EndDice(__instance); }
}
[HarmonyPatch(typeof(ShopPanel), nameof(ShopPanel.OnItemHover))]
internal static class ShopHoverPatch
{
    private static void Postfix(ShopPanel __instance, IGameItem item) => Plugin.Instance?.ShopItemHovered(__instance, item);
}
[HarmonyPatch(typeof(MenuToggleButton))]
internal static class MenuHoverPatch
{
    [HarmonyPostfix, HarmonyPatch(nameof(MenuToggleButton.OnPointerEnter))]
    private static void Enter(MenuToggleButton __instance) => Plugin.Instance?.OptionHovered(__instance);
    [HarmonyPostfix, HarmonyPatch(nameof(MenuToggleButton.OnSelect))]
    private static void Select(MenuToggleButton __instance) => Plugin.Instance?.OptionHovered(__instance);
}
// Consequence brackets after the native option text. UpdateContent rewrites the text from its source key each
// time, so appending once per call never stacks; the source key itself is left untouched.
[HarmonyPatch(typeof(NormalOptionButton), nameof(NormalOptionButton.UpdateContent))]
internal static class NormalOptionHintPatch
{
    private static void Postfix(NormalOptionButton __instance)
    { using (Perf.Time("option-hint")) Plugin.Instance?.OptionHints.Decorate(__instance, R.Field<Text>(__instance, "_source"), R.Field<Text[]>(__instance, "_text")); }
}
[HarmonyPatch(typeof(BreakOptionButton), nameof(BreakOptionButton.UpdateContent))]
internal static class BreakOptionHintPatch
{
    private static void Postfix(BreakOptionButton __instance)
    {
        // A row the game hides here (condition unmet) is listed under the menu instead (F107).
        Plugin.Instance?.HiddenOptions.RowUpdated(__instance);
        if (__instance.gameObject.activeSelf) using (Perf.Time("option-hint")) Plugin.Instance?.OptionHints.Decorate(__instance, R.Field<Text>(__instance, "_source"), R.Field<Text[]>(__instance, "_titleText"));
    }
}
[HarmonyPatch(typeof(DiceOption), nameof(DiceOption.UpdateContent))]
internal static class DiceOptionHintPatch
{
    private static void Postfix(DiceOption __instance)
    { using (Perf.Time("option-hint")) Plugin.Instance?.OptionHints.Decorate(__instance, R.Field<Text>(__instance, "_sourceText"), R.Field<TMP_Text>(__instance, "_normalText"), R.Field<TMP_Text>(__instance, "_highText")); }
}
// Manual save slots in the chosen order each time the load or save page refreshes them from disk (F44), with their
// stars and notes (F50).
[HarmonyPatch(typeof(LoadGamePanel), "UpdateSlot")]
internal static class LoadSlotSortPatch
{
    private static void Postfix(LoadGamePanel __instance)
    { Plugin.Instance?.SaveSort.Refreshed(__instance); Plugin.Instance?.SaveNotes.Refreshed(__instance); }
}
[HarmonyPatch(typeof(SaveGamePanel))]
internal static class SaveSlotSortPatch
{
    [HarmonyPostfix, HarmonyPatch("UpdateSlot")]
    private static void Refreshed(SaveGamePanel __instance)
    { Plugin.Instance?.SaveSort.Refreshed(__instance); Plugin.Instance?.SaveNotes.Refreshed(__instance); }
    [HarmonyPostfix, HarmonyPatch(nameof(SaveGamePanel.OnPanelOpen))]
    private static void Opened(SaveGamePanel __instance)
    => Plugin.Instance?.SaveSort.Opened(__instance);
}
// F128: newer pages both use SaveSystem.ManualSlotCount. Leave the game's setting untouched when disabled.
[HarmonyPatch]
internal static class ManualSlotCountPatch
{
    private static bool Prepare() => typeof(SaveSystem).GetProperty("ManualSlotCount")?.PropertyType == typeof(int);
    private static System.Reflection.MethodBase TargetMethod() => AccessTools.PropertyGetter(typeof(SaveSystem), "ManualSlotCount");
    private static void Postfix(ref int __result)
    {
        if (Plugin.Instance is { SaveFeatures: true } plugin) __result = plugin.SaveSlots;
    }
}
// More manual save slots (F51): older pages build theirs from _slotCount in Awake.
[HarmonyPatch]
internal static class SaveSlotCountPatch
{
    [HarmonyPrefix, HarmonyPatch(typeof(LoadGamePanel), "Awake")] private static void Load(LoadGamePanel __instance) => Plugin.Instance?.ExpandSaveSlots(__instance);
    [HarmonyPrefix, HarmonyPatch(typeof(SaveGamePanel), "Awake")] private static void Save(SaveGamePanel __instance) => Plugin.Instance?.ExpandSaveSlots(__instance);
    // A count changed in 设置 since the page was built (F90).
    [HarmonyPrefix, HarmonyPatch(typeof(LoadGamePanel), nameof(LoadGamePanel.OnPanelOpen))] private static void LoadOpen(LoadGamePanel __instance) => Plugin.Instance?.FitSaveSlots(__instance);
    [HarmonyPrefix, HarmonyPatch(typeof(SaveGamePanel), nameof(SaveGamePanel.OnPanelOpen))] private static void SaveOpen(SaveGamePanel __instance) => Plugin.Instance?.FitSaveSlots(__instance);
}
// 剧情中随时存档 (F71): a story save made away from the game's own save points writes the copy kept at this script's start.
[HarmonyPatch(typeof(SaveSystem), nameof(SaveSystem.SaveGameData), new[] { typeof(string) })]
internal static class SegmentSaveWritePatch
{
    // Held for the favourite question (F73): nothing is written now, so nothing is noted either.
    [ThreadStatic] private static bool held;
    private static bool Prefix(string slot)
    {
        held = Plugin.Instance?.SaveNotes?.HoldOverwrite(slot) == true;
        if (held) return false;
        Plugin.Instance?.Segments?.BeforeSave(); return true;
    }
    private static void Postfix(string slot)
    {
        if (held) { held = false; return; }
        Plugin.Instance?.Segments?.AfterSave(slot);
        Plugin.Instance?.SaveNotes?.Written(slot);
    }
}
[HarmonyPatch(typeof(SaveSystem), "CreateSaveData")]
internal static class SegmentSaveCreatePatch
{
    private static bool Prefix(ref GameSave __result)
    {
        if (Plugin.Instance?.Segments?.Substitute() is not GameSave copy) return true;
        __result = copy; return false;
    }
}
[HarmonyPatch(typeof(SaveSystem), nameof(SaveSystem.LoadGameData))]
internal static class SegmentSaveLoadPatch { private static void Postfix() => Plugin.Instance?.Segments?.Loaded(); }
// A load into a story with no action left keeps the 旬 until the story goes back to the map (F108).
[HarmonyPatch(typeof(MissionManagerData), nameof(MissionManagerData.UpdateCheckMissions))]
internal static class SegmentSaveRoundPatch { private static bool Prefix() => Plugin.Instance?.Segments?.KeepRound() != true; }
[HarmonyPatch(typeof(LuaManager), nameof(LuaManager.ToggleSaveButton))]
internal static class SegmentSaveNativePatch { private static void Postfix(int active) => Plugin.Instance?.Segments?.NativeToggle(active == 1); }
// Whether the music and ambience can be heard, for the note a story save keeps of them (F78).
[HarmonyPatch(typeof(SoundManager))]
internal static class SegmentSaveMusicPatch
{
    [HarmonyPostfix, HarmonyPatch(nameof(SoundManager.FadeOutMusic))] private static void MusicOut(int value) => Plugin.Instance?.Segments?.MusicLevel(value);
    [HarmonyPostfix, HarmonyPatch(nameof(SoundManager.FadeInMusic))] private static void MusicIn(int value) => Plugin.Instance?.Segments?.MusicLevel(value);
    [HarmonyPostfix, HarmonyPatch(nameof(SoundManager.FadeOutEnvSound))] private static void EnvOut(int value) => Plugin.Instance?.Segments?.EnvLevel(value);
    [HarmonyPostfix, HarmonyPatch(nameof(SoundManager.FadeInEnvSound))] private static void EnvIn(int value) => Plugin.Instance?.Segments?.EnvLevel(value);
}
// A save deleted in game takes its star and note with it.
[HarmonyPatch(typeof(SaveSystem), nameof(SaveSystem.DeleteSaveData))]
internal static class SaveNoteDeletePatch { private static void Postfix(string slot) => Plugin.Instance?.SaveNotes.Deleted(slot); }
// 「本次取消上限」 is offered whenever a martial (修炼) or upgrade (锻造 / 炼丹) panel opens.
[HarmonyPatch(typeof(MartialPanel), nameof(MartialPanel.Open))]
internal static class MartialOpenPatch { private static void Prefix(MartialPanel __instance) => Plugin.Instance?.Practice.Opened(__instance); }
// The upgrade panel has no unlimited mode of its own: once lifted for this opening, its count is kept topped up and shown as ∞.
[HarmonyPatch(typeof(UpgradePanel))]
internal static class UpgradeUnlimitedPatch
{
    internal static void Fill(MonoBehaviour panel) { if (PracticeLimits.Lifted(panel) && R.Field(panel, "_currentCount") is int count && count < 100000) R.Set(panel, "_currentCount", 1000000); }
    [HarmonyPrefix, HarmonyPatch(nameof(UpgradePanel.Open))] private static void Open(UpgradePanel __instance) => Plugin.Instance?.Practice.Opened(__instance);
    [HarmonyPrefix, HarmonyPatch("UpdateButton")] private static void Button(UpgradePanel __instance) => Fill(__instance);
    [HarmonyPrefix, HarmonyPatch("UpgradeButtonClick")] private static void Upgrade(UpgradePanel __instance) => Fill(__instance);
    [HarmonyPrefix, HarmonyPatch("NextLevelButtonClick")] private static void Next(UpgradePanel __instance) => Fill(__instance);
    [HarmonyPrefix, HarmonyPatch("UpdateStatus")] private static void Before(UpgradePanel __instance) => Fill(__instance);
    [HarmonyPostfix, HarmonyPatch("UpdateStatus")]
    private static void After(UpgradePanel __instance)
    { if (PracticeLimits.Lifted(__instance) && R.Field<Text>(__instance, "_maxCountText") is Text text && text != null) text.text = L.GameText("System/Infinity", "∞"); }
}
[HarmonyPatch(typeof(CheckPointManager), nameof(CheckPointManager.Switch))]
internal static class BranchPatch
{
    // A random switch the player picked an arm for (F127) returns that arm without rolling.
    private static bool Prefix(string name, ref int __result)
    {
        if (Plugin.Instance?.Adapter.TrySwitch(name, out var arm) == true) { __result = arm; return false; }
        return true;
    }
    private static void Postfix(string name, int __result) { Plugin.Instance?.BranchTaken(name, __result); Plugin.Instance?.Adapter.CompleteSwitch(name, __result); }
}
[HarmonyPatch(typeof(CheckPointManager), nameof(CheckPointManager.Dice))]
internal static class DicePatch
{
    private static void Prefix(string name, ref int random) => Plugin.Instance?.Adapter.BeforeDice(name, ref random);
    private static void Postfix(string name, int random, DiceCheckResult __result) => Plugin.Instance?.Adapter.AfterDice(name, random, __result);
}
