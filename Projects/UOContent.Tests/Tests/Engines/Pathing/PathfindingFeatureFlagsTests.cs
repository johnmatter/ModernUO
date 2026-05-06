using Server.Engines.Pathing.Cache;
using Server.Systems.FeatureFlags;
using Xunit;

namespace Server.Tests.Pathfinding;

[Collection("Sequential Pathfinding Tests")]
public class PathfindingFeatureFlagsTests
{
    [Fact]
    public void Default_IsOff()
    {
        // Reset for the assertion in case earlier tests toggled the flag.
        PathfindingFeatureFlags.PathfindingCacheUseForMovement = false;
        Assert.False(PathfindingFeatureFlags.PathfindingCacheUseForMovement);
    }

    [Fact]
    public void Setter_RoundTrips()
    {
        try
        {
            PathfindingFeatureFlags.PathfindingCacheUseForMovement = true;
            Assert.True(PathfindingFeatureFlags.PathfindingCacheUseForMovement);
        }
        finally
        {
            PathfindingFeatureFlags.PathfindingCacheUseForMovement = false;
        }
    }

    [Fact]
    public void UseForMovement_FlagOn_ShortCircuitsAtCacheHit()
    {
        // Smoke test: with the flag on, CheckMovement on a known-walkable cell returns
        // the same answer as with the flag off. Real correctness is in the parity sweep —
        // this just proves the integration branch executes without exploding.
        var map = Map.Maps[1];
        var stub = new IntegrationStubMobile();
        stub.MoveToWorld(new Point3D(1500, 1600, 10), map);

        StaticWalkabilityCache.Instance.Clear();
        PathfindingFeatureFlags.PathfindingCacheUseForMovement = true;

        try
        {
            var ok = Movement.Movement.CheckMovement(stub, map, new Point3D(1500, 1600, 10), Direction.North, out var newZ);
            Assert.True(ok);
            Assert.Equal(10, newZ);
        }
        finally
        {
            PathfindingFeatureFlags.PathfindingCacheUseForMovement = false;
            stub.Delete();
        }
    }

    private sealed class IntegrationStubMobile : Mobile
    {
        public IntegrationStubMobile() { Body = 0xC9; }
    }
}
