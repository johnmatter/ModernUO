using Server.Engines.Pathing.Cache;
using Server.Mobiles;
using Xunit;

namespace Server.Tests.Pathfinding;

[Collection("Sequential Pathfinding Tests")]
public class CachedMovementCheckTests
{
    [Fact]
    public void TryCheck_RawWalkableNorth_ReturnsTrueWithDestZ()
    {
        StaticWalkabilityCache.Instance.Clear();
        var map = Map.Maps[1];

        // Plan 2A pinned cell (1500, 1600, z=10), mask=0xC1 — N walkable.
        var stub = new DefaultStubMobile();
        stub.MoveToWorld(new Point3D(1500, 1600, 10), map);

        var ok = CachedMovementCheck.TryCheck(
            stub, map, new Point3D(1500, 1600, 10), Direction.North,
            out var newZ, out var hitKind
        );

        Assert.True(ok);
        Assert.Equal(CheckHitKind.Hit, hitKind);
        Assert.Equal(10, newZ);

        stub.Delete();
    }

    [Fact]
    public void TryCheck_RawBlockedSouth_ReturnsFalse()
    {
        StaticWalkabilityCache.Instance.Clear();
        var map = Map.Maps[1];

        // Same pinned cell — S is blocked (mask=0xC1, bit 4 = 0).
        var stub = new DefaultStubMobile();
        stub.MoveToWorld(new Point3D(1500, 1600, 10), map);

        var ok = CachedMovementCheck.TryCheck(
            stub, map, new Point3D(1500, 1600, 10), Direction.South,
            out _, out var hitKind
        );

        Assert.False(ok);
        Assert.Equal(CheckHitKind.Hit, hitKind);

        stub.Delete();
    }

    [Fact]
    public void TryCheck_DiagonalCornerCut_BlocksWhenBothPartnersBlocked()
    {
        // Synthetic: inject a chunk where only NE (bit 1) is raw-walkable; both
        // partners (N and E) are blocked. Corner-cut must override and return false.
        StaticWalkabilityCache.Instance.Clear();
        var map = Map.Maps[1];

        // Build a real chunk so we can mutate it.
        StaticWalkabilityCache.Instance.TryGetMask(
            map, 1500, 1600, 10,
            out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);

        var chunksField = typeof(StaticWalkabilityCache).GetField(
            "_chunks",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
        );
        var chunks = (System.Collections.Generic.Dictionary<long, WalkabilityChunk>)chunksField.GetValue(StaticWalkabilityCache.Instance);
        var key = StaticWalkabilityCacheKeyHelper.EncodeKey(map.MapID, 1500 >> 4, 1600 >> 4);
        var chunk = chunks[key];

        var cellIndex = ((1600 - ((1600 >> 4) << 4)) << 4) | (1500 - ((1500 >> 4) << 4));
        chunk.Mask[cellIndex] = 0b00000010; // only NE raw-walkable
        chunk.DestZNE[cellIndex] = 10;

        var stub = new DefaultStubMobile();
        stub.MoveToWorld(new Point3D(1500, 1600, 10), map);

        var ok = CachedMovementCheck.TryCheck(
            stub, map, new Point3D(1500, 1600, 10), Direction.Right,
            out _, out var hitKind
        );

        Assert.False(ok); // corner-cut blocks even though raw bit is set
        Assert.Equal(CheckHitKind.Hit, hitKind);

        stub.Delete();
    }

    [Fact]
    public void TryCheck_NonDefaultWalker_FallsThrough()
    {
        StaticWalkabilityCache.Instance.Clear();
        var map = Map.Maps[1];

        var stub = new SwimmingStubMobile(World.NewMobile);
        stub.DefaultMobileInit();
        stub.CanSwim = true;
        stub.MoveToWorld(new Point3D(1500, 1600, 10), map);

        var ok = CachedMovementCheck.TryCheck(
            stub, map, new Point3D(1500, 1600, 10), Direction.North,
            out _, out var hitKind
        );

        Assert.False(ok);
        Assert.Equal(CheckHitKind.NonDefaultWalker, hitKind);

        stub.Delete();
    }

    [Theory]
    [InlineData("britain_inn_dense", 1480, 1610, 32)]
    [InlineData("trammel_open_plain", 1500, 1600, 32)]
    [InlineData("britain_causeway", 1475, 1641, 32)]
    public void TryCheck_AgreesWithMovementImpl(string label, int xStart, int yStart, int size)
    {
        StaticWalkabilityCache.Instance.Clear();
        var map = Map.Maps[1];

        var stub = new DefaultStubMobile();
        stub.MoveToWorld(new Point3D(xStart, yStart, 0), map);

        var disagreements = 0;
        var samples = 0;
        var fallthroughs = 0;

        for (var x = xStart; x < xStart + size; x++)
        {
            for (var y = yStart; y < yStart + size; y++)
            {
                map.GetAverageZ(x, y, out _, out var avgZ, out _);
                var sourceZ = (sbyte)avgZ;
                var loc = new Point3D(x, y, sourceZ);

                for (var d = 0; d < 8; d++)
                {
                    var dir = (Direction)d;
                    samples++;

                    var slowOk = Movement.Movement.CheckMovement(stub, map, loc, dir, out var slowZ);
                    var fastOk = CachedMovementCheck.TryCheck(stub, map, loc, dir, out var fastZ, out var hitKind);

                    if (hitKind == CheckHitKind.Fallthrough)
                    {
                        fallthroughs++;
                        continue;
                    }

                    if (slowOk != fastOk)
                    {
                        disagreements++;
                        continue;
                    }

                    if (slowOk && slowZ != fastZ)
                    {
                        disagreements++;
                    }
                }
            }
        }

        stub.Delete();

        Assert.Equal(0, disagreements);
        // Sanity: at least some non-fallthrough samples in the dense region.
        if (label == "britain_inn_dense")
        {
            Assert.True(samples - fallthroughs > 0);
        }
    }

    private sealed class DefaultStubMobile : Mobile
    {
        public DefaultStubMobile() { Body = 0xC9; }
    }

    // Use the Serial constructor (deserialization path) to bypass NPCSpeeds init,
    // which requires the npc-speeds.json table loaded — not available in tests.
    private sealed class SwimmingStubMobile : BaseCreature
    {
        public SwimmingStubMobile(Serial serial) : base(serial)
        {
            Body = 0xC9; // arbitrary body — animal-class behavior not asserted, only CanSwim matters
        }
    }
}
