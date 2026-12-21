// Sail thrust math with no game types, so that the test project can compile it.

using DynamicWind.Config;
using System;
using DynamicWind.Utils;
using Vintagestory.API.MathTools;

namespace DynamicWind.Patches;

/// <summary>Pure sail thrust math with no game dependency. It is separate from <see cref="SailboatWind"/>
/// so that the unit test project can compile it without game DLLs.</summary>
internal static partial class SailboatWind
{
    #region Constants

    // Wind speed term: windBoost = f*Slope - Base, with f = windSpeed/WindReference.Speed. f has no clamp
    // above 1, so a storm keeps raising the boost. f has a floor of 0.
    internal static float SailboatWindBoostSlope => MagicNumbers.Current.Shared.Sailboat.WindBoostSlope;
    internal static float SailboatWindBoostBase => MagicNumbers.Current.Shared.Sailboat.WindBoostBase;

    // Sail angle term: +SailboatAngleBoostMax at pure tailwind, -SailboatAngleBoostMax at pure headwind and
    // 0 at pure crosswind. The half from headwind to crosswind also overshoots to a "tacking" peak through
    // SailboatTackBonusCoefficient (see AngleBoost below). A turn away from dead headwind rewards the trim
    // before the boost returns to 0 at crosswind. A real helmsman gains ground upwind in the same way.
    internal static float SailboatAngleBoostMax => MagicNumbers.Current.Shared.Sailboat.AngleBoostMax;
    internal static float SailboatTackBonusCoefficient => MagicNumbers.Current.Shared.Sailboat.TackBonusCoefficient;

    internal static float SailCrosswindEfficiency => MagicNumbers.Current.Shared.Sailboat.CrosswindEfficiency;
    // The trim angle where the crosswind falloff starts.
    internal static float SailboatTackBoostAngleDeg => MagicNumbers.Current.Shared.Sailboat.TackBoostAngleDeg;

    #endregion

    #region Wind and Angle Boost Calculation

    /// <summary>
    /// Returns the full thrust curve of a trimmed sail as a pure function of <c>cosGamma</c> and wind speed.
    /// <c>cosGamma</c> is the alignment between the wind and the sail (see <see cref="SailNormal"/>). The
    /// function is separate from <see cref="TrimmedFactor"/>. The live diagnostics graph
    /// (<see cref="Evaluate"/>, <c>Client/Gui/GuiDialogSailGraph</c>) can then plot the exact function that
    /// drives thrust. A hand-copied duplicate could drift out of sync with no warning.
    ///
    /// The function does not scale by <c>sailPosition</c>. The vanilla base sail force
    /// (`EntityBoat.SeatsToMotion`, before this postfix runs) already differs between half and full sail.
    /// It is linear in `sailPosition` (`num4 * dt * sailPosition * 1.5f`), so half sail gets 1x and full sail
    /// gets 2x. The `__result.X` that <see cref="Postfix"/> receives therefore already holds that difference.
    /// An earlier version also scaled this factor by `sailPosition / 2.0`. That applied the halving twice, so
    /// half sail gave about a quarter of the full-sail thrust and not the intended half. Without that term,
    /// the factor scales the correct vanilla baseline equally at every sail position. A furled sail
    /// (<c>sailPosition == 0</c>) is a pure on/off gate. The caller handles it, because
    /// <see cref="Postfix"/> returns before it calls this function.
    ///
    /// The function takes <c>trimAngleDeg</c>, so its angle term can go through
    /// <see cref="CrosswindBlendedAngleBoost"/> and not through the raw <see cref="AngleBoost"/> curve.
    /// </summary>
    internal static double FactorForCosGamma(double cosGamma, double windSpeed, double trimAngleDeg) =>
        1.0 + WindBoost(windSpeed) + CrosswindBlendedAngleBoost(cosGamma, trimAngleDeg);

    /// <summary>Returns the wind speed term alone (see the remarks of <see cref="TrimmedFactor"/>). It does
    /// not depend on <c>cosGamma</c>. On the diagnostics graph, it is a flat line that moves only when the
    /// wind speed changes. A bug in this term is therefore easy to tell apart from a bug in the angle term.</summary>
    internal static double WindBoost(double windSpeed) =>
        WindSpeedFraction(windSpeed) * SailboatWindBoostSlope - SailboatWindBoostBase;

    /// <summary>Returns the sail angle term alone (see the remarks of <see cref="TrimmedFactor"/>). It does
    /// not depend on wind speed. On the diagnostics graph, it is the fixed curve shape (tailwind ramp,
    /// headwind floor, tacking bump) at every wind strength.</summary>
    internal static double AngleBoost(double cosGamma)
    {
        if (cosGamma >= 0) return SailboatAngleBoostMax * cosGamma;
        double s = -cosGamma; // 0 at crosswind, 1 at dead headwind.
        return -SailboatAngleBoostMax * s + SailboatTackBonusCoefficient * s * (1.0 - s);
    }

    /// <summary>Returns the angle term that the thrust uses. It starts from the raw cosGamma curve of
    /// <see cref="AngleBoost"/>. As |trimAngleDeg| moves from <see cref="SailboatTackBoostAngleDeg"/> to full
    /// feather (90 deg, the geometric trim maximum), it blends toward <see cref="SailCrosswindEfficiency"/>.
    /// Below <see cref="SailboatTackBoostAngleDeg"/>, the method returns AngleBoost with no change. Above it,
    /// the blend follows a square root.</summary>
    internal static double CrosswindBlendedAngleBoost(double cosGamma, double trimAngleDeg)
    {
        double raw = AngleBoost(cosGamma);
        double mag = Math.Abs(trimAngleDeg);
        if (mag <= SailboatTackBoostAngleDeg) return raw;
        double t = Math.Sqrt((mag - SailboatTackBoostAngleDeg) / (90.0 - SailboatTackBoostAngleDeg));
        return raw + t * (SailCrosswindEfficiency - raw);
    }

    #endregion

    #region Shared Helpers

    /// <summary>Returns the sail normal, which is the forward axis of the hull rotated about Y by the trim
    /// angle. Zero trim points the sail dead ahead. The sign convention matches
    /// <see cref="EntityBehaviorSailTrim.CurrentAngleDeg"/> (+ is trimmed to starboard). Each caller reads
    /// <c>CurrentAngleDeg</c> itself, because it also needs the raw angle for
    /// <see cref="CrosswindBlendedAngleBoost"/>. For an unpatched or third-party boat whose sail cannot swing,
    /// the caller uses 0.</summary>
    internal static (double nx, double nz) SailNormal(double tx, double tz, double trimAngleDeg)
    {
        double angle = trimAngleDeg * GameMath.DEG2RAD;
        double cos = Math.Cos(angle);
        double sin = Math.Sin(angle);
        return (tx * cos - tz * sin, tx * sin + tz * cos);
    }

    /// <summary>Returns the wind speed fraction for the windBoost term of the thrust model, with no upper
    /// clamp. Above 1.0, it keeps rising, so the wind of a storm keeps raising thrust and does not stop at the
    /// "100%" reference speed. The floor is 0, because wind speed cannot be negative.</summary>
    internal static double WindSpeedFraction(double windSpeed)
    {
        return Math.Max(0.0, windSpeed / WindReference.Speed);
    }

    #endregion
}
