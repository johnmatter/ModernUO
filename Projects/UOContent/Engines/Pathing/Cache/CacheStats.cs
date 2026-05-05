namespace Server.Engines.Pathing.Cache;

/// <summary>
/// Snapshot of StaticWalkabilityCache counters. Returned by GetStats() and consumed
/// by the [PathCacheStats admin command. All counters are monotonic except ResidentChunks.
/// </summary>
public readonly struct CacheStats(
    int residentChunks,
    long hits,
    long missesNotBuilt,
    long missesDirtyRebuild,
    long fallthroughMultiZ,
    long fallthroughOffMap,
    long fallthroughSourceZMismatch,
    long evictionsByDeactivation,
    long evictionsByLruCap,
    long divergencesShadowMode,
    long buildsTotal,
    long loadedFromFile
)
{
    public readonly int ResidentChunks = residentChunks;
    public readonly long Hits = hits;
    public readonly long MissesNotBuilt = missesNotBuilt;
    public readonly long MissesDirtyRebuild = missesDirtyRebuild;
    public readonly long FallthroughMultiZ = fallthroughMultiZ;
    public readonly long FallthroughOffMap = fallthroughOffMap;
    public readonly long FallthroughSourceZMismatch = fallthroughSourceZMismatch;
    public readonly long EvictionsByDeactivation = evictionsByDeactivation;
    public readonly long EvictionsByLruCap = evictionsByLruCap;
    public readonly long DivergencesShadowMode = divergencesShadowMode;
    public readonly long BuildsTotal = buildsTotal;

    /// <summary>
    /// Number of chunk-miss resolutions served from a precomputed <c>.swb</c> file
    /// (Tier 3 read or Tier 0 synthesis) rather than the runtime baker. Plan 2E.1.B.
    /// </summary>
    public readonly long LoadedFromFile = loadedFromFile;
}
