// Eight-point compass names for a wind vector.

using System;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace DynamicWind.WindSystem;

/// <summary>
/// Shared 8-point cardinal names for a wind vector. <see cref="Client.Patches.HudClockWindPatch"/>, the
/// weathervane and the rotorvane use it, so all three agree on the bearing math and the localization. A
/// name tells where the wind blows from, by the meteorological convention. For example, a "southerly" wind
/// blows toward the north. The names come from the <c>direction-*</c> lang keys.
/// </summary>
internal static class WindCompass
{
    private static readonly string[] Dirs8Keys = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };

    /// <summary>Returns the localized wind name, for example "southerly", for the wind X/Z. The convention of
    /// this repo is +X = East and +Z = South. If the vector is negligible, the method returns the localized
    /// "calm" name.</summary>
    public static string GetName(double windX, double windZ)
    {
        if (windX * windX + windZ * windZ < 1e-8) return Lang.Get("dynamicwind:direction-calm");

        // atan2(Z,X) gives 0 = E, 90 = S, +/-180 = W and -90 = N, the bearing convention of this repo. The
        // compass bearing (0 = N, 90 = E) is this value + 90.
        double compassDeg = (Math.Atan2(windZ, windX) * GameMath.RAD2DEG + 90 + 360) % 360;
        int idx = (int)Math.Round(compassDeg / 45.0) % 8;
        return Lang.Get("dynamicwind:direction-" + Dirs8Keys[idx]);
    }
}
