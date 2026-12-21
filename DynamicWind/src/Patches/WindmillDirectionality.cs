// Server Harmony patches that make windmill power and spin direction follow the wind direction.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using DynamicWind.Config;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent.Mechanics;

namespace DynamicWind.Patches;

/// <summary>
/// Server Harmony patch that gives windmills a directional response.
///
/// The vanilla <see cref="BEBehaviorWindmillRotor"/>.CheckWindSpeed sets its scalar <c>windSpeed</c> from
/// <c>WeatherSystemBase.WeatherDataSlowAccess.GetWindSpeed(pos)</c>. That value is the raw, undirected
/// vanilla noise that <see cref="Client.Patches.HudClockWindPatch"/> also works around. It has no link to the
/// wind field of this mod (front excess, jetstream noise, orographic slowdown, occlusion).
///
/// The postfix replaces that value and does not scale it. The new value is the magnitude of the hooked wind
/// at this block (<see cref="IBlockAccessor.GetWindSpeedAt"/>), the same value that the HUD and the
/// particles show. The postfix multiplies it by |cos theta| between the wind and the rotor axle
/// (<c>ownFacing</c>), rescaled onto [<see cref="WindmillMinEfficiency"/>, 1]. Parallel wind gives full
/// power, and perpendicular wind gives the minimum efficiency. The rescale is not a floor on the result.
/// Power still changes continuously at every angle.
///
/// The postfix also records the sign of the alignment. If the wind comes from behind the rotor
/// (cos theta &lt; 0), the mill turns backwards. Exactly edge-on, that sign is numerical noise. There, the
/// side on which the wind passes sets the direction (<see cref="PerpendicularDeadBand"/>).
///
/// A real windmill has rotational inertia, so its sails do not follow a gusty or shifting wind at once.
/// The patch eases the speed and the alignment of each rotor (<see cref="SmoothState"/>) toward the raw
/// reading of each tick (<see cref="SpeedEaseRatePerSecond"/>). It uses the vanilla tick <c>dt</c>, because
/// CheckWindSpeed already runs on a 1 s <c>RegisterGameTickListener</c>. The eased alignment also decides
/// reversal. A shifting wind therefore slows the mill through a stall and then speeds it up the other way.
/// The direction does not flip at the same instant as the raw wind.
///
/// The engine cannot reverse from a negative windSpeed. <see cref="BEBehaviorMPRotor"/>.GetTorque applies
/// <c>Max(0, ...)</c>, and a negative target only stalls. The patch therefore keeps windSpeed as the
/// positive torque magnitude. For a wind-reversed rotor, a GetTorque prefix flips the
/// <c>propagationDir</c> of the rotor, and a finalizer restores it. This drives the mechanical network the
/// other way and keeps the vanilla speed governor active in reverse.
/// </summary>
internal static class WindmillDirectionality
{
    #region Constants

    // Windmills have real rotational inertia. The rotor eases toward the raw wind reading of each tick and
    // does not snap to it (see the class remarks).
    private static double SpeedEaseRatePerSecond => MagicNumbers.Current.Server.Windmill.SpeedEaseRatePerSecond;

    // Edge-on dead band. Exactly perpendicular, the alignment cosine is 0. Its sign selects the spin
    // direction, but there it is pure numerical noise. A rotor square to the wind would therefore chatter
    // between forward and reverse from rounding alone. Inside this band, the side on which the wind passes
    // (the cross product) sets the direction. Wind from the left of the rotor turns it counter-clockwise,
    // and wind from the right turns it clockwise. Outside the band, the alignment sign decides as before,
    // so head-on and rear wind behave the same as before.
    private static double PerpendicularDeadBand => MagicNumbers.Current.Server.Windmill.PerpendicularDeadBand;

    // A reversal first ramps the output of the rotor down through zero. Only then does the patch publish the
    // network flip, and the output ramps back up to the target. Sails have rotational inertia and cannot
    // reverse at once. A flip at full power would snap a geared assembly from +x to -x speed in one tick.
    private static double ReversalRampRatePerSecond => MagicNumbers.Current.Server.Windmill.ReversalRampRatePerSecond;
    // A |ramp| below this value counts as "through zero".
    private static double ReversalRampFloor => MagicNumbers.Current.Server.Windmill.ReversalRampFloor;

    // This was a DynamicWindConfig setting. It now comes from magicnumbers.json (see MagicNumbers).
    private static float WindmillMinEfficiency => MagicNumbers.Current.Server.Windmill.WindmillMinEfficiency;

    #endregion

    #region State

    private sealed class SmoothState
    {
        public double Len;
        public double Dot;
        /// <summary>The eased side of the wind (cross product). It decides the direction when the rotor is
        /// edge-on.</summary>
        public double Cross;
        public bool Initialized;
        /// <summary>The output scale in [0,1]. It goes to 0 while a reversal is pending and back to 1 after the
        /// reversal.</summary>
        public double Ramp = 1.0;
        /// <summary>The spin direction that the patch published to the network. It flips only when
        /// <see cref="Ramp"/> reaches 0.</summary>
        public bool Reversed;
        public bool HasDirection;
    }

