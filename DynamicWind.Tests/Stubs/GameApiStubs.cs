// Minimal replacements for the game API members that the linked mod sources use. The signatures match
// the real VintagestoryAPI types, so the linked files compile with no change.
// ReSharper disable all
using System;

namespace Vintagestory.API.MathTools
{
    /// <summary>Replaces the 2D double vector of the game.</summary>
    public class Vec2d
    {
        public double X;
        public double Y;

        public Vec2d() { }
        public Vec2d(double x, double y) { X = x; Y = y; }

        public double Length() => Math.Sqrt(X * X + Y * Y);
    }

    /// <summary>Replaces the math helpers of the game. It holds only the members that the linked code calls.</summary>
    public static class GameMath
    {
        public const float DEG2RAD = 0.017453292f;

        public static double Clamp(double value, double min, double max) => value < min ? min : (value > max ? max : value);
        public static float Clamp(float value, float min, float max) => value < min ? min : (value > max ? max : value);
        public static int Clamp(int value, int min, int max) => value < min ? min : (value > max ? max : value);
    }
}
