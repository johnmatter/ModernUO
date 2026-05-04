using Server;
using Xunit;

namespace Server.Tests.Pathfinding;

[Collection("Sequential Pathfinding Tests")]
public class PathfindingFixtureSanityTest
{
    [Fact]
    public void Trammel_GetLandTile_ReturnsRealData()
    {
        var trammel = Map.Maps[1];
        Assert.NotNull(trammel);

        var tile = trammel.Tiles.GetLandTile(1500, 1600);
        Assert.NotEqual(0, tile.ID);

        trammel.GetAverageZ(1500, 1600, out var lowZ, out var avgZ, out var highZ);
        Assert.True(highZ >= lowZ, $"highZ ({highZ}) should be >= lowZ ({lowZ})");
    }
}
