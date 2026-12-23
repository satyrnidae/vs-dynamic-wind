// Unit tests for the sail thrust curves in SailboatWindMath.

using System;
using DynamicWind.Config;
using DynamicWind.Patches;
using Xunit;

namespace DynamicWind.Tests;

public class SailboatWindMathTests
{
    private const int P = 6; // The constants are floats, so the tolerance is about 1e-7.

    [Fact]
    public void WindSpeedFraction_ZeroNegativeAndUnclamped()
    {
        Assert.Equal(0.0, SailboatWind.WindSpeedFraction(0.0));
        Assert.Equal(0.0, SailboatWind.WindSpeedFraction(-3.0)); // The fraction has a floor of 0.
        Assert.Equal(1.0, SailboatWind.WindSpeedFraction(1.0), P); // 1.0 is WindReference.Speed.
        Assert.Equal(2.0, SailboatWind.WindSpeedFraction(2.0), P); // No clamp at the reference speed.
    }

    [Fact]
    public void WindBoost_CalmReferenceAndUnclampedAbove()
    {
        Assert.Equal(-0.15, SailboatWind.WindBoost(0.0), P);
        Assert.Equal(0.25, SailboatWind.WindBoost(1.0), P);
        Assert.Equal(0.65, SailboatWind.WindBoost(2.0), P);
        Assert.Equal(-0.15, SailboatWind.WindBoost(-1.0), P);
        // The boost is linear. Equal steps in wind give equal steps in boost.
        double d1 = SailboatWind.WindBoost(1.0) - SailboatWind.WindBoost(0.5);
        double d2 = SailboatWind.WindBoost(3.0) - SailboatWind.WindBoost(2.5);
        Assert.Equal(d1, d2, P);
    }

    [Fact]
    public void AngleBoost_AnchorPoints()
    {
        Assert.Equal(0.25, SailboatWind.AngleBoost(1.0), P);   // Tailwind.
        Assert.Equal(0.0, SailboatWind.AngleBoost(0.0), P);    // Crosswind.
        Assert.Equal(-0.25, SailboatWind.AngleBoost(-1.0), P); // Headwind.
    }

    [Fact]
    public void AngleBoost_TailwindHalfIsALinearRamp()
    {
        Assert.Equal(0.125, SailboatWind.AngleBoost(0.5), P);
    }

    [Fact]
    public void AngleBoost_TackingBumpIsPositiveBetweenHeadwindAndCrosswind()
    {
        // The bump is positive from crosswind to a cosGamma of about -0.75. The zero crossing is at
        // s = 1 - 0.25/1.05. Past that point, the headwind penalty is larger than the bump.
        foreach (double cg in new[] { -0.7, -0.5, -0.3, -0.1 })
            Assert.True(SailboatWind.AngleBoost(cg) > 0, $"cosGamma {cg}");
        Assert.True(SailboatWind.AngleBoost(-0.9) < 0);
        // The expected value is -0.25 s + 1.05 s (1 - s) at s = 0.5.
        Assert.Equal(0.1375, SailboatWind.AngleBoost(-0.5), P);
        // A scan finds the peak near +15%.
        double peak = double.MinValue;
        for (double cg = -1.0; cg <= 0.0; cg += 0.001) peak = Math.Max(peak, SailboatWind.AngleBoost(cg));
        Assert.InRange(peak, 0.14, 0.16);
    }

    [Fact]
    public void AngleBoost_IsContinuousAtCrosswind()
    {
        Assert.Equal(SailboatWind.AngleBoost(1e-9), SailboatWind.AngleBoost(-1e-9), 6);
        Assert.Equal(0.0, SailboatWind.AngleBoost(-1e-9), 6);
    }

    [Theory]
    [InlineData(-0.8)]
    [InlineData(-0.2)]
    [InlineData(0.3)]
    [InlineData(1.0)]
    public void Blended_EqualsRawAtOrBelowTackAngle(double cg)
    {
        foreach (double trim in new[] { 0.0, 20.0, 45.0, -45.0 })
            Assert.Equal(SailboatWind.AngleBoost(cg), SailboatWind.CrosswindBlendedAngleBoost(cg, trim), P);
    }

