// Unit tests for the angle interpolation helpers in AngleMath.

using System;
using DynamicWind.Utils;
using Xunit;

namespace DynamicWind.Tests;

public class AngleMathTests
{
    private static double Rad(double deg) => deg * Math.PI / 180.0;

    [Fact]
    public void AngleDiff_WrapsTheShortWay()
    {
        // The short path from 170 deg to -170 deg is 20 deg counter-clockwise, not -340 deg.
        Assert.Equal(Rad(20), AngleMath.AngleDiff(Rad(170), Rad(-170)), 9);
        Assert.Equal(Rad(-20), AngleMath.AngleDiff(Rad(-170), Rad(170)), 9);
    }

    [Theory]
    [InlineData(10, 80)]
    [InlineData(170, -170)]
    [InlineData(-3, 3)]
    [InlineData(0, 120)]
    public void AngleDiff_IsAntisymmetric(double aDeg, double bDeg)
    {
        double ab = AngleMath.AngleDiff(Rad(aDeg), Rad(bDeg));
        double ba = AngleMath.AngleDiff(Rad(bDeg), Rad(aDeg));
        Assert.Equal(-ab, ba, 9);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1.234)]
    [InlineData(-3.0)]
    public void AngleDiff_SameAngleIsZero(double a)
    {
        Assert.Equal(0.0, AngleMath.AngleDiff(a, a), 12);
    }

    [Fact]
    public void AngleDiff_FullTurnIsZero()
    {
        Assert.Equal(0.0, AngleMath.AngleDiff(0.5, 0.5 + 2 * Math.PI), 9);
    }

    [Fact]
    public void AngleLerp_EndpointsAndMidpoint()
    {
        double from = Rad(170), to = Rad(-170);
        Assert.Equal(from, AngleMath.AngleLerp(from, to, 0.0), 12);
        // At t = 1, the result equals the target modulo a full turn.
        Assert.Equal(0.0, AngleMath.AngleDiff(AngleMath.AngleLerp(from, to, 1.0), to), 9);
        // At t = 0.5, the path goes through 180 deg, which is the short way. It does not go through 0.
        double mid = AngleMath.AngleLerp(from, to, 0.5);
        Assert.Equal(Rad(180), mid, 9);
    }

    [Fact]
    public void AngleLerp_FloatOverloadMatchesDouble()
    {
        float r = AngleMath.AngleLerp((float)Rad(170), (float)Rad(-170), 0.5f);
        Assert.Equal((float)Rad(180), r, 4);
        Assert.Equal((float)Rad(170), AngleMath.AngleLerp((float)Rad(170), (float)Rad(-170), 0f), 4);
    }
}
