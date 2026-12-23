// Unit tests for MagicNumbers. They cover defaults, range and cross-field validation, protobuf sync and JSON parsing.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using DynamicWind.Config;
using ProtoBuf;
using Xunit;

namespace DynamicWind.Tests;

public class MagicNumbersTests
{
    private static IEnumerable<(string Path, PropertyInfo Prop, object Owner)> Numbers(object owner, string path)
    {
        foreach (PropertyInfo p in owner.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Type t = p.PropertyType;
            if (t == typeof(double) || t == typeof(float) || t == typeof(int))
            {
                yield return (path + "." + p.Name, p, owner);
            }
            else if (t is { IsClass: true, IsArray: false } && t != typeof(string))
            {
                foreach (var n in Numbers(p.GetValue(owner)!, path + "." + p.Name)) yield return n;
            }
        }
    }

    [Fact]
    public void DefaultsPassValidationWithNoWarnings()
    {
        var m = new MagicNumbers();
        var warnings = new List<string>();
        m.Validate(warnings);
        Assert.Empty(warnings);
    }

    [Fact]
    public void EveryNumberHasARangeThatHoldsItsDefault()
    {
        foreach (var (path, prop, owner) in Numbers(new MagicNumbers(), "Magic"))
        {
            var range = prop.GetCustomAttribute<MagicRangeAttribute>();
            Assert.True(range != null, path + " has no MagicRange.");
            double v = Convert.ToDouble(prop.GetValue(owner), CultureInfo.InvariantCulture);
            Assert.True(range.Contains(v), path + " default is outside its range.");
        }
    }

    [Fact]
    public void OutOfRangeValueRevertsToDefaultAndOthersStay()
    {
        var m = new MagicNumbers();
        m.Shared.Orographic.OroWakeScale = 0;          // A divisor. The range excludes 0.
        m.Shared.Orographic.OroSlowdown = 0.25;        // In range. It must stay.
        m.Client.Radar.MaxCells = 5;                   // Under the minimum cell budget.
        m.Shared.Sailboat.TackBoostAngleDeg = 90f;     // The code divides by 90 minus this value.
        var warnings = new List<string>();
        m.Validate(warnings);
        Assert.Equal(40.0, m.Shared.Orographic.OroWakeScale);
        Assert.Equal(0.25, m.Shared.Orographic.OroSlowdown);
        Assert.Equal(1600, m.Client.Radar.MaxCells);
        Assert.Equal(45f, m.Shared.Sailboat.TackBoostAngleDeg);
        Assert.Equal(3, warnings.Count);
    }

    [Fact]
    public void NaNRevertsToDefault()
    {
        var m = new MagicNumbers();
        m.Shared.WindField.GradSampleDist = double.NaN;
        m.Validate([]);
        Assert.Equal(48.0, m.Shared.WindField.GradSampleDist);
    }

    [Fact]
    public void NullGroupRevertsToDefaultGroup()
    {
        var m = new MagicNumbers
        {
            Server =
            {
                Spawn = null!
            }
        };
        m.Validate([]);
        Assert.NotNull(m.Server.Spawn);
        Assert.Equal(40000.0, m.Server.Spawn.SpawnDistanceBlocks);
    }

    [Fact]
    public void MinStrengthAboveTheSpawnStrengthLeavesAValidSet()
    {
        var m = new MagicNumbers();
        m.Server.Cells.MinStrength = 0.5; // Above the default SpawnStrengthMin of 0.4.

        m.Validate([]);

        Assert.Equal(0.04, m.Server.Cells.MinStrength);
        var second = new List<string>();
        m.Validate(second);
        Assert.Empty(second);
    }

    [Fact]
    public void InvertedRadiusRangeRevertsEveryValueInTheCheck()
    {
        var m = new MagicNumbers();
        m.Server.Cells.CellRadiusMin = 50000f;
        m.Server.Cells.CellRadiusMax = 20000f;
        var warnings = new List<string>();
        m.Validate(warnings);
        Assert.Equal(15000f, m.Server.Cells.CellRadiusMin);
        Assert.Equal(30000f, m.Server.Cells.CellRadiusMax);
        Assert.Single(warnings);
    }

