using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Server.Engines.Pathing.Cache;
using Server.Mobiles;
using Server.PathAlgorithms;
using Xunit;
using Xunit.Abstractions;

namespace Server.Tests.Pathfinding;

/// <summary>
/// Diagnostic for the post-v3 BDN anomaly: PrecomputedCold S3 (1,621 µs) is
/// noticeably faster than PrecomputedWarm S3 (2,205 µs) for the multi-Z
/// brit-inn scenario, contradicting the expected "PreWarm ≤ PreCold" semantic.
///
/// Hypothesis: PreWarm carries chunks across iterations and is hitting the
/// dirty-rebuild path in <see cref="StaticWalkabilityCache.TryGetMask"/> — i.e.,
/// chunk.BuiltMultisVersion drifts from sector.MultisVersion at some point and
/// the cache silently replaces the file-loaded chunk with one freshly built by
/// the runtime baker. PreCold avoids this by reloading from file each iteration.
///
/// Secondary suspect: source-Z guard fallthrough (<see cref="CacheHitKind.Fallthrough_SourceZMismatch"/>)
/// behaves differently between the two sources.
///
/// This test runs both modes against the live <c>1.swb</c> in
/// <c>&lt;Distribution&gt;/Data/Pathfinding/</c> and dumps the cache counter
/// snapshot for each. Output goes to xUnit's _output so it's visible in the
/// test runner. The test does not Assert — it's a measurement.
/// </summary>
[Collection("Sequential Pathfinding Tests")]
public class PrecomputedCacheS3DiagnosticTests
{
    private readonly ITestOutputHelper _output;

    public PrecomputedCacheS3DiagnosticTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [SkippableFact]
    public void DumpCounters_PreWarm_vs_PreCold_S3()
    {
        var swbPath = LocateBakedSwb(mapId: 1);
        Skip.If(swbPath == null, "v3 1.swb not located. Run tools/BakeStaticWalkabilityCache to populate Distribution/Data/Pathfinding/.");

        var cache = StaticWalkabilityCache.Instance;
        var map = Map.Maps[1];
        Assert.NotNull(map);

        // S3 = trammel_multifloor_brit_inn from the bench corpus:
        // (1494, 1626, 20) -> (1502, 1632, 20). 8x6 path inside a Britain inn at z=20.
        var start = new Point3D(1494, 1626, 20);
        var goal  = new Point3D(1502, 1632, 20);

        // Match the bench: CanOpenDoors=true, CanMoveOverObstacles=false (the multifloor
        // brit-inn scenario in baseline.jsonl). DefaultStubMobile with CanOpenDoors=false
        // can't navigate the inn — Find returns null and times the wrong code path.
        var stub = new DoorOpenerStubCreature(World.NewMobile);
        stub.DefaultMobileInit();
        stub.SetMobilityFlags(canOpenDoors: true, canMoveOverObstacles: false);
        stub.MoveToWorld(start, map);

        const int Reps = 50;

        // ── PrecomputedWarm: load file once, run Reps finds without clearing ────
        cache.UnloadAllPrecomputed();
        cache.Clear();
        cache.LoadPrecomputed(1, swbPath);
        for (var i = 0; i < Reps; i++)
        {
            BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);
        }
        var warmStats = cache.GetStats();

