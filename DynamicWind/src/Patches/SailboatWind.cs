// Harmony patch that scales sailboat thrust by wind speed and by the angle between the wind and the sail.

using System;
using System.Reflection;
using DynamicWind.Config;
using DynamicWind.Entities;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind.Patches;

/// <summary>
/// Harmony patch making sailboats respond to wind direction and speed. Vanilla <see cref="EntityBoat"/>
/// SeatsToMotion adds a constant sail force regardless of wind. The postfix multiplies that vanilla
/// baseline by <c>1 + windBoost + angleBoost</c> - windBoost from local wind speed alone, angleBoost from
/// how the trimmed SAIL (see <see cref="EntityBehaviorSailTrim"/>) sits relative to the wind alone (not
/// boat travel direction), further blended toward <see cref="SailCrosswindEfficiency"/> near full-feather
/// trim (see <see cref="CrosswindBlendedAngleBoost"/>) - falling back to the older hull-heading-vs-wind
/// curve when <c>SailboatSailAngleEnabled</c> is off.
///
/// Patched on the base type (subclasses inherit); also patches an overriding EntityShipwrightBoat if that
/// mod is present. Applied on BOTH sides - EntityBoat runs SeatsToMotion from OnRenderFrame client-side
/// for prediction and from OnGameTick server-side, and the two must agree or the boat visibly rubber-bands.
/// </summary>
internal static partial class SailboatWind
{
    #region Constants

    // Former DynamicWindConfig tunables, now fixed constants (see DynamicWindConfig's class remarks).
    private const float SailboatTailwindMaxBoost = 0.5f;
    private const float SailboatHeadwindMaxPenalty = 0.1f;

    #endregion

    #region Harmony Patch Entry Point

    public static void Apply(Harmony harmony, ILogger logger)
    {
        // Both sides call Apply. In singleplayer they share one process, and a second postfix would square
        // the thrust factor. The postfix picks its side from the boat, so one attachment serves both.
        if (!PatchGuard.TryClaim(nameof(SailboatWind), harmony.Id)) return;
        try
        {
            MethodInfo baseTarget = AccessTools.Method(typeof(EntityBoat), "SeatsToMotion");
            if (baseTarget == null)
            {
                PatchGuard.Unclaim(nameof(SailboatWind), harmony.Id);
                logger.Warning("[dynamicwind] EntityBoat.SeatsToMotion not found; sailboats keep vanilla behaviour.");
                return;
            }
            var postfix = new HarmonyMethod(typeof(SailboatWind), nameof(Postfix));
            harmony.Patch(baseTarget, postfix: postfix);

            // Optional: a third-party boat that OVERRIDES SeatsToMotion needs its own patch.
            Type? shipwright = AccessTools.TypeByName("Vintagestory.GameContent.EntityShipwrightBoat");
            if (shipwright != null)
            {
                MethodInfo? swTarget = AccessTools.DeclaredMethod(shipwright, "SeatsToMotion");
                if (swTarget != null) harmony.Patch(swTarget, postfix: postfix);
            }
            logger.Notification("[dynamicwind] Sailboat wind response enabled.");
        }
        catch (Exception e)
        {
            PatchGuard.Unclaim(nameof(SailboatWind), harmony.Id);
            logger.Warning("[dynamicwind] Failed to patch sailboat motion; sailboats keep vanilla behaviour: {0}", e);
        }
    }

    private static void Postfix(EntityBoat __instance, ref Vec2d __result)
    {
        EnumAppSide side = __instance.World.Side;
        DynamicWindConfig? cfg = DynamicWindRuntime.ConfigFor(side);
        WindField? field = DynamicWindRuntime.FieldFor(side);
        if (cfg == null || field == null || !cfg.SailboatEnabled) return;

        // Alternate trim control (Ctrl+A/D repurposing the tiller's own turn keys) - checked regardless of
        // furl state, since trim works in all three sail positions.
        if (cfg.SailboatSailAngleEnabled) HandleCtrlTrim(__instance, ref __result);

        // Only when under sail.
        if (__instance.WatchedAttributes.GetInt("sailPosition", 0) <= 0) return;

        // Same wind sample as Evaluate, so the thrust, the billow and the sail graph always agree.
        if (!SampleWind(__instance, field, out double len, out double wx, out double wz)) return;

        // Travel direction = -viewVector (boat moves opposite its view vector for ForwardSpeed > 0). Still
        // needed as the reference frame the sail normal rotates away from, even though thrust no longer
        // depends on travel direction directly.
        Vec3f vv = __instance.Pos.GetViewVector();
        double tx = -vv.X;
        double tz = -vv.Z;
        double tl = Math.Sqrt(tx * tx + tz * tz);
        if (tl < 1e-6) return;
        tx /= tl;
        tz /= tl;

        // Dead calm is not automatically "no thrust": windBoost alone applies its -15% floor at 0 speed, so
        // a well-trimmed sail still creeps in dead calm rather than stopping outright.

        // Vanilla zeroes paddleForce whenever the sails are up, so with sailPosition > 0 the whole of
        // __result.X IS the sail term - scaling it outright is a complete substitution, not a nudge.
        __result.X *= cfg.SailboatSailAngleEnabled
            ? TrimmedFactor(__instance, tx, tz, wx, wz, len)
            : LegacyFactor(tx, tz, wx, wz);
    }

