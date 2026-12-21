// Marching-squares contour tracing over a regular scalar grid, for isobars and front lines.

using System;
using System.Collections.Generic;
using Vintagestory.API.MathTools;

namespace DynamicWind.Utils;

/// <summary>
/// Generic marching squares contour extraction over a regular scalar grid. Two classes use it:
/// - <see cref="Client.MapLayers.FrontMapLayer"/> traces isobars over the whole visible viewport.
/// - <see cref="PressureSystem.FrontComputer"/> traces front lines where the footprints of two cells
///   overlap. There, the single-cell analytic ellipse
///   (<see cref="EllipseGeometry.RadiusToward(PressureCell,double,double)"/>) no longer matches the summed
///   pressure field.
/// The class has no game-specific knowledge. The caller supplies the sampled grid and gets raw, unordered
/// line segments at a target level.
/// </summary>
internal static class MarchingSquares
{
    public readonly struct Segment
    {
        public readonly Vec2d A, B;
        public Segment(Vec2d a, Vec2d b) { A = a; B = b; }
    }

    /// <summary>
    /// Traces every crossing of <paramref name="level"/> in a regular grid of
    /// <paramref name="nx"/> x <paramref name="nz"/> samples. The grid is row-major with x fastest.
    /// <paramref name="values"/>[j*nx+i] is the sample at the world position
    /// (<paramref name="originX"/> + i*<paramref name="step"/>, <paramref name="originZ"/> + j*<paramref
    /// name="step"/>).
    /// The method returns disconnected 2-point segments from the standard 16-case table. The average of the
    /// four corners resolves the two ambiguous diagonal cases (5 and 10). A caller that needs one ordered
    /// polyline must pass the result through <see cref="ChainSegments"/>. Front lines need this, because they
    /// place symbols by arc length. A caller that draws each segment as a separate stroke, for example the
    /// isobars, can use the raw list.
    /// </summary>
    public static List<Segment> Trace(float[] values, int nx, int nz, double originX, double originZ, double step, double level)
    {
        var segments = new List<Segment>();
        for (int j = 0; j < nz - 1; j++)
        {
            for (int i = 0; i < nx - 1; i++)
            {
                double v00 = values[j * nx + i];           // Bottom left.
                double v10 = values[j * nx + i + 1];       // Bottom right.
                double v11 = values[(j + 1) * nx + i + 1]; // Top right.
                double v01 = values[(j + 1) * nx + i];     // Top left.

                int caseIdx = 0;
                if (v00 > level) caseIdx |= 1;
                if (v10 > level) caseIdx |= 2;
                if (v11 > level) caseIdx |= 4;
                if (v01 > level) caseIdx |= 8;
                if (caseIdx == 0 || caseIdx == 15) continue; // All corners are below or above. No crossing.

                double x0 = originX + i * step, x1 = x0 + step;
                double z0 = originZ + j * step, z1 = z0 + step;

                Vec2d Bottom() => new(Lerp(x0, x1, v00, v10, level), z0);
                Vec2d Top() => new(Lerp(x0, x1, v01, v11, level), z1);
                Vec2d Left() => new(x0, Lerp(z0, z1, v00, v01, level));
                Vec2d Right() => new(x1, Lerp(z0, z1, v10, v11, level));

                switch (caseIdx)
                {
                    case 1: case 14: segments.Add(new Segment(Left(), Bottom())); break;
                    case 2: case 13: segments.Add(new Segment(Bottom(), Right())); break;
                    case 3: case 12: segments.Add(new Segment(Left(), Right())); break;
                    case 4: case 11: segments.Add(new Segment(Right(), Top())); break;
                    case 6: case 9: segments.Add(new Segment(Bottom(), Top())); break;
                    case 7: case 8: segments.Add(new Segment(Left(), Top())); break;
                    case 5: // Ambiguous diagonal. Bottom left and top right are above the level.
                        if ((v00 + v10 + v11 + v01) * 0.25 > level)
                        { segments.Add(new Segment(Left(), Top())); segments.Add(new Segment(Bottom(), Right())); }
                        else
                        { segments.Add(new Segment(Left(), Bottom())); segments.Add(new Segment(Right(), Top())); }
                        break;
                    case 10: // Ambiguous diagonal. Bottom right and top left are above the level.
                        if ((v00 + v10 + v11 + v01) * 0.25 > level)
                        { segments.Add(new Segment(Left(), Bottom())); segments.Add(new Segment(Right(), Top())); }
                        else
                        { segments.Add(new Segment(Left(), Top())); segments.Add(new Segment(Bottom(), Right())); }
                        break;
                }
            }
        }
        return segments;
    }

    private static double Lerp(double a, double b, double va, double vb, double level)
    {
        double t = Math.Abs(vb - va) > 1e-9 ? (level - va) / (vb - va) : 0.5;
        if (t < 0) t = 0; else if (t > 1) t = 1;
        return a + (b - a) * t;
    }

    /// <summary>Joins an unordered set of segments into continuous polylines. The greedy method matches
    /// endpoints that are within <paramref name="mergeEps"/> world units of each other. Segments that share a
    /// grid edge produce the same interpolated endpoints, apart from floating-point error, so a tolerance at
    /// grid-cell scale is enough. The cost is O(n^2) in the segment count. That is acceptable for the small
    /// local segment sets that <see cref="PressureSystem.FrontComputer"/> traces around one overlapping cell
    /// pair. The method is not for isobars, which have much larger segment sets and need no order.</summary>
    public static List<Vec2d[]> ChainSegments(List<Segment> segments, double mergeEps)
    {
        var used = new bool[segments.Count];
        var chains = new List<Vec2d[]>();
        for (int start = 0; start < segments.Count; start++)
        {
            if (used[start]) continue;
            used[start] = true;
            var chain = new List<Vec2d> { segments[start].A, segments[start].B };
            bool extended = true;
            while (extended)
            {
                extended = false;
                for (int k = 0; k < segments.Count; k++)
                {
                    if (used[k]) continue;
                    Segment s = segments[k];
                    if (Near(chain[^1], s.A, mergeEps)) { chain.Add(s.B); used[k] = true; extended = true; }
                    else if (Near(chain[^1], s.B, mergeEps)) { chain.Add(s.A); used[k] = true; extended = true; }
                    else if (Near(chain[0], s.A, mergeEps)) { chain.Insert(0, s.B); used[k] = true; extended = true; }
                    else if (Near(chain[0], s.B, mergeEps)) { chain.Insert(0, s.A); used[k] = true; extended = true; }
                }
            }
            chains.Add(chain.ToArray());
        }
        return chains;
    }

    private static bool Near(Vec2d a, Vec2d b, double eps)
    {
        double dx = a.X - b.X, dz = a.Y - b.Y;
        return dx * dx + dz * dz <= eps * eps;
    }
}
