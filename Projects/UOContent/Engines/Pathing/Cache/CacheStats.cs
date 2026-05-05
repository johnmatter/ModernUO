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
    long loadedFromFile,
    long tier4Hits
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

    /// <summary>
    /// Tier 4 PoC: number of fallthrough cases served by the in-memory (cell, sourceZ)
    /// memo instead of dispatching to the slow path. Each Tier 4 hit replaces a slow-path
    /// dispatch — same correctness, ~40× faster per cell.
    /// </summary>
    public readonly long Tier4Hits = tier4Hits;
}
