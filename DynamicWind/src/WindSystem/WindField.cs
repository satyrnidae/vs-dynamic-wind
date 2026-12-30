// Deterministic wind field. The server and the client evaluate it from the same synced state.

using System;
using System.Collections.Generic;
using DynamicWind.Config;
using DynamicWind.Network;
using DynamicWind.PressureSystem;
using DynamicWind.Utils;
using Vintagestory.API.MathTools;

namespace DynamicWind.WindSystem;

/// <summary>
/// Deterministic wind field that the server and the client share. With the same parameters and cell list
/// (synced through <see cref="WindFieldState"/>), <see cref="WindAt(double,double,double)"/>
/// returns the same results on both
/// sides. The clients therefore need no wind stream for each block.
///
/// Axis convention is +X = East and +Z = South. The returned vector points in the travel direction of the wind. Its
/// magnitude is the strength multiplier for the vanilla scalar wind speed. The base jetstream blows toward +X (west
/// to east) with a slow, large-scale meander.
/// </summary>
public class WindField
{
    private static MagicNumbers.HumidityGroup HumidityTuning => MagicNumbers.Current.Shared.Humidity;
    private static MagicNumbers.OrographicGroup OrographicTuning => MagicNumbers.Current.Shared.Orographic;
    private static MagicNumbers.WindFieldGroup WindFieldTuning => MagicNumbers.Current.Shared.WindField;

    #region Jetstream & Circulation Parameters

    // The initial values come from the magic numbers. DynamicWindModCommon.ApplyConfigToField sets them again
    // after the magic numbers load or the shared section arrives from the server. Tests set them directly.

    public double BaseStrength = MagicNumbers.Current.Shared.Jetstream.BaseStrength;
    /// <summary>The maximum meander of the base jetstream angle, in radians.</summary>
    public double MeanderAmplitude = MagicNumbers.Current.Shared.Jetstream.MeanderAmplitude;
    /// <summary>The frequency multiplier for the jetstream meander in space and time. A higher value makes the
    /// bearing change over shorter N/S distances and faster in time.</summary>
    public double MeanderFrequency = MagicNumbers.Current.Shared.Jetstream.MeanderFrequency;
    /// <summary>The inflow and outflow tilt of the cyclonic circulation, in radians (about 20 deg).</summary>
    public double CyclonicInflowAngle = MagicNumbers.Current.Shared.Jetstream.CyclonicInflowAngle;
    /// <summary>The multiplier on the induced circulation of each pressure cell (tangential and radial flow).
    /// A value above 1 makes the wind swirl more strongly around lows and highs.</summary>
    public double CirculationStrength = MagicNumbers.Current.Shared.Jetstream.CirculationStrength;

    /// <summary>
    /// The seasonal north/south bias of the base jetstream, in [-1, 1]. A positive value tilts the westerly
    /// toward +Z (south), and a negative value toward -Z (north). The server computes it again on each tick
    /// from the season and the hemisphere (poleward in summer, equatorward in winter) and syncs it. The value
    /// is the same everywhere, because the hemisphere flip and the half-year season offset cancel.
    /// </summary>
    public double SeasonalBiasZ;
    /// <summary>The maximum N/S tilt of the base jetstream at peak summer or winter, in radians.</summary>
    public double SeasonalBiasMaxAngle;

    /// <summary>The amplitude of the slow jet streak speed noise. The field multiplies the baseline jetstream speed
    /// by 1 +/- this value. This gives faster and slower streaks that move over space and time. 0 means
    /// none.</summary>
    public double JetNoiseAmplitude = MagicNumbers.Current.Shared.Jetstream.JetNoiseAmplitude;

    #endregion

    #region Pressure Cell State

    /// <summary>
    /// The calendar time (total hours) at which <see cref="PressureCell.X"/>/<c>Z</c> of each cell was the
    /// true position. The effective positions advect by velocity from this anchor. One snapshot therefore
    /// keeps the server and the client identical between updates.
    /// </summary>
    public double AnchorHours;

    public readonly List<PressureCell> Cells = [];

    /// <summary>Guards every read and every change of <see cref="Cells"/>. Item physics entities can query the
    /// wind, and so iterate <see cref="Cells"/>, from another thread (the same concern as
    /// <see cref="TerrainSystem.ThermalCache"/>). The server tick, network receive, render and command
    /// threads also read or change it. <c>lock</c> is reentrant for each thread. A nested call that already
    /// holds this lock is therefore safe, for example a CellPressureAt call from the gradient sample of
    /// WindAt.</summary>
    public readonly object CellsLock = new();

    #endregion

    #region Terrain & Weather Data Hooks

    /// <summary>
    /// Optional near-surface temperature anomaly (deg C) from the terrain at (x, z, totalHours) (see
    /// <see cref="TerrainSystem.TerrainThermal"/>). Each side sets it from its own world data. A + value is warmer
    /// than ambient, for example sun-warmed land or water in the cold season. A - value is cooler. It drives the sea
    /// breeze term in <see cref="WindAt(double,double,double)"/> and the climate temperature shift in
    /// <c>DynamicWindModCommon.OnGetClimate</c>. It is not part of
    /// <see cref="CellPressureAt(double,double,double)"/>, because pressure is purely synoptic (moving cells and the
    /// altitude lapse).
    /// </summary>
    public Func<double, double, double, double>? TerrainTempFunc;

