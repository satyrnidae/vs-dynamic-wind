// Server pressure simulation. It spawns, moves, evolves and expires the pressure cells on its own thread.

using System;
using System.Collections.Generic;
using System.Threading;
using DynamicWind.Config;
using DynamicWind.Network;
using DynamicWind.PressureSystem;
using DynamicWind.Utils;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;

namespace DynamicWind.WindSystem;

/// <summary>
/// Server-authoritative pressure system simulation. It spawns low and high cells far upwind of a random player and
/// advects them on the local wind. It also expires old cells and saves the set with the world. It writes directly
/// into the shared <see cref="WindField"/> that the hook reads.
///
/// It runs on its own dedicated thread (see <see cref="Start"/>/<see cref="Stop"/>), not on the main server
/// tick. The per-cell math (advection, the O(n^2) neighbor search of occlusion, the climate samples of the
/// weather feedback) is the largest cost of this mod. It has no reason to compete with the main tick for CPU
/// time. The world queries here (Calendar, GetClimateAt through ThermalCache, the terrain sampler) already
/// run off the main thread elsewhere in this mod. See the thread-safety note of ThermalCache. Item physics
/// already queries the wind, and so these same lookups, from other threads.
///
/// One part is not safe. That is an enumeration of <c>IWorldAccessor.AllOnlinePlayers</c>/<c>NearestPlayer</c>
/// while players join or leave on the main thread. The main thread therefore copies the player positions once
/// per tick (see <see cref="CapturePlayerSnapshot"/>) into an immutable array. The sim thread reads that
/// array without a lock.
/// </summary>
public class WindFieldSimulation(ICoreServerAPI sapi, WindField field, DynamicWindConfig config)
{
    private static MagicNumbers.CellsGroup CellsTuning => MagicNumbers.Current.Server.Cells;
    private static MagicNumbers.FrontsGroup FrontsTuning => MagicNumbers.Current.Server.Fronts;
    private static MagicNumbers.SpawnGroup SpawnTuning => MagicNumbers.Current.Server.Spawn;

    private const string SaveKey = "dynamicwind:state";

    #region Advection / orientation constants

    // Air mass movement bias. The AirMassTemp of a cell rotates its target advection bearing toward the pole
    // (warm) or the equator (cold). WindField.SeasonalBiasZ tilts the base jetstream angle in the same way.
    // "Poleward" and "equatorward" therefore stay relative to the local flow. They are not a flat push along the Z
    // axis. See AirMassBiasedAngle.
    // About 25 deg at |AirMassTemp| = 1.
    private static double AirMassTempMoveBiasMaxAngle => CellsTuning.AirMassTempMoveBiasMaxAngleDeg * Math.PI / 180.0;

    #endregion

    #region Spawn placement constants

    // The scatter (+/-) around the pure upwind bearing.
    private static double SpawnAngleSpreadRad => SpawnTuning.SpawnAngleSpreadDeg * Math.PI / 180.0;

    // Every mobile cell comes from the jetstream spawner below. TerrainThermal spawns nothing. It is a
    // temperature field that drives the sea breeze in WindField.WindAt.

    #endregion

    // The tick interval of the dedicated sim thread. It is the same as that of the old main-thread listener.
    private const int SimIntervalMs = 2000;

    private readonly Random rand = new();

    private double lastGameHours;
    private bool initialized;
    private bool loadedPendingReanchor;
    private int dirty;
    private void MarkDirty() => Volatile.Write(ref dirty, 1);

    /// <summary>Returns the dirty flag and clears it in one atomic step. Only the broadcast path calls it.
    /// A send to one player or a save must not clear the flag. Otherwise other clients miss the change.
    ///
    /// Only a discrete change sets the flag. Such a change is a spawn, an expiry, an occlusion or a re-anchor after a
    /// load. Slow continuous changes wait for the heartbeat broadcast, and clients extrapolate until then.</summary>
    public bool TakeDirty() => Interlocked.Exchange(ref dirty, 0) != 0;

    // An immutable snapshot of the X/Z positions of online players. The main thread refreshes it once per tick
    // (see CapturePlayerSnapshot), and the sim thread reads it without a lock. The swap of the array reference
    // is the only publication necessary, because nothing changes the array after it is built.
    private volatile PlayerPos[] playerSnapshot = [];

    private readonly struct PlayerPos(double x, double z)
    {
        public readonly double X = x, Z = z;
    }

    // If nobody is online, nothing exists to spawn near or to despawn against. This happens, for example,
    // between the first CapturePlayerSnapshot call and the first player join, or on an empty dedicated server.
    // Spawn and despawn then stop at once and do not run checks for each cell or attempt that always fail.
    private bool HasPlayers => playerSnapshot.Length > 0;

    private Thread? simThread;
    private volatile bool running;
    // Stop sets this event, so the loop wakes at once and does not finish its sleep interval.
    private readonly ManualResetEventSlim stopSignal = new(false);

    #region Thread lifecycle

    /// <summary>Main thread only. Refreshes the player position snapshot that the sim thread reads. Call it once
    /// per main server tick.</summary>
    public void CapturePlayerSnapshot()
    {
        var list = new List<PlayerPos>();
        foreach (IPlayer plr in sapi.World.AllOnlinePlayers)
        {
            Entity e = plr.Entity;
            if (e != null) list.Add(new PlayerPos(e.Pos.X, e.Pos.Z));
        }
        playerSnapshot = [.. list];
    }

    /// <summary>Starts the dedicated sim thread. Call it once, after the first <see cref="CapturePlayerSnapshot"/>
    /// and <see cref="Load"/>. Otherwise its first tick runs against an empty player snapshot or a cell list
    /// that is not restored yet.</summary>
    public void Start()
    {
        if (simThread != null) return;
        running = true;
        stopSignal.Reset();
        simThread = TyronThreadPool.CreateDedicatedThread(SimLoop, "dynamicwind-sim");
        simThread.Start();
    }

