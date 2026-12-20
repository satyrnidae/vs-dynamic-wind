// Minimal stand-ins for the game API that the linked mod sources touch. Signatures mirror the real
// VintagestoryAPI types, so the linked files compile untouched.

using System;

namespace Vintagestory.API.MathTools
{
    /// <summary>Stub of the game's 2D double vector.</summary>
    public class Vec2d
    {
        public double X;
        public double Y;

        public Vec2d() { }
        public Vec2d(double x, double y) { X = x; Y = y; }

        public double Length() => Math.Sqrt(X * X + Y * Y);
    }

    /// <summary>Stub of the game's math helpers (only the members the linked code calls).</summary>
    public static class GameMath
    {
        public const float DEG2RAD = 0.017453292f;

        public static double Clamp(double value, double min, double max) => value < min ? min : (value > max ? max : value);
    }
}
