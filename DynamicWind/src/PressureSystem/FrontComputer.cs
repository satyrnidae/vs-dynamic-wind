// Computes pressure markers and weather front lines from the pressure cells, for the front map layer.

using System;
using System.Collections.Generic;
using System.Linq;
using DynamicWind.Config;
using DynamicWind.Utils;
using DynamicWind.WindSystem;
using Vintagestory.API.MathTools;

namespace DynamicWind.PressureSystem;

public enum FrontType { Cold, Warm, Stationary, Occluded, ColdOcclusion, WarmOcclusion }

/// <summary>A pressure system marker (the "H" or "L" letter) at the current effective center of a cell. It
/// holds the elliptical footprint of the cell (<see cref="Radius"/>, <see cref="RadiusMinor"/>,
/// <see cref="Orientation"/>). If the true center scrolls off screen, a renderer can clamp the marker to the
/// boundary of the system (see
/// <see cref="Utils.EllipseGeometry.RadiusToward(double,double,double,double,double)"/>). This is the same
/// boundary that the leading edge arc of a front traces (<see cref="FrontComputer.BuildLeadingEdgeArc"/>).
/// The icon therefore never shows the system farther ahead than its influence reaches.</summary>
public struct FrontMarker
{
    public double X;
    public double Z;
    public bool IsHigh;
    public float Radius;
    public float RadiusMinor;
    public float Orientation;
}

/// <summary>
/// A weather front for one low pressure system. Highs carry no fronts (see FrontComputer). A front has
/// one of these types:
///   - Warm or Cold: one of the two lines of a moving low.
///   - Stationary: the line toward the nearest significant neighbor.
///   - Occluded, ColdOcclusion or WarmOcclusion: the line toward the pressure cell that the cold front
///     caught.
/// Every front is an open polyline (<see cref="Points"/>), never a closed loop. On a flat map that is not
/// global, a front reads as a boundary that sweeps across the land, not as a ring. This is also true if the
/// system barely advances. <see cref="Strength"/> (|cell strength|) scales how prominent the front looks.
/// </summary>
public struct FrontLine
{
    public FrontType Type;
    public float Strength;

    // The elliptical leading edge of the low in world space, not its center (see
    // FrontComputer.BuildLeadingEdgeArc and EllipseGeometry.RadiusToward).
    public Vec2d[] Points;
    // The cumulative arc length along Points (CumulativeLength[0] == 0, CumulativeLength[^1] == total length).
    // The code computes it once together with Points, so SampleAt does not build it again on every call.
    public double[] CumulativeLength;
    // The unit direction in which this front advances. By convention, the pips and triangles of a front
    // point the way that it advances.
    //   - Warm and Cold: the travel direction of the low.
    //   - Stationary: the velocity of the neighbor relative to this low. The velocity of the low itself is
    //     near zero by definition.
    //   - Occlusion: the travel direction, or the catch direction when that is near zero.
    // The poleward or equatorward bias direction is not used here. It can lie almost parallel to the tangent
    // of the curve. Both tangent perpendiculars then have a dot product near zero, and the facing side is
    // arbitrary. At every sample, the symbol faces the local tangent perpendicular that best aligns with
    // this direction (see <see cref="ChooseFacing"/>).
    public double RefX, RefZ;
}

/// <summary>
/// Derives weather fronts from the synced and saved pressure cell field only. It is a pure, deterministic
/// function of <see cref="WindField.CellPressureAt(double,double,double)"/>.
/// The client computes the fronts from the synced cells, and the
/// fronts survive world reloads exactly as the cells do. Live weather sampling has state and depends on the side, and
/// it made fronts jump on every reload.
///
/// Only low cells carry fronts. A real high is fair-weather subsidence with no frontal boundary.
///   - A moving low renders the classic Norwegian cyclone pair. The warm front leads the travel direction
///     of the low and tilts poleward, where warm air overruns. The cold front trails the low and tilts
///     equatorward, where cold air digs in. Each line is an arc of the edge of the low. See the moving
///     branch of <see cref="Compute"/> and <see cref="WindField.PolewardZSign"/>.
///   - A near-stationary low renders one line toward its nearest significant neighbor, flagged Stationary.
///     A real stationary front sits on that connecting line.
///   - A low in occlusion (see WindFieldSimulation.ApplyOcclusion) renders one line toward the pressure cell
///     that its cold front caught. <see cref="PressureCell.OcclusionKind"/> selects Occluded, ColdOcclusion
///     or WarmOcclusion.
/// Highs get an H marker and no front line. Every significant cell gets a marker.
/// </summary>
public static class FrontComputer
{
    private static MagicNumbers.FrontMapGroup FrontMapTuning => MagicNumbers.Current.Client.FrontMap;
    private static MagicNumbers.WindFieldGroup WindFieldTuning => MagicNumbers.Current.Shared.WindField;