    private static FieldInfo? fWindSpeed;
    private static FieldInfo? fOwnFacing;
    private static FieldInfo? fPropagationDir;
    // Flag for each rotor that the wind hits its back. The patches share it.
    private static readonly ConditionalWeakTable<BEBehaviorMPRotor, StrongBox<bool>> reversed = new();
    // Eased wind speed and alignment for each rotor (see SmoothState).
    private static readonly ConditionalWeakTable<BEBehaviorWindmillRotor, SmoothState> smoothing = new();

    #endregion

    #region Patch entry point

    public static void Apply(Harmony harmony, ILogger logger)
    {
        try
        {
            MethodInfo checkWind = AccessTools.Method(typeof(BEBehaviorWindmillRotor), "CheckWindSpeed");
            MethodInfo getTorque = AccessTools.Method(typeof(BEBehaviorMPRotor), "GetTorque");
            fWindSpeed = AccessTools.Field(typeof(BEBehaviorWindmillRotor), "windSpeed");
            fOwnFacing = AccessTools.Field(typeof(BEBehaviorMPRotor), "ownFacing");
            fPropagationDir = AccessTools.Field(typeof(BEBehaviorMPBase), "propagationDir");
            if (checkWind == null || getTorque == null || fWindSpeed == null || fOwnFacing == null || fPropagationDir == null)
            {
                logger.Warning("[dynamicwind] Windmill patch target not found; windmills keep vanilla behaviour.");
                return;
            }
            harmony.Patch(checkWind, postfix: new HarmonyMethod(typeof(WindmillDirectionality), nameof(CheckWindSpeedPostfix)));
            harmony.Patch(getTorque,
                prefix: new HarmonyMethod(typeof(WindmillDirectionality), nameof(GetTorquePrefix)),
                // A finalizer and not a postfix. It must restore propagationDir also if GetTorque throws.
                // Otherwise the rotor stays wind-reversed permanently.
                finalizer: new HarmonyMethod(typeof(WindmillDirectionality), nameof(GetTorqueFinalizer)));
            logger.Notification("[dynamicwind] Windmill directionality enabled.");
        }
        catch (Exception e)
        {
            logger.Warning("[dynamicwind] Failed to patch windmill rotor; windmills keep vanilla behaviour: {0}", e);
        }
    }

    #endregion

    #region Speed, alignment and reversal ramp

