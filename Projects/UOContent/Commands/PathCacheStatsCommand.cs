using Server.Engines.Pathing.Cache;

namespace Server.Commands;

public static class PathCacheStatsCommand
{
    public static void Configure()
    {
        CommandSystem.Register("PathCacheStats", AccessLevel.Administrator, PathCacheStats_OnCommand);
    }

    [Usage("PathCacheStats")]
    [Description("Display the StaticWalkabilityCache's hit/miss/eviction counters and resident chunk count.")]
    private static void PathCacheStats_OnCommand(CommandEventArgs e)
    {
        var stats = StaticWalkabilityCache.Instance.GetStats();

        e.Mobile.SendMessage("=== Static Walkability Cache ===");
        e.Mobile.SendMessage($"Resident chunks: {stats.ResidentChunks}");
        e.Mobile.SendMessage($"Hits: {stats.Hits}");
        e.Mobile.SendMessage($"Misses (not built): {stats.MissesNotBuilt}");
        e.Mobile.SendMessage($"Misses (dirty rebuild): {stats.MissesDirtyRebuild}");
        e.Mobile.SendMessage($"Fallthrough multi-Z: {stats.FallthroughMultiZ}");
        e.Mobile.SendMessage($"Fallthrough off-map: {stats.FallthroughOffMap}");
        e.Mobile.SendMessage($"Fallthrough source-Z mismatch: {stats.FallthroughSourceZMismatch}");
        e.Mobile.SendMessage($"Evictions (deactivation): {stats.EvictionsByDeactivation}");
        e.Mobile.SendMessage($"Evictions (LRU cap): {stats.EvictionsByLruCap}");
        e.Mobile.SendMessage($"Divergences (shadow mode): {stats.DivergencesShadowMode}");
        e.Mobile.SendMessage($"Builds total: {stats.BuildsTotal}");
        e.Mobile.SendMessage($"Loaded from file: {stats.LoadedFromFile}");
    }
}
