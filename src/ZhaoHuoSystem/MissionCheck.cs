using System;

namespace ZhaoHuoSystem;

// F129: the optional fromLoad argument changed the binary signature. Bind once by shape so one
// plugin works with either game, including when built against the other version.
internal static class MissionCheck<T>
{
    private static readonly System.Reflection.MethodInfo? WithLoad = typeof(T).GetMethod("UpdateCheckMissions", new[] { typeof(bool) });
    private static readonly System.Reflection.MethodInfo? Legacy = typeof(T).GetMethod("UpdateCheckMissions", Type.EmptyTypes);
    public static bool Available => WithLoad != null || Legacy != null;
    public static bool NeedsRoundGuard => WithLoad == null && Legacy != null;

    public static void Run(T missions, bool fromLoad)
    {
        if (WithLoad != null) WithLoad.Invoke(missions, new object[] { fromLoad });
        else if (Legacy != null) Legacy.Invoke(missions, null);
        else throw new MissingMethodException(typeof(T).FullName, "UpdateCheckMissions");
    }
}
