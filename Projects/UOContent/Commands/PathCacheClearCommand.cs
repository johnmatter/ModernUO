using Server.Engines.Pathing.Cache;

namespace Server.Commands;

public static class PathCacheClearCommand
{
    public static void Configure()
    {
        CommandSystem.Register("PathCacheClear", AccessLevel.Administrator, PathCacheClear_OnCommand);
    }

    [Usage("PathCacheClear")]
    [Description("Drop all cached chunks and reset the cache's telemetry counters. Used for cold-start measurement and as an ops escape hatch.")]
    private static void PathCacheClear_OnCommand(CommandEventArgs e)
    {
        var before = StaticWalkabilityCache.Instance.GetStats().ResidentChunks;
        StaticWalkabilityCache.Instance.Clear();
        e.Mobile.SendMessage($"Static walkability cache cleared (was {before} chunks).");
    }
}