    /// <summary>
    /// Optional terrain surface height in blocks at (x, z). The server uses Algernons Terrain Sampler. The
    /// client uses the synced height window and the rain-map height of loaded chunks. It drives the
    /// orographic deflection and slowdown in <see cref="WindAt(double,double,double)"/>
    /// and <see cref="WaterProximityAt"/>.
    /// </summary>
    public Func<double, double, double>? TerrainHeightFunc;

    /// <summary>
    /// Optional humidity baseline from terrain noise at (x, z, totalHours). It is the worldgen rainfall noise
    /// with a small forest density term (see <see cref="TerrainSystem.TerrainHumidity"/>). Each side sets it.
    /// <see cref="HumidityAt"/> blends it in.
    /// </summary>
    public Func<double, double, double, double>? TerrainHumidityFunc;

    #endregion

    #region Orographic Tuning

    // Orographic (terrain) interaction.
    public bool OrographicEnabled;

    #endregion

    #region Altitude Lapse

    // Altitude pressure lapse. Real air pressure falls with height. Only the Y-aware PressureAt overload
    // samples it. It is a vertical term, so it adds no horizontal wind gradient.
    public double SeaLevel = 110;
    public double WorldHeight = 256;

    #endregion

    #region Latitude & Poleward Direction

    /// <summary>The world Z of the N/S midline of the map. Each side sets it from MapSizeZ / 2. It comes from
    /// the world geometry and is not synced, but both sides get the same value. The real climate latitude of
    /// Vintage Story (<see cref="LatitudeFunc"/>) is a repeating triangle wave, not one equator and pole pair
    /// at the map edges. This value is therefore only a crude fallback for <see cref="PolewardZSign"/> until
    /// <see cref="LatitudeFunc"/> is connected, for example very early at startup.</summary>
    public double MapCenterZ = 128.0;

    /// <summary>
    /// Optional hook to the real climate latitude of the game at world Z (<c>Calendar.OnGetLatitude</c>). It
    /// is +1 at a north pole, -1 at a south pole and 0 at an equator. Each side sets it when the calendar is
    /// ready. The latitude of Vintage Story is a repeating triangle wave. Its period is
    /// <c>4 x polarEquatorDistance</c>, a world config value, and an offset for each seed shifts the phase.
    ///
    /// Poles and equators therefore alternate across the map. The map does not have one equator at its center and
    /// poles at its edges. See <see cref="PolewardZSign"/>.
    /// </summary>
    public Func<double, double>? LatitudeFunc;

    /// <summary>
    /// Returns a stand-in latitude for the time before the game connects its latitude function. It is 0 at
    /// <see cref="MapCenterZ"/>, +1 at the north edge (Z = 0) and -1 at the south edge. Its absolute value
    /// grows away from the midline, so <see cref="PolewardZSign"/> gives the midline result with it.
    /// </summary>
    public double MidlineLatitude(double z) => Math.Clamp((MapCenterZ - z) / MapCenterZ, -1.0, 1.0);

    /// <summary>
    /// Returns +1 if the local poleward direction at world Z <paramref name="z"/> is +Z, or -1 otherwise.
    /// Poleward means away from the equator, toward the nearer pole. The sign comes from the local slope of
    /// |latitude| from <see cref="LatitudeFunc"/>, not from a fixed hemisphere. The real latitude of Vintage
    /// Story alternates north and south across the map (see <see cref="LatitudeFunc"/>). The poleward
    /// direction therefore flips every <c>2 x polarEquatorDistance</c> blocks, not once at a map midline. If
    /// <see cref="LatitudeFunc"/> is not connected yet, the method uses the old map-midline heuristic (through
    /// <see cref="MapCenterZ"/>).
    /// </summary>
    public double PolewardZSign(double z)
    {
        if (LatitudeFunc == null) return z < MapCenterZ ? -1.0 : 1.0;
        double m0 = Math.Abs(LatitudeFunc(z));
        double m1 = Math.Abs(LatitudeFunc(z + WindFieldTuning.LatitudeSampleDist));
        return m1 >= m0 ? 1.0 : -1.0;
    }

    #endregion

    #region Sea Breeze & Front Geometry Parameters

    /// <summary>The tilt in radians of the warm and cold front bias angles of a moving low. Each angle leaves the
    /// travel axis toward the real-world side of its front. <see cref="MovingFrontAngles"/> uses it, and so do the
    /// front lines of <see cref="DynamicWind.PressureSystem.FrontComputer"/> and the weather intensity bias. The
    /// weather therefore always lines up with the drawn fronts.</summary>
    public static double WaveFrontTiltAngle => WindFieldTuning.WaveFrontTiltAngleDeg * Math.PI / 180.0;

    /// <summary>Returns the leading (warm) and trailing (cold) bias angles of a moving open-wave low (see
    /// <see cref="WaveFrontTiltAngle"/>). This method is the single source for the split.
    /// <see cref="DynamicWind.PressureSystem.FrontComputer"/> calls it to draw the two front lines.
    /// <see cref="FrontRegimeBiasAt"/> calls it to weight the precipitation type intensity toward the same two
    /// edges. The two therefore cannot drift out of sync again.</summary>
    public void MovingFrontAngles(double velX, double velZ, double z, out double warmAngle, out double coldAngle)
    {
        double travelAngle = Math.Atan2(velZ, velX);
        double poleSign = PolewardZSign(z);
        warmAngle = travelAngle + poleSign * WaveFrontTiltAngle;
        // The trailing axis is travelAngle + PI. A tilt of the cold front toward the equator therefore adds
        // poleSign * tilt here and does not subtract it. A subtraction rotates the reversed direction back
        // toward the side of the warm front. For travel = 0 and poleSign = +1, it gives 160 deg, which is
        // (-0.94, +0.34) and poleward. That collapses the comma shape and cancels the Z term of the regime split.
        coldAngle = travelAngle + Math.PI + poleSign * WaveFrontTiltAngle;
    }

