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
/// at this block (<see cref="IBlockAccessor.GetWindSpeedAt(Vec3d)"/>), the same value that the HUD and the
/// particles show. The postfix multiplies it by |cos theta| between the wind and the rotor axle
/// (<c>ownFacing</c>), rescaled onto [<c>WindmillMinEfficiency</c>, 1]. Parallel wind gives full
/// power, and perpendicular wind gives the minimum efficiency. The rescale is not a floor on the result.
/// Power still changes continuously at every angle.
///
/// The sign of the alignment sets the spin direction, and a reversal ramps through zero. The speed and the
/// alignment of each rotor ease toward the reading of each tick. See "Windmills" in CLAUDE.md for the reasons.
/// </summary>
internal static class WindmillDirectionality
{
    private static MagicNumbers.WindmillGroup WindmillTuning => MagicNumbers.Current.Server.Windmill;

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
    private static readonly ConditionalWeakTable<BEBehaviorMPRotor, StrongBox<bool>> REVERSED = new();
    // Eased wind speed and alignment for each rotor (see SmoothState).
    private static readonly ConditionalWeakTable<BEBehaviorWindmillRotor, SmoothState> SMOOTHING = new();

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
                logger.Warning("[dynamicwind] Windmill patch target not found; windmills keep vanilla behavior.");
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
            logger.Warning("[dynamicwind] Failed to patch windmill rotor; windmills keep vanilla behavior: {0}", e);
        }
    }

    #endregion

    #region Speed, alignment and reversal ramp

    // ReSharper disable once InconsistentNaming
    private static void CheckWindSpeedPostfix(BEBehaviorWindmillRotor __instance, float dt)
    {
        DynamicWindConfig? cfg = DynamicWindRuntime.ServerConfig;
        if (cfg == null || !cfg.WindmillDirectionality) return;
        if (fWindSpeed == null || fOwnFacing == null) return;

        if (fOwnFacing.GetValue(__instance) is not BlockFacing axle) return;
        BlockPos pos = __instance.Blockentity.Pos;
        ICoreAPI api = __instance.Blockentity.Api;

        // Align against the facing axis of the rotor. The spin direction flips in WantsReversal. The axis does
        // not rotate.
        double ax = axle.Normalf.X;
        double az = axle.Normalf.Z;
        double al = Math.Sqrt(ax * ax + az * az);
        if (al < 1e-6) return;

        WindReading reading = ReadWind(api, pos, ax, az, al);
        SmoothState state = SMOOTHING.GetValue(__instance, _ => new SmoothState());
        Ease(state, reading, dt);
        StepReversal(__instance, state, dt);

        // windSpeed stays the positive torque magnitude. The reversal flips the drive direction in GetTorque,
        // so the vanilla speed governor still caps the speed. A negated torque would not keep that cap. This
        // write replaces the vanilla windSpeed and does not scale it, because that value never agreed with the
        // field of this mod.
        fWindSpeed.SetValue(__instance, state.Len * OutputMagnitude(state.Dot) * state.Ramp);
    }

    /// <summary>The wind at a rotor in one tick. <c>Len</c> is the speed, <c>Dot</c> the signed alignment with the
    /// axle and <c>Cross</c> the side on which the wind passes.</summary>
    private readonly record struct WindReading(double Len, double Dot, double Cross);

    private static WindReading ReadWind(ICoreAPI api, BlockPos pos, double ax, double az, double al)
    {
        // The real hooked wind at this block, which already includes front excess, jetstream noise,
        // orographic slowdown and occlusion. It is not the raw, undirected vanilla noise (see the class
        // remarks). The windSpeed write below replaces the vanilla value, so it must also apply the vanilla
        // cave gate. An occluded rotor reads calm, and its eased speed decays to zero.
        Vec3d trueWind = VaneWind.IsOccluded(api, pos)
            ? new Vec3d()
            : api.World.BlockAccessor.GetWindSpeedAt(pos.ToVec3d());
        double len = Math.Sqrt(trueWind.X * trueWind.X + trueWind.Z * trueWind.Z);
        // The signed alignment (no Math.Abs). The sign selects the spin direction, and the magnitude is the
        // power.
        //
        // It stays 0 when calm. len is then also 0, so the eased speed decays toward 0 (see below).
        double dot = len > 1e-6 ? (trueWind.X * ax + trueWind.Z * az) / (len * al) : 0.0; // A value in [-1, 1].
        // The side on which the wind passes (+ is one side, - is the other). The code reads it only when the
        // rotor is almost edge-on, where the sign of `dot` has no information (see PerpendicularDeadBand).
        double cross = len > 1e-6 ? (ax * trueWind.Z - az * trueWind.X) / (len * al) : 0.0; // A value in [-1, 1].
        return new WindReading(len, dot, cross);
    }

    // Ease the speed and the alignment toward the raw reading of this tick. A real windmill does not follow
    // a gusty or shifting wind at once (see the class remarks). The first reading sets the values
    // directly, so the rotor does not ramp up from a false start value of 0.
    private static void Ease(SmoothState state, WindReading reading, float dt)
    {
        double ease = Math.Min(1.0, dt * WindmillTuning.SpeedEaseRatePerSecond);
        if (!state.Initialized)
        {
            state.Len = reading.Len;
            state.Dot = reading.Dot;
            state.Cross = reading.Cross;
            state.Initialized = true;
        }
        else
        {
            state.Len += (reading.Len - state.Len) * ease;
            state.Dot += (reading.Dot - state.Dot) * ease;
            state.Cross += (reading.Cross - state.Cross) * ease;
        }
    }

    // WindmillMinEfficiency is the efficiency of a rotor exactly perpendicular to the wind, so it rescales
    // the alignment curve. A clamp would flatten every angle below the minimum to one speed.
    private static double OutputMagnitude(double dot)
    {
        double aligned = Math.Min(1.0, Math.Abs(dot));
        double minEff = WindmillTuning.WindmillMinEfficiency;
        return minEff + (1.0 - minEff) * aligned;
    }

    // Find the direction that the rotor turns, from the eased readings. Normally the alignment sign
    // decides, flipped by 180 deg against the naive sign. Edge-on, that sign is numerical noise, and a
    // rotor square to the wind would chatter every tick. There, the side on which the wind passes decides.
    private static bool WantsReversal(SmoothState state) =>
        Math.Abs(state.Dot) >= WindmillTuning.PerpendicularDeadBand ? state.Dot > 0 : state.Cross > 0;

    // The patch publishes a reversal through MechanicalNetwork.DirectionHasReversed, as vanilla does. A torque
    // sign flip alone leaves a geared assembly stalled near zero. The flip waits until the output ramps down
    // through zero, so the assembly never snaps from full speed to full reverse.
    private static void StepReversal(BEBehaviorWindmillRotor rotor, SmoothState state, float dt)
    {
        bool desiredReversed = WantsReversal(state);
        StrongBox<bool> box = REVERSED.GetOrCreateValue(rotor);
        if (!state.HasDirection)
        {
            state.Reversed = desiredReversed;
            state.HasDirection = true;
            box.Value = desiredReversed;
        }
        else if (desiredReversed != state.Reversed)
        {
            state.Ramp -= dt * WindmillTuning.ReversalRampRatePerSecond;
            if (state.Ramp <= WindmillTuning.ReversalRampFloor)
            {
                state.Ramp = 0.0;
                state.Reversed = desiredReversed;
                box.Value = desiredReversed;
                MechanicalNetwork? net = rotor.Network;
                if (net != null) net.DirectionHasReversed = true;
            }
        }
        else if (state.Ramp < 1.0)
        {
            state.Ramp += dt * WindmillTuning.ReversalRampRatePerSecond;
        }
        state.Ramp = GameMath.Clamp(state.Ramp, 0.0, 1.0);
    }

    #endregion

    #region Torque direction flip

    // When the wind hits the back of the rotor, flip its network propagation direction for the duration of
    // GetTorque. That flips the `num` sign inside, so the rotor drives the network the other way. The vanilla
    // speed governor branch also applies in reverse and caps the speed. The finalizer restores it after the call.
    // ReSharper disable twice InconsistentNaming
    private static void GetTorquePrefix(BEBehaviorMPRotor __instance, out object? __state)
    {
        __state = null;
        if (fPropagationDir == null) return;
        if (REVERSED.TryGetValue(__instance, out StrongBox<bool>? box) && box.Value
            && fPropagationDir.GetValue(__instance) is BlockFacing dir)
        {
            __state = dir;
            fPropagationDir.SetValue(__instance, dir.Opposite);
        }
    }

    // ReSharper disable twice InconsistentNaming
    private static void GetTorqueFinalizer(BEBehaviorMPRotor __instance, object? __state)
    {
        if (__state is BlockFacing dir && fPropagationDir != null)
            fPropagationDir.SetValue(__instance, dir);
    }

    #endregion
}