    [Theory]
    [InlineData(-1.0)]
    [InlineData(-0.5)]
    [InlineData(0.4)]
    [InlineData(1.0)]
    public void Blended_EqualsCrosswindEfficiencyAtFullFeather(double cg)
    {
        float efficiency = MagicNumbers.Current.Shared.Sailboat.CrosswindEfficiency;
        Assert.Equal(efficiency, SailboatWind.CrosswindBlendedAngleBoost(cg, 90.0), P);
        Assert.Equal(efficiency, SailboatWind.CrosswindBlendedAngleBoost(cg, -90.0), P);
    }

    [Fact]
    public void Blended_IsSymmetricInTrimSign()
    {
        foreach (double trim in new[] { 50.0, 60.0, 75.0, 89.0 })
            Assert.Equal(
                SailboatWind.CrosswindBlendedAngleBoost(0.7, trim),
                SailboatWind.CrosswindBlendedAngleBoost(0.7, -trim), 12);
    }

    [Fact]
    public void Blended_MovesMonotonicallyFromRawToEfficiency()
    {
        float efficiency = MagicNumbers.Current.Shared.Sailboat.CrosswindEfficiency;
        // At cosGamma = 1, the raw value 0.25 falls toward the 0 efficiency. The fall is strict and has no overshoot.
        double prev = SailboatWind.CrosswindBlendedAngleBoost(1.0, 45.0);
        for (double trim = 46; trim <= 90; trim += 1)
        {
            double v = SailboatWind.CrosswindBlendedAngleBoost(1.0, trim);
            Assert.True(v < prev, $"trim {trim}");
            Assert.True(v >= efficiency - 1e-9);
            prev = v;
        }
        // The ramp is a square root. At the halfway angle (67.5 deg), the result is raw * (1 - sqrt(0.5)).
        Assert.Equal(0.25 * (1 - Math.Sqrt(0.5)), SailboatWind.CrosswindBlendedAngleBoost(1.0, 67.5), P);
    }

    [Theory]
    [InlineData(1.0, 0.0, 0.0)]
    [InlineData(0.5, 1.0, 30.0)]
    [InlineData(-0.5, 2.0, 70.0)]
    [InlineData(-1.0, 0.3, 90.0)]
    public void FactorForCosGamma_IsOnePlusWindPlusBlendedAngle(double cg, double wind, double trim)
    {
        double expected = 1.0 + SailboatWind.WindBoost(wind) + SailboatWind.CrosswindBlendedAngleBoost(cg, trim);
        Assert.Equal(expected, SailboatWind.FactorForCosGamma(cg, wind, trim), 12);
    }

    [Fact]
    public void FactorForCosGamma_NeutralPointIsBelowOneInCalmAir()
    {
        // Crosswind, dead calm and no trim give 1 + (-0.15) + 0.
        Assert.Equal(0.85, SailboatWind.FactorForCosGamma(0.0, 0.0, 0.0), P);
    }

    [Fact]
    public void SailNormal_ZeroTrimIsTheHeading()
    {
        (double nx, double nz) = SailboatWind.SailNormal(0.6, 0.8, 0.0);
        Assert.Equal(0.6, nx, 12);
        Assert.Equal(0.8, nz, 12);
    }

    [Fact]
    public void SailNormal_PlusNinetyRotatesPerTheFormula()
    {
        // The formula is (tx cos - tz sin, tx sin + tz cos). At +90 deg, a heading of +X turns to +Z.
        // The test checks the formula only. It does not check which side of the boat +Z is.
        (double nx, double nz) = SailboatWind.SailNormal(1.0, 0.0, 90.0);
        Assert.Equal(0.0, nx, 6);
        Assert.Equal(1.0, nz, 6);
        (nx, nz) = SailboatWind.SailNormal(1.0, 0.0, -90.0);
        Assert.Equal(0.0, nx, 6);
        Assert.Equal(-1.0, nz, 6);
    }

    [Theory]
    [InlineData(1.0, 0.0, 33.0)]
    [InlineData(0.0, -1.0, -71.5)]
    [InlineData(0.6, 0.8, 90.0)]
    public void SailNormal_StaysUnitLength(double tx, double tz, double trim)
    {
        (double nx, double nz) = SailboatWind.SailNormal(tx, tz, trim);
        Assert.Equal(1.0, nx * nx + nz * nz, 6);
    }
}
