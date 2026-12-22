// Optional patch that adds a relative humidity line to the HUD Clock mod.

using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;

namespace DynamicWind.Client.Patches;

/// <summary>
/// Optional runtime patch for the third-party "HUD Clock" mod (modid <see cref="HudClockWindPatch.HudClockModId"/>).
/// It adds a separate "RH: NN%" line. It works next to <see cref="HudClockWindPatch"/>, which handles the wind. It
/// does not replace the "Rainfall" line of HUD Clock. That line shows precipitation, and this mod keeps humidity out
/// of it (see "Humidity" in CLAUDE.md).
///
/// A closed internal enum, <c>MainHudLineKey</c>, controls the lines of HUD Clock:
/// - <c>VisibleLineKeys()</c> is a yield iterator. It selects the visible keys.
/// - <c>GetLineText(key)</c> switches on the key to get the display text.
/// - <c>LineKeyToElementName(key)</c> makes a GUI element name from a key. It is a plain string concat, so
///   it is safe for any value.
/// The patch adds a synthetic key value (<see cref="SyntheticKeyValue"/>) that the enum does not declare.
/// It uses two postfixes:
///   1. <c>VisibleLineKeys()</c>. The postfix adds the synthetic key when the line is on. The real return
///      type (<c>IEnumerable&lt;MainHudLineKey&gt;</c>) uses an internal enum that this mod cannot
///      reference at compile time. The postfix parameter is therefore the non-generic
///      <see cref="IEnumerable"/>.
///
///      The postfix calls <c>Enumerable.Append&lt;T&gt;</c> through reflection. The runtime type of the result then
///      implements the generic interface that the caller expects. This is required, because the foreach of the caller
///      was compiled against that exact type.
///   2. <c>GetLineText(key)</c>. The <c>key</c> parameter is declared as <see cref="object"/>, and Harmony
///      boxes the inaccessible value type. The postfix returns the formatted text for the synthetic value.
///
/// <c>LineKeyToElementName</c> needs no patch. Its string concat already gives a stable, unique name for any integer
/// value, the synthetic value included.
///
/// This is the most fragile patch of the feature. It uses reflection to reach the iterator-driven layout
/// of HUD Clock, not only a text overwrite. It therefore follows the pattern of
/// <see cref="Compat.ImmersiveBodyTemperatureCompat"/>:
/// - <see cref="AccessTools"/> finds every target. If a target is missing, the patch logs a warning and
///   does nothing.
/// - Each call reads <see cref="Config.DynamicWindClientConfig.HumidityHudClockLineEnabled"/> live, so the
///   player can turn the line off without a restart.
///
/// Known limitation, not fixed here. <c>MainHudViewModel.IsEmpty</c> of HUD Clock decides if the whole clock HUD
/// closes. It checks only the fixed set of built-in "IsXVisible" flags and not the synthetic line. If a player turns
/// off every other HUD Clock line, the HUD stays closed, also with the humidity line on. That case needs every other
/// HUD Clock setting turned off, so it does not justify a patch into <c>IsEmpty</c>.
/// </summary>
internal static class HudClockHumidityPatch
{
    // This value is far outside the declared MainHudLineKey range of HUD Clock (10 members, 0-9).
    private const int SyntheticKeyValue = 9001;

    private static ICoreClientAPI capi = null!;
    private static Type lineKeyType = null!;
    private static MethodInfo appendMethod = null!;

    public static void Apply(Harmony harmony, ICoreClientAPI api, ILogger logger)
    {
        try
        {
            Type? vmType = AccessTools.TypeByName("HudClock.Presentation.MainHud.MainHudViewModel");
            Type? keyType = AccessTools.TypeByName("HudClock.Presentation.MainHud.MainHudLineKey");
            MethodInfo? visibleLineKeys = vmType == null ? null : AccessTools.Method(vmType, "VisibleLineKeys");
            MethodInfo? getLineText = (vmType == null || keyType == null) ? null : AccessTools.Method(vmType, "GetLineText", [keyType]);

            if (vmType == null || keyType == null || visibleLineKeys == null || getLineText == null)
            {
                logger.Warning("[dynamicwind] HUD Clock humidity-line patch target not found; skipping.");
                return;
            }

            capi = api;
            lineKeyType = keyType;
            appendMethod = typeof(Enumerable).GetMethod("Append")!.MakeGenericMethod(keyType);

            harmony.Patch(visibleLineKeys, postfix: new HarmonyMethod(typeof(HudClockHumidityPatch), nameof(VisibleLineKeysPostfix)));
            harmony.Patch(getLineText, postfix: new HarmonyMethod(typeof(HudClockHumidityPatch), nameof(GetLineTextPostfix)));

            logger.Notification("[dynamicwind] HUD Clock RH (humidity) line enabled.");
        }
        catch (Exception e)
        {
            logger.Warning("[dynamicwind] Failed to patch HUD Clock humidity line: {0}", e);
        }
    }

    private static bool Enabled => DynamicWindRuntime.ClientConfig?.HumidityHudClockLineEnabled ?? false;

    // ReSharper disable once InconsistentNaming
    private static void VisibleLineKeysPostfix(ref IEnumerable __result)
    {
        if (!Enabled) return;
        object syntheticKey = Enum.ToObject(lineKeyType, SyntheticKeyValue);
        __result = (IEnumerable)appendMethod.Invoke(null, [__result, syntheticKey])!;
    }

    // ReSharper disable once InconsistentNaming
    private static void GetLineTextPostfix(object? key, ref string? __result)
    {
        if (!Enabled || key == null || Convert.ToInt32(key) != SyntheticKeyValue) return;

        WindField? field = DynamicWindRuntime.ClientField;
        if (field == null) return;

        Entity? plr = capi.World.Player?.Entity;
        if (plr == null) { __result = null; return; }

        double totalHours = capi.World.Calendar.TotalHours;
        double humidity = field.HumidityAt(plr.Pos.X, plr.Pos.Z, totalHours);
        __result = Lang.Get("dynamicwind:hudclock-humidity-line", $"{humidity * 100:0}");
    }
}
