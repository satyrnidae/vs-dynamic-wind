// Near-surface temperature anomaly from terrain and water, which drives the sea breeze.

using DynamicWind.Config;
using System;
using DynamicWind.WindSystem;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace DynamicWind.TerrainSystem;

/// <summary>
/// Near-surface temperature anomaly from the terrain, in deg C relative to the local ambient.
/// - Warm, sun-exposed dry land is always warmer than its surroundings.
/// - The sign for water is seasonal. In the warm season, water is cooler than the land beside it. This
///   gives the marine layer and the sea breeze. In the cold season, relatively warm water is warmer than
///   the frozen land beside it. This gives real nor'easters, polar lows and lake-effect systems.
/// The class computes the anomaly from the terrain (seabed) height and the climate and season at a
/// position. The time of day modulates it. The water term scales with the water depth (sea level minus
/// seabed). A shallow coast therefore reads near neutral, and a deep ocean reads strong. The same code runs
/// on the server and the client. A far or ungenerated column returns 0 (neutral).
///
/// Day and night: land keeps a large baseline at night from stored ground heat, and it peaks at solar
/// noon. The magnitude for water is stronger at night for both signs. The air and water contrast is
/// sharpest when the land stops radiating. This reverses the coastal flow into a night-time land breeze.
///
/// This field is a temperature, not a pressure. Temperature is the primary physical quantity in a
/// thermally direct circulation. Two consumers read it:
/// - The climate temperature shift in <c>DynamicWindModCommon.OnGetClimate</c>.
/// - The sea breeze term in <see cref="WindField.WindAt"/>, which blows up the temperature gradient,
///   toward warmer air and into the thermal low.
/// The field does not feed <see cref="WindField.PressureAt"/>. A pressure system pinned to the ground was
/// not physical. Pressure is now purely synoptic: moving cells and the altitude lapse. See CLAUDE.md.
///
/// Sign convention: + is warmer than ambient, - is cooler.
/// </summary>
internal static class TerrainThermal
{
    /// <summary>The nominal peak magnitude of the anomaly, in deg C. A strong land and water contrast reads
    /// about this far from ambient. A caller that needs a normalized [-1, 1] shape divides by this value.</summary>
    public static double Amplitude => MagicNumbers.Current.Shared.Thermal.Amplitude;
    // The depth in blocks that gives the full water term.
    private static double WaterFullDepth => MagicNumbers.Current.Shared.Thermal.WaterFullDepth;

    /// <summary>The center of the "Summer" season band from GameCalendar.GetSeason: (0.4685 + 0.726) / 2.</summary>
    public const double SummerPeakRel = 0.59725;

    /// <summary>Returns the seasonal warmth for a <c>GetSeasonRel</c> value: +1 at midsummer, -1 at
    /// midwinter.</summary>
    public static double SummerWarmth(float seasonRel) => Math.Cos(2.0 * Math.PI * (seasonRel - SummerPeakRel));

