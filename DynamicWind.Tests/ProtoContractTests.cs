// Unit tests for the protobuf contracts. They check explicit permanent tags and that no false or 0 value gets lost.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using DynamicWind.Config;
using DynamicWind.Network;
using DynamicWind.PressureSystem;
using ProtoBuf;
using Xunit;

namespace DynamicWind.Tests;

public class ProtoContractTests
{
    private static T RoundTrip<T>(T value)
    {
        using var stream = new MemoryStream();
        Serializer.Serialize(stream, value);
        stream.Position = 0;
        return Serializer.Deserialize<T>(stream);
    }

    [Fact]
    public void EveryContract_HasExplicitRequiredUniqueTags()
    {
        Type[] contracts = typeof(ProtoContractTests).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<ProtoContractAttribute>() != null).ToArray();
        Assert.Contains(typeof(PressureCell), contracts);
        Assert.Contains(typeof(WindFieldState), contracts);

        foreach (Type type in contracts)
        {
            Assert.Equal(ImplicitFields.None, type.GetCustomAttribute<ProtoContractAttribute>()!.ImplicitFields);

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            MemberInfo[] members = type.GetFields(flags).Cast<MemberInfo>()
                .Concat(type.GetProperties(flags).Where(p => p.CanWrite)).ToArray();
            foreach (MemberInfo member in members)
            {
                ProtoMemberAttribute? tag = member.GetCustomAttribute<ProtoMemberAttribute>();
                Assert.True(tag != null && tag.IsRequired, $"{type.Name}.{member.Name} needs a required ProtoMember");
            }

            int[] tags = members.Select(m => m.GetCustomAttribute<ProtoMemberAttribute>()!.Tag).ToArray();
            Assert.Equal(tags.Length, tags.Distinct().Count());
        }
    }

    // These numbers are the alphabetical numbers of the earlier implicit contract. Existing saves use them.
    [Theory]
    [InlineData(typeof(PressureCell), "AirMassTemp BornTotalHours ColdFrontReach DiesTotalHours "
        + "OccludedUntilTotalHours OcclusionKind Orientation Radius RadiusMinor StormLikelihood Strength VelX VelZ "
        + "WarmFrontReach X Z")]
    [InlineData(typeof(WindFieldState), "Cells DriftVelX DriftVelZ DriftX DriftZ SeasonalBiasZ TotalHoursAnchor")]
    public void SavedContracts_KeepTheirTagNumbers(Type type, string namesInTagOrder)
    {
        string[] names = namesInTagOrder.Split(' ');
        for (int i = 0; i < names.Length; i++)
        {
            MemberInfo member = type.GetMember(names[i]).Single();
            Assert.Equal(i + 1, member.GetCustomAttribute<ProtoMemberAttribute>()!.Tag);
        }
    }

    [Fact]
    public void Config_FalseAndZeroSurviveARoundTrip()
    {
        var request = new ConfigUpdateRequestPacket();
        foreach (PropertyInfo p in typeof(DynamicWindConfig).GetProperties())
        {
            if (p.PropertyType == typeof(bool)) p.SetValue(request.Config, false);
            if (p.PropertyType == typeof(int)) p.SetValue(request.Config, 0);
        }

        DynamicWindConfig received = RoundTrip(request).Config;

        foreach (PropertyInfo p in typeof(DynamicWindConfig).GetProperties())
        {
            Assert.Equal(p.GetValue(request.Config), p.GetValue(received));
        }
    }

    [Fact]
    public void MagicNumbers_ZeroSurvivesARoundTrip()
    {
        var packet = new MagicNumbersPacket();
        packet.Shared.Thermal.WaterMagnitude = 0;
        packet.Shared.Humidity.NoiseFreq = 0;
        packet.Shared.Sailboat.WindBoostBase = 0;

        MagicNumbers.SharedSection received = RoundTrip(packet).Shared;

        Assert.Equal(0, received.Thermal.WaterMagnitude);
        Assert.Equal(0, received.Humidity.NoiseFreq);
        Assert.Equal(0f, received.Sailboat.WindBoostBase);
    }
}
