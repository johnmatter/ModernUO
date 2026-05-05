using Server.Engines.Pathing.Cache;
using Server.PathAlgorithms.BitmapAStar;
using Server.PathAlgorithms.FastAStar;
using Xunit;
using Xunit.Abstractions;

namespace Server.Tests.Pathfinding;

/// <summary>
/// Parity tests for <see cref="BitmapAStarAlgorithm"/> vs <see cref="FastAStarAlgorithm"/>.
///
/// Goal isn't bit-for-bit equivalence — A* tie-breaks on equal-priority nodes can produce
/// different (but equally valid) paths. We assert agreement on reachability (both succeed
/// or both fail) and that the lengths are within ±2 steps when both succeed.
/// </summary>
[Collection("Sequential Pathfinding Tests")]
public class BitmapAStarAlgorithmTests
{
    private readonly ITestOutputHelper _output;

    public BitmapAStarAlgorithmTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory]
    [InlineData(1500, 1600, 1510, 1610)]   // open plain, short path
    [InlineData(1480, 1610, 1500, 1620)]   // dense inn area
    [InlineData(1475, 1641, 1490, 1650)]   // causeway region
    public void BitmapAStar_PathReachesGoal_SameAsFastAStar(int sx, int sy, int gx, int gy)
    {
        StaticWalkabilityCache.Instance.Clear();
        var map = Map.Maps[1];
        Assert.NotNull(map);

        var stub = new ParityStub();
        map.GetAverageZ(sx, sy, out _, out var startZ, out _);
        map.GetAverageZ(gx, gy, out _, out var goalZ, out _);
        var start = new Point3D(sx, sy, (sbyte)startZ);
        var goal = new Point3D(gx, gy, (sbyte)goalZ);

        stub.MoveToWorld(start, map);

        // Run both algorithms.
        var fastResult = FastAStarAlgorithm.Instance.Find(stub, map, start, goal);
        var bitmapResult = BitmapAStarAlgorithm.Instance.Find(stub, map, start, goal);

        stub.Delete();

        // Both must agree on reachability; A* tie-breaking can yield different (but equally
        // valid) paths, so we tolerate a small length delta when both succeed.
        if (fastResult == null)
        {
            Assert.Null(bitmapResult);
        }
        else
        {
            Assert.NotNull(bitmapResult);
            Assert.True(System.Math.Abs(fastResult.Length - bitmapResult.Length) <= 2,
                $"path lengths differ too much: fast={fastResult.Length} bitmap={bitmapResult.Length}");
            _output.WriteLine($"({sx},{sy})->({gx},{gy}): fast={fastResult.Length} steps, bitmap={bitmapResult.Length} steps");
        }
    }

    /// <summary>
    /// Minimal default-walker Mobile stub. Inherits directly from Mobile so MovementImpl
    /// sees no BaseCreature-specific flags (CanSwim=false, CanFly=false, bc==null) — the
    /// default static-walker baseline that BitmapAStarAlgorithm's fast path is designed for.
    /// </summary>
    private sealed class ParityStub : Mobile
    {
        public ParityStub()
        {
            Body = 0xC9; // arbitrary horse body
        }
    }
}
