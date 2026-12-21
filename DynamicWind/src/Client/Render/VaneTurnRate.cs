// Turn rate for the vane renderers. A vane turns slowly in light wind and quickly in strong wind.

using DynamicWind.Config;
using System;
using DynamicWind.Utils;
using Vintagestory.API.MathTools;

namespace DynamicWind.Client.Render;

/// <summary>
/// Sets the yaw easing rate of <see cref="WeathervaneRenderer"/> and <see cref="RotorvaneRenderer"/> from
/// the wind strength. A real vane is slow in a light breeze, because the force on the tail is too small to
/// overcome the friction of the pivot. In strong wind, the vane swings fast. One fixed rate for calm air
/// and for a gale is therefore not correct.
/// </summary>
internal static class VaneTurnRate
{
    // Rate coefficient in rad/s at near-calm wind.
    private static float MinRate => MagicNumbers.Current.Client.Vanes.TurnRateMin;
    // Rate coefficient in rad/s at full (100%) wind speed, the old fixed rate.
    private static float MaxRate => MagicNumbers.Current.Client.Vanes.TurnRateMax;

    public static float Compute(double windSpeed)
    {
        double frac = windSpeed / WindReference.Speed;
        if (frac < 0) frac = 0; else if (frac > 1) frac = 1;
        return MinRate + (MaxRate - MinRate) * (float)frac;
    }

    /// <summary>Eases <paramref name="currentYaw"/> toward <paramref name="targetYaw"/> at a rate that
    /// <paramref name="windSpeed"/> scales. A NaN target means that no target exists yet. The method then
    /// updates the shared turn squeak sound and returns the new eased yaw.</summary>
    public static float EaseYaw(float currentYaw, float targetYaw, double windSpeed, float dt, TurnSqueakSound squeak)
    {
        if (!float.IsNaN(targetYaw))
        {
            float delta = GameMath.AngleRadDistance(currentYaw, targetYaw);
            float rate = Compute(windSpeed);
            currentYaw += delta * Math.Min(1f, dt * rate); // The swing is smooth and faster in stronger wind.
        }
        squeak.Update(currentYaw, targetYaw);
        return currentYaw;
    }
}