    #endregion

    #region Wind Field Tuning Constants

    // EllipseGeometry.Norm2, Radial and RadiusToward hold the elliptical footprint math (falloff and gradient
    // samples on the along-stream and cross-stream axes of a cell). WindFieldSimulation uses the same code.

    #endregion

    #region Deterministic Helper Functions

    /// <summary>
    /// Returns the slow jet streak multiplier in [1-<see cref="JetNoiseAmplitude"/>, 1+<see
    /// cref="JetNoiseAmplitude"/>].
    /// It is the product of a slow X wave and a slow Z wave, and it changes slowly over time. It gives the
    /// jetstream faster and slower "streaks" in addition to the seasonal drift and the bearing meander. The
    /// effect is mild and never zero.
    /// </summary>
    public double JetStreak(double x, double z, double totalHours)
    {
        MagicNumbers.JetstreamGroup jet = MagicNumbers.Current.Shared.Jetstream;
        double sx = Math.Sin(x * jet.JetNoiseFreq + totalHours * jet.JetNoiseTimeFreqX);
        double sz = Math.Sin(z * jet.JetNoiseFreq + totalHours * jet.JetNoiseTimeFreqZ);
        return 1.0 + JetNoiseAmplitude * sx * sz;
    }

    /// <summary>
    /// Returns a slow, deterministic large-scale meander in [-1, 1]. A few incommensurate sines give an organic
    /// wander with no shared noise seed. The server and the client get the same result. <paramref name="freq"/>
    /// scales the frequency in space and time. The N/S term and the time terms have higher weights, so the jetstream
    /// winds more across Z and changes faster over time.
    /// </summary>
    public static double Meander(double x, double z, double totalHours, double freq)
    {
        MagicNumbers.JetstreamGroup jet = MagicNumbers.Current.Shared.Jetstream;
        double a = Math.Sin(x * jet.MeanderFreqX * freq + totalHours * jet.MeanderTimeFreqX * freq);
        double b = Math.Sin(z * jet.MeanderFreqZ * freq - totalHours * jet.MeanderTimeFreqZ * freq);
        double c = Math.Sin((x + z) * jet.MeanderFreqDiagonal * freq + totalHours * jet.MeanderTimeFreqDiagonal * freq);
        return (a + b + c) / 3.0;
    }

    #endregion

    #region Wind Vector Queries (WindAt)

    /// <summary>
    /// Returns the wind vector at a world position. The X and Z components are East and South. The magnitude
    /// is the strength multiplier, about 1.0 in calm jetstream flow and higher near strong lows.
    /// </summary>
    public Vec2d WindAt(double x, double z, double totalHours) => WindAt(x, z, totalHours, -1);

    /// <summary>
    /// Same as <see cref="WindAt(double,double,double)"/>, but can exclude one cell index from the circulation
    /// sum and from the pressure gradient. The server simulation uses it to advect a cell on the
    /// <em>background</em> flow, which is everything except its own contribution. This prevents self-advection.
    /// </summary>
    public Vec2d WindAt(double x, double z, double totalHours, int excludeCell) =>
        WindAtCore(x, z, totalHours, excludeCell, out _, true, false, out _);

    /// <summary>
    /// One-pass variant for <see cref="DynamicWindModCommon.ComputeWindSpeed"/>. That method needs the full
    /// wind vector (direction, terrain gradient included) and the magnitude of the cells-only field (for the
    /// front excess speed). The two differ only in the pressure source of the down-gradient term. Two calls
    /// to <see cref="WindAt(double,double,double,int)"/> would repeat work. They would walk the cell
    /// list twice under the lock, blend the steering again and run the orographic step again.
    ///
    /// This is the hottest path of the mod. Every <c>GetWindSpeedAt</c> call for each dropped item, weather particle,
    /// foliage sample and windmill tick uses it.
    ///
    /// The method takes <paramref name="cellsOnlyPreOroMagnitude"/> before the orographic step.
    /// </summary>
    public Vec2d WindAt(double x, double z, double totalHours, out double orographicFactor,
        out double cellsOnlyPreOroMagnitude)
        => WindAtCore(x, z, totalHours, -1, out orographicFactor, true, true, out cellsOnlyPreOroMagnitude);