    #endregion

    #region Trim Control Input

    /// <summary>
    /// Trim control: holding Ctrl repurposes the tiller's own turn keys (A/D -> <c>EntityControls.Left
    /// /Right</c>) to swing the sail instead of the hull. Reads <c>EntityBehaviorSeatable.ControllingControls</c>
    /// - the same synced, server-authoritative control state vanilla's own SeatsToMotion already used just
    /// above to compute <paramref name="__result"/>'s turn term - rather than a dedicated hotkey/packet, so
    /// this needs no extra network traffic and works identically on both sides. Must run in the SAME
    /// postfix that produced the turn term: suppressing it and redirecting Left/Right to the sail have to
    /// happen together, or the hull would keep spinning under Ctrl while the sail also swings. This is the
    /// sole trim input path - an earlier bracket-key hotkey + packet path was removed once this was
    /// confirmed working.
    /// </summary>
    private static void HandleCtrlTrim(EntityBoat boat, ref Vec2d __result)
    {
        EntityBehaviorSeatable? seatable = boat.GetBehavior<EntityBehaviorSeatable>();
        EntityControls? controls = seatable?.ControllingControls;
        EntityBehaviorSailTrim? trim = boat.GetBehavior<EntityBehaviorSailTrim>();
        if (controls == null || trim == null) return;

        if (!controls.CtrlKey)
        {
            trim.SetTrimIntent(0);
            return;
        }

        __result.Y = 0; // suppress vanilla's own turn term while Ctrl repurposes A/D for trim
        sbyte dir = 0;
        if (controls.Left) dir--;
        if (controls.Right) dir++;
        trim.SetTrimIntent(dir);
    }

    #endregion

    #region Wind and Angle Boost Calculation

    /// <summary>
    /// Thrust multiplier on vanilla's constant sail force: <c>1 + windBoost + angleBoost</c>, the two terms
    /// entirely independent of each other and of boat travel direction.
    ///
    /// <c>windBoost</c> is linear in wind speed alone (<see cref="WindSpeedFraction"/>, unclamped above
    /// 100% so a storm keeps extrapolating the boost upward): -15% in dead calm, +25% at a "100%" reference
    /// wind, floored only at zero speed (can't blow negative).
    ///
    /// <c>angleBoost</c> is a function of <c>cosGamma</c> only. <c>cosGamma</c> is the alignment between the
    /// wind and the sail normal (<see cref="SailNormal"/>). It does not depend on the boat heading. The term
    /// is +25% at pure tailwind, -25% at pure headwind and 0% at pure crosswind. The crosswind-to-tailwind
    /// half is a plain ramp between those two anchors.
    ///
    /// The headwind-to-crosswind half is not a plain ramp. When the sail turns off dead headwind, trim earns
    /// a "tacking" bonus that peaks near +15%. The peak is well above both endpoints of that half. The bonus
    /// then falls back to 0% at crosswind. A parabola (<c>K*s*(1-s)</c>) gives this shape. It is zero at
    /// both ends for any <c>K</c>, so the -25% headwind floor and the 0% crosswind point stay exact for any
    /// peak value.
    ///
    /// Beyond <see cref="SailboatTackBoostAngleDeg"/> trim, the angle term itself is further blended toward
    /// <see cref="SailCrosswindEfficiency"/> - see <see cref="CrosswindBlendedAngleBoost"/>.
    /// </summary>
    private static double TrimmedFactor(EntityBoat boat, double tx, double tz, double wx, double wz, double windSpeed)
    {
        double trimAngleDeg = boat.GetBehavior<EntityBehaviorSailTrim>()?.CurrentAngleDeg ?? 0f;
        (double nx, double nz) = SailNormal(tx, tz, trimAngleDeg);
        double cosGamma = GameMath.Clamp(wx * nx + wz * nz, -1.0, 1.0);
        return FactorForCosGamma(cosGamma, windSpeed, trimAngleDeg);
    }

