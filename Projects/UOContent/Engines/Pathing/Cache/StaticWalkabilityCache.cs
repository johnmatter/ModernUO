using System.Collections.Generic;
using Server.Logging;

namespace Server.Engines.Pathing.Cache;

/// <summary>
/// Singleton store of per-chunk static walkability data. Chunks correspond to
/// Map.SectorSize = 16; key encoding packs (mapId, chunkX, chunkY) into a long.
/// Lazily built on first query; invalidated by version-check vs Sector.MultisVersion;
/// evicted by CacheEvictionTimer when owning sector deactivates past the grace period.
///
/// Plan 2B scope: default ground walker only. Cells with multi-Z surfaces and queries
/// for non-default-walker mobiles route to the existing MovementImpl slow path.
/// </summary>
public sealed class StaticWalkabilityCache
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(StaticWalkabilityCache));

    public static StaticWalkabilityCache Instance { get; } = new StaticWalkabilityCache();

    private readonly Dictionary<long, WalkabilityChunk> _chunks = new();

    // Telemetry counters
    private long _hits;
    private long _missesNotBuilt;
    private long _missesDirtyRebuild;
    private long _fallthroughMultiZ;
    private long _fallthroughOffMap;
    private long _evictionsByDeactivation;
    private long _evictionsByLruCap;
    private long _divergencesShadowMode;
    private long _buildsTotal;

    private StaticWalkabilityCache() { }

    /// <summary>
    /// Pack (mapId, chunkX, chunkY) into a single long key.
    /// Layout: [reserved 16][mapId 16][chunkX 16][chunkY 16].
    /// </summary>
    internal static long EncodeKey(int mapId, int chunkX, int chunkY) =>
        ((long)(mapId & 0xFFFF) << 32) | ((long)(chunkX & 0xFFFF) << 16) | (long)(chunkY & 0xFFFF);

    public CacheStats GetStats() => new CacheStats(
        residentChunks: _chunks.Count,
        hits: _hits,
        missesNotBuilt: _missesNotBuilt,
        missesDirtyRebuild: _missesDirtyRebuild,
        fallthroughMultiZ: _fallthroughMultiZ,
        fallthroughOffMap: _fallthroughOffMap,
        evictionsByDeactivation: _evictionsByDeactivation,
        evictionsByLruCap: _evictionsByLruCap,
        divergencesShadowMode: _divergencesShadowMode,
        buildsTotal: _buildsTotal
    );

    /// <summary>
    /// Drop all cached chunks AND zero every telemetry counter. Used by the
    /// [PathCacheClear admin command and by tests/benchmarks that need a known
    /// cold-start state. Counter reset is intentional — counters are
    /// since-last-clear, not since-startup.
    /// </summary>
    public void Clear()
    {
        _chunks.Clear();
        _hits = 0;
        _missesNotBuilt = 0;
        _missesDirtyRebuild = 0;
        _fallthroughMultiZ = 0;
        _fallthroughOffMap = 0;
        _evictionsByDeactivation = 0;
        _evictionsByLruCap = 0;
        _divergencesShadowMode = 0;
        _buildsTotal = 0;

        logger.Information("StaticWalkabilityCache cleared");
    }

    /// <summary>
    /// Increment the shadow-mode divergence counter. Called by CachedMovementCheck
    /// (Task 10+) when the cache's answer disagrees with MovementImpl during the
    /// canary observation window. Surfaced via GetStats().DivergencesShadowMode.
    /// </summary>
    internal void RecordDivergence() => _divergencesShadowMode++;
}
