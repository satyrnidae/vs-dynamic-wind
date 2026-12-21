// Unit tests for PressureCell cloning and position extrapolation.

using System.Reflection;
using DynamicWind.PressureSystem;
using Xunit;

namespace DynamicWind.Tests;

public class PressureCellTests
{
    private static PressureCell Sample() => new()
    {
        X = 1, Z = 2, Strength = 3, Radius = 4, VelX = 5, VelZ = 6,
        BornTotalHours = 7, DiesTotalHours = 8, RadiusMinor = 9, Orientation = 10,
        StormLikelihood = 0.5f, OccludedUntilTotalHours = 11, AirMassTemp = -0.25f,
        ColdFrontReach = 1.5f, WarmFrontReach = 1.25f, OcclusionKind = PressureCell.OcclusionKindWarm,
    };

    [Fact]
    public void Clone_CopiesEveryPublicField()
    {
        PressureCell source = Sample();
        PressureCell copy = source.Clone();

        foreach (FieldInfo f in typeof(PressureCell).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.Equal(f.GetValue(source), f.GetValue(copy));
        }
    }

    [Fact]
    public void Clone_IsIndependentOfTheSource()
    {
        PressureCell source = Sample();
        PressureCell copy = source.Clone();

        Assert.NotSame(source, copy);
        source.X = 999;
        source.Strength = -1;
        Assert.Equal(1, copy.X);
        Assert.Equal(3f, copy.Strength);
    }

    [Fact]
    public void XAtZAt_ExtrapolateLinearlyFromTheAnchor()
    {
        PressureCell cell = Sample(); // X = 1, Z = 2, VelX = 5, VelZ = 6

        Assert.Equal(1.0, cell.XAt(0));
        Assert.Equal(11.0, cell.XAt(2));
        Assert.Equal(-4.0, cell.ZAt(-1));
    }
}