    private static void CheckWindSpeedPostfix(BEBehaviorWindmillRotor __instance, float dt)
    {
        DynamicWindConfig? cfg = DynamicWindRuntime.ServerConfig;
        if (cfg == null || !cfg.WindmillDirectionality) return;
        if (fWindSpeed == null || fOwnFacing == null) return;

        if (fOwnFacing.GetValue(__instance) is not BlockFacing axle) return;
        BlockPos pos = __instance.Blockentity.Pos;
        ICoreAPI api = __instance.Blockentity.Api;

        // Align against the facing axis of the rotor. An earlier report of "E/W and N/S reversed" was an
        // inversion of the spin direction (a 180 deg flip), not a 90 deg axis swap. The code therefore keeps
        // ownFacing and flips the sign below. It does not rotate the axis.
        double ax = axle.Normalf.X;
        double az = axle.Normalf.Z;
        double al = Math.Sqrt(ax * ax + az * az);
        if (al < 1e-6) return;

        // The real hooked wind at this block, which already includes front excess, jetstream noise,
        // orographic slowdown and occlusion. It is not the raw, undirected vanilla noise (see the class
        // remarks). The windSpeed write below replaces the vanilla value, so it must also apply the vanilla
        // cave gate. An occluded rotor reads calm, and its eased speed decays to zero.
        Vec3d trueWind = VaneWind.IsOccluded(api, pos)
            ? new Vec3d()
            : api.World.BlockAccessor.GetWindSpeedAt(pos.ToVec3d());
        double len = Math.Sqrt(trueWind.X * trueWind.X + trueWind.Z * trueWind.Z);
        // The signed alignment (no Math.Abs). The sign selects the spin direction, and the magnitude is the
        // power. It stays 0 when calm. len is then also 0, so the eased speed decays toward 0 (see below).
        double dot = len > 1e-6 ? (trueWind.X * ax + trueWind.Z * az) / (len * al) : 0.0; // A value in [-1, 1].
        // The side on which the wind passes (+ is one side, - is the other). The code reads it only when the
        // rotor is almost edge-on, where the sign of `dot` has no information (see PerpendicularDeadBand).
        double cross = len > 1e-6 ? (ax * trueWind.Z - az * trueWind.X) / (len * al) : 0.0; // A value in [-1, 1].

        // Ease the speed and the alignment toward the raw reading of this tick. A real windmill does not follow
        // a gusty or shifting wind at once (see the class remarks). The first reading sets the values
        // directly, so the rotor does not ramp up from a false start value of 0.
        SmoothState state = smoothing.GetValue(__instance, _ => new SmoothState());
        double ease = Math.Min(1.0, dt * SpeedEaseRatePerSecond);
        if (!state.Initialized) { state.Len = len; state.Dot = dot; state.Cross = cross; state.Initialized = true; }
        else
        {
            state.Len += (len - state.Len) * ease;
            state.Dot += (dot - state.Dot) * ease;
            state.Cross += (cross - state.Cross) * ease;
        }

        // WindmillMinEfficiency is the efficiency of a rotor exactly perpendicular to the wind, so it rescales
        // the alignment curve. An |alignment| of 0 gives MinEfficiency, and 1 (head-on) gives full power. A
        // clamp (max(|dot|, min)) would flatten the whole band below MinEfficiency to one constant. Every
        // rotor from perpendicular to half-aligned would then turn at the same speed. The clamp would also
        // hold the full MinEfficiency power up to the crossing, so the mill would snap into reverse. The
        // eased alignment below makes it slow down through a stall.
        double aligned = Math.Min(1.0, Math.Abs(state.Dot));
        double minEff = WindmillMinEfficiency;
        double mag = minEff + (1.0 - minEff) * aligned;

        // Find the direction that the rotor turns, from the eased readings. Normally the alignment sign
        // decides, flipped by 180 deg against the naive sign. Edge-on, that sign is numerical noise, and a
        // rotor square to the wind would chatter every tick. There, the side on which the wind passes decides.
        bool desiredReversed = Math.Abs(state.Dot) >= PerpendicularDeadBand
            ? state.Dot > 0
            : state.Cross > 0;

        // The patch publishes a reversal to the network as vanilla does. MechanicalNetwork.DirectionHasReversed
        // flips the speed sign of the network once, at the next network update. A flip of the torque sign of the
        // rotor alone (the GetTorque prefix below) is not enough. The speed integrator of the engine clamps
        // |speed| >= 1e-6 and keeps its sign in the braking branch. It flips the sign only when
        // |torque - resistance| is very small. A lone windmill with low resistance coasts through zero and
        // reverses. A geared assembly never reaches that branch and stalls near 0 permanently. A large gear is
        // an example, because its big gearedRatio raises networkResistance. A flip of the network speed
        // together with the torque sign keeps the rotor in the driving state and not the braking state. The
        // assembly then spins up the other way.
        //
        // The flip waits until the output of the rotor ramps down through zero. The output then accelerates
        // back to the target in the other direction. An immediate flip would snap the assembly from full speed
        // to full reverse in one tick. At perpendicular, the magnitude is WindmillMinEfficiency and not zero,
        // so the eased alignment alone never brings the output through zero.
        StrongBox<bool> box = reversed.GetOrCreateValue(__instance);
        if (!state.HasDirection)
        {
            state.Reversed = desiredReversed;
            state.HasDirection = true;
            box.Value = desiredReversed;
        }
        else if (desiredReversed != state.Reversed)
        {
            state.Ramp -= dt * ReversalRampRatePerSecond;
            if (state.Ramp <= ReversalRampFloor)
            {
                state.Ramp = 0.0;
                state.Reversed = desiredReversed;
                box.Value = desiredReversed;
                MechanicalNetwork? net = __instance.Network;
                if (net != null) net.DirectionHasReversed = true;
            }
        }
        else if (state.Ramp < 1.0)
        {
            state.Ramp += dt * ReversalRampRatePerSecond;
        }
        state.Ramp = GameMath.Clamp(state.Ramp, 0.0, 1.0);

        // windSpeed stays the positive torque magnitude. The reversal flips the drive direction in GetTorque,
        // so the vanilla speed governor still caps the speed. A negated torque would not keep that cap. This
        // write replaces the vanilla windSpeed and does not scale it, because that value never agreed with the
        // field of this mod.
        fWindSpeed.SetValue(__instance, state.Len * mag * state.Ramp);
    }

    #endregion

    #region Torque direction flip

    // When the wind hits the back of the rotor, flip its network propagation direction for the duration of
    // GetTorque. That flips the `num` sign inside, so the rotor drives the network the other way. The vanilla
    // speed governor branch also applies in reverse and caps the speed. The finalizer restores it after the call.
    private static void GetTorquePrefix(BEBehaviorMPRotor __instance, out object? __state)
    {
        __state = null;
        if (fPropagationDir == null) return;
        if (reversed.TryGetValue(__instance, out StrongBox<bool>? box) && box.Value
            && fPropagationDir.GetValue(__instance) is BlockFacing dir)
        {
            __state = dir;
            fPropagationDir.SetValue(__instance, dir.Opposite);
        }
    }

    private static void GetTorqueFinalizer(BEBehaviorMPRotor __instance, object? __state)
    {
        if (__state is BlockFacing dir && fPropagationDir != null)
            fPropagationDir.SetValue(__instance, dir);
    }

    #endregion
}