    private Vec2d WindAtCore(double x, double z, double totalHours, int excludeCell, out double orographicFactor,
        bool includeTerrainGradient, bool wantCellsOnlyMagnitude, out double cellsOnlyPreOroMagnitude)
    {
        double wx, wz;
        cellsOnlyPreOroMagnitude = 0;
        lock (CellsLock)
        {
            // The base jetstream is a due-East flow with a slow meandering bearing. The season tilts it N or S. It
            // tilts poleward in summer (-Z) and equatorward in winter (+Z). SeasonalBiasZ holds the sign.
            double meander = MeanderAmplitude * Meander(x, z, totalHours, MeanderFrequency);
            double angle = meander + SeasonalBiasMaxAngle * SeasonalBiasZ;
            wx = BaseStrength * Math.Cos(angle);
            wz = BaseStrength * Math.Sin(angle);

            var steering = default(Steering);
            AddCirculation(x, z, totalHours, excludeCell, ref wx, ref wz, ref steering);
            ApplySteering(steering, ref wx, ref wz);
            AddGradientFlow(x, z, totalHours, excludeCell, ref wx, ref wz);

            // Take the cells-only magnitude here, after the synoptic terms and before the sea breeze. The sea breeze
            // is the terrain term that is always present. It must not count as front wind (see the one-pass WindAt
            // overload and DynamicWindModCommon.ComputeWindSpeed).
            if (wantCellsOnlyMagnitude) cellsOnlyPreOroMagnitude = Math.Sqrt(wx * wx + wz * wz);
        }

        // The sea breeze and the orographic step do not touch Cells, so they run outside the lock.
        if (includeTerrainGradient && TerrainTempFunc != null) AddSeaBreeze(x, z, totalHours, ref wx, ref wz);

        orographicFactor = 1.0;
        if (OrographicEnabled && TerrainHeightFunc != null)
        {
            ApplyOrographic(ref wx, ref wz, x, z, out orographicFactor);
        }

        return new Vec2d(wx, wz);
    }

    /// <summary>The weighted target bearing of the directional steering, summed over the cells.</summary>
    private struct Steering
    {
        public double TargetX, TargetZ, WeightSum;
    }

    /// <summary>Adds the circulation speed of each cell to (wx, wz) and sums its steering target. The caller holds
    /// <see cref="CellsLock"/>.</summary>
    private void AddCirculation(double x, double z, double totalHours, int excludeCell, ref double wx, ref double wz,
        ref Steering steering)
    {
        double cosIn = Math.Cos(CyclonicInflowAngle);
        double sinIn = Math.Sin(CyclonicInflowAngle);
        double elapsed = totalHours - AnchorHours;

        for (int i = 0; i < Cells.Count; i++)
        {
            if (i == excludeCell) continue;
            PressureCell cell = Cells[i];
            double cellX = cell.XAt(elapsed);
            double cellZ = cell.ZAt(elapsed);
            double dx = x - cellX;
            double dz = z - cellZ;

            double norm2 = EllipseGeometry.Norm2(cell, dx, dz);
            // The directional falloff is wider than the speed falloff below on purpose (see
            // DirectionalFalloffFactor), so this gate runs first. A position can be out of range for
            // steering and the loop then skips it. The narrower speed falloff below still applies its own
            // separate check.
            double dirFalloff = Math.Exp(-norm2 * WindFieldTuning.DirectionalFalloffFactor);
            if (dirFalloff < WindFieldTuning.FalloffCutoff) continue;

            // The radial unit vector (center to sample, for the elliptical footprint of the cell) and the
            // tangent. With +X = East and +Z = South (north-up map view), (rz, -rx) is the counter-clockwise
            // tangent on screen. A low (s > 0) therefore circulates counter-clockwise and a high (s < 0)
            // clockwise, as in the real northern hemisphere convention.
            EllipseGeometry.Radial(cell, dx, dz, out double rx, out double rz);
            double tx = rz;
            double tz = -rx;

            // sideX/Z = cos(inflow)*tangent - sin(inflow)*radial. This is the unscaled direction toward which the
            // circulation of a low pulls the wind at this point. The pull is cyclonic (CCW tangent and inflow). A
            // high pulls the opposite way, through the sign of cell.Strength below.
            double sideX = cosIn * tx - sinIn * rx;
            double sideZ = cosIn * tz - sinIn * rz;

            // Speed push. It uses the narrower original falloff. The contribution of a cell to the wind speed
            // still fades quickly with distance, unlike the wider steering effect above.
            double falloff = Math.Exp(-norm2);
            if (falloff >= WindFieldTuning.FalloffCutoff)
            {
                double scale = cell.Strength * falloff * CirculationStrength;
                wx += scale * sideX;
                wz += scale * sideZ;
            }

            // Directional steering. Accumulate a weighted target bearing with the wide falloff. The target is
            // the circulation direction of this cell, sign only, independent of magnitude. The code blends it
            // into the final bearing once after the loop and keeps the magnitude.
            double sideLen = Math.Sqrt(sideX * sideX + sideZ * sideZ);
            if (sideLen > 1e-9)
            {
                double dirWeight = dirFalloff * Math.Abs(cell.Strength);
                double sgn = Math.Sign(cell.Strength);
                steering.TargetX += dirWeight * sgn * sideX / sideLen;
                steering.TargetZ += dirWeight * sgn * sideZ / sideLen;
                steering.WeightSum += dirWeight;
            }
        }
    }