    public void Stop()
    {
        running = false;
        stopSignal.Set();
        simThread?.Join(SimIntervalMs * 2);
        simThread = null;
    }

    // A tick that fails repeatedly logs its full exception once. It then logs one line per this many failures.
    private const int RepeatedFailureLogInterval = 150; // 150 x SimIntervalMs = 5 real minutes.

    private void SimLoop()
    {
        int failures = 0;
        while (running)
        {
            try
            {
                OnTick();
                if (failures > 0)
                {
                    sapi.Logger.Notification("[dynamicwind] Sim tick recovered after {0} failed ticks.", failures);
                    failures = 0;
                }
            }
            catch (Exception e)
            {
                failures++;
                if (failures == 1)
                    sapi.Logger.Error("[dynamicwind] Sim tick threw, skipping this tick: {0}", e);
                else if (failures % RepeatedFailureLogInterval == 0)
                    sapi.Logger.Error("[dynamicwind] Sim tick still failing ({0} ticks in a row): {1}", failures, e.Message);
            }
            stopSignal.Wait(SimIntervalMs);
        }
    }

    #endregion

    #region Tick loop

    public void OnTick()
    {
        double now = sapi.World.Calendar.TotalHours;
        UpdateSeasonalBias();
        if (loadedPendingReanchor)
        {
            // The cells came from disk just now. The saved anchor, and also the calendar at load time, can lag
            // the clock of the first live tick. An anchor at that old time would make this tick advect and
            // disperse every cell by a huge dt. The cells would move thousands of blocks, the radii would grow
            // to the cap and the strengths would hit the clamp. That is the "completely different systems on
            // reload" symptom.
            //
            // The code therefore re-anchors to the authoritative current time. The cells keep their saved positions
            // as current positions, because nothing simulates while the world is unloaded. The drift integral has its
            // own clock, so it needs the same fix. At the saved timestamp, CloudDriftAt would extrapolate across the
            // whole offline gap. The precipitation texture would then jump thousands of blocks on the first frame
            // after a load. Snapshot reads both values under the lock on the main thread, so the code writes them
            // under the lock too.
            ReAnchor(now);
            lastGameHours = now;
            initialized = true;
            loadedPendingReanchor = false;
            MarkDirty();
            return;
        }
        if (!initialized)
        {
            lastGameHours = now;
            ReAnchor(now);
            initialized = true;
            MarkDirty();
            return;
        }

        double dGameHours = now - lastGameHours;
        lastGameHours = now;
        if (dGameHours < 0) dGameHours = 0; // A guard against a calendar reset.

        if (!HasPlayers)
        {
            // Pause the sim when nobody is online, as the world tick itself pauses. No advection, occlusion,
            // weather feedback, spawn or despawn happens. The anchor still moves, so the old gap does not
            // accumulate. Without that, the next Advect after a long idle time would use the last velocity of every
            // cell across the whole gap. Each cell would move that far in one tick.
            //
            // That is the "teleport on reload" failure that loadedPendingReanchor prevents, here for an empty-server
            // gap and not a save and load gap. The cells keep their frozen X/Z and only the anchor moves, so nothing
            // seems to move until the sim continues.
            ReAnchor(now);
            return;
        }

        AccumulateCloudDrift(now, dGameHours);
        Advect(now, dGameHours);
        ApplyOcclusion(now, dGameHours);
        ApplyWeatherFeedback(now, dGameHours);
        Expire(now);
        MaybeSpawn(now, dGameHours);
    }

    #endregion

    #region Seasonal bias / cloud drift

    /// <summary>
    /// Computes the global seasonal N/S jetstream bias again from the season and the hemisphere at a reference
    /// position. The value is +1 (poleward) at peak summer and -1 (equatorward) at peak winter. The hemisphere
    /// sign makes northern sections blow from the southwest in summer and southern sections from the northwest.
    /// The result is the same everywhere, because the hemisphere flip and the half-year season offset cancel.
    /// One reference sample therefore represents the whole world. <see cref="WindFieldState"/> syncs it.
    /// </summary>
    private void UpdateSeasonalBias()
    {
        double bias = 0;
        if (field.SeasonalBiasMaxAngle > 0)
        {
            try
            {
                var refPos = new BlockPos(sapi.WorldManager.MapSizeX / 2, sapi.World.SeaLevel, sapi.WorldManager.MapSizeZ / 2, 0);
                float seasonRel = sapi.World.Calendar.GetSeasonRel(refPos);
                EnumHemisphere hemi = sapi.World.Calendar.GetHemisphere(refPos);
                double summerness = TerrainSystem.TerrainThermal.SummerWarmth(seasonRel); // +1 midsummer, -1 midwinter.
                // North pole = -Z, south pole = +Z.
                double polewardZdir = hemi == EnumHemisphere.South ? 1.0 : -1.0;
                bias = polewardZdir * summerness;
            }
            catch (Exception e)
            {
                // The hemisphere or the season is not ready yet, so there is no bias. This runs every tick, so it
                // logs only the first failure.
                if (!seasonalBiasFailureLogged)
                {
                    seasonalBiasFailureLogged = true;
                    sapi.Logger.Debug("[dynamicwind] Seasonal bias unavailable, using 0 until the calendar is ready: {0}", e.Message);
                }
            }
        }
        lock (field.CellsLock) { field.SeasonalBiasZ = bias; }
    }

    private bool seasonalBiasFailureLogged;

