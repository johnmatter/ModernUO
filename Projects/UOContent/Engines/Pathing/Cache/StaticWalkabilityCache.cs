using System;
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

    public static StaticWalkabilityCache Instance { get; } = new();

    private readonly Dictionary<long, WalkabilityChunk> _chunks = new();

    /// <summary>
    /// Per-mapId precomputed-cache files. Indexed by mapId (uses small dictionary
    /// rather than an array because mapId 0x7F (Internal) would otherwise force a
    /// 128-slot array for what is at most ~6 entries.)
    /// </summary>
    private readonly Dictionary<int, PrecomputedCacheFile> _precomputed = new();

    // Telemetry counters
    private long _hits;
    private long _missesNotBuilt;
    private long _missesDirtyRebuild;
    private long _fallthroughMultiZ;
    private long _fallthroughOffMap;
    private long _fallthroughSourceZMismatch;
    private long _evictionsByDeactivation;
    private long _evictionsByLruCap;
    private long _divergencesShadowMode;
    private long _buildsTotal;
    private long _loadedFromFile;

    // Tier 4 PoC (in-memory). Maps (mapId, x, y, sourceZ) → 9-byte packed answer
    // (1 byte mask + 8 sbyte destZs). Populated by BuildTier4ForRegion. Consulted
    // by TryGetMask just before returning a fallthrough — converts what would have
    // been a slow-path dispatch into a cache hit. No file-format coupling yet; if
    // viable, this graduates to a baked Tier 4 record.
    private readonly Dictionary<long, byte[]> _tier4Memo = new();
    private long _tier4Hits;

    // PoC diagnostic: capture (x, y, sourceZ) of any fallthrough that the memo couldn't
    // answer. Drained by tests to see what we're missing. Disabled by default.
    private List<(int x, int y, sbyte sourceZ, byte hitKind)> _tier4MissLog;
    public void EnableTier4MissLogging()
    {
        _tier4MissLog = new();
    }
    public IReadOnlyList<(int x, int y, sbyte sourceZ, byte hitKind)> DrainTier4MissLog()
    {
        var log = _tier4MissLog ?? new();
        _tier4MissLog = new();
        return log;
    }

    private StaticWalkabilityCache() { }

    /// <summary>Hard cap on resident chunk count. Default 8192. Override for tests / ops.</summary>
    public int MaxResidentChunks { get; set; } = 8192;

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
        fallthroughSourceZMismatch: _fallthroughSourceZMismatch,
        evictionsByDeactivation: _evictionsByDeactivation,
        evictionsByLruCap: _evictionsByLruCap,
        divergencesShadowMode: _divergencesShadowMode,
        buildsTotal: _buildsTotal,
        loadedFromFile: _loadedFromFile,
        tier4Hits: _tier4Hits
    );

    /// <summary>
    /// Open a pre-baked <c>.swb</c> file produced by <c>tools/BakeStaticWalkabilityCache</c>
    /// and register it for the given <paramref name="mapId"/>. Subsequent <see cref="TryGetMask"/>
    /// queries for that mapId resolve missing chunks from the file before falling
    /// through to the runtime baker. Replaces any previously loaded file for the
    /// same mapId (the old file is disposed). Throws on a malformed file
    /// (caller's choice whether to log-and-continue at the call site).
    /// </summary>
    public void LoadPrecomputed(int mapId, string path)
    {
        var file = PrecomputedCacheFile.Open(path);
        if (file.MapId != mapId)
        {
            file.Dispose();
            throw new System.IO.InvalidDataException(
                $"Precomputed file '{path}' was baked for map {file.MapId}, expected {mapId}."
            );
        }

        // tileDataHash gate: refuse to register a file baked against a different
        // tile-data table than the one currently loaded in this process. The runtime
        // baker will be used for every chunk on this map until the file is regenerated.
        var liveHash = PrecomputedCacheFile.ComputeLiveTileDataHash();
        if (file.TileDataHash != liveHash)
        {
            file.Dispose();
            throw new System.IO.InvalidDataException(
                $"Precomputed file '{path}' has tileDataHash=0x{file.TileDataHash:X16} but the live game's hash is 0x{liveHash:X16}. " +
                $"Re-bake the file against the current tile data."
            );
        }

        if (_precomputed.TryGetValue(mapId, out var existing))
        {
            existing.Dispose();
        }
        _precomputed[mapId] = file;
    }

    /// <summary>
    /// Variant of <see cref="LoadPrecomputed(int, string)"/> that logs and returns
    /// false on a tile-data hash mismatch (or any other open failure) instead of
    /// throwing. Production boot should prefer this so a stale .swb doesn't crash
    /// the server — the runtime baker takes over for that map.
    /// </summary>
    public bool TryLoadPrecomputed(int mapId, string path)
    {
        try
        {
            LoadPrecomputed(mapId, path);
            return true;
        }
        catch (System.IO.FileNotFoundException)
        {
            logger.Information("No precomputed cache file at '{Path}' — will use runtime baker for map {MapId}.", path, mapId);
            return false;
        }
        catch (System.IO.InvalidDataException ex)
        {
            logger.Warning(
                "Precomputed cache file '{Path}' rejected for map {MapId}: {Message}. Falling back to runtime baker.",
                path, mapId, ex.Message
            );
            return false;
        }
    }

    /// <summary>
    /// Drop and dispose all loaded precomputed files. Used by tests to ensure a
    /// clean state between cases. Does NOT touch resident chunks or counters —
    /// pair with <see cref="Clear"/> if a full reset is needed.
    /// </summary>
    public void UnloadAllPrecomputed()
    {
        foreach (var (_, file) in _precomputed)
        {
            file.Dispose();
        }
        _precomputed.Clear();
    }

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
        _fallthroughSourceZMismatch = 0;
        _evictionsByDeactivation = 0;
        _evictionsByLruCap = 0;
        _divergencesShadowMode = 0;
        _buildsTotal = 0;
        _loadedFromFile = 0;
        _tier4Hits = 0;
    }

    /// <summary>
    /// Walk all resident chunks and evict any whose owning sector is !Active and
    /// whose LastDeactivatedAt is older than `gracePeriod`. Called by CacheEvictionTimer
    /// every few seconds; also callable directly from tests.
    /// </summary>
    public void RunEvictionSweep(TimeSpan gracePeriod)
    {
        if (_chunks.Count == 0)
        {
            return;
        }

        var threshold = Core.Now - gracePeriod;

        // Snapshot keys so we can mutate during iteration.
        var keysToEvict = new List<long>();
        foreach (var (key, chunk) in _chunks)
        {
            // Decode key back to (mapId, chunkX, chunkY)
            DecodeKey(key, out var mapId, out var chunkX, out var chunkY);
            if (mapId < 0 || mapId >= Map.Maps.Length)
            {
                keysToEvict.Add(key);
                continue;
            }
            var map = Map.Maps[mapId];
            if (map == null)
            {
                keysToEvict.Add(key);
                continue;
            }
            var sector = map.GetRealSector(chunkX, chunkY);
            if (!sector.Active && sector.LastDeactivatedAt <= threshold && sector.LastDeactivatedAt != default)
            {
                keysToEvict.Add(key);
            }
        }

        foreach (var key in keysToEvict)
        {
            _chunks.Remove(key);
            _evictionsByDeactivation++;
        }

        if (keysToEvict.Count > 0)
        {
            logger.Debug(
                "Evicted {Count} chunk(s) by sector-deactivation; resident set now {Resident}",
                keysToEvict.Count, _chunks.Count
            );
        }

        EnforceLruCap();
    }

    /// <summary>
    /// If resident chunk count exceeds MaxResidentChunks, evict oldest-touched chunks
    /// until the count is at or below the cap. Called from RunEvictionSweep and directly
    /// from tests.
    /// </summary>
    public void EnforceLruCap()
    {
        var overflow = _chunks.Count - MaxResidentChunks;
        if (overflow <= 0)
        {
            return;
        }

        // Snapshot to (key, lastTouched). Sort ascending by lastTouched. Evict the first `overflow`.
        var snapshot = new List<KeyValuePair<long, long>>(_chunks.Count);
        foreach (var (k, c) in _chunks)
        {
            snapshot.Add(new KeyValuePair<long, long>(k, c.LastTouchedTicks));
        }
        snapshot.Sort((a, b) => a.Value.CompareTo(b.Value));

        for (var i = 0; i < overflow; i++)
        {
            _chunks.Remove(snapshot[i].Key);
            _evictionsByLruCap++;
        }
    }

    internal static void DecodeKey(long key, out int mapId, out int chunkX, out int chunkY)
    {
        mapId  = (int)((key >> 32) & 0xFFFF);
        chunkX = (int)((key >> 16) & 0xFFFF);
        chunkY = (int)(key & 0xFFFF);
    }

    /// <summary>
    /// Increment the shadow-mode divergence counter. Called by CachedMovementCheck
    /// (Task 10+) when the cache's answer disagrees with MovementImpl during the
    /// canary observation window. Surfaced via GetStats().DivergencesShadowMode.
    /// </summary>
    internal void RecordDivergence() => _divergencesShadowMode++;

    private const int ChunkSize = 16;

    /// <summary>
    /// Hot-path query. Returns the cached mask + 8 destination Z values for (map, x, y, sourceZ).
    /// Returns false on off-map or multi-Z fallthrough; the caller should use the slow path.
    /// </summary>
    public bool TryGetMask(
        Map map, int x, int y, sbyte sourceZ,
        out byte mask,
        out sbyte destZN, out sbyte destZNE, out sbyte destZE, out sbyte destZSE,
        out sbyte destZS, out sbyte destZSW, out sbyte destZW, out sbyte destZNW,
        out CacheHitKind hitKind
    )
    {
        mask = 0;
        destZN = destZNE = destZE = destZSE = destZS = destZSW = destZW = destZNW = 0;

        if (map == null || map == Map.Internal || x < 0 || y < 0 || x >= map.Width || y >= map.Height)
        {
            hitKind = CacheHitKind.Fallthrough_OffMap;
            _fallthroughOffMap++;
            return false;
        }

        var chunkX = x >> 4;
        var chunkY = y >> 4;
        var key = EncodeKey(map.MapID, chunkX, chunkY);

        var hitKindResult = CacheHitKind.Hit;
        if (!_chunks.TryGetValue(key, out var chunk))
        {
            chunk = ResolveMissingChunk(map, chunkX, chunkY);
            _chunks[key] = chunk;
            hitKindResult = CacheHitKind.Miss_NotBuilt;
        }
        else
        {
            var sector = map.GetRealSector(chunkX, chunkY);
            if (chunk.BuiltMultisVersion != sector.MultisVersion)
            {
                // Stale chunk — always rebuild via the runtime baker. Precomputed files
                // reflect the cold static world and would re-read the same stale answer.
                chunk = BuildChunk(map, chunkX, chunkY);
                _chunks[key] = chunk;
                hitKindResult = CacheHitKind.Miss_DirtyRebuild;
                // _missesDirtyRebuild++ moved into the success switch below to
                // preserve the mutual-exclusivity invariant (a multi-Z fallthrough
                // on a freshly dirty-rebuilt chunk must NOT count both counters).
            }
        }

        chunk.LastTouchedTicks = Core.TickCount;

        var cellIndex = ((y - (chunkY << 4)) << 4) | (x - (chunkX << 4));

        if (chunk.IsCellMultiZ(cellIndex))
        {
            // Tier 4: consult the chunk's per-cell strata first (v5 file-loaded), then
            // fall back to the in-memory memo (PoC / boot-time-warmup path).
            if (TryStrataHit(chunk, cellIndex, sourceZ,
                    out mask,
                    out destZN, out destZNE, out destZE, out destZSE,
                    out destZS, out destZSW, out destZW, out destZNW)
                || TryTier4Hit(map.MapID, x, y, sourceZ,
                    out mask,
                    out destZN, out destZNE, out destZE, out destZSE,
                    out destZS, out destZSW, out destZW, out destZNW))
            {
                hitKind = CacheHitKind.Hit;
                _tier4Hits++;
                return true;
            }
            _tier4MissLog?.Add((x, y, sourceZ, (byte)CacheHitKind.Fallthrough_MultiZ));
            hitKind = CacheHitKind.Fallthrough_MultiZ;
            _fallthroughMultiZ++;
            return false;
        }

        // Source-Z guard (Plan 2C Part 2.1): the cache stores one answer per cell, baked
        // for sourceZ == BakedSourceZ. Queries with a different source-Z would diverge from
        // the slow path. StepHeight tolerance accepts the engine's own per-step Z change
        // envelope (1-unit Z jitter from incremental movement is OK).
        // EXPERIMENT confirmed (Plan 2D): loosening tolerance beyond StepHeight breaks parity
        // — the cache mask was baked at BakedSourceZ exactly, and tile reachability shifts at
        // step-height boundaries. StepHeight is the right (correctness-preserving) value.
        if (Math.Abs(sourceZ - chunk.BakedSourceZ[cellIndex]) > StepHeight)
        {
            // Tier 4: strata lookup also covers source-Z mismatch on cells that aren't
            // marked multi-Z but where the bake's chosen surface differs from the query Z.
            // (Strata are only populated for multi-Z cells, so this normally returns false
            // and we fall through to the in-memory memo — kept as a layer for the PoC and
            // boot-warmup approach.)
            if (TryStrataHit(chunk, cellIndex, sourceZ,
                    out mask,
                    out destZN, out destZNE, out destZE, out destZSE,
                    out destZS, out destZSW, out destZW, out destZNW)
                || TryTier4Hit(map.MapID, x, y, sourceZ,
                    out mask,
                    out destZN, out destZNE, out destZE, out destZSE,
                    out destZS, out destZSW, out destZW, out destZNW))
            {
                hitKind = CacheHitKind.Hit;
                _tier4Hits++;
                return true;
            }
            hitKind = CacheHitKind.Fallthrough_SourceZMismatch;
            _fallthroughSourceZMismatch++;
            return false;
        }

        mask = chunk.Mask[cellIndex];
        destZN  = chunk.DestZN[cellIndex];
        destZNE = chunk.DestZNE[cellIndex];
        destZE  = chunk.DestZE[cellIndex];
        destZSE = chunk.DestZSE[cellIndex];
        destZS  = chunk.DestZS[cellIndex];
        destZSW = chunk.DestZSW[cellIndex];
        destZW  = chunk.DestZW[cellIndex];
        destZNW = chunk.DestZNW[cellIndex];

        switch (hitKindResult)
        {
            case CacheHitKind.Miss_NotBuilt:
                {
                    _missesNotBuilt++;
                    break;
                }
            case CacheHitKind.Miss_DirtyRebuild:
                {
                    _missesDirtyRebuild++;
                    break;
                }
            case CacheHitKind.Hit:
                {
                    _hits++;
                    break;
                }
        }
        hitKind = hitKindResult;

        return true;
    }

    // ── Tier 4 PoC ──────────────────────────────────────────────────────────────────────────
    // Layout decision (PoC): a flat in-memory dictionary keyed by (mapId, x, y, sourceZ)
    // packed into a long. For 716 entries in the brit-inn region the dictionary footprint
    // is ~50 KB — small. Production would graduate this to a Tier 4 chunk record on disk.

    private static long Tier4Key(int mapId, int x, int y, sbyte sourceZ)
    {
        // Layout: [mapId 8b][x 16b][y 16b][reserved 8b][sourceZ 8b]
        return ((long)(mapId & 0xFF) << 56)
             | ((long)(x & 0xFFFF) << 40)
             | ((long)(y & 0xFFFF) << 24)
             | (long)(byte)sourceZ;
    }

    /// <summary>
    /// Tier 4 PoC: pre-resolve every cell in a square region around <paramref name="centerX"/>,
    /// <paramref name="centerY"/> for the given <paramref name="sourceZ"/>. Cells that the cache
    /// can answer directly are skipped; cells that fall through are slow-path-resolved (via
    /// <see cref="Server.Movement.Movement.CheckMovement"/> per direction) and the answer is
    /// stored in the in-memory Tier 4 memo. Subsequent <see cref="TryGetMask"/> calls for the
    /// same (cell, sourceZ) return a cache hit instead of falling through.
    /// </summary>
    public int BuildTier4ForRegion(Mobile m, Map map, int centerX, int centerY, int range, sbyte sourceZ)
    {
        if (map == null || map == Map.Internal)
        {
            return 0;
        }

        var added = 0;
        var x0 = Math.Max(0, centerX - range);
        var x1 = Math.Min(map.Width - 1, centerX + range);
        var y0 = Math.Max(0, centerY - range);
        var y1 = Math.Min(map.Height - 1, centerY + range);

        for (var x = x0; x <= x1; x++)
        {
            for (var y = y0; y <= y1; y++)
            {
                // Quick cache probe (does NOT increment counters meaningfully — these are
                // population-only calls before the bench measurement starts).
                var ok = TryGetMask(
                    map, x, y, sourceZ,
                    out _, out _, out _, out _, out _, out _, out _, out _, out _,
                    out var hitKind
                );

                if (hitKind != CacheHitKind.Fallthrough_MultiZ &&
                    hitKind != CacheHitKind.Fallthrough_SourceZMismatch)
                {
                    continue;
                }

                // Slow-path resolve all 8 directions. Pack directly into the entry
                // buffer to avoid a per-cell stackalloc inside the loop (CA2014).
                var entry = new byte[9];
                byte mask = 0;
                var loc = new Point3D(x, y, sourceZ);
                for (var d = 0; d < 8; d++)
                {
                    if (Server.Movement.Movement.CheckMovement(m, map, loc, (Direction)d, out var newZ))
                    {
                        mask |= (byte)(1 << d);
                        entry[1 + d] = (byte)(sbyte)newZ;
                    }
                }
                entry[0] = mask;
                _tier4Memo[Tier4Key(map.MapID, x, y, sourceZ)] = entry;
                added++;
            }
        }
        return added;
    }

    /// <summary>
    /// Drop the Tier 4 memo. Counters are not touched.
    /// </summary>
    public void ClearTier4Memo()
    {
        _tier4Memo.Clear();
    }

    /// <summary>
    /// v6 Tier 4 strata lookup: each entry's first byte is the inclusive upper bound
    /// (zEnd) of a contiguous-same-answer interval. Implicit lower bound = previous
    /// entry's zEnd + 1 (or <see cref="PrecomputedCacheFile.StrataSweepMin"/> for the
    /// first entry). Linear-scan returns the first entry whose range contains the
    /// query sourceZ. Misses when sourceZ is below the sweep min, above the last
    /// entry's zEnd, or the chunk has no strata.
    /// </summary>
    private bool TryStrataHit(
        WalkabilityChunk chunk, int cellIndex, sbyte sourceZ,
        out byte mask,
        out sbyte destZN, out sbyte destZNE, out sbyte destZE, out sbyte destZSE,
        out sbyte destZS, out sbyte destZSW, out sbyte destZW, out sbyte destZNW
    )
    {
        var strata = chunk.Strata;
        var offsets = chunk.StrataOffsetByCell;
        if (strata == null || offsets == null)
        {
            mask = 0;
            destZN = destZNE = destZE = destZSE = destZS = destZSW = destZW = destZNW = 0;
            return false;
        }

        var off = offsets[cellIndex];
        if (off < 0 || sourceZ < PrecomputedCacheFile.StrataSweepMin)
        {
            mask = 0;
            destZN = destZNE = destZE = destZSE = destZS = destZSW = destZW = destZNW = 0;
            return false;
        }

        // Layout at off: u8 entryCount + N × (sbyte zEnd, byte mask, 8 sbyte destZs).
        var entryCount = strata[off];
        var entryStart = off + 1;
        const int EntrySize = PrecomputedCacheFile.Tier4StrataEntrySize;

        for (var i = 0; i < entryCount; i++)
        {
            var entryZEnd = (sbyte)strata[entryStart + i * EntrySize];
            if (sourceZ <= entryZEnd)
            {
                // Found the interval that covers query.z. Return its answer.
                var entryOff = entryStart + i * EntrySize;
                mask    = strata[entryOff + 1];
                destZN  = (sbyte)strata[entryOff + 2];
                destZNE = (sbyte)strata[entryOff + 3];
                destZE  = (sbyte)strata[entryOff + 4];
                destZSE = (sbyte)strata[entryOff + 5];
                destZS  = (sbyte)strata[entryOff + 6];
                destZSW = (sbyte)strata[entryOff + 7];
                destZW  = (sbyte)strata[entryOff + 8];
                destZNW = (sbyte)strata[entryOff + 9];
                return true;
            }
        }

        // sourceZ is above the last entry's zEnd — outside the sweep range. Fall through.
        mask = 0;
        destZN = destZNE = destZE = destZSE = destZS = destZSW = destZW = destZNW = 0;
        return false;
    }

    /// <summary>
    /// Tier 4 PoC: lookup a pre-resolved (cell, sourceZ) answer in the memo. Returns
    /// true and populates the out-params on hit.
    /// </summary>
    private bool TryTier4Hit(
        int mapId, int x, int y, sbyte sourceZ,
        out byte mask,
        out sbyte destZN, out sbyte destZNE, out sbyte destZE, out sbyte destZSE,
        out sbyte destZS, out sbyte destZSW, out sbyte destZW, out sbyte destZNW
    )
    {
        if (_tier4Memo.Count == 0)
        {
            mask = 0;
            destZN = destZNE = destZE = destZSE = destZS = destZSW = destZW = destZNW = 0;
            return false;
        }
        if (_tier4Memo.TryGetValue(Tier4Key(mapId, x, y, sourceZ), out var entry))
        {
            mask    = entry[0];
            destZN  = (sbyte)entry[1];
            destZNE = (sbyte)entry[2];
            destZE  = (sbyte)entry[3];
            destZSE = (sbyte)entry[4];
            destZS  = (sbyte)entry[5];
            destZSW = (sbyte)entry[6];
            destZW  = (sbyte)entry[7];
            destZNW = (sbyte)entry[8];
            return true;
        }
        mask = 0;
        destZN = destZNE = destZE = destZSE = destZS = destZSW = destZW = destZNW = 0;
        return false;
    }

    /// <summary>
    /// Chunk-miss resolution: consult any loaded precomputed file for this map
    /// before falling through to the runtime baker. Tier 0 is synthesized as an
    /// all-zero <see cref="WalkabilityChunk"/> (no I/O); Tier 3 reads ~2.6 KB
    /// from the file; missing-from-file or no-file-loaded falls through to
    /// <see cref="BuildChunk"/>.
    /// </summary>
    private WalkabilityChunk ResolveMissingChunk(Map map, int chunkX, int chunkY)
    {
        if (_precomputed.TryGetValue(map.MapID, out var file))
        {
            if (file.IsTier0(chunkX, chunkY))
            {
                var chunk = new WalkabilityChunk();
                // mask/destZ arrays already zero-initialised; Tier 0 means no walkable surface,
                // so MovementImpl will see mask=0 and report all 8 directions impassable.
                var sector = map.GetRealSector(chunkX, chunkY);
                chunk.BuiltMultisVersion = sector.MultisVersion;
                _loadedFromFile++;
                return chunk;
            }

            if (!file.IsNotInFile(chunkX, chunkY))
            {
                var chunk = new WalkabilityChunk();
                if (file.TryReadChunk(chunkX, chunkY, chunk, map))
                {
                    var sector = map.GetRealSector(chunkX, chunkY);
                    chunk.BuiltMultisVersion = sector.MultisVersion;
                    _loadedFromFile++;
                    return chunk;
                }
                // Fall through on read failure — the loader logs the warning.
            }
        }

        return BuildChunk(map, chunkX, chunkY);
    }

    private WalkabilityChunk BuildChunk(Map map, int chunkX, int chunkY)
    {
        var chunk = new WalkabilityChunk();
        var sector = map.GetRealSector(chunkX, chunkY);
        chunk.BuiltMultisVersion = sector.MultisVersion;

        var baseX = chunkX << 4;
        var baseY = chunkY << 4;

        for (var dy = 0; dy < ChunkSize; dy++)
        {
            for (var dx = 0; dx < ChunkSize; dx++)
            {
                var x = baseX + dx;
                var y = baseY + dy;
                var cell = (dy << 4) | dx;

                map.GetAverageZ(x, y, out _, out var avgZ, out _);

                // Bake from the slow path's "standing Z" — the Z a creature actually stands at
                // on this cell. For paver-over-ground / bridge cells, this is the SURFACE Z, not
                // the ground avg. A* tracks `_nodes[idx].z` as the slow path's newZ (= standing Z),
                // so the cache's BakedSourceZ must match for the source-Z guard to not over-fire.
                var standingZ = (sbyte)StaticWalkabilityBaker.ComputeStandingZ(map, x, y, avgZ);

                var result = StaticWalkabilityBaker.ComputeMaskAt(map, x, y, standingZ);

                chunk.Mask[cell] = result.Mask;
                chunk.BakedSourceZ[cell] = standingZ;
                chunk.DestZN[cell]  = result.DestZ_N;
                chunk.DestZNE[cell] = result.DestZ_NE;
                chunk.DestZE[cell]  = result.DestZ_E;
                chunk.DestZSE[cell] = result.DestZ_SE;
                chunk.DestZS[cell]  = result.DestZ_S;
                chunk.DestZSW[cell] = result.DestZ_SW;
                chunk.DestZW[cell]  = result.DestZ_W;
                chunk.DestZNW[cell] = result.DestZ_NW;

                // Multi-Z detection (Plan 2C Part 1): Z-aware reachability check.
                // A cell is multi-Z only if >=2 surfaces are reachable from standingZ —
                // mirrors the baker's CheckStaticStep filter so we don't over-mark.
                if (CountReachableSurfaces(map, x, y, standingZ) > 1)
                {
                    chunk.MarkCellMultiZ(cell);
                }
            }
        }

        _buildsTotal++;
        return chunk;
    }

    /// <summary>
    /// Conservative heuristic for multi-Z detection: counts walkable static + multi tiles
    /// plus walkable land. Does NOT verify vertical separation (creature standability gap).
    /// Over-counting is safe — false positives route the cell to the MovementImpl slow
    /// path harmlessly. Under-counting would be dangerous (would let the cache answer
    /// for a multi-Z cell). True multi-Z encoding is deferred to Plan 2C.
    ///
    /// Plan 2C Part 1: kept around for diagnostic comparison only — production code
    /// uses CountReachableSurfaces below.
    /// </summary>
    internal static int CountWalkableSurfaces(Map map, int x, int y)
    {
        var count = 0;
        foreach (var tile in map.Tiles.GetStaticAndMultiTiles(x, y))
        {
            var data = TileData.ItemTable[tile.ID & TileData.MaxItemValue];
            if (data.Surface && !data.Impassable)
            {
                count++;
            }
        }

        // Land itself counts as a surface unless impassable
        var landTile = map.Tiles.GetLandTile(x, y);
        var landFlags = TileData.LandTable[landTile.ID & TileData.MaxLandValue].Flags;
        if (!landTile.Ignored && (landFlags & TileFlag.Impassable) == 0)
        {
            count++;
        }

        return count;
    }

    private const int PersonHeight = 16;
    private const int StepHeight = 2;

    /// <summary>
    /// Z-aware multi-Z detection: counts walkable surfaces that are actually reachable
    /// from a creature standing at sourceZ. Mirrors the filter logic in
    /// StaticWalkabilityBaker.CheckStaticStep so cells flagged multi-Z here are exactly
    /// those where the baker would have multiple distinct candidate destinations.
    ///
    /// A surface is reachable when:
    ///   1. itemData.Surface && !itemData.Impassable
    ///   2. stepTop >= itemTop (creature can step UP onto it)
    ///   3. sourceZ + PersonHeight > itemZ && itemZ + itemData.Height > sourceZ (vertical overlap)
    /// </summary>
    internal static int CountReachableSurfaces(Map map, int x, int y, sbyte sourceZ)
    {
        var startTop = sourceZ + PersonHeight;
        var stepTop = startTop + StepHeight;
        var count = 0;

        foreach (var tile in map.Tiles.GetStaticAndMultiTiles(x, y))
        {
            var data = TileData.ItemTable[tile.ID & TileData.MaxItemValue];
            if (!data.Surface || data.Impassable)
            {
                continue;
            }

            var itemZ = tile.Z;
            var itemTop = data.Bridge ? itemZ : itemZ + data.Height;

            if (stepTop < itemTop)
            {
                continue;
            }

            if (sourceZ + PersonHeight > itemZ && itemZ + data.Height > sourceZ)
            {
                count++;
            }
        }

        // Land surface check — same shape, but use GetAverageZ for the land's effective top.
        var landTile = map.Tiles.GetLandTile(x, y);
        var landFlags = TileData.LandTable[landTile.ID & TileData.MaxLandValue].Flags;
        if (!landTile.Ignored && (landFlags & TileFlag.Impassable) == 0)
        {
            map.GetAverageZ(x, y, out var landZ, out _, out var landTop);
            if (stepTop >= landZ && sourceZ + PersonHeight > landZ && landTop > sourceZ)
            {
                count++;
            }
        }

        return count;
    }
}
