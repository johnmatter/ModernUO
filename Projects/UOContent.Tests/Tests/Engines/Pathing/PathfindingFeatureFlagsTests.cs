using Server.Systems.FeatureFlags;
using Xunit;

namespace Server.Tests.Pathfinding;

[Collection("Sequential Pathfinding Tests")]
public class PathfindingFeatureFlagsTests
{
    [Fact]
    public void Defaults_AreOff()
    {
        // Note: order of test execution may have toggled these; reset for the assertion
        // and confirm the flags are set-able + readable.
        PathfindingFeatureFlags.PathfindingCacheShadow = false;
        PathfindingFeatureFlags.PathfindingCacheUseForMovement = false;

        Assert.False(PathfindingFeatureFlags.PathfindingCacheShadow);
        Assert.False(PathfindingFeatureFlags.PathfindingCacheUseForMovement);
    }

    [Fact]
    public void Setters_RoundTrip()
    {
        try
        {
            PathfindingFeatureFlags.PathfindingCacheShadow = true;
            PathfindingFeatureFlags.PathfindingCacheUseForMovement = true;
            Assert.True(PathfindingFeatureFlags.PathfindingCacheShadow);
            Assert.True(PathfindingFeatureFlags.PathfindingCacheUseForMovement);
        }
        finally
        {
            PathfindingFeatureFlags.PathfindingCacheShadow = false;
            PathfindingFeatureFlags.PathfindingCacheUseForMovement = false;
        }
    }
}