    #region Constants

    // Warm and cold front tracing. The line traces the elliptical boundary of the pressure cell across a wide
    // angular span. The span centers on the bias direction. The bias direction is the travel heading for warm and
    // cold fronts. It is the catch direction for occluded fronts and the bearing to the neighbor for stationary
    // fronts. The ColdFrontReach or WarmFrontReach of the side scales the boundary outward.
    //
    // A front is the edge of the system and grows with the reach. It never marches freely or wobbles beyond that
    // edge.
    //
    // Two earlier approaches failed. An explicit Bezier join to a neighboring low could self-intersect or collapse
    // when systems sat close together. A free march with pressure gradient deflection and a sine "wobble" read as
    // jagged noise when cells grew to synoptic scale. This elliptical contour replaced both.
    // The half-span of the
    // leading edge arc.
    private static double ArcHalfAngle => FrontMapTuning.ArcHalfAngleDeg * Math.PI / 180.0;

    #endregion

    #region Public API

    public static void Compute(WindField field, double totalHours, List<FrontMarker> markers, List<FrontLine> lines)
    {
        markers.Clear();
        lines.Clear();
        lock (field.CellsLock)
        {
            if (field.Cells.Count == 0) return;

            double elapsed = totalHours - field.AnchorHours;

            // First pass. Find the effective positions and the significant cells first. The nearest neighbor lookup
            // below can then see every cell, independent of its list index.
            var systems = new Systems(new double[field.Cells.Count], new double[field.Cells.Count], []);
            var lowIndices = FindSystems(field, elapsed, systems, markers);

            foreach (int i in lowIndices)
            {
                PressureCell c = field.Cells[i];
                var low = new Low(field, totalHours, elapsed, i, c, systems.X[i], systems.Z[i]);
                double speed = Math.Sqrt(c.VelX * c.VelX + c.VelZ * c.VelZ);

                double center = field.CellPressureAt(low.X, low.Z, totalHours);
                if (Math.Abs(center) < FrontMapTuning.MarkerMinStrength) continue;

                if (totalHours < c.OccludedUntilTotalHours) AddOccludedLine(low, speed, lines);
                else if (speed < WindFieldTuning.StationarySpeed) AddStationaryLine(low, systems, lines);
                else AddWaveLines(low, speed, lines);
            }
        }
    }

    /// <summary>The effective positions of the cells and the indices of those that can get a marker.</summary>
    private readonly record struct Systems(double[] X, double[] Z, List<int> Significant);

    /// <summary>One low and its effective position at the time of the computation.</summary>
    private readonly record struct Low(WindField Field, double TotalHours, double Elapsed, int Index,
        PressureCell Cell, double X, double Z);

    /// <summary>Fills <paramref name="systems"/> and the markers. Returns the indices of the lows.</summary>
    private static List<int> FindSystems(WindField field, double elapsed, Systems systems, List<FrontMarker> markers)
    {
        var lowIndices = new List<int>();
        for (int i = 0; i < field.Cells.Count; i++)
        {
            PressureCell c = field.Cells[i];
            if (Math.Abs(c.Strength) < FrontMapTuning.MarkerMinStrength) continue;
            systems.X[i] = c.XAt(elapsed);
            systems.Z[i] = c.ZAt(elapsed);
            markers.Add(new FrontMarker
            {
                X = systems.X[i], Z = systems.Z[i], IsHigh = !c.IsLow,
                Radius = c.Radius, RadiusMinor = c.RadiusMinor, Orientation = c.Orientation
            });

            systems.Significant.Add(i);
            if (c.IsLow) lowIndices.Add(i);
        }
        return lowIndices;
    }