    /// <summary>Returns the near-surface temperature anomaly in deg C at (x, z). + is warmer than ambient, - is
    /// cooler.</summary>
    public static double TemperatureAnomalyAt(IWorldAccessor world, double x, double z, double totalHours)
    {
        int ix = (int)x;
        int iz = (int)z;

        var pos = new BlockPos(ix, 0, iz, 0);
        // The solid terrain height, which is the seabed under water. It excludes the water column.
        int terrainY = world.BlockAccessor.GetTerrainMapheightAt(pos);
        if (terrainY <= 0) return 0.0; // An ungenerated or void column reads neutral.

        int seaLevel = world.SeaLevel;
        double depth = seaLevel - terrainY;
        double diurnal = DiurnalFactor(world); // 0 at night, 1 at solar noon.

        if (depth > 0)
        {
            // Water: the season sets the sign (see the class doc), and the depth sets the scale. Shallow
            // water is weak and deep water is strong. The blend is continuous, so shoulder seasons taper
            // toward neutral and do not switch hard. The term is stronger at night for both signs.
            double depthFactor = depth / WaterFullDepth;
            if (depthFactor > 1) depthFactor = 1;
            double seasonWarmth = SeasonWarmthAt(world, pos); // +1 midsummer, -1 midwinter, 0 with no season.
            double sign = -seasonWarmth; // Summer makes water cooler (-). Winter makes water warmer (+).
            double nightBoost = 1.0 + 0.6 * (1.0 - diurnal); // 1.0 at noon, 1.6 at night.
            return sign * (MagicNumbers.Current.Shared.Thermal.WaterMagnitude * depthFactor) * Amplitude * nightBoost;
        }

        // Land: dry, sun-exposed ground heats most, and wet or forested ground heats less. Warmer and sunnier
        // conditions give a warmer anomaly.
        pos.Y = terrainY;
        ClimateCondition cc = world.BlockAccessor.GetClimateAt(pos, EnumGetClimateMode.NowValues, totalHours / world.Calendar.HoursPerDay);
        if (cc == null) return 0.0;

        double aridity = 1.0 - GameMath.Clamp(cc.Rainfall, 0f, 1f);
        double tempFactor = GameMath.Clamp((cc.Temperature + 5.0) / 30.0, 0.0, 1.0); // Maps -5..25 deg C to 0..1.
        MagicNumbers.ThermalGroup th = MagicNumbers.Current.Shared.Thermal;
        double coeff = th.AridityBase + th.AridityGain * aridity; // Positive, so land is warmer than ambient.
        // Stored heat gives a floor of 0.45 at night, because the ground stays warm. The value rises to 1 at
        // solar noon. Land therefore stays warmer than ambient at night, but less than under the midday sun.
        double mag = (th.DiurnalBase + th.DiurnalGain * diurnal) * (th.TemperatureBase + th.TemperatureGain * tempFactor);
        return coeff * mag * Amplitude;
    }

    /// <summary>Returns 0 at night and peaks near solar noon, as a sine over the daylight half.</summary>
    private static double DiurnalFactor(IWorldAccessor world)
    {
        // Use the fraction of the day, so noon stays at the peak if the world config sets a day length other than 24
        // hours.
        double dayFrac = world.Calendar.HourOfDay / world.Calendar.HoursPerDay; // A value in 0..1.
        double s = Math.Sin((dayFrac - 0.25) * 2.0 * Math.PI);
        return s < 0 ? 0 : s;
    }

    /// <summary>Returns the same cosine seasonal warmth signal that <c>WindFieldSimulation</c> uses for the
    /// birth air-mass temperature and the seasonal jetstream bias. The value is +1 at the midsummer of that
    /// hemisphere and -1 at midwinter. The method changes the Y of <paramref name="pos"/> for a short time and
    /// restores it before it returns. GetSeasonRel needs only X and Z, but the convention in this mod is to
    /// pass Y = sea level. The callers pass their own shared <see cref="BlockPos"/> and need it unchanged.</summary>
    private static double SeasonWarmthAt(IWorldAccessor world, BlockPos pos)
    {
        int savedY = pos.Y;
        try
        {
            pos.Y = world.SeaLevel;
            float seasonRel = world.Calendar.GetSeasonRel(pos);
            return SummerWarmth(seasonRel);
        }
        catch (Exception e)
        {
            // The season or the hemisphere is not ready yet, so the value is neutral (no seasonal water sign).
            // This is a hot path, so the code logs only the first failure.
            if (!seasonFailureLogged)
            {
                seasonFailureLogged = true;
                world.Logger.Debug("[dynamicwind] Season unavailable for terrain thermal, using neutral: {0}", e.Message);
            }
            return 0.0;
        }
        finally
        {
            pos.Y = savedY;
        }
    }

    private static bool seasonFailureLogged;
}