    /// <summary>
    /// Integrates the cloud texture drift for one tick. It samples the global base flow at a reference position,
    /// not the local wind. The offset applies uniformly to every precipitation noise lookup. A value that
    /// depends on position would shear or tear the noise field and not translate it. The method uses the same
    /// jetstream bearing as the base field (meander and seasonal tilt), so the clouds follow the prevailing
    /// synoptic flow.
    ///
    /// The method accumulates the drift here and does not derive it on demand, because the drift is a time
    /// integral. The bearing of the flow changes over the year. Any closed-form "bearing x elapsed time"
    /// shortcut would jump the whole pattern whenever the bearing changed.
    /// </summary>
    private void AccumulateCloudDrift(double now, double dGameHours)
    {
        if (dGameHours <= 0) return;

        double refX = sapi.WorldManager.MapSizeX * 0.5;
        double refZ = sapi.WorldManager.MapSizeZ * 0.5;
        double meander = field.MeanderAmplitude * WindField.Meander(refX, refZ, now, field.MeanderFrequency);
        double angle = meander + field.SeasonalBiasMaxAngle * field.SeasonalBiasZ;
        double speed = field.BaseStrength * CellsTuning.CloudDriftSpeed;

        // Snapshot reads the drift fields under the lock, so it never sees a half-updated set.
        lock (field.CellsLock)
        {
            field.CloudDriftVelX = Math.Cos(angle) * speed;
            field.CloudDriftVelZ = Math.Sin(angle) * speed;
            field.CloudDriftX += field.CloudDriftVelX * dGameHours;
            field.CloudDriftZ += field.CloudDriftVelZ * dGameHours;
            field.CloudDriftHours = now;
        }
    }

    #endregion

    #region Advection

    /// <summary>
    /// Advances every cell. A cell drifts along the local background wind, so the pressure differential moves
    /// with the wind. It spreads out and fades (dispersal). Its pressure falls or rises with wind speed
    /// (Bernoulli). The method stores the velocities, so the client can extrapolate linearly between snapshots.
    /// It samples in two passes, so cells that change early in the loop do not disturb later samples.
    /// </summary>
    private void Advect(double now, double dGameHours)
    {
        PressureCell[] cells;
        double elapsed; // The extrapolation time of the position (about dGameHours).
        lock (field.CellsLock)
        {
            cells = [.. field.Cells];
            elapsed = now - field.AnchorHours;
        }
        int n = cells.Length;
        if (n == 0) return;

        bool advectWithWind = config.AdvectWithWind;
        var newX = new double[n];
        var newZ = new double[n];
        var newVx = new double[n];
        var newVz = new double[n];
        var speed = new double[n];

        // Pass 1 samples the background flow at the current effective position of each cell. This pass runs without
        // the lock, because WindAt samples terrain and climate, and those lookups are slow. Only the sim thread
        // changes the cell list, so the index i stays valid.
        for (int i = 0; i < n; i++)
        {
            PressureCell c = cells[i];
            double ex = c.XAt(elapsed);
            double ez = c.ZAt(elapsed);
            newX[i] = ex;
            newZ[i] = ez;

            // The code always samples the background wind. Both advection and the Bernoulli coupling below
            // use it.
            Vec2d w = field.WindAt(ex, ez, now, i); // Background only, without this cell.
            speed[i] = w.Length();
            if (advectWithWind)
            {
                // Ease toward the local wind and do not jump to it (see VelocityEaseRatePerHour). The
                // AirMassTemp of this cell also rotates the target bearing toward the pole (warm) or the
                // equator (cold). See AirMassBiasedAngle.
                double baseAngle = Math.Atan2(w.Y, w.X);
                double biasedAngle = AirMassBiasedAngle(baseAngle, ez, c.AirMassTemp);
                double mag = speed[i] * CellsTuning.AdvectionSpeed; // speed[i] == w.Length(), sampled just above.
                double targetVx = Math.Cos(biasedAngle) * mag;
                double targetVz = Math.Sin(biasedAngle) * mag;
                double ease = 1.0 - Math.Exp(-CellsTuning.VelocityEaseRatePerHour * dGameHours);
                newVx[i] = c.VelX + (targetVx - c.VelX) * ease;
                newVz[i] = c.VelZ + (targetVz - c.VelZ) * ease;
            }
            else { newVx[i] = c.VelX; newVz[i] = c.VelZ; }
        }

        // Pass 2 writes the positions and velocities, and changes the strength and the radius.
        lock (field.CellsLock)
        {
            for (int i = 0; i < n; i++)
            {
                PressureCell c = cells[i];
                c.X = newX[i] + newVx[i] * dGameHours;
                c.Z = newZ[i] + newVz[i] * dGameHours;
                c.VelX = newVx[i];
                c.VelZ = newVz[i];

                ApplyDispersal(c, dGameHours);
                ApplyBernoulli(c, speed[i], dGameHours);
                GrowStormLikelihood(c, dGameHours);
                EaseOrientation(c, newVx[i], newVz[i], dGameHours);
            }

            field.AnchorHours = now;
        }
    }

    /// <summary>Moves the cell anchor and the cloud drift anchor to <paramref name="now"/>. The cells and the drift
    /// then do not move for the time that the simulation did not run.</summary>
    private void ReAnchor(double now)
    {
        lock (field.CellsLock)
        {
            field.AnchorHours = now;
            field.CloudDriftHours = now;
        }
    }

    /// <summary>Radius and strength dispersal (see DispersalSpreadPerHour and DispersalDecayPerHour).</summary>
    private static void ApplyDispersal(PressureCell c, double dGameHours)
    {
        if (dGameHours <= 0) return;

        c.Radius += (float)(CellsTuning.DispersalSpreadPerHour * dGameHours);
        if (c.Radius > CellsTuning.MaxRadius) c.Radius = (float)CellsTuning.MaxRadius;

        float minor = c.RadiusMinor > 1e-3f ? c.RadiusMinor : c.Radius;
        minor += (float)(CellsTuning.DispersalSpreadPerHour * CellsTuning.MinorDispersalFactor * dGameHours);
        c.RadiusMinor = Math.Min(minor, c.Radius); // The minor axis never becomes larger than the major axis.

        c.Strength *= (float)Math.Exp(-CellsTuning.DispersalDecayPerHour * dGameHours);
    }

