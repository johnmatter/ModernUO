using Server.Engines.Pathing.Cache;
using Server.Movement;
using Xunit;
using Xunit.Abstractions;

namespace Server.Tests.Pathfinding;

[Collection("Sequential Pathfinding Tests")]
public class StaticWalkabilityParityTests
{
    private readonly ITestOutputHelper _output;

    public StaticWalkabilityParityTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void BakerMatchesCheckMovement_TrammelOpenPlain_32x32()
    {
        var map = Map.Maps[1];
        Assert.NotNull(map);

        var stub = new ParityStubMobile();
        stub.MoveToWorld(new Point3D(1500, 1600, 0), map);

        var disagreements = 0;
        var samples = 0;

        for (var x = 1500; x < 1532; x++)
        {
            for (var y = 1600; y < 1632; y++)
            {
                map.GetAverageZ(x, y, out _, out var avgZ, out _);
                var sourceZ = (sbyte)avgZ;

                var loc = new Point3D(x, y, sourceZ);

                var bakerResult = StaticWalkabilityBaker.ComputeMaskAt(map, x, y, sourceZ);

                for (var d = 0; d < 8; d++)
                {
                    var dir = (Direction)d;
                    samples++;

                    var oldOk = Movement.Movement.CheckMovement(stub, map, loc, dir, out var oldZ);
                    var newOk = bakerResult.IsWalkable(dir);
                    var newZ = bakerResult.GetDestZ(dir);

                    if (oldOk != newOk)
                    {
                        disagreements++;
                        _output.WriteLine(
                            $"DISAGREE walkable @ ({x},{y},{sourceZ}) dir={dir}: " +
                            $"old={oldOk} new={newOk}"
                        );
                    }
                    else if (oldOk && oldZ != newZ)
                    {
                        disagreements++;
                        _output.WriteLine(
                            $"DISAGREE destZ @ ({x},{y},{sourceZ}) dir={dir}: " +
                            $"old={oldZ} new={newZ}"
                        );
                    }
                }
            }
        }

        stub.Delete();

        _output.WriteLine($"Samples: {samples}, Disagreements: {disagreements}");
        Assert.Equal(0, disagreements);
    }

    /// <summary>
    /// Minimal Mobile stub for parity testing. Inherits directly from Mobile so that
    /// MovementImpl sees no BaseCreature-specific flags (CanSwim=false, CanFly=false,
    /// bc==null → BaseCreature branches skipped) giving us the default static walker baseline.
    /// </summary>
    private class ParityStubMobile : Mobile
    {
        public ParityStubMobile()
        {
            Body = 0xC9; // arbitrary horse body
        }
    }
}
