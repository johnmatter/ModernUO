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
    /// (Tier 0 synthesis, Tier 1 broadcast, Tier 2 blit, or Tier 3 blit) rather than
    /// the runtime baker.
    /// </summary>
    public readonly long LoadedFromFile = loadedFromFile;

    /// <summary>
    /// Number of multi-Z / source-Z fallthroughs absorbed by Tier 4 strata — either
    /// the chunk's per-cell strata section (file-loaded) or the in-memory fallback
    /// memo. Each Tier 4 hit replaces a slow-path dispatch — same correctness,
    /// ~40× faster per cell.
    /// </summary>
    public readonly long Tier4Hits = tier4Hits;
}