    // Apply the directional steering blend to the bearing of the jetstream and circulation sum so far.
    // It is a pure rotation toward the target that keeps the current magnitude exactly. It therefore
    // only turns the flow and never adds speed (see the remarks of DirectionalFalloffFactor). It
    // applies before the pressure gradient term below. That term is a separate physical mechanism
    // (down-gradient flow), and this circulation steering does not change it.
    private static void ApplySteering(in Steering steering, ref double wx, ref double wz)
    {
        if (steering.WeightSum > 1e-6)
        {
            double dtx = steering.TargetX / steering.WeightSum, dtz = steering.TargetZ / steering.WeightSum;
            double dtLen = Math.Sqrt(dtx * dtx + dtz * dtz);
            double curLen = Math.Sqrt(wx * wx + wz * wz);
            if (dtLen > 1e-9 && curLen > 1e-9)
            {
                dtx /= dtLen; dtz /= dtLen;
                double curX = wx / curLen, curZ = wz / curLen;
                double blend = Math.Min(WindFieldTuning.MaxDirectionalBlend,
                    steering.WeightSum * WindFieldTuning.DirectionalSteeringStrength);
                double newX = curX * (1.0 - blend) + dtx * blend;
                double newZ = curZ * (1.0 - blend) + dtz * blend;
                double newLen = Math.Sqrt(newX * newX + newZ * newZ);
                if (newLen > 1e-9)
                {
                    wx = newX / newLen * curLen;
                    wz = newZ / newLen * curLen;
                }
            }
        }
    }

    // Down-gradient flow. Air flows from high toward low pressure (+gradient P points toward lows).
    // Pressure is purely synoptic. It comes from moving cells and the altitude lapse. The lapse is vertical
    // and has no horizontal gradient.
    //
    // This term is therefore the same for the full field and the cells-only field. The sea breeze below
    // separates them.
    private void AddGradientFlow(double x, double z, double totalHours, int excludeCell, ref double wx, ref double wz)
    {
        double d = WindFieldTuning.GradSampleDist;
        double gx = (CellPressureAt(x + d, z, totalHours, excludeCell)
            - CellPressureAt(x - d, z, totalHours, excludeCell)) / (2 * d);
        double gz = (CellPressureAt(x, z + d, totalHours, excludeCell)
            - CellPressureAt(x, z - d, totalHours, excludeCell)) / (2 * d);
        double gwx = WindFieldTuning.GradientWindScale * gx;
        double gwz = WindFieldTuning.GradientWindScale * gz;
        double gm = Math.Sqrt(gwx * gwx + gwz * gwz);
        if (gm > WindFieldTuning.GradMaxWind) { double s = WindFieldTuning.GradMaxWind / gm; gwx *= s; gwz *= s; }
        wx += gwx;
        wz += gwz;
    }

    // Sea breeze and land breeze. This is a thermally direct circulation from the terrain temperature
    // field, not from a pressure baseline pinned to the terrain. Surface air flows toward warmer air, into
    // the thermal low, which is up the temperature gradient. On a warm-season coast by day, the water is
    // cooler, so the flow runs inland (sea breeze).
    //
    // At night and in the cold season, the sign of TerrainThermal flips, and the flow reverses into a land breeze
    // with no extra code. The division by MagicNumbers.Current.Shared.Thermal.Amplitude normalizes the gradient, so
    // the gain stays valid if the deg C scale of that field changes. The term reads the world through
    // TerrainTempFunc.
    private void AddSeaBreeze(double x, double z, double totalHours, ref double wx, ref double wz)
    {
        double d = WindFieldTuning.SeaBreezeSampleDist;
        double inv = 1.0 / (2 * d * MagicNumbers.Current.Shared.Thermal.Amplitude);
        double tgx = (TerrainTempFunc!(x + d, z, totalHours) - TerrainTempFunc!(x - d, z, totalHours)) * inv;
        double tgz = (TerrainTempFunc!(x, z + d, totalHours) - TerrainTempFunc!(x, z - d, totalHours)) * inv;
        double bwx = WindFieldTuning.SeaBreezeGain * tgx;
        double bwz = WindFieldTuning.SeaBreezeGain * tgz;
        double bm = Math.Sqrt(bwx * bwx + bwz * bwz);
        if (bm > WindFieldTuning.SeaBreezeMaxWind) { double s = WindFieldTuning.SeaBreezeMaxWind
            / bm; bwx *= s; bwz *= s; }
        wx += bwx;
        wz += bwz;
    }

    #endregion

    #region Orographic Terrain Application