    /// <summary>Flow faster than nominal lowers the pressure (toward low, +). Stagnant air raises it.</summary>
    private static void ApplyBernoulli(PressureCell c, double speed, double dGameHours)
    {
        if (dGameHours <= 0) return;

        c.Strength += (float)(CellsTuning.BernoulliPerHour * (speed - 1.0) * dGameHours);
        if (c.Strength > CellsTuning.MaxStrength) c.Strength = (float)CellsTuning.MaxStrength;
        else if (c.Strength < -CellsTuning.MaxStrength) c.Strength = -(float)CellsTuning.MaxStrength;
    }

    private static void GrowStormLikelihood(PressureCell c, double dGameHours)
    {
        if (dGameHours <= 0) return;
        c.StormLikelihood = Math.Min(1f, c.StormLikelihood + (float)(CellsTuning.StormLikelihoodGrowthPerHour
            * dGameHours));
    }

    /// <summary>Rotates <paramref name="baseAngle"/> toward the pole (warm) or the equator (cold), scaled by
    /// <paramref name="airMassTemp"/>. <see cref="Advect"/> uses it for the eased target velocity of the cell.
    /// <see cref="Spawn"/> uses it so a cell aims upwind of the path on which it will really drift, not only
    /// the flat jetstream bearing. It works like the tilt of the base jetstream angle by
    /// <see cref="WindField.SeasonalBiasZ"/> and does not push a raw Z velocity component. The bias therefore
    /// stays relative to the local flow.</summary>
    private double AirMassBiasedAngle(double baseAngle, double z, float airMassTemp)
        => baseAngle + field.PolewardZSign(z) * airMassTemp * AirMassTempMoveBiasMaxAngle;

    /// <summary>Eases the stored orientation of the ellipse toward the travel bearing of the cell and does not
    /// jump, so the shape rotates smoothly. At a near-zero speed, the orientation stays fixed, because the
    /// direction is numerical noise there. This is common for slow or stalled systems.</summary>
    private static void EaseOrientation(PressureCell c, double velX, double velZ, double dGameHours)
    {
        if (dGameHours <= 0) return;
        double ownSpeed = Math.Sqrt(velX * velX + velZ * velZ);
        if (ownSpeed <= CellsTuning.MinSpeedForOrientation) return;

        double target = OrientationFromVelocity(velX, velZ);
        double t = 1.0 - Math.Exp(-CellsTuning.OrientationEaseRate * dGameHours);
        c.Orientation = (float)AngleMath.AngleLerp(c.Orientation, target, t);
    }

    #endregion

    #region Occlusion / fronts

    /// <summary>Returns the reach growth multiplier for the cell on one side (see DeltaTSlowdownScale above). A
    /// similar air mass offers little resistance. That is the case when the <see cref="PressureCell.AirMassTemp"/>
    /// of <paramref name="targetIndex"/> is close to that of <paramref name="c"/>. The base rate then applies
    /// almost unchanged. A very different air mass slows it. With no cell on that side, the base rate
    /// applies.</summary>
    private double ReachGrowthMult(PressureCell c, int targetIndex) => targetIndex >= 0
        ? 1.0 / (1.0 + FrontsTuning.DeltaTSlowdownScale * Math.Abs(c.AirMassTemp
            - field.Cells[targetIndex].AirMassTemp))
        : 1.0;

    /// <summary>
    /// Grows <see cref="PressureCell.ColdFrontReach"/> and <see cref="PressureCell.WarmFrontReach"/> of each
    /// low every hour. <see cref="ReachGrowthMult"/> sets the rate against the cell on that side.
    ///
    /// The method then checks whether the advancing cold front of the low has caught another pressure cell
    /// (low or high) on its equatorward side. Real occlusion is the cold front of a cyclone that overtakes
    /// the boundary ahead of it. It is a two-cell event, not a fixed ratio against the warm front and not
    /// an age timer. <see cref="PressureCell.OccludedUntilTotalHours"/> is a one-shot latch, so a cell
    /// occludes only once.
    ///
    /// After a catch, the temperature difference between the two cells sets
    /// <see cref="PressureCell.OcclusionKind"/>, as in real synoptic classification. If the catching air is
    /// colder than or equal to the caught cell, the kind is cold. If it is warmer, the kind is warm. Storm
    /// likelihood then drops hard, and the remaining lifetime gets shorter.
    /// </summary>
    private void ApplyOcclusion(double now, double dGameHours)
    {
        if (dGameHours <= 0) return;
        lock (field.CellsLock)
        {
            for (int i = 0; i < field.Cells.Count; i++)
            {
                PressureCell c = field.Cells[i];
                if (!c.IsLow) continue; // Highs do not occlude.

                double poleSign = field.PolewardZSign(c.Z);
                int coldTarget = FindNearestCellOnSide(i, 0.0, -poleSign, FrontsTuning.OcclusionNeighborMinStrength);
                int warmTarget = FindNearestCellOnSide(i, 0.0, poleSign, FrontsTuning.OcclusionNeighborMinStrength);

                double coldMult = ReachGrowthMult(c, coldTarget);
                double warmMult = ReachGrowthMult(c, warmTarget);

                c.ColdFrontReach = (float)Math.Min(FrontsTuning.MaxFrontReach,
                    c.ColdFrontReach + FrontsTuning.ColdReachGrowthPerHour * coldMult * dGameHours);
                c.WarmFrontReach = (float)Math.Min(FrontsTuning.MaxFrontReach,
                    c.WarmFrontReach + FrontsTuning.WarmReachGrowthPerHour * warmMult * dGameHours);

                if (c.OccludedUntilTotalHours > 0) continue; // One-shot latch. The cell occluded already.
                if (coldTarget < 0 || c.ColdFrontReach < FrontsTuning.OcclusionCatchMinReach) continue;

                PressureCell target = field.Cells[coldTarget];
                double dx = target.X - c.X, dz = target.Z - c.Z;
                double dist = Math.Sqrt(dx * dx + dz * dz);
                double catchDist = FrontsTuning.OcclusionCatchRadiusFactor * c.ColdFrontReach * c.Radius
                    + FrontsTuning.OcclusionCatchTargetRadiusFactor * target.Radius;
                if (dist > catchDist) continue; // Not caught yet.

                c.OcclusionKind = c.AirMassTemp <= target.AirMassTemp
                    ? PressureCell.OcclusionKindCold
                    : PressureCell.OcclusionKindWarm;
                // The storm weakens after occlusion.
                c.StormLikelihood = FrontsTuning.OcclusionAftermathStormLikelihood;
                c.OccludedUntilTotalHours = now + FrontsTuning.OccludedVisualHours;

                double remaining = c.DiesTotalHours - now;
                if (remaining > 0) c.DiesTotalHours = now + remaining * FrontsTuning.OcclusionDeathSpeedup;

                MarkDirty();
            }
        }
    }

