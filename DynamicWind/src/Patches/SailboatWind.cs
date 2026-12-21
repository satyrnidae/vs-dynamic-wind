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
/// Harmony patch that makes sailboats respond to wind direction and speed. The vanilla
/// <see cref="EntityBoat"/> SeatsToMotion adds a constant sail force, independent of the wind. The postfix
/// multiplies that vanilla baseline by <c>1 + windBoost + angleBoost</c>:
/// - windBoost comes from the local wind speed only.
/// - angleBoost comes only from the position of the trimmed sail relative to the wind (see
///   <see cref="EntityBehaviorSailTrim"/>), not from the travel direction of the boat. Near full feather,
///   it blends toward <see cref="SailCrosswindEfficiency"/> (see <see cref="CrosswindBlendedAngleBoost"/>).
/// If <c>SailboatSailAngleEnabled</c> is off, the postfix uses the older curve of hull heading against wind.
///
/// The patch goes on the base type, and subclasses inherit it. If the EntityShipwrightBoat mod is present and
/// overrides the method, the patch also goes on that override. Both sides apply it. EntityBoat runs
/// SeatsToMotion from OnRenderFrame on the client for prediction and from OnGameTick on the server. The two
/// must agree. Otherwise the boat visibly rubber-bands.
/// </summary>
internal static partial class SailboatWind
{
    #region Constants

    // These were DynamicWindConfig settings. They now come from magicnumbers.json (see MagicNumbers).
    private static float SailboatTailwindMaxBoost => MagicNumbers.Current.Shared.Sailboat.LegacyTailwindMaxBoost;
    private static float SailboatHeadwindMaxPenalty => MagicNumbers.Current.Shared.Sailboat.LegacyHeadwindMaxPenalty;

    #endregion

    #region Harmony Patch Entry Point

    public static void Apply(Harmony harmony, ILogger logger)
    {
        // Both sides call Apply. In singleplayer, they share one process, and a second postfix would square the
        // thrust factor. The postfix selects its side from the boat, so one attachment serves both sides.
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

            // Optional. A third-party boat that overrides SeatsToMotion needs its own patch.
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

        // Alternate trim control (Ctrl+A/D on the turn keys of the tiller). The check runs in every furl state,
        // because trim works in all three sail positions.
        if (cfg.SailboatSailAngleEnabled) HandleCtrlTrim(__instance, ref __result);

        // Continue only when the boat is under sail.
        if (__instance.WatchedAttributes.GetInt("sailPosition", 0) <= 0) return;

        // Use the same wind sample as Evaluate, so the thrust, the billow and the sail graph always agree.
        if (!SampleWind(__instance, field, out double len, out double wx, out double wz)) return;

        // The travel direction is -viewVector, because the boat moves opposite to its view vector for
        // ForwardSpeed > 0. The sail normal rotates away from this reference frame. The frame is still
        // necessary, although the thrust no longer depends directly on the travel direction.
        Vec3f vv = __instance.Pos.GetViewVector();
        double tx = -vv.X;
        double tz = -vv.Z;
        double tl = Math.Sqrt(tx * tx + tz * tz);
        if (tl < 1e-6) return;
        tx /= tl;
        tz /= tl;

        // Dead calm does not automatically mean no thrust. windBoost alone applies its -15% floor at speed 0,
        // so a well-trimmed sail still moves slowly in dead calm and does not stop.

        // Vanilla sets paddleForce to zero whenever the sails are up. With sailPosition > 0, all of __result.X
        // is therefore the sail term. A direct scale of it fully replaces the sail force.
        __result.X *= cfg.SailboatSailAngleEnabled
            ? TrimmedFactor(__instance, tx, tz, wx, wz, len)
            : LegacyFactor(tx, tz, wx, wz);
    }

    #endregion

    #region Trim Control Input

    /// <summary>
    /// Trim control. While the player holds Ctrl, the turn keys of the tiller (A/D, which map to
    /// <c>EntityControls.Left/Right</c>) swing the sail and not the hull. The method reads
    /// <c>EntityBehaviorSeatable.ControllingControls</c>. That is the synced, server-authoritative control
    /// state that the vanilla SeatsToMotion just used for the turn term of <paramref name="__result"/>. The
    /// method uses no separate hotkey or packet, so it needs no extra network traffic and works the same on
    /// both sides. It must run in the same postfix that produced the turn term. The suppression of the turn
    /// term and the redirect of Left/Right to the sail must happen together. Otherwise the hull keeps turning
    /// under Ctrl while the sail also swings. This is the only trim input path. An earlier path with bracket
    /// keys and a packet was removed after this path worked.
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

