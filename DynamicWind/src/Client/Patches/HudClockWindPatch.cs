// Optional patch that makes the HUD Clock wind readout show the directional wind of this mod.

using System;
using System.Reflection;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind.Client.Patches;

/// <summary>
/// Optional runtime patch for the third-party "HUD Clock" mod (modid <see cref="HudClockModId"/>). The
/// wind readout of that mod calls <c>WeatherSystemBase.WeatherDataSlowAccess.GetWindSpeed(pos)</c>
/// directly. That call reads the raw vanilla scalar noise. It does not call
/// <see cref="IBlockAccessor.GetWindSpeedAt(BlockPos)"/>, the API that
/// <see cref="DynamicWindModCommon.OnGetWindSpeed"/> rewrites. The readout therefore disagreed with the
/// true wind field of this mod, with no warning, and showed no direction.
///
/// A postfix on <c>MainHudViewModel.Tick()</c> writes the correct directional magnitude into the private
/// <c>_windSpeed</c> field. A postfix on the <c>WindText</c> getter adds an 8-point cardinal name. It adds
/// the name after the text that the Percentage, Beaufort or Hidden setting of HUD Clock produces, so that
/// setting keeps its function. In Hidden mode, the getter returns null and the postfix adds nothing.
///
/// The patch finds all members through <see cref="AccessTools"/>. HUD Clock is not a compile-time
/// dependency and is not in <c>modinfo.json</c>. If a HUD Clock update renames or removes these members,
/// the patch logs a warning and does nothing.
/// </summary>
internal static class HudClockWindPatch
{
    public const string HudClockModId = "hudclockpatch";

    private static ICoreClientAPI capi = null!;
    private static FieldInfo windSpeedField = null!;
    private static FieldInfo posProviderField = null!;
    private static string? lastCardinal;

    public static void Apply(Harmony harmony, ICoreClientAPI api, ILogger logger)
    {
        try
        {
            Type? vmType = AccessTools.TypeByName("HudClock.Presentation.MainHud.MainHudViewModel");
            MethodInfo? tick = vmType == null ? null : AccessTools.Method(vmType, "Tick");
            MethodInfo? windTextGetter = vmType == null ? null : AccessTools.PropertyGetter(vmType, "WindText");
            FieldInfo? windSpeed = vmType == null ? null : AccessTools.Field(vmType, "_windSpeed");
            FieldInfo? posProvider = vmType == null ? null : AccessTools.Field(vmType, "_playerPosition");

            if (vmType == null || tick == null || windTextGetter == null || windSpeed == null || posProvider == null)
            {
                logger.Warning("[dynamicwind] HUD Clock patch target not found; its wind display keeps vanilla values.");
                return;
            }

            capi = api;
            windSpeedField = windSpeed;
            posProviderField = posProvider;

            harmony.Patch(tick, postfix: new HarmonyMethod(typeof(HudClockWindPatch), nameof(TickPostfix)));
            harmony.Patch(windTextGetter, postfix: new HarmonyMethod(typeof(HudClockWindPatch), nameof(WindTextPostfix)));

            logger.Notification("[dynamicwind] HUD Clock wind display patched to use the directional wind field.");
        }
        catch (Exception e)
        {
            logger.Warning("[dynamicwind] Failed to patch HUD Clock wind display: {0}", e);
        }
    }

    // ReSharper disable once InconsistentNaming
    private static void TickPostfix(object __instance)
    {
        BlockPos? pos = (posProviderField.GetValue(__instance) as Delegate)?.DynamicInvoke() as BlockPos;
        if (pos == null) return;

        // HUD Clock runs its first tick during world load. The vanilla wind handler throws a null reference
        // until the client weather system finishes the load. HUD Clock shows 0 until then, so keep its value.
        if (capi.ModLoader.GetModSystem<WeatherSystemBase>()?.WeatherDataSlowAccess == null) return;

        // The HUD Clock provider gives the foot position of the player. The occlusion checks (room and
        // skylight) must use the head position, because the head decides sky access. A player in a shallow
        // pit with the head above the edge must not read as occluded. The reverse case also applies.
        Entity? plr = capi.World.Player?.Entity;
        Vec3d queryPos = pos.ToVec3d();
        if (plr != null) queryPos.Y = plr.Pos.Y + plr.LocalEyePos.Y;

        Vec3d wind = capi.World.BlockAccessor.GetWindSpeedAt(queryPos);
        double mag = Math.Sqrt(wind.X * wind.X + wind.Z * wind.Z);
        windSpeedField.SetValue(__instance, mag);

        if (mag < 1e-6)
        {
            lastCardinal = null;
            return;
        }

        // The parentheses are the display style of this HUD. WindCompass gives only the plain localized name.
        lastCardinal = "(" + WindCompass.GetName(wind.X, wind.Z) + ")";
    }

    // ReSharper disable once InconsistentNaming
    private static void WindTextPostfix(ref string? __result)
    {
        if (__result == null || lastCardinal == null) return;
        __result = __result + " " + lastCardinal;
    }
}
