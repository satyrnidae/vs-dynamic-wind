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
/// - <c>"clientside"</c> skips the controlserver privilege check.
/// The class therefore puts <c>[Category]</c> only on properties that need one of those tags.
///
/// The settings are limited to feature toggles and to settings that affect performance.
/// <see cref="MaxActiveCells"/> limits the O(n^2) cost of the pressure cell simulation. Every other value
/// that shapes the wind and weather model (strengths, rates, angles, thresholds) is a constant at its point
/// of use. With dozens of independent numeric settings, players could easily put the mod into a broken
/// state, for example dead-calm air or runaway storms. No validation of such a combination was possible.
/// All settings are flat top-level scalar properties. The managed-config reflection of ConfigLib sees only
/// top-level scalars and does not recurse into nested objects. The flat layout therefore shows every
/// setting in the GUI.
/// </summary>
[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class DynamicWindConfig
{
    // Jetstream (base flow).
    [Description("description-SeasonalBias")]
    public bool SeasonalBias { get; set; } = true;

    // Pressure systems.
    // The range includes the default from before the synoptic retune (9), although the retune lowered the
    // default to 2. Validate() clamps every int to its [Range]. A narrower range would rewrite and store the
    // saved value of an existing user, with no migration and no log line.
    [Range(0.0, 9.0)]
    [Description("description-MaxActiveCells")]
    public int MaxActiveCells { get; set; } = 2;

    // Humidity.
    [Description("description-HumidityEnabled")]
    public bool HumidityEnabled { get; set; } = true;

    [Description("description-HumidityBodyTempCompatEnabled")]
    public bool HumidityBodyTempCompatEnabled { get; set; } = true;

    [ProtoIgnore]
    [Category("clientside")]
    [Description("description-HumidityHudClockLineEnabled")]
    public bool HumidityHudClockLineEnabled { get; set; } = true;

    // Clouds.
    [ProtoIgnore]
    [Category("clientside")]
    [Description("description-CloudsFollowWind")]
    public bool CloudsFollowWind { get; set; } = true;

    // Pressure dynamics.
    [Description("description-AdvectWithWind")]
    public bool AdvectWithWind { get; set; } = true;

    // Orographic (terrain).
    [Description("description-OrographicEnabled")]
    public bool OrographicEnabled { get; set; } = true;

    // Occlusion (indoor and underground shielding).
    [Description("description-OcclusionEnabled")]
    public bool OcclusionEnabled { get; set; } = true;

    [Description("description-OcclusionRoomsZeroWind")]
    public bool OcclusionRoomsZeroWind { get; set; } = true;

    // Windmill.
    [Description("description-WindmillDirectionality")]
    public bool WindmillDirectionality { get; set; } = true;

    // Sailboat.
    [Description("description-SailboatEnabled")]
    public bool SailboatEnabled { get; set; } = true;

    // Trimmable sail. If it is off, thrust uses the older alignment curve between heading and wind, and the
    // sail stays square.
    [Description("description-SailboatSailAngleEnabled")]
    public bool SailboatSailAngleEnabled { get; set; } = true;

    #region Client-side only properties

    [ProtoIgnore]
    [Category("clientside")]
    [Description("description-DopplerRadarMapLayerVisibleByDefault")]
    public bool DopplerRadarMapLayerVisibleByDefault { get; set; } = false;

    [ProtoIgnore]
    [Category("clientside")]
    [Description("description-FrontMapLayerVisibleByDefault")]
    public bool FrontMapLayerVisibleByDefault { get; set; } = false;

    [ProtoIgnore]
    [Category("clientside")]
    [Description("description-WindDirectionMapLayerVisibleByDefault")]
    public bool WindDirectionMapLayerVisibleByDefault { get; set; } = false;

    #endregion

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

            if (prop.PropertyType == typeof(float))
            {
                float min = Convert.ToSingle(range.Minimum);
                float max = Convert.ToSingle(range.Maximum);
                prop.SetValue(this, GameMath.Clamp((float)prop.GetValue(this)!, min, max));
            }
            else if (prop.PropertyType == typeof(int))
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
    public void CopyFrom(DynamicWindConfig o)
    {
        if (o == null) return;
        SeasonalBias = o.SeasonalBias;
        MaxActiveCells = o.MaxActiveCells;
        HumidityEnabled = o.HumidityEnabled;
        HumidityBodyTempCompatEnabled = o.HumidityBodyTempCompatEnabled;
        AdvectWithWind = o.AdvectWithWind;
        OrographicEnabled = o.OrographicEnabled;
        OcclusionEnabled = o.OcclusionEnabled;
        OcclusionRoomsZeroWind = o.OcclusionRoomsZeroWind;
        WindmillDirectionality = o.WindmillDirectionality;
        SailboatEnabled = o.SailboatEnabled;
        SailboatSailAngleEnabled = o.SailboatSailAngleEnabled;
    }
}
