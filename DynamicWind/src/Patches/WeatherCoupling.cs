// Harmony patches that couple cloudness and rain to the pressure field, and move the rain pattern with the wind.

using System;
using System.Reflection;
using DynamicWind.Config;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace DynamicWind.Patches;

/// <summary>
/// Couples the pressure field to the real precipitation at <see cref="WeatherSystemBase.GetRainCloudness"/>.
/// Every consumer of precipitation goes through that one method. A postfix changes the cloudness by the local cell
/// pressure. A + value (low) gives wetter weather. A - value (high) gives clearer weather, as with real subsidence.
/// Three consumers therefore read one consistent field:
/// - Falling rain.
/// - The Rainfall and RainCloudOverlay of the climate, through <c>Event_OnGetClimate</c>.
/// - The Doppler radar, which reads <c>GetPrecipitation</c>.
/// Precipitation moves with the wind, because the pressure cells that gate it advect.
///
/// The gate reads only <see cref="WindField.CellPressureAt(double,double,double)"/>,
/// never the climate or thermal path, so it cannot recurse into GetRainCloudness.
///
/// The patch applies once (see <see cref="PatchGuard"/>). In singleplayer, both weather system instances share the
/// base method. The postfix selects its side and field from <c>api.Side</c>.
/// </summary>
internal static class WeatherCoupling
{
    private static MagicNumbers.WeatherGroup WeatherTuning => MagicNumbers.Current.Shared.Weather;

    #region Constants

    // No upper clamp, on purpose. See "Weather coupling" in CLAUDE.md.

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
        try
        {
            harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(WeatherCoupling), nameof(DriftPrefix)),
                postfix: new HarmonyMethod(typeof(WeatherCoupling), nameof(Postfix)));
            logger.Notification(
                "[dynamicwind] Precipitation coupling enabled (pressure -> rain/clouds/radar, wind-advected).");
        }
        catch (Exception e)
        {
            PatchGuard.Unclaim(nameof(WeatherCoupling), harmony.Id);
            logger.Warning("[dynamicwind] Failed to patch GetRainCloudness; precipitation coupling disabled: {0}", e);
        }
    }

    #endregion

    #region Cloud Drift

    // The vanilla precipitation noise barely moves and ignores the wind. getPrecipNoise samples
    // `posX/18 + totalDays*18` with no time term on Z. The pattern therefore slides due West at a fixed 324 blocks
    // per day and never moves north or south. That is about 30x slower than the pressure cells advect. This became
    // visible when precipitation became multiplicative, because the vanilla noise is now the visible texture and not
    // one term among several.
    //
    //
    // The fix moves the sample position by the accumulated wind drift before vanilla samples. A sample upwind makes
    // the pattern travel downwind. The same shift cancels the vanilla westward term. The shift applies only to posX
    // and posZ. `conds` and wgenRain (the worldgen rainfall baseline) stay unchanged.
    //
    // The climate of a region therefore stays in place, and only the weather over it moves. <summary>The magnitude of
    // the hardcoded westward pattern drift of vanilla, in blocks per game day. The first noise axis of getPrecipNoise
    // is <c>posX/18 + totalDays*18</c>, so a feature stays at <c>posX = 18u - 324t</c>. The prefix subtracts this
    // drift, so the wind is the only thing that moves the pattern.</summary>
    private const double VanillaWestwardDriftPerDay = 324.0;

    // ReSharper disable twice InconsistentNaming
    private static void DriftPrefix(WeatherSystemBase? __instance, ref double posX, ref double posZ,
        double totalDays, out (double X, double Z)? __state)
    {
        // The postfix needs the true world position, not the drifted sample. Harmony passes the posX and posZ
        // values that this prefix leaves. The prefix therefore stores the originals here, before any early exit.
        __state = (posX, posZ);

        if (__instance?.api is not { } api) return;
        WindField? field = DynamicWindRuntime.FieldFor(api.Side);
        if (field == null) return;

        double totalHours = totalDays * api.World.Calendar.HoursPerDay;
        field.CloudDriftAt(totalHours, out double driftX, out double driftZ);

        posX -= driftX + VanillaWestwardDriftPerDay * totalDays;
        posZ -= driftZ;
    }

    #endregion

    #region Coupling Postfix

    // ReSharper disable thrice InconsistentNaming
    private static void Postfix(WeatherSystemBase? __instance, ref float __result, double posX, double posZ,
        double totalDays, (double X, double Z)? __state)
    {
        // Use the true position, without drift. Pressure cells live in world space, not in the drifting frame
        // of the noise field. See DriftPrefix.
        if (__state is { } orig) (posX, posZ) = orig;

        if (__instance?.api is not { } api) return;
        WindField? field = DynamicWindRuntime.FieldFor(api.Side);
        if (field == null) return;

        double totalHours = totalDays * api.World.Calendar.HoursPerDay;
        double p = WindField.ClampPressure(field.CellPressureAt(posX, posZ, totalHours));

        // Weight the low side by the front regimes that affect this position (occluded > cold > warm >
        // stationary, see the constants above). Highs have no front regime, so they scale down uniformly.
        double typeMult = 1.0;
        if (p > 0)
        {
            typeMult = field.FrontRegimeBiasAt(posX, posZ, totalHours)
                .WeightedMean(WeatherTuning.OccludedPrecipMult, WeatherTuning.ColdPrecipMult,
                    WeatherTuning.WarmPrecipMult, WeatherTuning.StationaryPrecipMult);
        }

        // Multiply the vanilla cloudness. + pressure (low) scales it up past the precipitation threshold, and
        // - (high) scales it down. The coupling is proportional on purpose. A region that vanilla left dry
        // stays dry, because a pressure system modulates an existing pattern and does not invent one.
        __result *= (float)Math.Exp(p * typeMult * WeatherTuning.PrecipLogGain);

        if (__result < 0f) __result = 0f;
    }

    #endregion
}
