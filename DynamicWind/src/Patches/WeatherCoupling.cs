// Harmony patches that couple cloudness and rain to the pressure field, and move the rain pattern with the wind.

using DynamicWind.Config;
using System;
using System.Reflection;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace DynamicWind.Patches;

/// <summary>
/// Couples the pressure field to the real precipitation at <see cref="WeatherSystemBase.GetRainCloudness"/>.
/// Every consumer of precipitation goes through that one method. A postfix changes the cloudness by the
/// local cell pressure. + (low) gives wetter weather, and - (high) gives clearer weather, as with real
/// fronts and subsidence. Three consumers therefore read one consistent field:
/// - Falling rain.
/// - The Rainfall and RainCloudOverlay of the climate, through <c>Event_OnGetClimate</c>.
/// - The Doppler radar, which reads <c>GetPrecipitation</c>.
/// Precipitation moves with the wind, because the pressure cells that gate it advect.
///
/// This replaces the old coupling through the <c>OnGetClimate</c> event. That coupling changed only
/// NowValues and never affected <c>GetPrecipitation</c>, which samples WorldGenValues. The radar then
/// showed rain where no rain fell. The gate reads only <see cref="WindField.CellPressureAt"/>, never the
/// climate or thermal path, so it cannot recurse into GetRainCloudness.
///
/// The patch applies once (static guard). In singleplayer, both weather system instances share the base
/// method. The postfix selects its side and field from <c>api.Side</c>.
/// </summary>
internal static class WeatherCoupling
{
    #region Constants

    // Precipitation is multiplicative, not additive. A low scales the vanilla cloudness pattern up, and a high
    // scales it down. This reuses the organic broad-scale texture of vanilla. It gives patchy storm bands and
    // patchy clearing with no separate noise map for each cell. The old CellWeatherNoise is removed. The
    // coupling is also sign-safe. A high can only scale cloudness down. A subtracted zero-mean noise could
    // raise it over half of the footprint of a high.
    //
    // exp() keeps the result strictly positive and makes low and high exact reciprocals. Pressure +p
    // multiplies by k, and -p divides by the same k.
    // The exponent per unit of clamped pressure.
    private static double PrecipLogGain => MagicNumbers.Current.Shared.Weather.PrecipLogGain;

    // No upper clamp, on purpose. GetPrecipitation is Max(0, cloudness - 0.5) with no ceiling. A cloudness cap
    // of 1 here would cap precipitation at 0.5, with no warning. It would flatten every storm core and the red
    // band of the radar. Vanilla already clamps where it needs to, because Event_OnGetClimate clamps into
    // RainCloudOverlay and Rainfall. The headroom above 1 makes an intense low read as intense.

    // Intensity by front type, as in real synoptic behavior: occluded > cold > warm > stationary. It scales
    // the low side of the exponent below through WindField.FrontRegimeBiasAt. StormLikelihood weights that
    // function, so an immature low does not get the full intensity.
    private static double OccludedPrecipMult => MagicNumbers.Current.Shared.Weather.OccludedPrecipMult;
    private static double ColdPrecipMult => MagicNumbers.Current.Shared.Weather.ColdPrecipMult;
    private static double WarmPrecipMult => MagicNumbers.Current.Shared.Weather.WarmPrecipMult;
    private static double StationaryPrecipMult => MagicNumbers.Current.Shared.Weather.StationaryPrecipMult;

    #endregion

    #region Patch Application

    public static void Apply(Harmony harmony, ILogger logger)
    {
        if (!PatchGuard.TryClaim(nameof(WeatherCoupling), harmony.Id)) return;
        MethodInfo? target = AccessTools.Method(typeof(WeatherSystemBase), "GetRainCloudness");
        if (target == null)
        {
            PatchGuard.Unclaim(nameof(WeatherCoupling), harmony.Id);
            logger.Warning("[dynamicwind] WeatherSystemBase.GetRainCloudness not found - precipitation coupling disabled.");
            return;
        }
        harmony.Patch(target,
            prefix: new HarmonyMethod(typeof(WeatherCoupling), nameof(DriftPrefix)),
            postfix: new HarmonyMethod(typeof(WeatherCoupling), nameof(Postfix)));
        logger.Notification("[dynamicwind] Precipitation coupling enabled (pressure -> rain/clouds/radar, wind-advected).");
    }