    // Occluded. The cold front caught another pressure cell on the equatorward side (see
    // WindFieldSimulation.ApplyOcclusion). The low renders one open curve toward that side,
    // with the cold or warm symbol from PressureCell.OcclusionKind. Unset uses the generic
    // occluded symbol, for example in a save from before that field existed.
    private static void AddOccludedLine(in Low low, double speed, List<FrontLine> lines)
    {
        PressureCell c = low.Cell;
        FrontType occType = c.OcclusionKind switch
        {
            PressureCell.OcclusionKindCold => FrontType.ColdOcclusion,
            PressureCell.OcclusionKindWarm => FrontType.WarmOcclusion,
            _ => FrontType.Occluded
        };

        double occPoleAngle = low.Field.PolewardZSign(low.Z) > 0 ? Math.PI / 2.0 : -Math.PI / 2.0;
        double coldAngle = occPoleAngle + Math.PI; // Equatorward, the catching side.

        Vec2d[] occPts = BuildFrontLine(low, coldAngle, c.ColdFrontReach);

        // Use the travel direction of the low where it has a meaning. An occluded low can be almost
        // stationary, so the code then uses the catch direction and does not divide by a near-zero speed.
        NormalizeOrFallback(c.VelX, c.VelZ, speed, coldAngle, out double occRefX, out double occRefZ);

        lines.Add(MakeLine(occType, Math.Abs(c.Strength), occPts, occRefX, occRefZ));
    }

    // Stationary. A real stationary front sits on the boundary between two systems, which does
    // not advance. It is not a closed loop around one system. The low renders one open curve
    // toward its nearest significant neighbor, or toward a fallback direction if it is isolated.
    // Its facing follows the movement of that connecting line.
    //
    // That movement is the velocity of the neighbor relative to this low. The velocity of the low
    // itself is near zero by definition, so it is not a useful facing reference.
    private static void AddStationaryLine(in Low low, in Systems systems, List<FrontLine> lines)
    {
        PressureCell c = low.Cell;
        int neighbor = FindNearestSignificantCell(systems.Significant, low.Index, systems.X, systems.Z);
        double fallbackAngle = low.Field.PolewardZSign(low.Z) > 0 ? Math.PI / 2.0 : -Math.PI / 2.0;
        double bearingAngle = neighbor >= 0
            ? Math.Atan2(systems.Z[neighbor] - low.Z, systems.X[neighbor] - low.X)
            : fallbackAngle;
        float statReach = (c.ColdFrontReach + c.WarmFrontReach) * 0.5f;

        Vec2d[] statPts = BuildFrontLine(low, bearingAngle, statReach);

        double relVelX = neighbor >= 0 ? low.Field.Cells[neighbor].VelX - c.VelX : Math.Cos(bearingAngle);
        double relVelZ = neighbor >= 0 ? low.Field.Cells[neighbor].VelZ - c.VelZ : Math.Sin(bearingAngle);
        double relSpeed = Math.Sqrt(relVelX * relVelX + relVelZ * relVelZ);
        NormalizeOrFallback(relVelX, relVelZ, relSpeed, bearingAngle, out double statRefX, out double statRefZ);

        lines.Add(MakeLine(FrontType.Stationary, Math.Abs(c.Strength), statPts, statRefX, statRefZ));
    }