    /// <summary>Finds the nearest other significant pressure cell of any type that is strictly on the
    /// (<paramref name="dirX"/>, <paramref name="dirZ"/>) side of cell <paramref name="selfIndex"/>. A low uses
    /// it to pick the reference for the reach growth of its cold and warm fronts. It also uses it to pick the
    /// occlusion catch target of its cold front. The method reads positions directly from <c>field.Cells</c>.
    /// This is valid because only <see cref="ApplyOcclusion"/> calls it, after <see cref="Advect"/> made the stored
    /// X/Z of every cell current.</summary>
    private int FindNearestCellOnSide(int selfIndex, double dirX, double dirZ, float minStrength)
    {
        PressureCell self = field.Cells[selfIndex];
        int best = -1;
        double bestDist = double.MaxValue;
        for (int j = 0; j < field.Cells.Count; j++)
        {
            if (j == selfIndex) continue;
            PressureCell o = field.Cells[j];
            if (Math.Abs(o.Strength) < minStrength) continue;
            double dx = o.X - self.X, dz = o.Z - self.Z;
            if (dx * dirX + dz * dirZ <= 0) continue; // Not on this side.
            double dist = Math.Sqrt(dx * dx + dz * dz);
            if (dist < bestDist) { bestDist = dist; best = j; }
        }
        return best;
    }

    #endregion

    #region Weather feedback

    /// <summary>
    /// Lets the weather map feed back onto pressure. The method samples cloud cover and precipitation at each
    /// cell and pushes its strength. Clear skies push toward high (- strength), clouds toward low (+) and storms
    /// strongly toward low. The weather of a cell therefore reinforces the cell. Lows that storm deepen, and
    /// highs that stay clear strengthen.
    ///
    /// The strength clamp, the dispersal decay and the finite cell lifetime limit the effect. The method reads the
    /// live climate, which already includes the pressure to weather coupling. This closes the loop.
    /// </summary>
    private void ApplyWeatherFeedback(double now, double dGameHours)
    {
        if (dGameHours <= 0) return;

        // Copy the cells and their current positions under the lock, then sample the climate with the lock
        // released. GetClimateAt runs the climate hooks of other mods and loads world data, so the main thread
        // must not wait on CellsLock for that time.
        PressureCell[] cells;
        int[] xs, zs;
        lock (field.CellsLock)
        {
            int n = field.Cells.Count;
            if (n == 0) return;
            cells = [.. field.Cells];
            xs = new int[n];
            zs = new int[n];
            double elapsed = now - field.AnchorHours;
            for (int i = 0; i < n; i++)
            {
                xs[i] = (int)cells[i].XAt(elapsed);
                zs[i] = (int)cells[i].ZAt(elapsed);
            }
        }

        double totalDays = sapi.World.Calendar.TotalDays;
        var pos = new BlockPos(0, sapi.World.SeaLevel, 0, 0);
        var forcing = new double[cells.Length];
        var sampled = new bool[cells.Length];
        for (int i = 0; i < cells.Length; i++)
        {
            pos.X = xs[i];
            pos.Z = zs[i];
            ClimateCondition cc = sapi.World.BlockAccessor.GetClimateAt(pos, EnumGetClimateMode.NowValues, totalDays);
            if (cc == null) continue;

            double cloud = GameMath.Clamp(cc.RainCloudOverlay, 0f, 1f);
            double precip = GameMath.Clamp(cc.Rainfall, 0f, 1f);
            // Clear (cloud below the threshold) gives a negative push, toward high. Cloudy gives a positive push,
            // toward low. Storms add a strong extra push toward low, so they deepen the low that produces them.
            forcing[i] = (cloud - CellsTuning.ClearCloudThreshold) + CellsTuning.StormForcingGain * precip;
            sampled[i] = true;
        }

        // A cell that left the list in the meantime gets a harmless write to an object that nothing reads.
        lock (field.CellsLock)
        {
            for (int i = 0; i < cells.Length; i++)
            {
                if (!sampled[i]) continue;
                PressureCell c = cells[i];
                c.Strength += (float)(CellsTuning.WeatherPressureCoupling * forcing[i] * dGameHours);
                if (c.Strength > CellsTuning.MaxStrength) c.Strength = (float)CellsTuning.MaxStrength;
                else if (c.Strength < -CellsTuning.MaxStrength) c.Strength = -(float)CellsTuning.MaxStrength;
            }
        }
    }