    #endregion

    #region Cloud Drift

    // The vanilla precipitation noise barely moves and ignores the wind. getPrecipNoise samples
    // `posX/18 + totalDays*18` with no time term on Z. The pattern therefore slides due West at a fixed
    // 324 blocks per day, about 30x slower than the pressure cells advect, and never moves north or south.
    // This became visible when precipitation became multiplicative, because the vanilla noise is now the
    // visible texture and not one term among several.
    //
    // Fix: move the sample position by the accumulated wind drift before vanilla samples. A sample upwind
    // makes the pattern travel downwind. The same shift cancels the vanilla westward term. The shift applies
    // only to posX and posZ. `conds` and wgenRain (the worldgen rainfall baseline) stay unchanged. The
    // climate of a region therefore stays in place, and only the weather over it moves.
    /// <summary>The magnitude of the hardcoded westward pattern drift of vanilla, in blocks per game day. The
    /// first noise axis of getPrecipNoise is <c>posX/18 + totalDays*18</c>, so a feature stays at
    /// <c>posX = 18u - 324t</c>. The prefix subtracts this drift, so the wind is the only thing that moves
    /// the pattern.</summary>
    private const double VanillaWestwardDriftPerDay = 324.0;

    private static void DriftPrefix(WeatherSystemBase __instance, ref double posX, ref double posZ,
        double totalDays, out object? __state)
    {
        // The postfix needs the true world position, not the drifted sample. Harmony passes the posX and posZ
        // values that this prefix leaves. The prefix therefore stores the originals here, before any early exit.
        __state = new[] { posX, posZ };

        EnumAppSide side = __instance?.api?.Side ?? EnumAppSide.Server;
        WindField? field = DynamicWindRuntime.FieldFor(side);
        if (field == null) return;

        double totalHours = totalDays * __instance!.api.World.Calendar.HoursPerDay;
        field.CloudDriftAt(totalHours, out double driftX, out double driftZ);

        posX -= driftX + VanillaWestwardDriftPerDay * totalDays;
        posZ -= driftZ;
    }

    #endregion

    #region Coupling Postfix

    private static void Postfix(WeatherSystemBase __instance, ref float __result, double posX, double posZ,
        double totalDays, object? __state)
    {
        // Use the true position, without drift. Pressure cells live in world space, not in the drifting frame
        // of the noise field. See DriftPrefix.
        if (__state is double[] orig && orig.Length == 2) { posX = orig[0]; posZ = orig[1]; }

        EnumAppSide side = __instance?.api?.Side ?? EnumAppSide.Server;
        WindField? field = DynamicWindRuntime.FieldFor(side);
        if (field == null) return;

        double totalHours = totalDays * (__instance!.api.World.Calendar.HoursPerDay);
        double p = WindField.ClampPressure(field.CellPressureAt(posX, posZ, totalHours));

        // Weight the low side by the front regimes that affect this position (occluded > cold > warm >
        // stationary, see the constants above). Highs have no front regime, so they scale down uniformly.
        double typeMult = 1.0;
        if (p > 0)
        {
            typeMult = field.FrontRegimeBiasAt(posX, posZ, totalHours)
                .WeightedMean(OccludedPrecipMult, ColdPrecipMult, WarmPrecipMult, StationaryPrecipMult);
        }

        // Multiply the vanilla cloudness. + pressure (low) scales it up past the precipitation threshold, and
        // - (high) scales it down. The coupling is proportional on purpose. A region that vanilla left dry
        // stays dry, because a pressure system modulates an existing pattern and does not invent one.
        __result *= (float)Math.Exp(p * typeMult * PrecipLogGain);

        if (__result < 0f) __result = 0f;
    }

    #endregion
}
