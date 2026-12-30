// Client Harmony patch that moves the clouds with the rain pattern.

using System;
using System.Collections.Generic;
using System.Reflection;
using DynamicWind.Config;
using DynamicWind.Utils;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace DynamicWind.Client.Patches;

/// <summary>
/// Client Harmony patch that moves the clouds at the velocity of the rain pattern.
///
/// Two vanilla classes hold almost the same copy of the drift logic:
/// - <see cref="CloudRenderer"/>, active at the cloud quality setting "simple".
/// - <c>FluffyClouds.CloudRendererMap</c>, active at "volumetric".
/// The <c>cloudRenderMode</c> setting of the player selects one at runtime. The mod must patch both.
/// Otherwise the clouds keep the vanilla drift under one of the two settings, with no warning.
///
/// Each class eases its cloud speed vector toward a constant eastward target. The target is
/// <c>targetCloudSpeedX</c> (random 0..5) plus <c>3 x windSpeed</c>. Both terms are always positive, so
/// vanilla clouds drift only toward +X. The postfix writes a vector from the directional wind field into
/// the live speed and into the easing targets. The easing then converges to the real bearing.
///
/// The velocity is <see cref="WindField.CloudDriftVelX"/> and <see cref="WindField.CloudDriftVelZ"/>, the same
/// values that move the precipitation noise (<see cref="DynamicWind.Patches.WeatherCoupling"/>). The clouds and
/// the rain therefore move together. The velocity is global. It does not use the local circulation of a
/// pressure cell, and it does not change when the player goes indoors.
///
/// Each class has its own guard. If a type, method or field is missing, the patch logs the problem and skips that
/// class. A game version that renames a renderer can cause this. The other class still gets the patch.
/// </summary>
internal static class CloudRendererPatch
{
    private readonly record struct FieldSet(FieldInfo SpeedX, FieldInfo SpeedZ, FieldInfo? TargetX, FieldInfo? TargetZ);

    private static ICoreClientAPI capi = null!;
    private static readonly Dictionary<Type, FieldSet> FIELDS_BY_TYPE = new();

    public static void Apply(Harmony harmony, ICoreClientAPI api, ILogger logger)
    {
        capi = api;
        ApplyTo(harmony, typeof(CloudRenderer), logger);
        ApplyTo(harmony, typeof(FluffyClouds.CloudRendererMap), logger);
    }

    private static void ApplyTo(Harmony harmony, Type rendererType, ILogger logger)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(rendererType, "CloudTick");
            FieldInfo? speedX = AccessTools.Field(rendererType, "cloudSpeedX");
            FieldInfo? speedZ = AccessTools.Field(rendererType, "cloudSpeedZ");
            FieldInfo? targetX = AccessTools.Field(rendererType, "targetCloudSpeedX");
            FieldInfo? targetZ = AccessTools.Field(rendererType, "targetCloudSpeedZ");
            if (target == null || speedX == null || speedZ == null)
            {
                logger.Warning("[dynamicwind] Cloud renderer patch target not found on {0}; clouds keep vanilla drift.", rendererType.FullName);
                return;
            }
            FIELDS_BY_TYPE[rendererType] = new FieldSet(speedX, speedZ, targetX, targetZ);
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(CloudRendererPatch), nameof(Postfix)));
        }
        catch (Exception e)
        {
            logger.Warning("[dynamicwind] Failed to patch {0}; clouds keep vanilla drift: {1}", rendererType.FullName, e);
        }
    }

    // ReSharper disable once InconsistentNaming
    private static void Postfix(object __instance)
    {
        DynamicWindClientConfig? cfg = DynamicWindRuntime.ClientConfig;
        WindField? field = DynamicWindRuntime.ClientField;
        if (cfg == null || field == null || !cfg.CloudsFollowWind) return;
        if (!FIELDS_BY_TYPE.TryGetValue(__instance.GetType(), out FieldSet fields)) return;

        IClientWorldAccessor? world = capi.World;
        if (world == null) return;

        // No drift means that no server snapshot arrived yet. Vanilla then keeps control.
        if (field is { CloudDriftVelX: 0, CloudDriftVelZ: 0 }) return;

        // Set the live speed for this frame and the easing targets. The vanilla easing on each tick then does not
        // pull the clouds back east.
        double mul = world.Calendar.CalendarSpeedMul;
        float sx = (float)CloudMotion.RendererSpeed(field.CloudDriftVelX, mul);
        float sz = (float)CloudMotion.RendererSpeed(field.CloudDriftVelZ, mul);
        fields.SpeedX.SetValue(__instance, sx);
        fields.SpeedZ.SetValue(__instance, sz);
        fields.TargetX?.SetValue(__instance, sx);
        fields.TargetZ?.SetValue(__instance, sz);
    }
}
