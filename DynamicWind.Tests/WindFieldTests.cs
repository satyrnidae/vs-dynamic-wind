// Unit tests for WindField: jetstream direction, cell circulation and pressure.

using System;
using DynamicWind.PressureSystem;
using DynamicWind.WindSystem;
using Xunit;

namespace DynamicWind.Tests;

public class WindFieldTests
{
    private static PressureCell[] SampleCells() => new[]
    {
        new PressureCell { X = -4000, Z = 1500, Strength = 1.0f, Radius = 9000f, RadiusMinor = 6500f,
            Orientation = 0.4f, VelX = 400, VelZ = 30, StormLikelihood = 1f },
        new PressureCell { X = 6000, Z = -3500, Strength = -0.8f, Radius = 12000f, RadiusMinor = 9000f,
            Orientation = -1.1f, VelX = 350, VelZ = -60, StormLikelihood = 1f },
        new PressureCell { X = 1000, Z = 8000, Strength = 0.6f, Radius = 7000f, RadiusMinor = 7000f,
            Orientation = 2.0f, VelX = 0, VelZ = 120, StormLikelihood = 1f },
    };

    private static WindField Make(params PressureCell[] cells)
    {
        var f = new WindField { AnchorHours = 100.0, SeasonalBiasZ = 0.35, SeasonalBiasMaxAngle = 0.5 };
        f.Cells.AddRange(cells);
        return f;
    }

    /// <summary>Field with the meander and seasonal tilt off: calm jetstream is exactly +X.</summary>
    private static WindField Flat(params PressureCell[] cells)
    {
        var f = new WindField { MeanderAmplitude = 0, JetNoiseAmplitude = 0, SeasonalBiasZ = 0, AnchorHours = 0 };
        f.Cells.AddRange(cells);
        return f;
    }

    private static long Bits(double d) => BitConverter.DoubleToInt64Bits(d);

    // Checks determinism inside one process only. It cannot detect differences between machines or runtimes.
    [Fact]
    public void WindAt_IsBitIdenticalAcrossInstancesAndRepeatedCallsInOneProcess()
    {
        WindField a = Make(SampleCells());
        WindField b = Make(SampleCells());

        for (double x = -20000; x <= 20000; x += 5000)
        for (double z = -20000; z <= 20000; z += 5000)
        for (double t = 100; t <= 130; t += 7.5)
        {
            var wa = a.WindAt(x, z, t);
            var wa2 = a.WindAt(x, z, t);
            var wb = b.WindAt(x, z, t);
            Assert.Equal(Bits(wa.X), Bits(wb.X));
            Assert.Equal(Bits(wa.Y), Bits(wb.Y));
            Assert.Equal(Bits(wa.X), Bits(wa2.X));
            Assert.Equal(Bits(wa.Y), Bits(wa2.Y));
            Assert.True(double.IsFinite(wa.X) && double.IsFinite(wa.Y));
        }
    }

    [Fact]
    public void WindAt_NoCellsFlatJetstreamBlowsEastAtBaseStrength()
    {
        WindField f = Flat();
        foreach (var (x, z, t) in new[] { (0.0, 0.0, 0.0), (5000.0, -9000.0, 12.5), (-700.0, 300.0, 400.0) })
        {
            var w = f.WindAt(x, z, t);
            Assert.True(double.IsFinite(w.X) && double.IsFinite(w.Y));
            Assert.Equal(f.BaseStrength, w.X, 9);
            Assert.Equal(0.0, w.Y, 9);
        }
    }

    [Fact]
    public void WindAt_NoCellsWithMeanderStaysFiniteWithBaseMagnitude()
    {
        var f = new WindField { SeasonalBiasZ = 0 };
        var w = f.WindAt(1234, -5678, 42);
        Assert.Equal(f.BaseStrength, w.Length(), 9);
        Assert.True(w.X > 0); // meander amplitude 0.9 rad < 90 deg, so still eastward
    }

    // Convention (CLAUDE.md): +X east, +Z south, counter-clockwise tangent on the map is (rz, -rx).
    // East of a cell, radial = (1, 0), so the CCW tangent is (0, -1): north.
    private static PressureCell At(double x, double z, float strength) =>
        new() { X = x, Z = z, Strength = strength, Radius = 5000f, RadiusMinor = 5000f, StormLikelihood = 1f };

