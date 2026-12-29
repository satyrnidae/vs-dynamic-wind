// Unit tests for the elliptical pressure-cell footprint math in EllipseGeometry.

using System;
using DynamicWind.PressureSystem;
using DynamicWind.Utils;
using Xunit;

namespace DynamicWind.Tests;

public class EllipseGeometryTests
{
    private static PressureCell Circle(float r = 1000f) =>
        new() { Radius = r, RadiusMinor = r, Orientation = 0.7f };

    private static PressureCell Ellipse(float major, float minor, float orientation) =>
        new() { Radius = major, RadiusMinor = minor, Orientation = orientation };

    [Theory]
    [InlineData(300, 400)]
    [InlineData(-750, 20)]
    [InlineData(0, -1000)]
    public void Norm2_CircularCellIsDistSquaredOverRadiusSquared(double dx, double dz)
    {
        var cell = Circle(1000f);
        double expected = (dx * dx + dz * dz) / (1000.0 * 1000.0);
        Assert.Equal(expected, EllipseGeometry.Norm2(cell, dx, dz), 9);
    }

    [Theory]
    [InlineData(0.0f)]
    [InlineData(0.6f)]
    [InlineData(-2.1f)]
    public void Norm2_IsOneOnTheEllipseBoundaryAlongBothAxes(float orientation)
    {
        var cell = Ellipse(2000f, 800f, orientation);
        double o = orientation;
        // The cross-stream (major) axis is (cos o, sin o). The along-stream (minor) axis is (-sin o, cos o).
        Assert.Equal(1.0, EllipseGeometry.Norm2(cell, 2000 * Math.Cos(o), 2000 * Math.Sin(o)), 9);
        Assert.Equal(1.0, EllipseGeometry.Norm2(cell, -800 * Math.Sin(o), 800 * Math.Cos(o)), 9);
    }

    [Fact]
    public void Norm2_AtCenterIsZero()
    {
        Assert.Equal(0.0, EllipseGeometry.Norm2(Ellipse(2000f, 800f, 0.3f), 0, 0), 12);
    }

    [Theory]
    [InlineData(300, 400)]
    [InlineData(-5, 9)]
    [InlineData(0, -1)]
    public void Radial_CircularCellIsTheUnitRadial(double dx, double dz)
    {
        EllipseGeometry.Radial(Circle(), dx, dz, out double nx, out double nz);
        double dist = Math.Sqrt(dx * dx + dz * dz);
        Assert.Equal(dx / dist, nx, 9);
        Assert.Equal(dz / dist, nz, 9);
        Assert.Equal(1.0, nx * nx + nz * nz, 9);
    }

    [Fact]
    public void Radial_EllipticalCellStillHasUnitLength()
    {
        EllipseGeometry.Radial(Ellipse(2000f, 800f, 0.9f), 1234, -567, out double nx, out double nz);
        Assert.Equal(1.0, nx * nx + nz * nz, 9);
    }

    [Fact]
    public void Radial_AtCenterFallsBackToTheCrossStreamAxis()
    {
        // The expected value comes from the code. A zero gradient returns (cos o, sin o).
        EllipseGeometry.Radial(Ellipse(2000f, 800f, 0.9f), 0, 0, out double nx, out double nz);
        Assert.Equal(Math.Cos(0.9f), nx, 9);
        Assert.Equal(Math.Sin(0.9f), nz, 9);
    }

    [Theory]
    [InlineData(0.0f)]
    [InlineData(1.1f)]
    public void RadiusToward_AlongStreamIsMinorAndCrossStreamIsMajor(float orientation)
    {
        var cell = Ellipse(2000f, 800f, orientation);
        double o = orientation;
        Assert.Equal(800.0, EllipseGeometry.RadiusToward(cell, -Math.Sin(o), Math.Cos(o)), 6);
        Assert.Equal(2000.0, EllipseGeometry.RadiusToward(cell, Math.Cos(o), Math.Sin(o)), 6);
    }

    [Fact]
    public void RadiusToward_DoesNotNeedANormalizedVector()
    {
        var cell = Ellipse(2000f, 800f, 0f);
        Assert.Equal(2000.0, EllipseGeometry.RadiusToward(cell, 5000, 0), 6);
    }

    [Fact]
    public void RadiusToward_ZeroOffsetReturnsMajorRadius()
    {
        Assert.Equal(2000.0, EllipseGeometry.RadiusToward(Ellipse(2000f, 800f, 0.4f), 0, 0), 9);
    }

    [Fact]
    public void RadiusMinorBelowThreshold_FallsBackToRadius()
    {
        // A cell from a save before RadiusMinor existed loads with 0. That value must act like a circle.
        var legacy = new PressureCell { Radius = 1000f, RadiusMinor = 0f, Orientation = 0.5f };
        Assert.Equal(1.0, EllipseGeometry.Norm2(legacy, 1000, 0) , 9);
        Assert.Equal(1000.0, EllipseGeometry.RadiusToward(legacy, 0.3, 0.9), 6);
    }
}
