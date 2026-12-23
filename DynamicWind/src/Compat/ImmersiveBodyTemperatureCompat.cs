// Optional compatibility patch that feeds the humidity of this mod into the Immersive Body Temperature mod.

using System;
using System.Reflection;
using DynamicWind.Config;
using DynamicWind.Patches;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;

namespace DynamicWind.Compat;

/// <summary>
/// Optional compat with the "Immersive Body Temperature" mod (modid <see cref="ModId"/>). That mod is not a
/// compile-time or modinfo dependency. <see cref="AccessTools"/> finds all its members. This class holds
/// all such code, so a missing DLL cannot cause a type-load failure. <see cref="Client.DynamicWindConfigLib"/>
/// uses the same convention.
///
/// A decompile of the mod confirmed these facts:
/// - Its <c>Modifiers.HumidityModifier</c> is an inert stub that always adds 0 degC.
/// - Its <c>Modifiers.WetnessModifier</c> reads the live <c>ClimateCondition.Rainfall</c> only for the
///   wetness gain term.
/// - Drying is a flat server config value (<c>ModConfigServer.Instance.WetnessDrySpeed</c>). The climate
///   does not affect it.
/// When Dynamic Wind feeds the live Rainfall (see <see cref="DynamicWindModCommon.OnGetClimate"/>), humidity
/// therefore does not reduce the cooling effect, and wet players do not stay damp longer. Both effects need
/// the new patches in this class.
///
/// The compat runs on the server only. The modifiers of <c>EntityBehaviorBodyTemperature</c> tick on the
/// server, because entity and watched attribute state is server-authoritative. The class therefore reads
/// <see cref="DynamicWindRuntime.ServerField"/> and <see cref="DynamicWindRuntime.ServerConfig"/> directly.
/// It does not select a side as <see cref="WeatherCoupling"/> does.
///
/// <see cref="Config.DynamicWindConfig.HumidityBodyTempCompatEnabled"/> gates the whole compat. The compat
/// reaches into the private tick logic of another mod, and any update can change those internals. It must
/// therefore be easy to turn off. The caller checks the flag before <see cref="Apply"/>, so a world that
/// loads with the flag off never patches. The postfixes check it again on every call, together with
/// <see cref="Config.DynamicWindConfig.HumidityEnabled"/>.
///
/// A live config change therefore turns the compat off without a restart. To turn it on after a load with the flag
/// off, restart the game.
/// </summary>
internal static class ImmersiveBodyTemperatureCompat
{
    private static MagicNumbers.BodyTemperatureGroup BodyTemperatureTuning =>
        MagicNumbers.Current.Server.BodyTemperature;

    public const string ModId = "warmweathereffects";

    private const string ModifiersNamespace = "VS_ImmersiveBodyTemperature.Modifiers";

    #region Reflection setup

    // Apply finds these members once.
    // Both postfixes use them.
    private static PropertyInfo? entityGetter;       // TemperatureModifier.Entity (protected get).
    private static MethodInfo? temperatureSetter;     // TemperatureModifier.Temperature (protected set).
    private static PropertyInfo? wetnessProp;          // WetnessModifier.Wetness (private get and set).
    private static PropertyInfo? lastWetnessUpdateProp; // WetnessModifier.LastWetnessUpdateTotalHours (private).
    private static PropertyInfo? wetnessDrySpeedProp;  // ModConfigServer.Instance.WetnessDrySpeed (public).
    private static PropertyInfo? modConfigServerInstanceProp; // ModConfigServer.Instance (public static).

    public static void Apply(Harmony harmony, ILogger logger)
    {
        if (!PatchGuard.TryClaim(nameof(ImmersiveBodyTemperatureCompat), harmony.Id)) return;

        if (!TryFindMembers(out MethodInfo? humidityCalc, out MethodInfo? wetnessCalc))
        {
            PatchGuard.Unclaim(nameof(ImmersiveBodyTemperatureCompat), harmony.Id);
            logger.Warning("[dynamicwind] Immersive Body Temperature compat targets not found; skipping (mod may have "
                + "updated internals).");
            return;
        }

        try
        {
            harmony.Patch(humidityCalc!, postfix: new HarmonyMethod(typeof(ImmersiveBodyTemperatureCompat),
                nameof(HumidityPostfix)));
            harmony.Patch(wetnessCalc!,
                prefix: new HarmonyMethod(typeof(ImmersiveBodyTemperatureCompat), nameof(WetnessPrefix)),
                postfix: new HarmonyMethod(typeof(ImmersiveBodyTemperatureCompat), nameof(WetnessPostfix)));
            logger.Notification(
                "[dynamicwind] Immersive Body Temperature compat enabled "
            + "(humidity -> cooling effectiveness + wetness drying).");
        }
        catch (Exception e)
        {
            PatchGuard.Unclaim(nameof(ImmersiveBodyTemperatureCompat), harmony.Id);
            logger.Warning("[dynamicwind] Failed to patch Immersive Body Temperature; compat disabled: {0}", e);
        }
    }