    // Moving, open wave. A mature wave low shows two fronts at the same time, as in the classic Norwegian
    // cyclone model. The warm front leads and the cold front trails.
    //
    // Each line tilts off the pure travel axis toward its real-world side. The warm front tilts poleward,
    // where warm air overruns. The cold front tilts equatorward, where cold air digs in. The result is
    // the classic "comma" shape, not two lines exactly opposite each other.
    //
    // WindField.MovingFrontAngles is the single source for this split. FrontRegimeBiasAt also uses it, so
    // the precipitation type weighting follows the same two edges. WarmFrontReach and ColdFrontReach grow
    // at different rates (see "Front reach" in CLAUDE.md), so each side has its own extent.
    private static void AddWaveLines(in Low low, double speed, List<FrontLine> lines)
    {
        PressureCell c = low.Cell;
        float strength = Math.Abs(c.Strength);
        low.Field.MovingFrontAngles(c.VelX, c.VelZ, low.Z, out double waveWarmAngle, out double waveColdAngle);

        Vec2d[] warmPts = BuildFrontLine(low, waveWarmAngle, c.WarmFrontReach);
        Vec2d[] coldPts = BuildFrontLine(low, waveColdAngle, c.ColdFrontReach);

        double refX = c.VelX / speed, refZ = c.VelZ / speed; // speed >= StationarySpeed here, so never zero.

        lines.Add(MakeLine(FrontType.Warm, strength, warmPts, refX, refZ));
        lines.Add(MakeLine(FrontType.Cold, strength, coldPts, refX, refZ));
    }

    #endregion

    #region Line-Building Helpers

    /// <summary>Normalizes (vx, vz), with the known length <paramref name="len"/>, to a unit vector. If the
    /// vector is too near zero to normalize safely, the method returns the unit vector at
    /// <paramref name="fallbackAngle"/>. The reference velocity of a front can be almost stationary (see the
    /// Occluded and Stationary branches above).</summary>
    private static void NormalizeOrFallback(double vx, double vz, double len, double fallbackAngle,
        out double nx, out double nz)
    {
        if (len > 1e-6) { nx = vx / len; nz = vz / len; }
        else { nx = Math.Cos(fallbackAngle); nz = Math.Sin(fallbackAngle); }
    }

    /// <summary>Builds a computed <see cref="FrontLine"/> from its traced points. All four branches in
    /// <see cref="Compute"/> (Occluded, Stationary, Warm, Cold) use it.</summary>
    private static FrontLine MakeLine(FrontType type, float strength, Vec2d[] pts, double refX, double refZ) => new()
    {
        Type = type,
        Strength = strength,
        Points = pts,
        CumulativeLength = BuildCumulative(pts),
        RefX = refX,
        RefZ = refZ
    };