    #endregion

    #region Expiry / despawn

    private void Expire(double now)
    {
        lock (field.CellsLock)
        {
            bool hasPlayers = HasPlayers; // With no players online, no distance exists to cull against.
            for (int i = field.Cells.Count - 1; i >= 0; i--)
            {
                PressureCell c = field.Cells[i];
                if (now >= c.DiesTotalHours || Math.Abs(c.Strength) < CellsTuning.MinStrength
                    || (hasPlayers && IsTooFarFromAllPlayers(c)))
                {
                    field.Cells.RemoveAt(i);
                    MarkDirty();
                }
            }
        }
    }

    /// <summary>
    /// Returns true if the nearest online player is too far from the center of the cell. The limit is
    /// <c>DespawnMargin</c> plus the effective radius of the cell toward that player. Nobody will see or feel
    /// a system that drifts this far away, so it despawns and does not simulate forever. Because of the radius term,
    /// the edge of a large cell, not only its center, must pass the margin before it despawns.
    ///
    /// Only <see cref="Expire"/> calls it, after a <see cref="HasPlayers"/> guard, so an empty player list never
    /// reaches here. It reads the lock-free <see cref="playerSnapshot"/> and not
    /// <see cref="IWorldAccessor.AllOnlinePlayers"/>. This method runs on the dedicated sim thread, and that
    /// collection can change while players join or leave on the main thread.
    /// </summary>
    private bool IsTooFarFromAllPlayers(PressureCell c)
    {
        foreach (PlayerPos p in playerSnapshot)
        {
            double dx = p.X - c.X;
            double dz = p.Z - c.Z;
            double distSq = dx * dx + dz * dz;
            double threshold = SpawnTuning.DespawnMargin + EllipseGeometry.RadiusToward(c, dx, dz);
            if (distSq <= threshold * threshold) return false;
        }
        return true;
    }

    /// <summary>
    /// Returns the distance from (<paramref name="x"/>, <paramref name="z"/>) to the nearest online player, or
    /// <see cref="double.MaxValue"/> if nobody is online. <see cref="Spawn"/> uses it, so a new front does not
    /// land directly on a player. It reads the same <see cref="playerSnapshot"/> as
    /// <see cref="IsTooFarFromAllPlayers"/>, for the same thread-safety reason.
    /// </summary>
    private double NearestOnlinePlayerDistance(double x, double z)
    {
        double best = double.MaxValue;
        foreach (PlayerPos p in playerSnapshot)
        {
            double dx = p.X - x, dz = p.Z - z;
            double dist = Math.Sqrt(dx * dx + dz * dz);
            if (dist < best) best = dist;
        }
        return best;
    }

    #endregion

    #region Spawning

    private void MaybeSpawn(double now, double dGameHours)
    {
        if (dGameHours <= 0 || !HasPlayers) return; // Nobody to spawn near, so nothing else happens this tick.
        lock (field.CellsLock) { if (field.Cells.Count >= config.MaxActiveCells) return; }
        // The expected count scales with elapsed game time, so pressure systems evolve on the world clock.
        // They speed up while a player sleeps, because the calendar then gives a larger dGameHours per tick.
        double hoursPerDay = sapi.World.Calendar.HoursPerDay;
        SpawnExpected(now, SpawnTuning.LowSpawnRatePerDay / hoursPerDay * dGameHours, isLow: true);
        SpawnExpected(now, SpawnTuning.HighSpawnRatePerDay / hoursPerDay * dGameHours, isLow: false);
    }

    /// <summary>Spawns about <paramref name="expected"/> cells. The count is the whole part plus a chance for the
    /// fraction.</summary>
    private void SpawnExpected(double now, double expected, bool isLow)
    {
        if (expected <= 0) return;
        int n = (int)expected;
        if (n > SpawnTuning.MaxSpawnPerTick) n = SpawnTuning.MaxSpawnPerTick;
        for (int i = 0; i < n; i++) Spawn(now, isLow);
        if (rand.NextDouble() < expected - Math.Floor(expected)) Spawn(now, isLow);
    }