    /// <summary>
    /// Terrain interaction. Wind that climbs into a slope slows down (stagnation) and curves along the contour
    /// around the obstacle. Wind behind higher terrain upwind slows down in the lee wake.
    /// </summary>
    private void ApplyOrographic(ref double wx, ref double wz, double x, double z, out double orographicFactor)
    {
        orographicFactor = 1.0;
        double origSpd = Math.Sqrt(wx * wx + wz * wz);
        if (origSpd < 1e-4) return;
        double spd = origSpd;
        double dirx = wx, dirz = wz;
        Vec2Math.TryNormalize(ref dirx, ref dirz);

        Func<double, double, double> terrainHeightFunc = TerrainHeightFunc!;
        double d = OrographicTuning.OroGradDist;
        double h = terrainHeightFunc(x, z);
        if (h < OrographicTuning.OroHeightThreshold) return;
        double hx = (terrainHeightFunc(x + d, z) - terrainHeightFunc(x - d, z)) / (2 * d);
        double hz = (terrainHeightFunc(x, z + d) - terrainHeightFunc(x, z - d)) / (2 * d);
        double gmag = Math.Sqrt(hx * hx + hz * hz);

        // Windward. A climb into rising terrain slows the wind and deflects it along the contour toward lower ground.
        double along = dirx * hx + dirz * hz; // A value above 0 means uphill ahead.
        if (gmag > 1e-5 && along > 0)
        {
            double climb = along * OrographicTuning.OroSlopeSens;
            if (climb > 1) climb = 1;

            double cx = -hz / gmag, cz = hx / gmag; // The contour direction, perpendicular to the gradient.
            if (dirx * cx + dirz * cz < 0) { cx = -cx; cz = -cz; } // Keep the contour direction forward.
            double k = OrographicTuning.OroDeflection * climb;
            double ndx = dirx * (1 - k) + cx * k;
            double ndz = dirz * (1 - k) + cz * k;
            double nl = Math.Sqrt(ndx * ndx + ndz * ndz);
            if (nl > 1e-6) { dirx = ndx / nl; dirz = ndz / nl; }

            spd *= 1.0 - OrographicTuning.OroSlowdown * climb;
        }

        // Lee wake. If upwind terrain is much higher than here, the position is sheltered and the wind is low.
        double hUp = terrainHeightFunc(x - dirx * OrographicTuning.OroWakeProbe, z - dirz * OrographicTuning.OroWakeProbe);
        double rise = hUp - h;
        if (rise > OrographicTuning.OroWakeMinRise)
        {
            double wake = (rise - OrographicTuning.OroWakeMinRise) / OrographicTuning.OroWakeScale;
            if (wake > 1) wake = 1;
            spd *= 1.0 - OrographicTuning.OroWake * wake;
        }

        wx = dirx * spd;
        wz = dirz * spd;
        orographicFactor = spd / origSpd;
    }

    #endregion

    #region Front Pressure Falloff

    /// <summary>
    /// Returns the radial pressure falloff of one cell from <see cref="EllipseGeometry.Norm2"/>, which is 1.0
    /// on the elliptical boundary of the cell. The formula is <c>exp(-sqrt(norm2))</c>, not the gaussian
    /// <c>exp(-norm2)</c> of the circulation terms. Both agree exactly at the boundary (e^-1, about 0.37). This
    /// function has a much fatter tail, so the pressure differential of a system still has a meaning where its
    /// front lines are drawn. A front sits at <c>radius x reach</c>, and reach grows to <c>MaxFrontReach</c> = 3,
    /// so norm2 = 9. A gaussian gives e^-9 there, about 0.0001, four orders of magnitude down.
    ///
    /// Pressure, and everything that comes from it (weather coupling, isobars, map tint, gradient wind), was then
    /// dead along a mature front. This function gives e^-3, about 0.05, which is about 500x stronger.
    ///
    /// <c>FrontComputer</c> relies on an identity between reach and level that follows from this function.
    /// The contour at <c>radius x reach</c> sits at <c>|Strength| * PressureFalloff(reach^2)</c>, which is
    /// <c>|Strength| * e^-reach</c>. If this function changes, keep the two consistent.
    /// </summary>
    public static double PressureFalloff(double norm2) => Math.Exp(-Math.Sqrt(norm2));

    #endregion

    #region Cloud Drift

    /// <summary>
    /// Returns the accumulated wind drift in blocks of the cloud and precipitation texture at
    /// <paramref name="totalHours"/>. The method extrapolates it linearly from the last synced snapshot, as it
    /// does for cell positions. The server integrates the drift (see <c>WindFieldSimulation.AccumulateCloudDrift</c>)
    /// and syncs it, so both sides agree. They must agree. Otherwise the Doppler overlay would show rain
    /// where no rain falls.
    ///
    /// The GetRainCloudness prefix of <c>WeatherCoupling</c> uses it to offset the sample position, so the
    /// vanilla precipitation noise advects with the real wind. The vanilla field barely moves. Its noise
    /// samples at <c>posX/18 + totalDays*18</c> with no Z term, so the pattern slides due West at a hardcoded
    /// 324 blocks per day. It cannot move north or south, whatever the wind. That is about 30x slower than the
    /// cells advect (AdvectionSpeed, 400 blocks per hour), and in a fixed direction.
    /// </summary>
    public void CloudDriftAt(double totalHours, out double driftX, out double driftZ)
    {
        lock (CellsLock)
        {
            double elapsed = totalHours - CloudDriftHours;
            driftX = CloudDriftX + CloudDriftVelX * elapsed;
            driftZ = CloudDriftZ + CloudDriftVelZ * elapsed;
        }
    }

    /// <summary>The accumulated cloud drift at <see cref="CloudDriftHours"/> and its current rate (see
    /// <see cref="CloudDriftAt"/>). The drift has its own timestamp and does not use <see cref="AnchorHours"/>.
    /// The cell anchor moves whenever a cell spawns or expires, and that must not shift the drift integral.
    /// The snapshot expresses the drift relative to the anchor on the wire. Read and write these five fields
    /// under <see cref="CellsLock"/>.</summary>
    public double CloudDriftX, CloudDriftZ, CloudDriftVelX, CloudDriftVelZ, CloudDriftHours;

    #endregion

    #region Pressure Queries

    /// <summary>
    /// Returns the signed horizontal pressure, the sum of the moving cell contributions. + is low, - is high.
    /// It is a pure function of the synced cells, so the server and the client agree. The Y-aware
    /// <see cref="PressureAt(double,double,double,double)"/> adds the altitude lapse.
    /// </summary>
    public double CellPressureAt(double x, double z, double totalHours) => CellPressureAt(x, z, totalHours, -1);