    /// <summary>Returns the Euclidean distance between two curve points. Every polyline length sum below uses
    /// it, so no call site has its own copy of the formula.</summary>
    private static double SegmentLength(Vec2d a, Vec2d b)
    {
        double dx = b.X - a.X, dz = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dz * dz);
    }

    private static double PolylineLength(Vec2d[] pts)
    {
        double length = 0;
        for (int i = 1; i < pts.Length; i++) length += SegmentLength(pts[i - 1], pts[i]);
        return length;
    }

    /// <summary>Computes the cumulative arc length along the points of an open curve once.
    /// <see cref="SampleAt"/> reuses it in O(1) and does not build it again for each sample.</summary>
    private static double[] BuildCumulative(Vec2d[] pts)
    {
        var cumLen = new double[pts.Length];
        for (int i = 1; i < pts.Length; i++)
            cumLen[i] = cumLen[i - 1] + SegmentLength(pts[i - 1], pts[i]);
        return cumLen;
    }

    /// <summary>Finds the nearest other significant cell to <paramref name="self"/> in any direction, low or
    /// high. <paramref name="candidateIndices"/> must be <c>significantIndices</c>. That list holds every cell that
    /// can get a marker. A Stationary low uses the result as the target of its connecting line. Unlike a warm or cold
    /// front, that target can be on any side. Returns -1 if the field has no other significant cell.</summary>
    private static int FindNearestSignificantCell(List<int> candidateIndices, int self, double[] ex, double[] ez)
    {
        int best = -1;
        double bestDist = double.MaxValue;
        foreach (var j in candidateIndices)
        {
            if (j == self) continue;
            double dx = ex[j] - ex[self], dz = ez[j] - ez[self];
            double dist = Math.Sqrt(dx * dx + dz * dz);
            if (dist < bestDist) { bestDist = dist; best = j; }
        }
        return best;
    }

    #endregion

    #region Isolated-Cell Arc Tracing

    /// <summary>Samples <c>ArcStepCount</c>+1 points along the elliptical boundary of the pressure
    /// cell. It uses <see cref="EllipseGeometry.RadiusToward(PressureCell,double,double)"/>,
    /// so an elongated, oriented cell gets its true
    /// edge and not a circle. The samples span <see cref="ArcHalfAngle"/> to each side of
    /// <paramref name="biasAngle"/>. <paramref name="reach"/> (ColdFrontReach or WarmFrontReach) scales the
    /// boundary radius.
    ///
    /// The reach grows over the life of the front, so the traced edge visibly grows with it. This arc is the whole
    /// front line, with no free march and no added noise. A real synoptic chart also draws a front along the boundary
    /// of the system and not as an arbitrary curve away from it.</summary>
    private static Vec2d[] BuildLeadingEdgeArc(PressureCell cell, double ex, double ez, double biasAngle, float reach)
    {
        var pts = new Vec2d[FrontMapTuning.ArcStepCount + 1];
        for (int s = 0; s <= FrontMapTuning.ArcStepCount; s++)
        {
            double t = (double)s / FrontMapTuning.ArcStepCount;
            double angle = biasAngle - ArcHalfAngle + t * (2.0 * ArcHalfAngle);
            double dirX = Math.Cos(angle), dirZ = Math.Sin(angle);
            double r = EllipseGeometry.RadiusToward(cell, dirX, dirZ) * Math.Max(1.0, reach);
            pts[s] = new Vec2d(ex + dirX * r, ez + dirZ * r);
        }
        return pts;
    }

    /// <summary>Builds the line of one front. If the cell of <paramref name="low"/> is isolated, the method uses the
    /// cheap single-cell analytic arc (<see cref="BuildLeadingEdgeArc"/>). If the cell clearly overlaps another
    /// significant cell, it uses the marching squares trace of the real combined field
    /// (<see cref="BuildFrontLineViaOverlap"/>). See <c>OverlapDistanceFactor</c>.</summary>
    private static Vec2d[] BuildFrontLine(in Low low, double biasAngle, float reach)
    {
        double ownRadius = Math.Max(low.Cell.Radius, low.Cell.RadiusMinor);
        if (HasSignificantOverlap(low, ownRadius)) return BuildFrontLineViaOverlap(low, ownRadius, biasAngle, reach);
        return BuildLeadingEdgeArc(low.Cell, low.X, low.Z, biasAngle, reach);
    }

    /// <summary>Returns true if another significant cell is close to the cell of <paramref name="low"/>.
    /// The single-cell analytic arc then does not match the summed pressure field. The check compares the distance
    /// between the centers with the sum of the major-axis radii of the two cells, scaled by
    /// <c>OverlapDistanceFactor</c>. It is approximate on purpose and ignores the ellipse orientation. It only decides
    /// if the more expensive marching squares path runs. It does not affect the traced geometry.</summary>
    private static bool HasSignificantOverlap(in Low low, double ownRadius)
        => OverlappingCells(low, ownRadius).Any();

    /// <summary>Returns the center and the major-axis radius of each significant cell that overlaps
    /// <paramref name="low"/>. See <see cref="HasSignificantOverlap"/> for the test.</summary>
    private static IEnumerable<(double X, double Z, double Radius)> OverlappingCells(Low low, double ownRadius)
    {
        List<PressureCell> cells = low.Field.Cells;
        for (int j = 0; j < cells.Count; j++)
        {
            if (j == low.Index) continue;
            PressureCell o = cells[j];
            if (Math.Abs(o.Strength) < FrontMapTuning.MarkerMinStrength) continue;
            double ox = o.XAt(low.Elapsed), oz = o.ZAt(low.Elapsed);
            double dx = ox - low.X, dz = oz - low.Z;
            double oRadius = Math.Max(o.Radius, o.RadiusMinor);
            double threshold = (ownRadius + oRadius) * FrontMapTuning.OverlapDistanceFactor;
            if (dx * dx + dz * dz < threshold * threshold) yield return (ox, oz, oRadius);
        }
    }

    #endregion

    #region Overlap Tracing (Marching Squares)

    /// <summary>
    /// Traces the line of this front from the real combined pressure field of every cell, not only
    /// the cell of <paramref name="low"/>, with <see cref="MarchingSquares"/>. The method is for the case where the
    /// footprint of a nearby system makes the single-cell analytic ellipse visibly wrong. The ellipse would
    /// then cross through the other system and miss the real merged or pinched boundary between them.
    ///
    /// The target level follows from the radius scaling of the analytic arc. A boundary radius that
    /// <paramref name="reach"/> scales equals a contour at <c>|Strength| * WindField.PressureFalloff(reach^2)</c>.
    /// The reason is that the <c>norm2</c> of the elliptical falloff is exactly reach^2 at radius x reach.
    ///
    /// Reach therefore still sets how far out the front sits, as a pressure level and not as a radius multiplier.
    /// Both formulas agree exactly at reach = 1. This method must call <see cref="WindField.PressureFalloff"/> and
    /// must not copy its formula. Otherwise the traced contour can land at a different radius than the analytic arc
    /// that it falls back to.
    ///
    /// The method samples a local grid once and marches it at that level. The grid covers the footprint of
    /// this cell and of each cell that it overlaps, not the whole map. A wedge around
    /// <paramref name="biasAngle"/> (as wide as <see cref="ArcHalfAngle"/>) filters the raw segments. The
    /// method also drops segments farther than <c>OverlapWedgeMaxDistFactor</c> x radius from the
    /// center of the cell of <paramref name="low"/>. An unrelated contour in the box, such as the far side of the
    /// neighbor, is therefore never picked up.
    ///
    /// The method chains the filtered segments into polylines (<see cref="MarchingSquares.ChainSegments"/>) and
    /// returns the longest chain. If the grid was too coarse to catch anything in the wedge, it falls back to the
    /// analytic arc.
    /// </summary>
    private static Vec2d[] BuildFrontLineViaOverlap(in Low low, double ownRadius, double biasAngle, float reach)
    {
        PressureCell cell = low.Cell;
        double cx = low.X, cz = low.Z;
        double absStrength = Math.Abs(cell.Strength);
        double signedLevel = Math.Sign(cell.Strength) * absStrength * WindField.PressureFalloff((double)reach * reach);

        // Local sample box. It covers the footprint of this cell and grows to include each cell that it overlaps. The
        // box edge therefore does not cut off the merged or pinched boundary between them.
        double boxHalf = ownRadius * Math.Max(FrontMapTuning.OverlapBoxMarginFactor,
            reach + FrontMapTuning.OverlapBoxReachPad);
        double minX = cx - boxHalf, maxX = cx + boxHalf;
        double minZ = cz - boxHalf, maxZ = cz + boxHalf;
        foreach ((double ox, double oz, double oRadius) in OverlappingCells(low, ownRadius))
        {
            minX = Math.Min(minX, ox - oRadius); maxX = Math.Max(maxX, ox + oRadius);
            minZ = Math.Min(minZ, oz - oRadius); maxZ = Math.Max(maxZ, oz + oRadius);
        }

        double spanX = maxX - minX, spanZ = maxZ - minZ;
        double step = Math.Max(spanX, spanZ) / FrontMapTuning.OverlapGridResolution;
        if (step < 1.0) step = 1.0;
        while ((spanX / step) * (spanZ / step) > FrontMapTuning.OverlapGridMaxCells) step *= 1.5;

        int nx = (int)Math.Ceiling(spanX / step) + 2;
        int nz = (int)Math.Ceiling(spanZ / step) + 2;
        var values = new float[nx * nz];
        for (int j = 0; j < nz; j++)
            for (int i = 0; i < nx; i++)
                values[j * nx + i] = (float)low.Field.CellPressureAt(minX + i * step, minZ + j * step, low.TotalHours);

        List<MarchingSquares.Segment> rawSegs = MarchingSquares.Trace(values, nx, nz, minX, minZ, step, signedLevel);

        double maxDist = ownRadius * FrontMapTuning.OverlapWedgeMaxDistFactor;
        var filtered = new List<MarchingSquares.Segment>(rawSegs.Count);
        foreach (MarchingSquares.Segment seg in rawSegs)
        {
            double mx = (seg.A.X + seg.B.X) * 0.5, mz = (seg.A.Y + seg.B.Y) * 0.5;
            double dx = mx - cx, dz = mz - cz;
            if (dx * dx + dz * dz > maxDist * maxDist) continue;
            double angle = Math.Atan2(dz, dx);
            double diff = AngleMath.AngleDiff(biasAngle, angle);
            if (Math.Abs(diff) > ArcHalfAngle) continue;
            filtered.Add(seg);
        }
        if (filtered.Count == 0) return BuildLeadingEdgeArc(cell, cx, cz, biasAngle, reach);

        List<Vec2d[]> chains = MarchingSquares.ChainSegments(filtered,
            step * FrontMapTuning.OverlapChainMergeStepFactor);
        Vec2d[] best = chains[0];
        double bestLen = PolylineLength(best);
        for (int k = 1; k < chains.Count; k++)
        {
            double len = PolylineLength(chains[k]);
            if (len > bestLen) { bestLen = len; best = chains[k]; }
        }
        return best;
    }

    #endregion

    #region Curve Sampling (Public)

    /// <summary>Returns the +/-90 deg perpendicular of a normalized tangent that best aligns with
    /// <paramref name="refX"/>/<paramref name="refZ"/>. That reference is the advance direction of the front,
    /// because real front symbols point in the direction in which the front advances. Rendering
    /// (<see cref="SampleAt"/>) uses it, so a front symbol keeps the correct orientation along the whole
    /// curve. The choice becomes almost degenerate when the tangent of the curve is nearly parallel to the
    /// reference. Both candidates then align almost equally.</summary>
    private static void ChooseFacing(double tanX, double tanZ, double refX, double refZ, out double faceX, out double faceZ)
    {
        double p1X = -tanZ, p1Z = tanX;
        double p2X = tanZ, p2Z = -tanX;
        if (p1X * refX + p1Z * refZ >= p2X * refX + p2Z * refZ) { faceX = p1X; faceZ = p1Z; }
        else { faceX = p2X; faceZ = p2Z; }
    }

    /// <summary>Returns the total drawable world-space length of the traced polyline of a front.</summary>
    public static double CurveLength(in FrontLine f) => PolylineLength(f.Points);

    /// <summary>
    /// Samples the curve uniformly. <paramref name="t"/> in [0,1] spans the whole open curve. The method returns the
    /// exact world position on the traced polyline, with no noise or wobble. A front is the edge of its system (see
    /// <see cref="BuildLeadingEdgeArc"/>). It also returns the local facing angle. That angle is the tangent
    /// perpendicular that best matches <see cref="FrontLine.RefX"/>/<see cref="FrontLine.RefZ"/> (see
    /// <see cref="ChooseFacing"/>).
    /// </summary>
    public static void SampleAt(in FrontLine f, double t, out double wx, out double wz, out double facingAngle)
    {
        Vec2d[] pts = f.Points;
        if (pts.Length < 2)
        {
            wx = pts.Length == 1 ? pts[0].X : 0;
            wz = pts.Length == 1 ? pts[0].Y : 0;
            facingAngle = 0;
            return;
        }

        double[] cumLen = f.CumulativeLength ?? BuildCumulative(pts);
        double target = t * cumLen[pts.Length - 1];
        int seg = 0;
        while (seg < pts.Length - 2 && cumLen[seg + 1] < target) seg++;
        double segLen = cumLen[seg + 1] - cumLen[seg];
        double frac = segLen > 1e-9 ? (target - cumLen[seg]) / segLen : 0;

        double tanX = pts[seg + 1].X - pts[seg].X, tanZ = pts[seg + 1].Y - pts[seg].Y;
        double tanLen = Math.Sqrt(tanX * tanX + tanZ * tanZ);
        if (tanLen > 1e-9) { tanX /= tanLen; tanZ /= tanLen; }

        wx = pts[seg].X + (pts[seg + 1].X - pts[seg].X) * frac;
        wz = pts[seg].Y + (pts[seg + 1].Y - pts[seg].Y) * frac;

        ChooseFacing(tanX, tanZ, f.RefX, f.RefZ, out double faceX, out double faceZ);
        facingAngle = Math.Atan2(faceZ, faceX);
    }

    #endregion
}
