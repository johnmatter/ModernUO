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
    [InlineData("britain_causeway", 1475, 1641, 32, true)]      // GUARD: must show divergences
    public void SourceZ_Sweep_DivergenceHistogram(
        string label, int xStart, int yStart, int size, bool requireDivergences)
    {
        StaticWalkabilityCache.Instance.Clear();
        var map = Map.Maps[1];
        Assert.NotNull(map);

        var stub = new DiagnosticStubMobile();
        stub.MoveToWorld(new Point3D(xStart, yStart, 0), map);

        // divergencesByDelta[deltaIndex] counts cell-direction pairs where
        // the cache's answer differs from the slow path's at that source-Z offset.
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

        stub.Delete();

        _output.WriteLine($"[{label}] source-Z sweep");
        var totalDivergences = 0;
        for (var dIdx = 0; dIdx < SourceZDeltas.Length; dIdx++)
        {
            _output.WriteLine(
                $"  delta={SourceZDeltas[dIdx],+4}: {divergencesByDelta[dIdx]} divergences " +
                $"({samplesByDelta[dIdx]} samples, {fallthroughsByDelta[dIdx]} fallthroughs)"
            );
            totalDivergences += divergencesByDelta[dIdx];
        }
        _output.WriteLine($"  TOTAL divergences: {totalDivergences}");

        if (requireDivergences)
        {
            Assert.True(
                totalDivergences > 0,
                $"[{label}] non-vacuity: expected source-Z divergences in multi-Z terrain but found none — " +
                "either the cache was unexpectedly correct (great!) or the test isn't exercising real multi-Z cells."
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