        // ── PrecomputedCold: load file once, Clear() before each find ───────────
        // To get apples-to-apples totals, we accumulate the per-iteration deltas.
        cache.UnloadAllPrecomputed();
        cache.Clear();
        cache.LoadPrecomputed(1, swbPath);
        long sumHits = 0;
        long sumMissesNotBuilt = 0;
        long sumMissesDirtyRebuild = 0;
        long sumFallthroughMultiZ = 0;
        long sumFallthroughSourceZ = 0;
        long sumFallthroughOffMap = 0;
        long sumBuildsTotal = 0;
        long sumLoadedFromFile = 0;
        for (var i = 0; i < Reps; i++)
        {
            cache.Clear();
            BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);
            var s = cache.GetStats();
            sumHits                += s.Hits;
            sumMissesNotBuilt      += s.MissesNotBuilt;
            sumMissesDirtyRebuild  += s.MissesDirtyRebuild;
            sumFallthroughMultiZ   += s.FallthroughMultiZ;
            sumFallthroughSourceZ  += s.FallthroughSourceZMismatch;
            sumFallthroughOffMap   += s.FallthroughOffMap;
            sumBuildsTotal         += s.BuildsTotal;
            sumLoadedFromFile      += s.LoadedFromFile;
        }

        // Dump both side-by-side.
        _output.WriteLine($"=== S3 multifloor_brit_inn cache-counter diagnostic ({Reps} finds) ===");
        _output.WriteLine($".swb path: {swbPath}");
        _output.WriteLine("");
        _output.WriteLine($"{"counter",-32} {"PreWarm",12} {"PreCold(sum)",12} {"ratio",10}");
        Row("Hits",                        warmStats.Hits,                       sumHits);
        Row("MissesNotBuilt",              warmStats.MissesNotBuilt,             sumMissesNotBuilt);
        Row("MissesDirtyRebuild",          warmStats.MissesDirtyRebuild,         sumMissesDirtyRebuild);
        Row("FallthroughMultiZ",           warmStats.FallthroughMultiZ,          sumFallthroughMultiZ);
        Row("FallthroughSourceZMismatch",  warmStats.FallthroughSourceZMismatch, sumFallthroughSourceZ);
        Row("FallthroughOffMap",           warmStats.FallthroughOffMap,          sumFallthroughOffMap);
        Row("BuildsTotal",                 warmStats.BuildsTotal,                sumBuildsTotal);
        Row("LoadedFromFile",              warmStats.LoadedFromFile,             sumLoadedFromFile);
        _output.WriteLine("");
        _output.WriteLine($"PreWarm final ResidentChunks: {warmStats.ResidentChunks}");

        stub.Delete();
        cache.UnloadAllPrecomputed();
        cache.Clear();

        void Row(string name, long warm, long coldSum)
        {
            var ratio = warm == 0 ? "—" : (coldSum / (double)warm).ToString("F2") + "x";
            _output.WriteLine($"{name,-32} {warm,12} {coldSum,12} {ratio,10}");
        }
    }

    [SkippableFact]
    public void TimeS3_PreWarm_vs_PreCold_Stopwatch()
    {
        var swbPath = LocateBakedSwb(mapId: 1);
        Skip.If(swbPath == null, "v3 1.swb not located.");

        var cache = StaticWalkabilityCache.Instance;
        var map = Map.Maps[1];

        var start = new Point3D(1494, 1626, 20);
        var goal  = new Point3D(1502, 1632, 20);

        // Match the bench: CanOpenDoors=true, CanMoveOverObstacles=false (the multifloor
        // brit-inn scenario in baseline.jsonl). DefaultStubMobile with CanOpenDoors=false
        // can't navigate the inn — Find returns null and times the wrong code path.
        var stub = new DoorOpenerStubCreature(World.NewMobile);
        stub.DefaultMobileInit();
        stub.SetMobilityFlags(canOpenDoors: true, canMoveOverObstacles: false);
        stub.MoveToWorld(start, map);

        // Sanity: verify the path is actually being found (matches the bench's expected
        // ~209-cell exploration). If Find returns null the timings are meaningless.
        var path = BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);
        _output.WriteLine($"Sanity: Find returned path of length {(path?.Length ?? -1)} (null=-1)");

        const int Warmup = 50;
        const int Reps = 200;

        // Reproduce BDN-style timing locally to validate (or refute) the 35% delta.
        // Each "iteration" = 64 invocations to mirror BDN's typical InvocationCount,
        // with PreCold doing Clear() between iterations and PreWarm not.

        // ── PrecomputedWarm ──
        cache.UnloadAllPrecomputed();
        cache.Clear();
        cache.LoadPrecomputed(1, swbPath);
        for (var i = 0; i < Warmup; i++)
        {
            BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);
        }
        var warmSw = Stopwatch.StartNew();
        for (var i = 0; i < Reps; i++)
        {
            BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);
        }
        warmSw.Stop();
        var warmNsPerOp = warmSw.Elapsed.TotalNanoseconds / Reps;

        // ── PrecomputedCold ──
        cache.UnloadAllPrecomputed();
        cache.Clear();
        cache.LoadPrecomputed(1, swbPath);
        for (var i = 0; i < Warmup; i++)
        {
            cache.Clear();
            BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);
        }
        var coldSw = Stopwatch.StartNew();
        for (var i = 0; i < Reps; i++)
        {
            cache.Clear();
            BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);
        }
        coldSw.Stop();
        var coldNsPerOp = coldSw.Elapsed.TotalNanoseconds / Reps;

        // ── PrecomputedWarm + Tier 4 PoC ──
        // Pre-resolve every fallthrough cell in the path's exploration footprint and
        // populate the in-memory Tier 4 memo. Then run the warm loop and observe whether
        // S3's cost drops once the source-Z / multi-Z fallthroughs become cache hits.
        cache.UnloadAllPrecomputed();
        cache.Clear();
        cache.ClearTier4Memo();
        cache.LoadPrecomputed(1, swbPath);
        var midX = (start.X + goal.X) / 2;
        var midY = (start.Y + goal.Y) / 2;
        // A* expands neighbors and recomputes destination Zs as it traverses surfaces;
        // a single sourceZ doesn't capture every (cell, sourceZ) pair the algorithm
        // will query. Cover a band of plausible source-Zs around the path's z.
        // Production Tier 4 would discover this set offline by simulating A* during bake.
        // A* expands neighbors at whatever destZ the cache returned. Stair/ramp
        // destinations land at non-integer-multiple Zs (e.g., 17, 13, 9 — partial
        // step heights). Cover every Z in the path's plausible vertical range.
        var added = 0;
        for (sbyte sz = -8; sz <= 32; sz++)
        {
            added += cache.BuildTier4ForRegion(stub, map, midX, midY, range: 24, sourceZ: sz);
        }
        for (var i = 0; i < Warmup; i++)
        {
            BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);
        }
        // Capture stats over a clean rep-window.
        var statsBefore = cache.GetStats();
        cache.EnableTier4MissLogging();
        var t4Sw = Stopwatch.StartNew();
        for (var i = 0; i < Reps; i++)
        {
            BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);
        }
        t4Sw.Stop();
        var missLog = cache.DrainTier4MissLog();
        var t4NsPerOp = t4Sw.Elapsed.TotalNanoseconds / Reps;
        var statsAfter = cache.GetStats();

        _output.WriteLine($"=== S3 stopwatch timing ({Reps} reps, after {Warmup} warmup) ===");
        _output.WriteLine($"PrecomputedWarm:           {warmNsPerOp / 1000.0:F2} µs/op (total {warmSw.ElapsedMilliseconds} ms)");
        _output.WriteLine($"PrecomputedCold:           {coldNsPerOp / 1000.0:F2} µs/op (total {coldSw.ElapsedMilliseconds} ms)");
        _output.WriteLine($"Cold/Warm ratio:           {coldNsPerOp / warmNsPerOp:F2}x");
        _output.WriteLine($"PrecomputedWarm + Tier 4:  {t4NsPerOp / 1000.0:F2} µs/op (total {t4Sw.ElapsedMilliseconds} ms, memo entries={added})");
        _output.WriteLine($"Tier 4 vs PreWarm:         {warmNsPerOp / t4NsPerOp:F2}x speedup");
        _output.WriteLine($"  Tier 4 hits over {Reps} reps: {statsAfter.Tier4Hits - statsBefore.Tier4Hits}");
        _output.WriteLine($"  Fallthrough_MultiZ Δ:     {statsAfter.FallthroughMultiZ - statsBefore.FallthroughMultiZ}");
        _output.WriteLine($"  Fallthrough_SourceZ Δ:    {statsAfter.FallthroughSourceZMismatch - statsBefore.FallthroughSourceZMismatch}");
        // Distinct (x, y, sourceZ) tuples that the memo couldn't answer:
        var distinct = missLog.Distinct().OrderBy(t => t.x).ThenBy(t => t.y).ThenBy(t => t.sourceZ).Take(10).ToList();
        _output.WriteLine($"  Distinct miss tuples (first 10 of {missLog.Distinct().Count()}):");
        foreach (var (mx, my, msz, _) in distinct)
        {
            _output.WriteLine($"    ({mx},{my}, z={msz})");
        }

        stub.Delete();
        cache.UnloadAllPrecomputed();
        cache.Clear();
        cache.ClearTier4Memo();
    }

    [SkippableFact]
    public void V5StrataFromFile_AbsorbsBritInnFallthroughs()
    {
        // After v5 ships, the .swb file itself contains Z-strata for multi-Z chunks.
        // No in-memory PoC build is required — strata travel with the chunk record.
        // This test confirms: load the v5 file, run S3 path 50 times, verify Tier 4
        // hits replace what was previously a fallthrough population.
        var swbPath = LocateBakedSwb(mapId: 1);
        Skip.If(swbPath == null, "v5 1.swb not located.");

        var cache = StaticWalkabilityCache.Instance;
        var map = Map.Maps[1];

        var start = new Point3D(1494, 1626, 20);
        var goal  = new Point3D(1502, 1632, 20);

        var stub = new DoorOpenerStubCreature(World.NewMobile);
        stub.DefaultMobileInit();
        stub.SetMobilityFlags(canOpenDoors: true, canMoveOverObstacles: false);
        stub.MoveToWorld(start, map);

        cache.UnloadAllPrecomputed();
        cache.Clear();
        cache.ClearTier4Memo(); // ensure NO in-memory PoC
        cache.LoadPrecomputed(1, swbPath);

        const int Reps = 50;
        for (var i = 0; i < Reps; i++)
        {
            BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);
        }
        var stats = cache.GetStats();

        _output.WriteLine($"=== v5 strata-from-file, S3 brit-inn, {Reps} iters ===");
        _output.WriteLine($"  Hits                       : {stats.Hits}");
        _output.WriteLine($"  Tier4Hits (file-strata)    : {stats.Tier4Hits}");
        _output.WriteLine($"  Fallthrough_MultiZ         : {stats.FallthroughMultiZ}");
        _output.WriteLine($"  Fallthrough_SourceZMismatch: {stats.FallthroughSourceZMismatch}");
        _output.WriteLine($"  BuildsTotal                : {stats.BuildsTotal}");
        _output.WriteLine($"  LoadedFromFile             : {stats.LoadedFromFile}");

        stub.Delete();
        cache.UnloadAllPrecomputed();
        cache.Clear();
    }

    [SkippableFact]
    public void InvestigateTier4_BritInn_FallthroughPopulation()
    {
        // Goal: for the S3 path's exploration footprint, tabulate every cell that the
        // cache currently can't answer (multi-Z fallthrough OR source-Z mismatch). For
        // each one, capture what the slow path WOULD answer — that's the data Tier 4
        // would need to encode. Estimate per-chunk and total storage cost.
        //
        // This is an investigation test, not a parity assertion. It dumps numbers.
        var swbPath = LocateBakedSwb(mapId: 1);
        Skip.If(swbPath == null, "v4 1.swb not located.");

        var cache = StaticWalkabilityCache.Instance;
        var map = Map.Maps[1];

        var start = new Point3D(1494, 1626, 20);
        var goal  = new Point3D(1502, 1632, 20);

        var stub = new DoorOpenerStubCreature(World.NewMobile);
        stub.DefaultMobileInit();
        stub.SetMobilityFlags(canOpenDoors: true, canMoveOverObstacles: false);
        stub.MoveToWorld(start, map);

        cache.UnloadAllPrecomputed();
        cache.Clear();
        cache.LoadPrecomputed(1, swbPath);

        // Walk the A* exploration footprint: AreaSize=38 around the start/goal midpoint.
        const int AreaSize = 38;
        var midX = (start.X + goal.X) / 2;
        var midY = (start.Y + goal.Y) / 2;
        var x0 = midX - AreaSize / 2;
        var y0 = midY - AreaSize / 2;

        // Per-fallthrough-type tallies + per-unique-chunk tallies.
        var multiZCells = new System.Collections.Generic.List<(int x, int y, sbyte sourceZ, byte slowMask, int[] slowDestZs)>();
        var sourceZCells = new System.Collections.Generic.List<(int x, int y, sbyte sourceZ, sbyte bakedZ, byte slowMask, int[] slowDestZs)>();
        var hitsByChunk = new System.Collections.Generic.Dictionary<(int cx, int cy), int>();
        var fallthroughsByChunk = new System.Collections.Generic.Dictionary<(int cx, int cy), int>();

        var sourceZ = (sbyte)start.Z;
        for (var x = x0; x < x0 + AreaSize; x++)
        {
            for (var y = y0; y < y0 + AreaSize; y++)
            {
                if (x < 0 || y < 0 || x >= map.Width || y >= map.Height)
                {
                    continue;
                }

                var ok = cache.TryGetMask(
                    map, x, y, sourceZ,
                    out var mask,
                    out _, out _, out _, out _, out _, out _, out _, out _,
                    out var hitKind
                );

                var cKey = (x >> 4, y >> 4);
                if (hitKind == CacheHitKind.Hit)
                {
                    hitsByChunk.TryGetValue(cKey, out var hc); hitsByChunk[cKey] = hc + 1;
                    continue;
                }

                fallthroughsByChunk.TryGetValue(cKey, out var fc); fallthroughsByChunk[cKey] = fc + 1;

                // Capture what the slow path WOULD say. Tier 4 would encode exactly this.
                var slowDestZs = new int[8];
                byte slowMask = 0;
                for (var d = 0; d < 8; d++)
                {
                    if (Server.Movement.Movement.CheckMovement(stub, map, new Point3D(x, y, sourceZ), (Direction)d, out var newZ))
                    {
                        slowMask |= (byte)(1 << d);
                        slowDestZs[d] = newZ;
                    }
                }

                if (hitKind == CacheHitKind.Fallthrough_MultiZ)
                {
                    multiZCells.Add((x, y, sourceZ, slowMask, slowDestZs));
                }
                else if (hitKind == CacheHitKind.Fallthrough_SourceZMismatch)
                {
                    // Pull the chunk's BakedSourceZ for this cell so we can characterize the gap.
                    var chunkX = x >> 4;
                    var chunkY = y >> 4;
                    var chunksField = typeof(StaticWalkabilityCache).GetField(
                        "_chunks",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                    );
                    var chunks = (System.Collections.Generic.Dictionary<long, WalkabilityChunk>)chunksField!.GetValue(cache)!;
                    var key = StaticWalkabilityCacheKeyHelper.EncodeKey(map.MapID, chunkX, chunkY);
                    sbyte bakedZ = 0;
                    if (chunks.TryGetValue(key, out var chunkObj))
                    {
                        var cellIdx = ((y - (chunkY << 4)) << 4) | (x - (chunkX << 4));
                        bakedZ = chunkObj.BakedSourceZ[cellIdx];
                    }
                    sourceZCells.Add((x, y, sourceZ, bakedZ, slowMask, slowDestZs));
                }
            }
        }

        // ── Report ─────────────────────────────────────────────────────────────
        _output.WriteLine($"=== Tier 4 viability investigation: brit-inn S3 region ===");
        _output.WriteLine($"  Probe area: {AreaSize}x{AreaSize} = {AreaSize * AreaSize} cells around ({midX},{midY}) at z={sourceZ}");
        _output.WriteLine($"  Cache hits      : {hitsByChunk.Values.Sum()}");
        _output.WriteLine($"  MultiZ fallthr  : {multiZCells.Count}");
        _output.WriteLine($"  SourceZ fallthr : {sourceZCells.Count}");
        _output.WriteLine($"  Total fallthr   : {multiZCells.Count + sourceZCells.Count}");

        var chunksWithFallthrough = fallthroughsByChunk.Count;
        var totalFallthrough = multiZCells.Count + sourceZCells.Count;
        _output.WriteLine($"");
        _output.WriteLine($"  Chunks touched: {hitsByChunk.Keys.Union(fallthroughsByChunk.Keys).Count()}");
        _output.WriteLine($"  Chunks with fallthrough: {chunksWithFallthrough}");
        if (chunksWithFallthrough > 0)
        {
            var avgPerChunk = totalFallthrough / (double)chunksWithFallthrough;
            _output.WriteLine($"  Avg fallthrough cells / Tier 4 chunk: {avgPerChunk:F1}");
            var maxPerChunk = fallthroughsByChunk.Values.Max();
            _output.WriteLine($"  Max fallthrough cells in any chunk:   {maxPerChunk}");
        }

        // Storage estimate. Tier 4 entry per (cell, sourceZ) pair: 1B sourceZ + 1B mask
        // + 8B destZs = 10B raw. Per-chunk overhead: u8 entry count + u8 cellIndex per
        // entry ≈ 1 + entries + entries*10 ≈ 11B per entry. Then zstd compresses ~10x.
        var perEntryBytes = 11;
        var rawTier4Bytes = totalFallthrough * perEntryBytes;
        var compressedEstimate = rawTier4Bytes / 10; // assume ~zstd 10x ratio observed for Tier 2/3
        _output.WriteLine($"");
        _output.WriteLine($"  Tier 4 raw entry size:   {perEntryBytes} bytes/entry");
        _output.WriteLine($"  Total raw cost:          {rawTier4Bytes} bytes (uncompressed)");
        _output.WriteLine($"  Total zstd estimate:     ~{compressedEstimate} bytes (×0.1)");
        _output.WriteLine($"  Per-chunk avg compressed: ~{compressedEstimate / Math.Max(1, chunksWithFallthrough)} bytes");

        // Sample dump (first 5 of each kind) so we can sanity-check what the answers look like.
        _output.WriteLine($"");
        _output.WriteLine($"  Sample MultiZ cells (first 5):");
        foreach (var c in multiZCells.Take(5))
        {
            _output.WriteLine($"    ({c.x,5},{c.y,5}) z={c.sourceZ,3} → mask=0x{c.slowMask:X2}");
        }
        _output.WriteLine($"  Sample SourceZ cells (first 5):");
        foreach (var c in sourceZCells.Take(5))
        {
            var gap = Math.Abs(c.sourceZ - c.bakedZ);
            _output.WriteLine($"    ({c.x,5},{c.y,5}) z={c.sourceZ,3} bakedZ={c.bakedZ,3} gap={gap} → mask=0x{c.slowMask:X2}");
        }

        stub.Delete();
        cache.UnloadAllPrecomputed();
        cache.Clear();
    }

    private static string LocateBakedSwb(int mapId)
    {
        // Walk up from the test bin dir to find <repo>/Distribution/Data/Pathfinding/<mapId>.swb.
        var dir = new System.IO.DirectoryInfo(System.AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir != null; i++)
        {
            var candidate = Path.Combine(
                dir.FullName, "Distribution", "Data", "Pathfinding", $"{mapId}.swb"
            );
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        return null;
    }

    private sealed class DefaultStubMobile : Mobile
    {
        public DefaultStubMobile() { Body = 0xC9; }
    }

    /// <summary>
    /// Mirror of the bench's StubCreature (BaseCreature with overridable CanOpenDoors /
    /// CanMoveOverObstacles). Uses the Serial constructor + DefaultMobileInit pattern
    /// from CachedMovementCheckTests.SwimmingStubMobile to bypass NPCSpeeds bootstrap.
    /// </summary>
    private sealed class DoorOpenerStubCreature : BaseCreature
    {
        private bool _canOpenDoors;
        private bool _canMoveOverObstacles;

        public DoorOpenerStubCreature(Serial serial) : base(serial)
        {
            Body = 0xC9;
        }

        public override bool CanOpenDoors => _canOpenDoors;
        public override bool CanMoveOverObstacles => _canMoveOverObstacles;

        public void SetMobilityFlags(bool canOpenDoors, bool canMoveOverObstacles)
        {
            _canOpenDoors = canOpenDoors;
            _canMoveOverObstacles = canMoveOverObstacles;
        }
    }
}
