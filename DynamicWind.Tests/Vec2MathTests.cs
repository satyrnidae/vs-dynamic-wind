// Unit tests for the 2D vector helpers in Vec2Math.

using DynamicWind.Utils;
using Xunit;

namespace DynamicWind.Tests;

public class Vec2MathTests
{
    [Fact]
    public void TryNormalize_GivesUnitVector()
    {
        double x = 3, z = 4;
        Assert.True(Vec2Math.TryNormalize(ref x, ref z));
        Assert.Equal(0.6, x, 12);
        Assert.Equal(0.8, z, 12);
        Assert.Equal(1.0, x * x + z * z, 12);
    }

    [Fact]
    public void TryNormalize_ZeroVectorReturnsFalseAndStaysZero()
    {
        double x = 0, z = 0;
        Assert.False(Vec2Math.TryNormalize(ref x, ref z));
        Assert.Equal(0.0, x);
        Assert.Equal(0.0, z);
    }

    [Fact]
    public void TryNormalize_BelowMinLengthZeroesTheVector()
    {
        double x = 0.5, z = 0;
        Assert.False(Vec2Math.TryNormalize(ref x, ref z, minLength: 1.0));
        Assert.Equal(0.0, x);
        Assert.Equal(0.0, z);
    }

    [Fact]
    public void TryNormalize_AtOrAboveMinLengthNormalizes()
    {
        double x = 0, z = -2;
        Assert.True(Vec2Math.TryNormalize(ref x, ref z, minLength: 1.0));
        Assert.Equal(0.0, x, 12);
        Assert.Equal(-1.0, z, 12);
    }
}
