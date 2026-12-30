// Tests for the worldgen climate window that the server sends to each client.

using DynamicWind.TerrainSystem;
using Xunit;

namespace DynamicWind.Tests;

public class ClimateGridTests
{
    // Temperature rises to the east and rainfall rises to the south. The low byte is unused noise.
    private static int Sample(int x, int z)
        => (((x / 64) % 200) << 16) | (((z / 64) % 200) << 8) | 0x7F;

    [Fact]
    public void NodeReturnsTheSampledTemperatureAndRain()
    {
        ClimateGrid g = ClimateGrid.Build(6400, 6400, Sample);
        Assert.True(g.TryGet(6400, 7040, out int temp, out int rain));
        Assert.Equal(100, temp);
        Assert.Equal(110, rain);
    }

    [Fact]
    public void PointBetweenNodesInterpolates()
    {
        ClimateGrid g = ClimateGrid.Build(6400, 6400, (x, _) => (x >= 6464 ? 200 : 100) << 16);
        Assert.True(g.TryGet(6432, 6400, out int temp, out _));
        Assert.Equal(150, temp);
    }

    [Fact]
    public void PointOutsideTheWindowFails()
    {
        ClimateGrid g = ClimateGrid.Build(6400, 6400, Sample);
        Assert.False(g.TryGet(6400 + 100000, 6400, out _, out _));
        Assert.False(g.TryGet(6400, 6400 - 100000, out _, out _));
    }

    [Fact]
    public void EncodeThenDecodeKeepsEveryNode()
    {
        ClimateGrid g = ClimateGrid.Build(6400, 6400, Sample);
        ClimateGrid? d = ClimateGrid.Decode(g.OriginTileX, g.OriginTileZ, g.Width, g.Height, g.Encode());
        Assert.NotNull(d);
        Assert.True(d.TryGet(7040, 5760, out int temp, out int rain));
        Assert.Equal(110, temp);
        Assert.Equal(90, rain);
    }

    [Fact]
    public void DecodeRejectsBadInput()
    {
        Assert.Null(ClimateGrid.Decode(0, 0, 1, 5, [1]));
        Assert.Null(ClimateGrid.Decode(0, 0, 4, 4, [1, 2, 3]));
    }
}
