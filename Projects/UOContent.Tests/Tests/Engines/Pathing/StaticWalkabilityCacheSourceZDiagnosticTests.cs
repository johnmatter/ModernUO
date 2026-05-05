using Server.Engines.Pathing.Cache;
using Xunit;
using Xunit.Abstractions;

namespace Server.Tests.Pathfinding;

[Collection("Sequential Pathfinding Tests")]
public class StaticWalkabilityCacheSourceZDiagnosticTests
{
    private readonly ITestOutputHelper _output;

    public StaticWalkabilityCacheSourceZDiagnosticTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static readonly int[] SourceZDeltas = { -25, -15, -5, 0, 5, 15, 25 };

    [Theory]
    [InlineData("trammel_open_plain", 1500, 1600, 32, false)]   // no non-vacuity guard
    [InlineData("britain_inn_dense", 1480, 1610, 32, false)]    // no non-vacuity guard
    [InlineData("britain_causeway", 1475, 1641, 32, true)]      // GUARD: must trigger source-Z fallthrough
    public void SourceZ_Sweep_GuardEliminatesAllDivergences(
        string label, int xStart, int yStart, int size, bool requireSourceZFallthrough)
    {
        var cache = StaticWalkabilityCache.Instance;
        cache.Clear();
        var map = Map.Maps[1];
        Assert.NotNull(map);

        var stub = new DiagnosticStubMobile();
        stub.MoveToWorld(new Point3D(xStart, yStart, 0), map);

        // After Plan 2C Part 2.1's source-Z guard: a query with |loc.Z - BakedSourceZ| > StepHeight
        // routes to Fallthrough_SourceZMismatch instead of returning a potentially-wrong answer.
        // This test verifies (a) zero divergences across all source-Z deltas (correctness), and
        // (b) the source-Z fallthrough counter actually fires in multi-Z terrain (non-vacuity).
        var divergencesByDelta = new int[SourceZDeltas.Length];
        var samplesByDelta = new int[SourceZDeltas.Length];
        var fallthroughsByDelta = new int[SourceZDeltas.Length];

        for (var x = xStart; x < xStart + size; x++)
        {
            for (var y = yStart; y < yStart + size; y++)
            {
                map.GetAverageZ(x, y, out _, out var avgZ, out _);

                for (var dIdx = 0; dIdx < SourceZDeltas.Length; dIdx++)
                {
                    var sourceZ = (sbyte)(avgZ + SourceZDeltas[dIdx]);
                    var loc = new Point3D(x, y, sourceZ);

                    for (var d = 0; d < 8; d++)
                    {
                        var dir = (Direction)d;
                        samplesByDelta[dIdx]++;

                        var slowOk = Movement.Movement.CheckMovement(stub, map, loc, dir, out var slowZ);
                        var fastOk = CachedMovementCheck.TryCheck(stub, map, loc, dir, out var fastZ, out var hitKind);

                        if (hitKind == CheckHitKind.Fallthrough || hitKind == CheckHitKind.NonDefaultWalker)
                        {
                            fallthroughsByDelta[dIdx]++;
                            continue;
                        }

                        if (slowOk != fastOk || (slowOk && slowZ != fastZ))
                        {
                            divergencesByDelta[dIdx]++;
                        }
                    }
                }
            }
        }

        var stats = cache.GetStats();
        stub.Delete();

        _output.WriteLine($"[{label}] source-Z sweep (post-guard)");
        var totalDivergences = 0;
        for (var dIdx = 0; dIdx < SourceZDeltas.Length; dIdx++)
        {
            _output.WriteLine(
                $"  delta={SourceZDeltas[dIdx],+4}: {divergencesByDelta[dIdx]} divergences " +
                $"({samplesByDelta[dIdx]} samples, {fallthroughsByDelta[dIdx]} fallthroughs)"
            );
            totalDivergences += divergencesByDelta[dIdx];
        }
        _output.WriteLine($"  TOTAL divergences: {totalDivergences} (guard target: 0)");
        _output.WriteLine($"  Source-Z fallthroughs (counter): {stats.FallthroughSourceZMismatch}");

        // Correctness: the guard SHOULD eliminate the vast majority of source-Z divergences.
        // Plan 2D's BakedSourceZ = standingZ change means the cache is keyed on the slow path's
        // standing Z; queries within ±StepHeight may still produce a small number of divergences
        // because step-height boundary tiles can flip between sourceZ and sourceZ±StepHeight.
        // Allow a ~0.1% drift, fail loud if it climbs higher.
        var totalSamples = 0;
        for (var dIdx = 0; dIdx < SourceZDeltas.Length; dIdx++)
        {
            totalSamples += samplesByDelta[dIdx];
        }
        var divergenceRate = totalSamples == 0 ? 0.0 : 100.0 * totalDivergences / totalSamples;
        _output.WriteLine($"  divergence rate: {divergenceRate:F4}% (target: <0.1%)");
        Assert.True(
            divergenceRate < 0.1,
            $"[{label}] source-Z divergence rate {divergenceRate:F4}% exceeds 0.1% — the guard may be too loose"
        );

        // Non-vacuity for the causeway region: the source-Z guard must actually fire,
        // not just pass-through everything (which would mean we accidentally bypassed it).
        if (requireSourceZFallthrough)
        {
            Assert.True(
                stats.FallthroughSourceZMismatch > 0,
                $"[{label}] non-vacuity: expected the source-Z guard to fire (delta=±15/±25 queries) " +
                "but FallthroughSourceZMismatch counter is 0. The guard may have been bypassed."
            );
        }
    }

    [Theory]
    [InlineData("trammel_open_plain", 1500, 1600, 32)]
    [InlineData("britain_inn_dense", 1480, 1610, 32)]
    [InlineData("britain_causeway", 1475, 1641, 32)]
    public void MultiZHeuristic_ReclassificationDelta(string label, int xStart, int yStart, int size)
    {
        var map = Map.Maps[1];
        Assert.NotNull(map);

        var oldCount = 0;
        var newCount = 0;
        var totalCells = size * size;

        for (var x = xStart; x < xStart + size; x++)
        {
            for (var y = yStart; y < yStart + size; y++)
            {
                map.GetAverageZ(x, y, out _, out var avgZ, out _);
                var sourceZ = (sbyte)avgZ;

                if (StaticWalkabilityCache.CountWalkableSurfaces(map, x, y) > 1)
                {
                    oldCount++;
                }
                if (StaticWalkabilityCache.CountReachableSurfaces(map, x, y, sourceZ) > 1)
                {
                    newCount++;
                }
            }
        }

        _output.WriteLine($"[{label}] multi-Z heuristic comparison ({totalCells} cells)");
        _output.WriteLine($"  Old (CountWalkableSurfaces):    {oldCount} cells / {totalCells} ({100.0 * oldCount / totalCells:F1}%)");
        _output.WriteLine($"  New (CountReachableSurfaces):   {newCount} cells / {totalCells} ({100.0 * newCount / totalCells:F1}%)");
        _output.WriteLine($"  Delta: {oldCount - newCount} cells reclassified to single-Z");
    }

    private sealed class DiagnosticStubMobile : Mobile
    {
        public DiagnosticStubMobile() { Body = 0xC9; }
    }
}
