// Mod configuration. The same class is the JSON config file and the network packet.

using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using ProtoBuf;
using Vintagestory.API.MathTools;

namespace DynamicWind.Config;

/// <summary>
/// Server-authoritative configuration. The same object is the JSON file on disk (through
/// <c>LoadModConfig</c>/<c>StoreModConfig</c>) and the protobuf network packet that the server sends to
/// the clients. The optional ConfigLib integration reads the attributes (<see cref="DescriptionAttribute"/>,
/// <see cref="RangeAttribute"/>, <see cref="CategoryAttribute"/>) through reflection and builds the in-game
/// GUI from them. If ConfigLib is absent, the attributes have no effect. The managed-config reflection of
/// ConfigLib does not use <c>[Category]</c> for visual groups. It recognizes only two literal tags:
/// - <c>"logarithmic"</c> gives a slider with a log scale.
/// - <c>"clientside"</c> skips the controlserver privilege check. No property here uses it.
/// The class therefore puts <c>[Category]</c> only on properties that need one of those tags.
///
/// The mod reads and writes this class at <see cref="ConfigPaths.Config"/>. It holds only synced settings.
/// The settings of each player are in <see cref="DynamicWindClientConfig"/>.
///
/// The settings are limited to feature toggles and to settings that affect performance.
/// <see cref="MaxActiveCells"/> limits the O(n^2) cost of the pressure cell simulation. Every other value
/// that shapes the wind and weather model (strengths, rates, angles, thresholds) is in
/// <see cref="MagicNumbers"/>, an unsupported file that ConfigLib does not show. Many independent numeric settings in
/// the GUI would let players break the mod easily. Examples are dead-calm air and runaway storms.
///
/// All settings are flat top-level scalar properties. The managed-config reflection of ConfigLib sees only top-level
/// scalars and does not recurse into nested objects. The flat layout therefore shows every setting in the GUI.
/// </summary>
[ProtoContract]
public class DynamicWindConfig
{
    // Give a new setting the next unused ProtoMember number. Never change or reuse a number. IsRequired makes
    // protobuf-net send false and 0. Without it, the receiver keeps the property initializer.

    // Jetstream (base flow).
    [ProtoMember(10, IsRequired = true)]
    [Description("description-SeasonalBias")]
    public bool SeasonalBias { get; set; } = true;

    // Pressure systems.
    // The range includes 9, an earlier default. Validate() clamps every int to its [Range]. A narrower range
    // would rewrite and store the saved value of an existing user, with no migration and no log line.
    [ProtoMember(4, IsRequired = true)]
    [Range(0.0, 9.0)]
    [Description("description-MaxActiveCells")]
    public int MaxActiveCells { get; set; } = 2;

    // Humidity.
    [ProtoMember(3, IsRequired = true)]
    [Description("description-HumidityEnabled")]
    public bool HumidityEnabled { get; set; } = true;

    [ProtoMember(2, IsRequired = true)]
    [Description("description-HumidityBodyTempCompatEnabled")]
    public bool HumidityBodyTempCompatEnabled { get; set; } = true;

    // Pressure dynamics.
    [ProtoMember(1, IsRequired = true)]
    [Description("description-AdvectWithWind")]
    public bool AdvectWithWind { get; set; } = true;

    // Orographic (terrain).
    [ProtoMember(7, IsRequired = true)]
    [Description("description-OrographicEnabled")]
    public bool OrographicEnabled { get; set; } = true;

    // Occlusion (indoor and underground shielding).
    [ProtoMember(5, IsRequired = true)]
    [Description("description-OcclusionEnabled")]
    public bool OcclusionEnabled { get; set; } = true;

    [ProtoMember(6, IsRequired = true)]
    [Description("description-OcclusionRoomsZeroWind")]
    public bool OcclusionRoomsZeroWind { get; set; } = true;

    // Windmill.
    [ProtoMember(11, IsRequired = true)]
    [Description("description-WindmillDirectionality")]
    public bool WindmillDirectionality { get; set; } = true;

    // Sailboat.
    [ProtoMember(8, IsRequired = true)]
    [Description("description-SailboatEnabled")]
    public bool SailboatEnabled { get; set; } = true;

    // Trimmable sail. If it is off, thrust uses the older alignment curve between heading and wind, and the
    // sail stays square.
    [ProtoMember(9, IsRequired = true)]
    [Description("description-SailboatSailAngleEnabled")]
    public bool SailboatSailAngleEnabled { get; set; } = true;

    /// <summary>
    /// Clamps every value into its valid range. The method changes the object in place, and repeated calls
    /// are safe. It reads the bounds from the <see cref="RangeAttribute"/> of each property through
    /// reflection. The clamp therefore always matches the range of the ConfigLib GUI slider.
    /// </summary>
    public void Validate()
    {
        foreach (PropertyInfo prop in typeof(DynamicWindConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            RangeAttribute? range = prop.GetCustomAttribute<RangeAttribute>();
            if (range == null || !prop.CanRead || !prop.CanWrite) continue;

            if (prop.PropertyType == typeof(int))
            {
                int min = Convert.ToInt32(range.Minimum);
                int max = Convert.ToInt32(range.Maximum);
                prop.SetValue(this, GameMath.Clamp((int)prop.GetValue(this)!, min, max));
            }
        }
    }

    /// <summary>
    /// Copies all values from another instance into this one. The reference stays the same. This is
    /// important for the object that ConfigLib manages when the server sends a synced config.
    /// </summary>
    public void CopyFrom(DynamicWindConfig? o)
    {
        if (o == null) return;
        foreach (PropertyInfo prop in typeof(DynamicWindConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop is { CanRead: true, CanWrite: true }) prop.SetValue(this, prop.GetValue(o));
        }
    }
}
