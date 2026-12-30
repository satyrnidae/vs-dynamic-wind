// Tests for the terrain height window that the server sends to each client.

using DynamicWind.TerrainSystem;
using Xunit;

namespace DynamicWind.Tests;

public class TerrainHeightGridTests
{
    // Height rises by 1 for each tile to the east and by 2 for each tile to the south.
    private static int Sample(int x, int z) => x / 32 + 2 * (z / 32);

    [Fact]
    public void NodeReturnsTheSampledHeight()
    {
        TerrainHeightGrid g = TerrainHeightGrid.Build(3200, 3200, Sample);
        Assert.True(g.TryGet(3200, 3520, out double height));
        Assert.Equal(320.0, height);
    }

    [Fact]
    public void PointBetweenNodesInterpolates()
    {
        TerrainHeightGrid g = TerrainHeightGrid.Build(3200, 3200, Sample);
        Assert.True(g.TryGet(3216, 3216, out double height));
        Assert.Equal(301.5, height);
    }

    [Fact]
    public void PointOutsideTheWindowFails()
    {
        TerrainHeightGrid g = TerrainHeightGrid.Build(3200, 3200, Sample);
        Assert.False(g.TryGet(3200 + 100000, 3200, out _));
        Assert.False(g.TryGet(3200, 3200 - 100000, out _));
    }

    [Fact]
    public void CenterIsTheTileOfTheBuildPoint()
    {
        TerrainHeightGrid g = TerrainHeightGrid.Build(3210, 3250, Sample);
        Assert.Equal((3200.0, 3232.0), g.Center);
    }

    [Fact]
    public void EncodeThenDecodeKeepsEveryNode()
    {
        // The sample covers negative values and a step that wraps the short difference.
        TerrainHeightGrid g = TerrainHeightGrid.Build(0, 0, (x, _) => x % 64 == 0 ? 30000 : -30000);
        TerrainHeightGrid? back = TerrainHeightGrid.Decode(g.OriginTileX, g.OriginTileZ, g.Width, g.Height, g.Encode());
        Assert.NotNull(back);
        // Offset 0 reads each node. Offset 0.75 also reaches the last row and column.
        foreach (double offset in new[] { 0.0, 0.75 })
            for (int iz = 0; iz < g.Height - 1; iz++)
            for (int ix = 0; ix < g.Width - 1; ix++)
            {
                double x = (g.OriginTileX + ix + offset) * TerrainHeightGrid.TileSize;
                double z = (g.OriginTileZ + iz + offset) * TerrainHeightGrid.TileSize;
                Assert.True(g.TryGet(x, z, out double expected));
                Assert.True(back.TryGet(x, z, out double actual));
                Assert.Equal(expected, actual);
            }
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(5, 1)]
    [InlineData(2000, 5)]
    public void DecodeRejectsBadDimensions(int width, int height)
        => Assert.Null(TerrainHeightGrid.Decode(0, 0, width, height, [1, 2, 3]));

    [Fact]
    public void DecodeRejectsTruncatedData()
    {
        TerrainHeightGrid g = TerrainHeightGrid.Build(0, 0, Sample);
        Assert.Null(TerrainHeightGrid.Decode(0, 0, g.Width + 1, g.Height, g.Encode()));
    }
}
