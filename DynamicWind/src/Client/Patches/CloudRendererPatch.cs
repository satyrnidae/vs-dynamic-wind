// Client Harmony patch that turns the cloud drift to the wind bearing.

using System;
using System.Collections.Generic;
using System.Reflection;
using DynamicWind.Config;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind.Client.Patches;

/// <summary>
/// Client Harmony patch that makes clouds drift along the true wind direction.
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
/// The magnitude scales with the wind strength, so strong flow gives faster clouds. If the wind reverses
/// in a pressure system, the clouds also reverse. The old code projected the eased magnitude, which held
/// the eastward bias. That magnitude fell to about 0 at a reversal, and the clouds stopped.
///
/// The vector comes from <see cref="WindField.WindAt(double,double,double)"/>, not from
/// <c>GetWindSpeedAt</c>. Clouds follow the synoptic flow aloft. The surface hook applies occlusion at the
/// position of the player, so the clouds would stop each time the player goes indoors. The hook also
/// applies orography and the vanilla gusts.
///
/// Each class has its own guard. If a type, method or field is missing, for example after a game version
/// renames a renderer, the patch logs the problem and skips that class. The other class still gets the patch.
/// </summary>
internal static class CloudRendererPatch
{
    // Cloud speed units per unit of wind field magnitude. The base jetstream (|w| of about 1) gives a
    // moderate drift, near the vanilla average. Strong flow near a low gives a faster drift.
    private static float CloudSpeedScale => MagicNumbers.Current.Client.Clouds.CloudSpeedScale;

    private readonly record struct FieldSet(FieldInfo SpeedX, FieldInfo SpeedZ, FieldInfo? TargetX, FieldInfo? TargetZ);

    private static ICoreClientAPI capi = null!;
    private static readonly Dictionary<Type, FieldSet> FieldsByType = new();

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
            FieldsByType[rendererType] = new FieldSet(speedX, speedZ, targetX, targetZ);
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(CloudRendererPatch), nameof(Postfix)));
        }
        catch (Exception e)
        {
            logger.Warning("[dynamicwind] Failed to patch {0}; clouds keep vanilla drift: {1}", rendererType.FullName, e);
        }
    }

    private static void Postfix(object __instance)
    {
        DynamicWindClientConfig? cfg = DynamicWindRuntime.ClientConfig;
        WindField? field = DynamicWindRuntime.ClientField;
        if (cfg == null || field == null || !cfg.CloudsFollowWind) return;
        if (!FieldsByType.TryGetValue(__instance.GetType(), out FieldSet fields)) return;

        IClientWorldAccessor? world = capi.World;
        var plr = world?.Player?.Entity;
        if (world == null || plr == null) return;

        Vec2d w = field.WindAt(plr.Pos.X, plr.Pos.Z, world.Calendar.TotalHours);
        if (w.Length() < 1e-6) return;

        // Set the cloud speed directly from the wind vector, with a magnitude proportional to the wind
        // strength. Set the live speed for this frame and the easing targets. The vanilla easing on each
        // tick then converges toward the wind direction and does not pull the clouds back east. The clouds
        // can then turn, and can reverse when the circulation of a pressure system overrides the jetstream.
        float sx = CloudSpeedScale * (float)w.X;
        float sz = CloudSpeedScale * (float)w.Y;
        fields.SpeedX.SetValue(__instance, sx);
        fields.SpeedZ.SetValue(__instance, sz);
        fields.TargetX?.SetValue(__instance, sx);
        fields.TargetZ?.SetValue(__instance, sz);
    }
}