    private void Spawn(double now, bool isLow)
    {
        lock (field.CellsLock)
        {
            if (field.Cells.Count >= config.MaxActiveCells) return;
            if (!TryGetSpawnAnchor(out double cx, out double cz)) return;

            // Synoptic systems span the whole [CellRadiusMin, CellRadiusMax] size range.
            float radius = GameMath.Clamp(
                (float)(CellsTuning.CellRadiusMin + rand.NextDouble() * (CellsTuning.CellRadiusMax
                    - CellsTuning.CellRadiusMin)),
                CellsTuning.CellRadiusMin, CellsTuning.CellRadiusMax);

            // The mean jetstream bearing, tilted N/S by the season. Systems spawn upwind of this bearing, with a
            // scatter (+/-), so they drift back down the jet through the area of the player. Otherwise the tilted
            // stream would carry them north or south. A due-west lean would make seasonally tilted systems sail past
            // the player. The spawn also pre-biases the bearing by the estimated AirMassTemp lean of this cell (see
            // AirMassBiasedAngle).
            //
            // A warm or cold cell drifts to one side after its lean eases in during Advect. A pure upwind aim on the
            // flat jet would not include that drift. The estimate is coarse, because it samples at the anchor and not
            // at the real spawn position below. It is sufficient to correct the systematic lean. The code still
            // computes the real AirMassTemp of the cell at its true spawn position.
            double jetAng = field.SeasonalBiasMaxAngle * field.SeasonalBiasZ;
            float estimatedAirMassTemp = ComputeAirMassTemp(cx, cz);
            double travelAngle = AirMassBiasedAngle(jetAng, cz, estimatedAirMassTemp);
            // The downwind unit vector along the expected path.
            double fx = Math.Cos(travelAngle), fz = Math.Sin(travelAngle);

            // The advection speed in blocks per hour along the bearing, scaled by the base strength.
            double advect = RandomIn(SpawnTuning.SpawnAdvectSpeedMin, SpawnTuning.SpawnAdvectSpeedMax)
                * Math.Max(SpawnTuning.SpawnAdvectMinBaseStrength, field.BaseStrength);
            double velX = fx * advect;
            double velZ = fz * advect;

            // Lifetime. Lows live shorter and are sharper than highs.
            double durationHours = isLow
                ? RandomIn(SpawnTuning.LowLifetimeHoursMin, SpawnTuning.LowLifetimeHoursMax)
                : RandomIn(SpawnTuning.HighLifetimeHoursMin, SpawnTuning.HighLifetimeHoursMax);

            double upwindAngle = travelAngle + Math.PI; // Opposite to the expected downwind bearing.
            double bearing = upwindAngle + (rand.NextDouble() - 0.5) * 2.0 * SpawnAngleSpreadRad;
            double dirX = Math.Cos(bearing), dirZ = Math.Sin(bearing);

            double dist = SpawnTuning.SpawnDistanceBlocks + (rand.NextDouble()
                - 0.5) * 2.0 * SpawnTuning.SpawnDistanceJitter;
            double maxSafeDist = SpawnTuning.DespawnMargin + radius - SpawnTuning.SpawnDespawnSafetyMargin;
            if (dist > maxSafeDist) dist = maxSafeDist;

            double startX = cx + dirX * dist;
            double startZ = cz + dirZ * dist;

            // Do not spawn directly on any online player. The anchor is only one random player, and the scatter
            // above can still land near another player. The code then pushes the position farther upwind and
            // does not discard the attempt.
            double nearestPlayerDist = NearestOnlinePlayerDistance(startX, startZ);
            if (nearestPlayerDist < SpawnTuning.SpawnPlayerAvoidRadius)
            {
                double extra = SpawnTuning.SpawnPlayerAvoidRadius - nearestPlayerDist
                    + SpawnTuning.SpawnPlayerAvoidPush;
                startX += dirX * extra;
                startZ += dirZ * extra;
            }

            float magnitude = (float)RandomIn(SpawnTuning.SpawnStrengthMin, SpawnTuning.SpawnStrengthMax);
            float strength = isLow ? magnitude : -magnitude;

            double minorRatio = RandomIn(SpawnTuning.SpawnMinorRatioMin, SpawnTuning.SpawnMinorRatioMax);

            field.Cells.Add(new PressureCell
            {
                X = startX,
                Z = startZ,
                Strength = strength,
                Radius = radius,
                VelX = velX,
                VelZ = velZ,
                BornTotalHours = now,
                DiesTotalHours = now + durationHours,
                RadiusMinor = radius * (float)minorRatio,
                Orientation = OrientationFromVelocity(velX, velZ),
                StormLikelihood = (float)rand.NextDouble(),
                AirMassTemp = ComputeAirMassTemp(startX, startZ),
            });
            // Re-anchor, so the stored X/Z of the new cell are valid at the shared anchor.
            field.AnchorHours = now;
            MarkDirty();
        }
    }

    /// <summary>Returns a uniform random value in [<paramref name="min"/>, <paramref name="max"/>).</summary>
    private double RandomIn(double min, double max) => min + rand.NextDouble() * (max - min);

    /// <summary>Returns the world-space orientation angle in radians of the major (cross-stream) axis of a
    /// cell, from its velocity bearing (see <see cref="PressureCell.Orientation"/>).</summary>
    private static float OrientationFromVelocity(double velX, double velZ)
        => (float)(Math.Atan2(velZ, velX) + Math.PI / 2.0);

    /// <summary>
    /// Returns the intrinsic air mass character in [-1, 1] of a new cell (see
    /// <see cref="PressureCell.AirMassTemp"/>). It is colder toward a real pole, through
    /// <see cref="WindField.LatitudeFunc"/>. It is warmer or colder by the season at the birth position, through
    /// <see cref="IGameCalendar.GetSeasonRel"/>, which already includes the hemisphere. Random jitter is added,
    /// so systems of the same latitude and season still vary. Real air masses are not perfectly uniform.
    /// </summary>
    private float ComputeAirMassTemp(double x, double z)
    {
        double poleward = field.LatitudeFunc != null
            ? GameMath.Clamp((float)Math.Abs(field.LatitudeFunc(z)), 0f, 1f) // 0 = equator, 1 = pole.
            : 0f; // The latitude is not ready yet, so the value is neutral.

        double seasonWarmth = 0;
        try
        {
            var pos = new BlockPos((int)x, sapi.World.SeaLevel, (int)z, 0);
            float seasonRel = sapi.World.Calendar.GetSeasonRel(pos); // Includes the hemisphere.
            // +1 at midsummer of that hemisphere, -1 at midwinter.
            seasonWarmth = TerrainSystem.TerrainThermal.SummerWarmth(seasonRel);
        }
        catch (Exception e)
        {
            // The hemisphere or the season is not ready yet, so the value is neutral. Spawns are rare, so each
            // failure logs.
            sapi.Logger.Debug("[dynamicwind] Season unavailable for air-mass temperature, using neutral: {0}", e.Message);
        }

        double jitter = (rand.NextDouble() * 2.0 - 1.0) * CellsTuning.AirMassJitter;
        double t = -CellsTuning.AirMassLatitudeWeight * poleward + CellsTuning.AirMassSeasonWeight * seasonWarmth
            + jitter;
        return (float)(t < -1.0 ? -1.0 : (t > 1.0 ? 1.0 : t));
    }