    /// <summary>
    /// Same as <see cref="CellPressureAt(double,double,double)"/>, but can exclude one cell index. The result
    /// is the background field of every other system. The pressure gradient term of
    /// <see cref="WindAt(double,double,double)"/>
    /// uses
    /// it, so the simulation can advect a cell on the background flow without its own contribution.
    /// </summary>
    public double CellPressureAt(double x, double z, double totalHours, int excludeCell)
    {
        lock (CellsLock)
        {
            double p = 0;
            double elapsed = totalHours - AnchorHours;
            for (int i = 0; i < Cells.Count; i++)
            {
                if (i == excludeCell) continue;
                PressureCell cell = Cells[i];
                double dx = x - cell.XAt(elapsed);
                double dz = z - cell.ZAt(elapsed);
                p += cell.Strength * PressureFalloff(EllipseGeometry.Norm2(cell, dx, dz));
            }
            return p;
        }
    }

    #endregion

    #region Front Regime Classification

    /// <summary>
    /// Returns the share of the influence of nearby lows at a position, weighted by falloff and
    /// <see cref="PressureCell.StormLikelihood"/>. The share is split by the weather regime of each low:
    /// - Occluded: its cold front caught another pressure cell.
    /// - Stationary: its own velocity is near zero.
    /// - Moving: split into Warm and Cold by real geography, with the same leading and trailing convention
    ///   that <see cref="MovingFrontAngles"/> uses for the front lines.
    /// The result answers "what kind of front is this" for the intensity weighting (see
    /// <see cref="FrontRegimeBias.WeightedMean"/> and its callers in WeatherCoupling and DynamicWindModCommon).
    /// It does not trace the exact spatial extent of the storm band.
    /// </summary>
    public struct FrontRegimeBias
    {
        public double Cold;
        public double Warm;
        public double Occluded;
        public double Stationary;

        /// <summary>Returns the mean of the four regime multipliers, weighted by this bias. Returns
        /// <paramref name="fallback"/> where no front regime has weight.</summary>
        public readonly double WeightedMean(double occluded, double cold, double warm, double stationary,
            double fallback = 1.0)
        {
            double total = Cold + Warm + Occluded + Stationary;
            if (total <= 1e-6) return fallback;
            return (Occluded * occluded + Cold * cold + Warm * warm + Stationary * stationary) / total;
        }
    }

    /// <summary>Clamps the signed pressure to [-<c>PressureClamp</c>, +<c>PressureClamp</c>].</summary>
    public static double ClampPressure(double p) => Math.Clamp(p, -WindFieldTuning.PressureClamp,
        WindFieldTuning.PressureClamp);

    /// <summary>See <see cref="FrontRegimeBias"/>. Real fronts trail a low, so highs contribute nothing.</summary>
    public FrontRegimeBias FrontRegimeBiasAt(double x, double z, double totalHours)
    {
        lock (CellsLock)
        {
            var result = new FrontRegimeBias();
            double elapsed = totalHours - AnchorHours;
            foreach (var c in Cells)
            {
                if (!c.IsLow || c.StormLikelihood <= 0f) continue;

                double cx = c.XAt(elapsed);
                double cz = c.ZAt(elapsed);
                double dx = x - cx, dz = z - cz;
                double falloff = Math.Exp(-EllipseGeometry.Norm2(c, dx, dz));
                if (falloff < WindFieldTuning.FalloffCutoff) continue;

                // Also weight by the pressure strength of the cell, as CellTemperatureAt does. Otherwise a weak low
                // and an intense low at the same distance would change the mix of wind character equally. The mix is
                // Cold, Warm, Occluded and Stationary. The chosen gust multiplier would then not follow the strength
                // of the system that pushes the wind.
                double weight = falloff * c.StormLikelihood * Math.Max(0.2, Math.Abs(c.Strength));

                if (totalHours < c.OccludedUntilTotalHours) { result.Occluded += weight; continue; }

                double speed = Math.Sqrt(c.VelX * c.VelX + c.VelZ * c.VelZ);
                if (speed < WindFieldTuning.StationarySpeed) { result.Stationary += weight; continue; }

                // In a moving open-wave low, warm is leading and cold is trailing. These are the same
                // MovingFrontAngles axes that the two front lines of FrontComputer use. The weight splits smoothly by
                // how much closer this position projects toward one axis than the other. A Tanh curve covers a band
                // across the midline between the axes. It does not switch abruptly.
                MovingFrontAngles(c.VelX, c.VelZ, cz, out double warmAngle, out double coldAngle);
                double warmAlong = dx * Math.Cos(warmAngle) + dz * Math.Sin(warmAngle);
                double coldAlong = dx * Math.Cos(coldAngle) + dz * Math.Sin(coldAngle);
                double blendWidth = Math.Max(1.0, c.Radius) * WindFieldTuning.RegimeBlendWidthFactor;
                double warmFrac = 0.5 * (1.0 + Math.Tanh((warmAlong - coldAlong) / blendWidth));
                result.Warm += weight * warmFrac;
                result.Cold += weight * (1.0 - warmFrac);
            }
            return result;
        }
    }

    #endregion

    #region Air Mass Temperature

