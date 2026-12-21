// Shared wind math for the vane block entities: occlusion gate, target yaw and speed.

using System;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace DynamicWind.WindSystem;

/// <summary>
/// Shared occlusion, yaw and speed math for the wind vane block entities
/// (<see cref="Blocks.BlockEntityWeathervane"/>, <see cref="Blocks.BlockEntityRotorvane"/>). The cave gate,
/// the downwind yaw formula and the wind magnitude formula exist only in this class.
/// </summary>
internal static class VaneWind
{
    /// <summary>Applies the same cave gate as the windmill rotors (<c>BEBehaviorWindmillRotor.CheckWindSpeed</c>).
    /// A vane in a cave or in another place with no sky exposure gets no wind, unless the world config
    /// <c>undergroundWindmills</c> is on.</summary>
    public static bool IsOccluded(ICoreAPI api, BlockPos pos)
    {
        return api.World.BlockAccessor.GetLightLevel(pos, EnumLightLevelType.OnlySunLight) < 5
            && api.World.Config.GetString("undergroundWindmills", "false") != "true";
    }

    /// <summary>Returns the yaw in radians that points a vane downwind. Returns NaN if the wind is calm.</summary>
    public static float TargetYawFor(Vec3d wind)
    {
        if (wind.X * wind.X + wind.Z * wind.Z < 1e-8) return float.NaN; // The wind is calm.
        // The arrow points downwind, away from the source. The +pi/2 term corrects the rendered orientation
        // of the model arrow, so the arrow points along the true downwind bearing. An earlier -pi/2 term was
        // 90 deg off in the other direction and pointed the arrow into the wind.
        return (float)(Math.Atan2(wind.X, wind.Z) + Math.PI / 2.0);
    }

    /// <summary>Returns the true directional magnitude of the wind vector.</summary>
    public static double SpeedOf(Vec3d wind)
    {
        return Math.Sqrt(wind.X * wind.X + wind.Z * wind.Z);
    }
}