    /// <summary>
    /// Picks the position of a random online player as the anchor for one spawn. In multiplayer, an average
    /// of all players would put systems in the empty middle between distant players. A random player for each
    /// call scatters systems around the area of every player over time. In singleplayer, it is the same as
    /// "the player". It reads <see cref="playerSnapshot"/> and not <see cref="IWorldAccessor.AllOnlinePlayers"/>
    /// (see its doc comment).
    /// </summary>
    private bool TryGetSpawnAnchor(out double x, out double z)
    {
        PlayerPos[] snap = playerSnapshot;
        if (snap.Length == 0) { x = 0; z = 0; return false; }

        PlayerPos p = snap[rand.Next(snap.Length)];
        x = p.X; z = p.Z;
        return true;
    }

    #endregion

    #region Persistence

    public WindFieldState Snapshot()
    {
        lock (field.CellsLock)
        {
            // Copies, not the live cells. The sim thread changes the live cells after the lock is released,
            // while the caller serializes the snapshot or gives it to the singleplayer client.
            var cells = new PressureCell[field.Cells.Count];
            for (int i = 0; i < cells.Length; i++) cells[i] = field.Cells[i].Clone();
            return new WindFieldState
            {
                Cells = cells,
                SeasonalBiasZ = field.SeasonalBiasZ,
                // Express the drift relative to the shared anchor, so the extrapolation of the client starts
                // from the same instant as the cell positions. On the server, the drift has its own clock.
                DriftX = field.CloudDriftX + field.CloudDriftVelX * (field.AnchorHours - field.CloudDriftHours),
                DriftZ = field.CloudDriftZ + field.CloudDriftVelZ * (field.AnchorHours - field.CloudDriftHours),
                DriftVelX = field.CloudDriftVelX,
                DriftVelZ = field.CloudDriftVelZ,
                TotalHoursAnchor = field.AnchorHours
            };
        }
    }

    public void Save()
    {
        try
        {
            WindFieldState snap = Snapshot();
            byte[] data = SerializerUtil.Serialize(snap);
            sapi.WorldManager.SaveGame.StoreData(SaveKey, data);
            sapi.Logger.Notification("[dynamicwind] Saved {0} pressure cells ({1} bytes, anchor {2:0.0}h).",
                snap.Cells.Length, data.Length, snap.TotalHoursAnchor);
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[dynamicwind] Failed to persist wind field: {0}", e);
        }
    }

    public void Load()
    {
        try
        {
            byte[] data = sapi.WorldManager.SaveGame.GetData(SaveKey);
            if (data == null)
            {
                sapi.Logger.Notification("[dynamicwind] No saved wind field found under '{0}' - fresh start.", SaveKey);
                return;
            }
            WindFieldState s = SerializerUtil.Deserialize<WindFieldState>(data);
            if (s?.Cells == null)
            {
                sapi.Logger.Warning("[dynamicwind] Saved wind field deserialized to null cells - fresh start.");
                return;
            }
            lock (field.CellsLock)
            {
                field.Cells.Clear();
                field.Cells.AddRange(s.Cells);

                // Migrate cells from saves before RadiusMinor and Orientation existed. Protobuf sets a missing
                // field to 0, and the dispersal growth in Advect adds to that value on each tick. Without this
                // fix, a cell from an old save would render as a thin needle ellipse for its first several game
                // hours. Reset it to a circle (rad1 = rad2) and orient it along the current jetstream bearing,
                // with the same formula as Spawn().
                double jetOrientation = field.SeasonalBiasMaxAngle * field.SeasonalBiasZ + Math.PI / 2.0;
                foreach (PressureCell c in field.Cells)
                {
                    if (c.RadiusMinor > 1e-3f) continue;
                    c.RadiusMinor = c.Radius;
                    c.Orientation = (float)jetOrientation;
                }

                // Migrate cells from saves before StormLikelihood existed. Protobuf sets a missing field to 0,
                // which would read as "will never storm". The intended default for an existing system is
                // "unknown, so assume the worst".
                foreach (PressureCell c in field.Cells)
                {
                    if (c.StormLikelihood <= 0f) c.StormLikelihood = 1f;
                }

                // Migrate cells from saves before ColdFrontReach and WarmFrontReach existed. Protobuf sets a
                // missing field to 0, which would collapse the front contour to nothing. The intended value is
                // a neutral 1, which matches the base ellipse with no asymmetry.
                foreach (PressureCell c in field.Cells)
                {
                    if (c.ColdFrontReach <= 0f) c.ColdFrontReach = 1f;
                    if (c.WarmFrontReach <= 0f) c.WarmFrontReach = 1f;
                }

                // Cloud drift is a running integral, so it must survive a reload. Otherwise the whole
                // precipitation texture would snap back to its origin on every world load. A save from before
                // the drift leaves these at the protobuf default of 0. That means no accumulated drift, which is
                // correct.
                field.CloudDriftX = s.DriftX;
                field.CloudDriftZ = s.DriftZ;
                field.CloudDriftVelX = s.DriftVelX;
                field.CloudDriftVelZ = s.DriftVelZ;
                field.CloudDriftHours = s.TotalHoursAnchor;

                field.AnchorHours = s.TotalHoursAnchor; // Provisional. The next tick re-anchors to the live clock.
                loadedPendingReanchor = true;           // The first live tick sets the time baseline (see OnTick).
                sapi.Logger.Notification("[dynamicwind] Loaded {0} pressure cells (saved anchor {1:0.0}h); re-anchoring to live clock.",
                    field.Cells.Count, field.AnchorHours);
            }
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[dynamicwind] Failed to load wind field, starting fresh: {0}", e);
        }
    }

    #endregion
}
