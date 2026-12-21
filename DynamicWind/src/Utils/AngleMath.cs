// Angle interpolation helpers.

using System;

namespace DynamicWind.Utils;

/// <summary>Holds angle interpolation helpers. The simulation and the map rendering both use them.</summary>
internal static class AngleMath
{
    /// <summary>Returns the shortest signed angular distance from <paramref name="from"/> to
    /// <paramref name="to"/>, in radians. The result wraps in the shorter direction.</summary>
    public static double AngleDiff(double from, double to) => Math.Atan2(Math.Sin(to - from), Math.Cos(to - from));

    /// <summary>Interpolates along the shortest path from <paramref name="from"/> toward
    /// <paramref name="to"/> by the fraction <paramref name="t"/>. The result wraps in the shorter direction.</summary>
    public static double AngleLerp(double from, double to, double t) => from + AngleDiff(from, to) * t;

    /// <summary>Float overload of <see cref="AngleLerp(double, double, double)"/>.</summary>
    public static float AngleLerp(float from, float to, float t)
        => (float)AngleLerp((double)from, to, t);
}
