namespace Server.Engines.Pathing.Cache;

/// <summary>
/// Snapshot of StaticWalkabilityCache counters. Returned by GetStats() and consumed
/// by the [PathCacheStats admin command. All counters are monotonic except ResidentChunks.
/// </summary>
public readonly struct CacheStats
{
    public readonly int ResidentChunks;
    public readonly long Hits;
    public readonly long MissesNotBuilt;
    public readonly long MissesDirtyRebuild;
    public readonly long FallthroughMultiZ;
    public readonly long FallthroughOffMap;
    public readonly long EvictionsByDeactivation;
    public readonly long EvictionsByLruCap;
    public readonly long DivergencesShadowMode;
    public readonly long BuildsTotal;

    public CacheStats(
        int residentChunks,
        long hits,
        long missesNotBuilt,
        long missesDirtyRebuild,
        long fallthroughMultiZ,
        long fallthroughOffMap,
        long evictionsByDeactivation,
        long evictionsByLruCap,
        long divergencesShadowMode,
        long buildsTotal
    )
    {
        ResidentChunks = residentChunks;
        Hits = hits;
        MissesNotBuilt = missesNotBuilt;
        MissesDirtyRebuild = missesDirtyRebuild;
        FallthroughMultiZ = fallthroughMultiZ;
        FallthroughOffMap = fallthroughOffMap;
        EvictionsByDeactivation = evictionsByDeactivation;
        EvictionsByLruCap = evictionsByLruCap;
        DivergencesShadowMode = divergencesShadowMode;
        BuildsTotal = buildsTotal;
    }
}
