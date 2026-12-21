// Helpers for 2D vectors in the horizontal X/Z plane.

using System;

namespace DynamicWind.Utils;

/// <summary>Holds 2D vector helpers for the horizontal X/Z plane. The simulation and the front tracing use
/// them.</summary>
internal static class Vec2Math
{
    /// <summary>Normalizes (x, z) in place. If the length is below <paramref name="minLength"/>, the method
    /// sets both values to 0, because the vector is too near zero to normalize safely.</summary>
    public static bool TryNormalize(ref double x, ref double z, double minLength = 1e-6)
    {
        double len = Math.Sqrt(x * x + z * z);
        if (len < minLength) { x = 0; z = 0; return false; }
        x /= len;
        z /= len;
        return true;
    }
}
