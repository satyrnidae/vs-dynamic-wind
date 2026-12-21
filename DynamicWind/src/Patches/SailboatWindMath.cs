// Sail thrust math with no game types, so that the test project can compile it.

using System;
using DynamicWind.Utils;
using Vintagestory.API.MathTools;

namespace DynamicWind.Patches;

/// <summary>Pure, game-free sail-thrust math. Split out of <see cref="SailboatWind"/> so the unit-test
/// project can compile it without game DLLs.</summary>
internal static partial class SailboatWind
{
    #region Constants

    // Wind-speed term: windBoost = f*Slope - Base, f = windSpeed/WindReference.Speed (unclamped
    // above 1 - a storm keeps extrapolating the boost upward, only floored at f=0).
    internal const float SailboatWindBoostSlope = 0.4f;
    internal const float SailboatWindBoostBase = 0.15f;

    // Sail-angle term: +SailboatAngleBoostMax at pure tailwind, -SailboatAngleBoostMax at pure headwind,
    // 0 at pure crosswind. The headwind->crosswind half additionally overshoots to a "tacking" peak via
    // SailboatTackBonusCoefficient (see AngleBoost below) - swiveling off dead headwind rewards trim before
    // the boost settles back to 0 at crosswind, matching how a helmsman actually recovers ground upwind.
    internal const float SailboatAngleBoostMax = 0.25f;
    internal const float SailboatTackBonusCoefficient = 1.05f;

    internal const float SailCrosswindEfficiency = 0f;
    internal const float SailboatTackBoostAngleDeg = 45f; // where the crosswind falloff begins

    #endregion

    #region Wind and Angle Boost Calculation

    /// <summary>
    /// The whole trimmed-sail thrust curve as a pure function of <c>cosGamma</c> (wind-to-sail alignment,
    /// see <see cref="SailNormal"/>) and wind speed, factored out of <see cref="TrimmedFactor"/> so the
    /// live diagnostics graph (<see cref="Evaluate"/>, <c>Client/Gui/GuiDialogSailGraph</c>) plots the
    /// EXACT function driving thrust rather than a hand-copied duplicate that could silently drift out of
    /// sync with it.
    ///
    /// Deliberately does NOT scale by <c>sailPosition</c> - vanilla's OWN base sail-force term
    /// (`EntityBoat.SeatsToMotion`, before this postfix ever runs) already differs between half and full
    /// sail: it's linear in `sailPosition` (`num4 * dt * sailPosition * 1.5f` - half gets 1x, full gets
    /// 2x), so `__result.X` going into <see cref="Postfix"/> already carries that distinction. An earlier
    /// version of this factor ALSO scaled by `sailPosition / 2.0` on top of that - double-applying the
    /// halving, so half sail ended up delivering roughly a QUARTER of full sail's thrust instead of
    /// vanilla's own intended half. Removing it lets this factor scale vanilla's already-correct baseline
    /// uniformly, regardless of sail position. <c>sailPosition == 0</c> (furled) is a pure on/off gate
    /// handled entirely by the caller (<see cref="Postfix"/> returns before reaching here at all) - not a
    /// scaling case this function needs to represent.
    ///
    /// Takes <c>trimAngleDeg</c> so its angle term can route through <see cref="CrosswindBlendedAngleBoost"/>
    /// rather than the raw <see cref="AngleBoost"/> curve directly.
    /// </summary>
    internal static double FactorForCosGamma(double cosGamma, double windSpeed, double trimAngleDeg) =>
        1.0 + WindBoost(windSpeed) + CrosswindBlendedAngleBoost(cosGamma, trimAngleDeg);

    /// <summary>Wind-speed term alone (see <see cref="TrimmedFactor"/>'s remarks) - independent of
    /// <c>cosGamma</c>, so on the diagnostics graph this plots as a flat line that only moves up/down as
    /// wind speed changes, letting a bug in this term (vs. the angle term below) be told apart at a
    /// glance.</summary>
    internal static double WindBoost(double windSpeed) =>
        WindSpeedFraction(windSpeed) * SailboatWindBoostSlope - SailboatWindBoostBase;

    /// <summary>Sail-angle term alone (see <see cref="TrimmedFactor"/>'s remarks) - independent of wind
    /// speed, so on the diagnostics graph this is the fixed curve shape (tailwind ramp, headwind floor,
    /// tacking bump) regardless of how hard the wind is blowing.</summary>
    internal static double AngleBoost(double cosGamma)
    {
        if (cosGamma >= 0) return SailboatAngleBoostMax * cosGamma;
        double s = -cosGamma; // 0 at crosswind, 1 at dead headwind
        return -SailboatAngleBoostMax * s + SailboatTackBonusCoefficient * s * (1.0 - s);
    }

    /// <summary>The angle term actually used for thrust - <see cref="AngleBoost"/>'s raw cosGamma curve,
    /// blended toward <see cref="SailCrosswindEfficiency"/> as |trimAngleDeg| moves from
    /// <see cref="SailboatTackBoostAngleDeg"/> out to full feather (90 deg, the geometric trim maximum).
    /// Below <see cref="SailboatTackBoostAngleDeg"/> this returns AngleBoost unmodified; square-root blend
    /// above it.</summary>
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

    /// <summary>Sail normal = hull forward axis rotated by the given trim angle about Y. Zero trim points
    /// the sail dead ahead; the sign convention matches <see cref="EntityBehaviorSailTrim.CurrentAngleDeg"/>
    /// (+ = trimmed to starboard). Callers fetch <c>CurrentAngleDeg</c> themselves (falling back to 0 for an
    /// unpatched or third-party boat whose sail cannot swing) since they also need the raw angle for
    /// <see cref="CrosswindBlendedAngleBoost"/>.</summary>
    internal static (double nx, double nz) SailNormal(double tx, double tz, double trimAngleDeg)
    {
        double angle = trimAngleDeg * GameMath.DEG2RAD;
        double cos = Math.Cos(angle);
        double sin = Math.Sin(angle);
        return (tx * cos - tz * sin, tx * sin + tz * cos);
    }

    /// <summary>Unclamped wind-speed fraction for the thrust model's windBoost term - keeps extrapolating
    /// above 1.0 so a storm's wind keeps boosting thrust rather than plateauing at the "100%" reference
    /// speed. Floored at 0 (wind speed can't be negative).</summary>
    internal static double WindSpeedFraction(double windSpeed)
    {
        return Math.Max(0.0, windSpeed / WindReference.Speed);
    }

    #endregion
}