    /// <summary>Finds each member that the compat uses. Returns false if one of them is missing.</summary>
    private static bool TryFindMembers(out MethodInfo? humidityCalc, out MethodInfo? wetnessCalc)
    {
        Type? temperature = AccessTools.TypeByName(ModifiersNamespace + ".TemperatureModifier");
        Type? humidity = AccessTools.TypeByName(ModifiersNamespace + ".HumidityModifier");
        Type? wetness = AccessTools.TypeByName(ModifiersNamespace + ".WetnessModifier");
        Type? config = AccessTools.TypeByName("VS_ImmersiveBodyTemperature.ModConfigServer");

        entityGetter = Property(temperature, "Entity");
        temperatureSetter = Property(temperature, "Temperature")?.GetSetMethod(nonPublic: true);
        humidityCalc = Method(humidity, "InternalCalculate");
        wetnessCalc = Method(wetness, "InternalCalculate");
        wetnessProp = Property(wetness, "Wetness");
        lastWetnessUpdateProp = Property(wetness, "LastWetnessUpdateTotalHours");
        modConfigServerInstanceProp = Property(config, "Instance");
        wetnessDrySpeedProp = Property(config, "WetnessDrySpeed");

        object?[] members =
        [
            entityGetter, temperatureSetter, humidityCalc, wetnessCalc, wetnessProp, lastWetnessUpdateProp,
            modConfigServerInstanceProp, wetnessDrySpeedProp
        ];
        return Array.TrueForAll(members, m => m != null);
    }

    private static PropertyInfo? Property(Type? type, string name) =>
        type == null ? null : AccessTools.Property(type, name);

    private static MethodInfo? Method(Type? type, string name) =>
        type == null ? null : AccessTools.Method(type, name);

    #endregion

    #region Humidity patch

    /// <summary>Returns the server field, or null if the compat is off in the live config.</summary>
    private static WindField? ActiveField()
    {
        DynamicWindConfig? cfg = DynamicWindRuntime.ServerConfig;
        if (cfg == null || !cfg.HumidityEnabled || !cfg.HumidityBodyTempCompatEnabled) return null;
        return DynamicWindRuntime.ServerField;
    }

    // ReSharper disable once InconsistentNaming
    private static void HumidityPostfix(object __instance)
    {
        WindField? field = ActiveField();
        if (field == null) return;

        var entity = entityGetter!.GetValue(__instance) as Entity;
        if (entity?.World == null) return;

        double totalHours = entity.World.Calendar.TotalHours;
        double humidity = field.HumidityAt(entity.Pos.X, entity.Pos.Z, totalHours);

        double warmth = entity.World.BlockAccessor
            .GetClimateAt(entity.Pos.AsBlockPos)?.Temperature ?? 20f;
        double warmFactor = (warmth - BodyTemperatureTuning.WarmThresholdC) / BodyTemperatureTuning.WarmFadeRangeC;
        if (warmFactor < 0) warmFactor = 0; else if (warmFactor > 1) warmFactor = 1;
        if (warmFactor <= 0) return;

        float discomfort = (float)(BodyTemperatureTuning.HumidityDiscomfortMax * humidity * warmFactor);
        temperatureSetter!.Invoke(__instance, [discomfort]);
    }

    #endregion

    #region Wetness patch

    // ReSharper disable twice InconsistentNaming
    private static void WetnessPrefix(object __instance, out (Entity? entity, double lastUpdateHours, float wetnessBefore) __state)
    {
        var entity = entityGetter!.GetValue(__instance) as Entity;
        double lastUpdate = (double)lastWetnessUpdateProp!.GetValue(__instance)!;
        float wetnessBefore = (float)wetnessProp!.GetValue(__instance)!;
        __state = (entity, lastUpdate, wetnessBefore);
    }

    // ReSharper disable twice InconsistentNaming
    private static void WetnessPostfix(object __instance, (Entity? entity, double lastUpdateHours, float wetnessBefore) __state)
    {
        WindField? field = ActiveField();
        if (field == null) return;

        Entity? entity = __state.entity;
        if (entity?.World == null) return;

        double nowHours = entity.World.Calendar.TotalHours;
        double hoursElapsed = nowHours - __state.lastUpdateHours;
        if (hoursElapsed <= 0) return;

        double humidity = field.HumidityAt(entity.Pos.X, entity.Pos.Z, nowHours);
        if (humidity <= 0) return;

        object modConfigServer = modConfigServerInstanceProp!.GetValue(null)!;
        double drySpeed = (float)wetnessDrySpeedProp!.GetValue(modConfigServer)!;

        double restore = BodyTemperatureTuning.HumidityWetnessDryingSuppression * humidity * hoursElapsed * drySpeed;
        if (restore <= 0) return;

        float wetnessAfter = (float)wetnessProp!.GetValue(__instance)!;
        // Restore no more than this tick dried, and clamp the result to the valid range [0, 1].
        float newWetness = (float)Math.Min(__state.wetnessBefore, wetnessAfter + restore);
        if (newWetness < 0f) newWetness = 0f; else if (newWetness > 1f) newWetness = 1f;
        wetnessProp.SetValue(__instance, newWetness);
    }

    #endregion
}