        __result.Y = 0; // Suppress the vanilla turn term while Ctrl sends A/D to the trim.
        sbyte dir = 0;
        if (controls.Left) dir--;
        if (controls.Right) dir++;
        trim.SetTrimIntent(dir);
    }

    #endregion

    #region Wind and Angle Boost Calculation

    /// <summary>
    /// Returns the thrust multiplier for the constant vanilla sail force: <c>1 + windBoost + angleBoost</c>.
    /// The two terms are independent of each other and of the travel direction of the boat.
    ///
    /// <c>windBoost</c> is linear in the wind speed only (<see cref="WindSpeedFraction"/>). It has no clamp
    /// above 100%, so a storm keeps raising the boost. It is -15% in dead calm and +25% at the "100%"
    /// reference wind. Its only floor is at speed 0, because wind speed cannot be negative.
    ///
    /// <c>angleBoost</c> is a function of <c>cosGamma</c> only. <c>cosGamma</c> is the alignment between the
    /// wind and the sail normal (<see cref="SailNormal"/>). It does not depend on the boat heading. The term
    /// is +25% at pure tailwind, -25% at pure headwind and 0% at pure crosswind. The half from crosswind to
    /// tailwind is a plain ramp between those two points.
    ///
    /// The half from headwind to crosswind is not a plain ramp. When the sail turns off dead headwind, trim
    /// earns a "tacking" bonus that peaks near +15%. The peak is well above both endpoints of that half. The
    /// bonus then falls back to 0% at crosswind. A parabola (<c>K*s*(1-s)</c>) gives this shape. It is zero
    /// at both ends for any <c>K</c>, so the -25% headwind floor and the 0% crosswind point stay exact for
    /// any peak value.
    ///
    /// Past a trim of <see cref="SailboatTackBoostAngleDeg"/>, the angle term also blends toward
    /// <see cref="SailCrosswindEfficiency"/> (see <see cref="CrosswindBlendedAngleBoost"/>).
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

    /// <summary>Returns a live snapshot of the sail thrust model for a boat with a pilot. It is a general
    /// readout, not only a diagnostic. The trim graph (<c>.dwind sailgraph</c>) and
    /// <c>EntityBehaviorSailTrim.UpdateBillow</c> both read it as the single source for how well the sail
    /// catches the wind. It uses the same wind sample and travel direction as <see cref="Postfix"/>, so the
    /// callers always agree with the force that drives the boat.
    ///
    /// <c>WindMult</c> and <c>TrimMult</c> are the two raw terms (see <see cref="WindBoost"/> and
    /// <see cref="CrosswindBlendedAngleBoost"/>). They do not include the <c>1.0 +</c> baseline that
    /// <see cref="FactorForCosGamma"/> applies for the real thrust. <c>sailPosition</c> does not affect them.
    /// The vanilla base sail force already differs by sail position before this factor runs (see the
    /// remarks of <see cref="FactorForCosGamma"/>).</summary>
    internal readonly record struct SailState(bool Valid, double WindSpeed, double CosGamma, double WindMult, double TrimMult, int SailPosition, bool AngleModel)
    {
        public double CombinedMult => WindMult + TrimMult;
    }

    /// <summary>
    /// Returns the wind sample that <see cref="Postfix"/> and <see cref="Evaluate"/> both use.
    /// - The speed <paramref name="len"/> comes from <c>GetWindSpeedAt</c>, the full hook with vanilla noise,
    ///   front excess, orography and occlusion. It can reach a real 0.
    /// - The unit direction comes from <see cref="WindField.WindAt(double,double,double)"/>, whose magnitude
    ///   never reaches 0.
    /// The trim bonus is a pure function of the angle between the wind and the sail. A direction from a speed
    /// vector near zero rounds toward (0,0) and sets the bonus to zero. The method returns false only if the
    /// field has no direction.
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

    /// <summary>Returns the thrust from the hull heading against the wind only, as before trim existed. The
    /// method stays for <c>SailboatSailAngleEnabled = false</c>, so existing worlds can turn off the new
    /// mechanic.</summary>
    private static double LegacyFactor(double tx, double tz, double wx, double wz)
    {
        double align = tx * wx + tz * wz; // A value in [-1, 1].
        return 1.0 + (align >= 0
            ? SailboatTailwindMaxBoost * align
            : SailboatHeadwindMaxPenalty * align);
    }

    #endregion
}