    [Fact]
    public void MismatchedWaterArraysRevertTogether()
    {
        var m = new MagicNumbers();
        m.Shared.Humidity.WaterProximityRadii = [10.0, 20.0];
        m.Shared.Humidity.WaterProximityWeights = [1.0];
        m.Validate([]);
        Assert.Equal(new[] { 32.0, 96.0, 200.0 }, m.Shared.Humidity.WaterProximityRadii);
        Assert.Equal(new[] { 1.0, 0.6, 0.3 }, m.Shared.Humidity.WaterProximityWeights);
    }

    [Fact]
    public void DescendingWaterRadiiRevert()
    {
        var m = new MagicNumbers();
        m.Shared.Humidity.WaterProximityRadii = [96.0, 32.0, 200.0];
        m.Validate([]);
        Assert.Equal(new[] { 32.0, 96.0, 200.0 }, m.Shared.Humidity.WaterProximityRadii);
    }

    [Fact]
    public void SharedSectionProtobufRoundTripReplacesArrays()
    {
        var sent = new MagicNumbers.SharedSection
        {
            Jetstream =
            {
                BaseStrength = 1.25
            },
            Humidity =
            {
                WaterProximityRadii = [50.0, 150.0],
                WaterProximityWeights = [0.9, 0.4]
            },
            Sailboat =
            {
                CrosswindEfficiency = -0.25f
            }
        };

        using var ms = new MemoryStream();
        Serializer.Serialize(ms, sent);
        ms.Position = 0;
        var got = Serializer.Deserialize<MagicNumbers.SharedSection>(ms);

        Assert.Equal(1.25, got.Jetstream.BaseStrength);
        Assert.Equal(new[] { 50.0, 150.0 }, got.Humidity.WaterProximityRadii);
        Assert.Equal(new[] { 0.9, 0.4 }, got.Humidity.WaterProximityWeights);
        Assert.Equal(-0.25f, got.Sailboat.CrosswindEfficiency);
    }

    [Fact]
    public void WithSharedKeepsServerAndClientSections()
    {
        var local = new MagicNumbers();
        local.Client.Radar.Range = 2000.0;
        var shared = new MagicNumbers.SharedSection();
        MagicNumbers next = local.WithShared(shared);
        Assert.Same(shared, next.Shared);
        Assert.Same(local.Server, next.Server);
        Assert.Equal(2000.0, next.Client.Radar.Range);
    }

    [Fact]
    public void DefaultFileStartsWithCommentAndParsesToDefaults()
    {
        string text = MagicNumbersJson.DefaultFileText();
        Assert.StartsWith(MagicNumbersJson.HeaderComment, text);
        var warnings = new List<string>();
        MagicNumbers m = MagicNumbersJson.Parse(text, warnings);
        Assert.Empty(warnings);
        foreach (var ((path, prop, owner), (_, _, defOwner)) in
                 Numbers(m, "Magic").Zip(Numbers(new MagicNumbers(), "Magic")))
        {
            Assert.True(Equals(prop.GetValue(owner), prop.GetValue(defOwner)), path + " differs from its default.");
        }
    }

    [Fact]
    public void PartialFileKeepsDefaultsForMissingKeys()
    {
        string text = MagicNumbersJson.HeaderComment + "\n{ \"Shared\": { \"Jetstream\": { \"BaseStrength\": 0.9 } } }";
        var warnings = new List<string>();
        MagicNumbers m = MagicNumbersJson.Parse(text, warnings);
        Assert.Empty(warnings);
        Assert.Equal(0.9, m.Shared.Jetstream.BaseStrength);
        Assert.Equal(0.9, m.Shared.Jetstream.MeanderAmplitude);
        Assert.Equal(40000.0, m.Server.Spawn.SpawnDistanceBlocks);
    }

    [Fact]
    public void UnknownKeyAndBadValueGiveWarnings()
    {
        string text = "{ \"Shared\": { \"Jetstream\": { \"BaseStrengthTypo\": 1, \"MeanderAmplitude\": 99 } } }";
        var warnings = new List<string>();
        MagicNumbers m = MagicNumbersJson.Parse(text, warnings);
        Assert.Equal(0.9, m.Shared.Jetstream.MeanderAmplitude);
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("Shared.Jetstream.BaseStrengthTypo"));
    }

    [Fact]
    public void WrongValueTypeThrows()
    {
        string text = "{ \"Shared\": { \"Jetstream\": { \"BaseStrength\": \"strong\" } } }";
        Assert.ThrowsAny<Exception>(() => MagicNumbersJson.Parse(text, []));
    }
}