    [Fact]
    public void Low_CirculatesCounterClockwise_EastOfCentreBlowsNorth()
    {
        WindField f = Flat(At(0, 0, 1.0f));
        var w = f.WindAt(3000, 0, 0);
        double tangential = w.X * 0 + w.Y * -1; // dot with CCW tangent (0, -1)
        Assert.True(tangential > 0, $"wind {w.X:F3},{w.Y:F3}");
    }

    [Fact]
    public void High_CirculatesClockwise_EastOfCentreBlowsSouth()
    {
        WindField f = Flat(At(0, 0, -1.0f));
        var w = f.WindAt(3000, 0, 0);
        double tangential = w.Y * -1;
        Assert.True(tangential < 0, $"wind {w.X:F3},{w.Y:F3}");
    }

    [Fact]
    public void LowAndHigh_TangentialComponentsMirror()
    {
        // Same geometry, opposite sign: the tangential component flips. Only that component is checked.
        var low = Flat(At(0, 0, 1.0f)).WindAt(3000, 0, 0);
        var high = Flat(At(0, 0, -1.0f)).WindAt(3000, 0, 0);
        Assert.True(low.Y < 0 && high.Y > 0);
    }

    [Fact]
    public void LowCirculation_WestOfCentreBlowsSouth()
    {
        // Radial (-1, 0) -> CCW tangent (0, +1): south.
        var w = Flat(At(0, 0, 1.0f)).WindAt(-3000, 0, 0);
        Assert.True(w.Y > 0, $"wind {w.X:F3},{w.Y:F3}");
    }

    [Fact]
    public void Advection_MovingCellMatchesStaticCellAtTheNewPosition()
    {
        const double dt = 5.0;
        var moving = At(1000, 500, 1.0f);
        moving.VelX = 100; moving.VelZ = -40;
        var fieldA = Flat(moving); // anchor 0
        var still = At(1000 + 100 * dt, 500 - 40 * dt, 1.0f);
        var fieldB = Flat(still);

        for (double x = -3000; x <= 6000; x += 1500)
        for (double z = -3000; z <= 3000; z += 1500)
        {
            var wa = fieldA.WindAt(x, z, dt);
            var wb = fieldB.WindAt(x, z, dt);
            Assert.Equal(wb.X, wa.X, 9);
            Assert.Equal(wb.Y, wa.Y, 9);
        }
    }

    [Fact]
    public void Advection_AtAnchorTimeCellSitsAtItsStoredPosition()
    {
        var f = Flat(At(1000, 500, 1.0f));
        f.Cells[0].VelX = 999;
        var g = Flat(At(1000, 500, 1.0f));
        var wa = f.WindAt(2000, 100, 0);
        var wb = g.WindAt(2000, 100, 0);
        Assert.Equal(wb.X, wa.X, 12);
        Assert.Equal(wb.Y, wa.Y, 12);
    }

    [Fact]
    public void PolewardZSign_FallsBackToMapCentreWithoutLatitudeFunc()
    {
        var f = new WindField { MapCenterZ = 1000 };
        Assert.Equal(-1.0, f.PolewardZSign(0));
        Assert.Equal(-1.0, f.PolewardZSign(999));
        Assert.Equal(1.0, f.PolewardZSign(1000));
        Assert.Equal(1.0, f.PolewardZSign(5000));
    }

    [Fact]
    public void PolewardZSign_FollowsTheLatitudeSlope()
    {
        // Triangle wave: equator at z=0, pole (|lat| = 1) at z=1000, back to equator at 2000, and so on.
        static double Lat(double z)
        {
            double m = ((z % 2000) + 2000) % 2000;
            return m <= 1000 ? m / 1000.0 : (2000 - m) / 1000.0;
        }
        var f = new WindField { MapCenterZ = 1000, LatitudeFunc = Lat };
        Assert.Equal(1.0, f.PolewardZSign(300));   // |lat| rising with +Z
        Assert.Equal(-1.0, f.PolewardZSign(1500)); // |lat| falling with +Z
        Assert.Equal(-1.0, f.PolewardZSign(-300)); // mirrored side of the equator
        Assert.Equal(1.0, f.PolewardZSign(2300));  // next period flips again
    }

    [Fact]
    public void PolewardZSign_LatitudeFuncOverridesMapCentre()
    {
        // z = 100 is north of MapCenterZ (fallback says -1) but latitude rises there (+1).
        var f = new WindField { MapCenterZ = 1000, LatitudeFunc = z => z / 10000.0 };
        Assert.Equal(1.0, f.PolewardZSign(100));
    }
}