    /// <summary>
    /// Returns the falloff-weighted blend of the <see cref="PressureCell.AirMassTemp"/> of nearby cells, in
    /// [-1, 1]. A cold low and a warm high can both exist, so the value does not depend on the pressure sign.
    /// The weight of each cell is its footprint falloff times |Strength|, so stronger systems dominate their
    /// own air mass more. The method returns 0 (neutral) where no cell has real influence.
    /// DynamicWindModCommon.OnGetClimate uses it to shift the real temperature toward the local air mass.
    /// </summary>
    public double CellTemperatureAt(double x, double z, double totalHours)
    {
        lock (CellsLock)
        {
            double wSum = 0, tSum = 0;
            double elapsed = totalHours - AnchorHours;
            foreach (var cell in Cells)
            {
                double dx = x - cell.XAt(elapsed);
                double dz = z - cell.ZAt(elapsed);
                double falloff = Math.Exp(-EllipseGeometry.Norm2(cell, dx, dz));
                if (falloff < WindFieldTuning.FalloffCutoff) continue;
                double w = falloff * Math.Max(0.05, Math.Abs(cell.Strength));
                wSum += w;
                tSum += w * cell.AirMassTemp;
            }
            return wSum > 1e-6 ? tSum / wSum : 0.0;
        }
    }

    #endregion

    #region Water Proximity & Humidity

    /// <summary>
    /// Returns the "closeness to open water" in 0..1 at (x, z). It samples the connected
    /// <see cref="TerrainHeightFunc"/> against <see cref="SeaLevel"/>, with no flood search for each block.
    /// It samples a small ring of points at a few increasing radii. A ring with any sample below sea level adds
    /// its weight, and nearer rings weigh more. Coasts, lakes and wide rivers therefore count without an exact
    /// distance to the shore. Returns 0 if <see cref="TerrainHeightFunc"/> is not connected yet.
    /// </summary>
    public double WaterProximityAt(double x, double z)
    {
        Func<double, double, double>? h = TerrainHeightFunc;
        if (h == null) return 0.0;

        double best = 0.0;
        for (int r = 0; r < HumidityTuning.WaterProximityRadii.Length; r++)
        {
            double radius = HumidityTuning.WaterProximityRadii[r];
            bool found = false;
            for (int s = 0; s < HumidityTuning.WaterProximitySamplesPerRing; s++)
            {
                double angle = 2.0 * Math.PI * s / HumidityTuning.WaterProximitySamplesPerRing;
                double sx = x + radius * Math.Cos(angle);
                double sz = z + radius * Math.Sin(angle);
                if (h(sx, sz) < SeaLevel) { found = true; break; }
            }
            if (found && HumidityTuning.WaterProximityWeights[r] > best) best = HumidityTuning.WaterProximityWeights[r];
        }
        return best;
    }

    /// <summary>
    /// Returns the humidity at (x, z, totalHours) in [0, 1]. It is the sum of four terms:
    ///   - A baseline from the worldgen rainfall noise map (<see cref="TerrainHumidityFunc"/>).
    ///   - A water proximity boost (<see cref="WaterProximityAt"/>).
    ///   - A weather system term. Lows converge moist air and bring storms, and highs are dry subsidence.
    ///     The sign convention is the same as <see cref="CellPressureAt(double,double,double)"/>. A + value is low
    ///     and a - value is high.
    ///   - A fine deterministic noise term. It reuses <see cref="Meander"/> with a different scale and time
    ///     salt than the jetstream call.
    /// The value is deterministic from synced state, like <see cref="CellPressureAt(double,double,double)"/>
    /// and <see cref="CellTemperatureAt"/>, so it needs no separate network sync.
    /// </summary>
    public double HumidityAt(double x, double z, double totalHours)
    {
        double baseline = TerrainHumidityFunc?.Invoke(x, z, totalHours) ?? 0.5;
        double waterBoost = WaterProximityAt(x, z);
        double pressureTerm = ClampPressure(CellPressureAt(x, z, totalHours));
        double noise = Meander(x * HumidityTuning.NoiseSpatialSalt, z * HumidityTuning.NoiseSpatialSalt,
            totalHours * HumidityTuning.NoiseTimeSalt, HumidityTuning.NoiseFreq);

        double h = baseline
            + HumidityTuning.WaterProximityStrength * waterBoost
            + HumidityTuning.PressureStrength * pressureTerm
            + HumidityTuning.NoiseAmplitude * noise;

        return h < 0.0 ? 0.0 : (h > 1.0 ? 1.0 : h);
    }

    #endregion

    #region Altitude & Vertical Pressure

    /// <summary>
    /// Returns the signed pressure with the vertical lapse. Real air pressure falls with altitude, which this
    /// method reads as "more low" (+). Below sea level, nothing changes. At the build ceiling, the term reaches
    /// +<c>AltitudeMaxDrop</c>. The term has no horizontal gradient, so it never changes the wind. It
    /// changes only the displayed and weather-coupled pressure.
    /// </summary>
    public double PressureAt(double x, double y, double z, double totalHours)
        => CellPressureAt(x, z, totalHours) + AltitudeOffset(y);

    /// <summary>Returns the vertical pressure lapse at height <paramref name="y"/>. It is 0 at or below sea level
    /// and +AltitudeMaxDrop at the ceiling.</summary>
    public double AltitudeOffset(double y)
    {
        double span = WorldHeight - SeaLevel;
        if (span <= 0) return 0;
        double frac = (y - SeaLevel) / span;
        if (frac <= 0) return 0;
        if (frac > 1) frac = 1;
        return WindFieldTuning.AltitudeMaxDrop * frac; // + is low, because real pressure is lower aloft.
    }

    #endregion
}