    #endregion

    #region Diagnostics Snapshot (Evaluate)

    /// <summary>Live snapshot of the sail-thrust model for a mounted boat. It is a general readout, not
    /// only a diagnostic. The trim graph (<c>.dwind sailgraph</c>) and
    /// <c>EntityBehaviorSailTrim.UpdateBillow</c> both read it as the single source of truth for how well the
    /// sail catches the wind. It uses the same wind sample and travel direction as <see cref="Postfix"/>, so
    /// callers always agree with what drives the boat.
    ///
    /// <c>WindMult</c> and <c>TrimMult</c> are the two raw terms (see <see cref="WindBoost"/> and
    /// <see cref="CrosswindBlendedAngleBoost"/>). They do not include the <c>1.0 +</c> baseline that
    /// <see cref="FactorForCosGamma"/> applies for actual thrust. <c>sailPosition</c> does not affect them.
    /// The vanilla base sail force already differs by sail position before this factor runs (see the
    /// remarks on <see cref="FactorForCosGamma"/>).</summary>
    internal readonly record struct SailState(bool Valid, double WindSpeed, double CosGamma, double WindMult, double TrimMult, int SailPosition, bool AngleModel)
    {
        public double CombinedMult => WindMult + TrimMult;
    }

    /// <summary>
    /// The wind sample that both <see cref="Postfix"/> and <see cref="Evaluate"/> use. The speed
    /// <paramref name="len"/> comes from <c>GetWindSpeedAt</c>: the full hook (vanilla noise, front excess,
    /// orography, occlusion), which can reach a real 0. The unit direction comes from
    /// <see cref="WindField.WindAt(double,double,double)"/>, whose magnitude never reaches 0. The trim
    /// bonus is a pure function of the wind-to-sail angle, and a direction taken from a near-zero speed
    /// vector rounds toward (0,0) and zeroes it. Returns false only if the field has no direction.
    /// </summary>
    private static bool SampleWind(EntityBoat boat, WindField field, out double len, out double wx, out double wz)
    {
        Vec3d pos = boat.Pos.XYZ;
        Vec3d w3 = boat.World.BlockAccessor.GetWindSpeedAt(pos);
        len = Math.Sqrt(w3.X * w3.X + w3.Z * w3.Z);

        Vec2d dir = field.WindAt(pos.X, pos.Z, boat.World.Calendar.TotalHours);
        double dirLen = dir.Length();
        if (dirLen < 1e-6) { wx = wz = 0; return false; }
        wx = dir.X / dirLen;
        wz = dir.Y / dirLen;
        return true;
    }

    internal static SailState Evaluate(EntityBoat boat)
    {
        EnumAppSide side = boat.World.Side;
        DynamicWindConfig? cfg = DynamicWindRuntime.ConfigFor(side);
        WindField? field = DynamicWindRuntime.FieldFor(side);
        if (cfg == null || field == null || !cfg.SailboatEnabled) return default;

        if (!SampleWind(boat, field, out double len, out double wx, out double wz)) return default;

        Vec3f vv = boat.Pos.GetViewVector();
        double tx = -vv.X;
        double tz = -vv.Z;
        double tl = Math.Sqrt(tx * tx + tz * tz);
        if (tl < 1e-6) return default;
        tx /= tl;
        tz /= tl;

        int sailPosition = boat.WatchedAttributes.GetInt("sailPosition", 0);

        if (!cfg.SailboatSailAngleEnabled)
        {
            return new SailState(true, len, tx * wx + tz * wz, 0, 0, sailPosition, false);
        }

        double trimAngleDeg = boat.GetBehavior<EntityBehaviorSailTrim>()?.CurrentAngleDeg ?? 0f;
        (double nx, double nz) = SailNormal(tx, tz, trimAngleDeg);
        double cosGamma = GameMath.Clamp(wx * nx + wz * nz, -1.0, 1.0);
        return new SailState(true, len, cosGamma, WindBoost(len), CrosswindBlendedAngleBoost(cosGamma, trimAngleDeg), sailPosition, true);
    }

    #endregion

    #region Shared Helpers

    /// <summary>Pre-trim behavior: thrust from hull heading vs wind alone. Kept for
    /// <c>SailboatSailAngleEnabled = false</c> so existing worlds can opt out of the new mechanic.</summary>
    private static double LegacyFactor(double tx, double tz, double wx, double wz)
    {
        double align = tx * wx + tz * wz; // [-1, 1]
        return 1.0 + (align >= 0
            ? SailboatTailwindMaxBoost * align
            : SailboatHeadwindMaxPenalty * align);
    }

    #endregion
}
