// Client Harmony patch that draws rain clouds over map regions that the client did not load.

using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind.Client.Patches;

/// <summary>
/// Client postfix on <c>WeatherDataReaderBase.LoadLerp</c>. Both cloud renderers call that method for each cloud
/// tile. It thickens the clouds where rain falls, from the climate of the map region. It has no climate for a
/// region that the client did not load, so vanilla sets the rain overlay of the tile to 0 there. The patch sets
/// the overlay from the synced worldgen climate (<see cref="FarClimate"/>). The far clouds then match the
/// Doppler radar.
/// </summary>
internal static class FarCloudRainPatch
{
    public static void Apply(Harmony harmony, ILogger logger)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(typeof(WeatherDataReaderBase), "LoadLerp");
            if (target == null || AccessTools.Field(typeof(WeatherDataReaderBase), "api") == null
                || AccessTools.Field(typeof(WeatherDataReaderBase), "ws") == null)
            {
                logger.Warning("[dynamicwind] WeatherDataReaderBase.LoadLerp not found; far clouds show no rain.");
                return;
            }
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(FarCloudRainPatch), nameof(Postfix)));
        }
        catch (Exception e)
        {
            logger.Warning("[dynamicwind] Failed to patch WeatherDataReaderBase.LoadLerp; far clouds show no rain: {0}", e);
        }
    }

    // In singleplayer, the server readers also run this method. The side check skips them.
    // ReSharper disable thrice InconsistentNaming
    private static void Postfix(WeatherDataReaderBase __instance, ICoreAPI ___api, WeatherSystemBase ___ws,
        Vec3d pos, bool useArgValues, float lerpRainCloudOverlay)
    {
        if (___api.Side != EnumAppSide.Client) return;
        if (FarClimate.HasRegion(___api.World.BlockAccessor, pos.X, pos.Z)) return;

        // The caller passes a stored value on most updates and computes a new one only now and then.
        if (useArgValues)
        {
            __instance.lerpRainCloudOverlay = lerpRainCloudOverlay;
            return;
        }
        ClimateCondition? climate = FarClimate.WorldgenAt(___api.World, pos.X, pos.Y, pos.Z);
        if (climate == null) return;
        float cloudness = ___ws.GetRainCloudness(climate, pos.X, pos.Z, ___api.World.Calendar.TotalDays);
        __instance.lerpRainCloudOverlay = GameMath.Clamp(cloudness, 0f, 1f);
    }
}
