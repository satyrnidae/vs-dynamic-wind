// World map layer that draws pressure markers, weather fronts and isobars.

using System;
using System.Collections.Generic;
using DynamicWind.Config;
using DynamicWind.PressureSystem;
using DynamicWind.Utils;
using DynamicWind.WindSystem;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind.Client.MapLayers;

/// <summary>
/// Synoptic weather front overlay on the world map. The minimap does not show it. It draws surface analysis
/// symbols from the synced pressure field through <see cref="FrontComputer"/>.
///
/// Each system gets an "H" or "L" letter. The letter sits at the true center of the system when that center
/// is on screen. Otherwise, the letter moves to the edge of the system ellipse that faces the viewport (see
/// <see cref="Utils.EllipseGeometry.RadiusToward(double,double,double,double,double)"/>). That edge is the
/// same boundary that the leading edge arc of a front traces. If the edge is also off screen, the layer
/// skips the letter. Cell radii are large, so a center is often off the map.
///
/// The letter must never show a system farther ahead than its influence reaches. The layer draws the letter behind
/// the front geometry.
///
/// Each system also gets a procedural contour. A near-stationary or occluded system gets one line. A moving
/// open-wave low gets a warm front that leads its travel direction and a cold front that trails it. The
/// warm front tilts poleward and the cold front tilts equatorward (see <see cref="FrontComputer"/>). The
/// result is the classic Norwegian cyclone "comma" shape.
///
/// Each front draws in two passes:
///   1. A continuous stroke that bridges every fine-sampled segment, so it follows the curve exactly at any
///      bend. Angle-lerped icon tiles leave gaps or overlaps at sharp bends.
///   2. A decoration pass at even on-screen arc length spacing. Cold fronts get triangles, warm fronts get
///      half-discs, and stationary or generic occluded fronts alternate both. <see cref="FrontColors"/>
///      sets the colors.
///
/// The layer also draws isobars (<see cref="ComputeIsobars"/>) as faint marching squares contours behind
/// everything else. Isobars are constant pressure lines over the whole combined pressure field in the
/// viewport. Unlike fronts, they include highs. They use the same tint as the wind arrows. The map legend
/// toggles the layer.
/// </summary>
public class FrontMapLayer(ICoreAPI api, IWorldMapManager mapSink) : DynamicWindWorldMapLayerBase(api, mapSink)
{
    private static MagicNumbers.IsobarsGroup IsobarsTuning => MagicNumbers.Current.Client.Isobars;

    #region Constants and Fields

    // The on-screen spacing between decorations, and between color changes of the stroke and decorations.
    private const float TilePx = 32f;
    private const float MarkerPx = 48f;   // The on-screen size of an H or L letter.
    private const float LineWidthPx = 4f;       // The stroke width.
    private const float SymbolLengthPx = 20f;   // The distance that a pip or bump extends from the line.
    private const float SymbolWidthPx = 16f;    // The width of a pip or bump along the line.
    private const float IsobarLineWidthPx = 2f; // Isobar stroke width, thinner than a front, for background context.
    private const float IsobarBaseAlpha = 0.4f; // The opacity of the innermost ring.
    private const float IsobarAlphaStep = 0.04f; // The opacity decrease for each ring outward from the innermost.
    private const float IsobarMinAlpha = 0.12f;

    private DynamicWindClientConfig? cfg;
    private ICoreClientAPI? capi;
    private MeshRef? quad;
    private MeshRef? triMesh;
    private MeshRef? semiMesh;
    private int texWhite, texHigh, texLow;
    private readonly Matrixf mvMat = new();

    private readonly List<FrontMarker> markers = [];
    private readonly List<FrontLine> lines = [];
    private readonly List<IsobarSegment> isobarSegments = [];
    private readonly List<LineScratch> scratch = [];

    /// <summary>One marching squares segment of a constant pressure contour (see <see cref="ComputeIsobars"/>).
    /// Unlike front lines, isobars need no arc length order, because no decorations sit along them. The layer
    /// therefore draws the raw, unchained segments directly.</summary>
    private readonly struct IsobarSegment(Vec2d a, Vec2d b, bool isLow, int ringIndex)
    {
        public readonly Vec2d A = a, B = b;
        public readonly bool IsLow = isLow;
        public readonly int RingIndex = ringIndex; // 0 is the innermost ring (highest |pressure|) of the source cell.
    }

    private sealed class LineScratch
    {
        public float[] Sxs = [];
        public float[] Sys = [];
        public float[] Fas = [];
        public double[] CumulativePx = [];

        public void EnsureCapacity(int n)
        {
            if (Sxs.Length >= n) return;
            Sxs = new float[n];
            Sys = new float[n];
            Fas = new float[n];
            CumulativePx = new double[n];
        }
    }

    #endregion
    #region Lifecycle

    public override string Title => Lang.Get("game:maplayer-dynamicwindfronts");
    public override string LayerGroupCode => "dynamicwindfronts";
    public override EnumMapAppSide DataSide => EnumMapAppSide.Client;
    public override bool RequireChunkLoaded => false;

    public override void OnLoaded()
    {
        if (api.Side != EnumAppSide.Client) return;
        cfg = DynamicWindRuntime.ClientConfig;
        capi = (ICoreClientAPI)api;
        quad = capi.Render.UploadMesh(QuadMeshUtil.GetQuad());
        triMesh = capi.Render.UploadMesh(ShapeMeshUtil.GetTriangle());
        semiMesh = capi.Render.UploadMesh(ShapeMeshUtil.GetSemicircle());
        texWhite = Tex("front-line-white");
        texHigh = Tex("pressure-system-high");
        texLow = Tex("pressure-system-low");
        RestoreActiveState(cfg?.FrontMapLayerVisibleByDefault ?? false); // Off by default. The map legend toggles it.
    }

    private int Tex(string name) => LoadIconTexture(capi!, name);

    public override void Dispose()
    {
        quad?.Dispose();
        quad = null;
        triMesh?.Dispose();
        triMesh = null;
        semiMesh?.Dispose();
        semiMesh = null;
    }

    #endregion

    #region Style Helpers

    /// <summary>Selects the stroke and decoration color and the decoration shape for a front type at a
    /// decoration tile index. The index makes stationary and generic occluded fronts alternate between cold
    /// and warm segments.</summary>
    private static void GetFrontStyle(FrontType type, int tileIndex, out Vec4f color, out bool useSemicircle)
    {
        switch (type)
        {
            case FrontType.Cold:
                color = FrontColors.ColdBlue;
                useSemicircle = false;
                break;
            case FrontType.Warm:
                color = FrontColors.WarmCrimson;
                useSemicircle = true;
                break;
            case FrontType.ColdOcclusion:
                color = FrontColors.OccludedPurple;
                useSemicircle = false;
                break;
            case FrontType.WarmOcclusion:
                color = FrontColors.OccludedPurple;
                useSemicircle = true;
                break;
            case FrontType.Stationary:
                useSemicircle = (tileIndex % 2) != 0;
                color = useSemicircle ? FrontColors.WarmCrimson : FrontColors.ColdBlue;
                break;
            default: // FrontType.Occluded with a generic or unset occlusion kind.
                useSemicircle = (tileIndex % 2) != 0;
                color = FrontColors.OccludedPurple;
                break;
        }
    }

    #endregion

    #region Rendering

    /// <summary>The map element and the world area that it shows.</summary>
    private readonly record struct MapView(ElementBounds Bounds, Cuboidd Blocks)
    {
        /// <summary>Returns true if a screen point is on the map element or close to it. The tolerance is the
        /// same as in ToScreen.</summary>
        public bool Contains(double sx, double sy)
        {
            double fx = (sx - Bounds.renderX) / Bounds.InnerWidth, fy = (sy - Bounds.renderY) / Bounds.InnerHeight;
            return fx is >= -0.05 and <= 1.05 && fy is >= -0.05 and <= 1.05;
        }
    }

    public override void Render(GuiElementMap mapElem, float dt)
    {
        if (!Active || capi == null || quad == null || triMesh == null || semiMesh == null) return;
        if (IsMinimap(mapElem)) return; // World map only.
        if (DynamicWindRuntime.ClientField == null) return;

        TickResample(dt, mapElem);

        var view = new MapView(mapElem.Bounds, mapElem.CurrentBlockViewBounds);
        double spanX = view.Blocks.X2 - view.Blocks.X1, spanZ = view.Blocks.Z2 - view.Blocks.Z1;
        if (spanX < 1e-6 || spanZ < 1e-6) return;
        double scaleX = view.Bounds.InnerWidth / spanX;  // Pixels per block.

        IShaderProgram shader = BindStandardShader(capi, texWhite);

        // The layer draws the isobars first, then the markers, then the fronts. Each pass covers the one before.
        DrawIsobars(shader, view);
        DrawMarkers(shader, view);

        // Fronts. Every front is an open curve along the elliptical edge of its low (see FrontComputer). A moving
        // low has a warm front that leads its travel and a cold front that trails it. A stationary front faces
        // its nearest neighbor, and an occluded front faces the cell that its cold front caught. FrontComputer
        // gives the geometry (deterministic, cells only). This layer only decides how to draw it.
        for (int li = 0; li < lines.Count; li++)
        {
            while (scratch.Count <= li) scratch.Add(new LineScratch());
            DrawFront(shader, view, scaleX, lines[li], scratch[li]);
        }
    }

    /// <summary>Draws one mesh at a screen position, with a rotation and a scale.</summary>
    private void DrawMesh(IShaderProgram shader, MeshRef mesh, float x, float y, float z, float angle,
        float scaleX, float scaleY)
    {
        mvMat.Set(capi!.Render.CurrentModelviewMatrix)
            .Translate(x, y, z)
            .RotateZ(angle)
            .Scale(scaleX, scaleY, 0f);
        shader.UniformMatrix("modelViewMatrix", mvMat.Values);
        capi.Render.RenderMesh(mesh);
    }

    /// <summary>Draws a straight stroke between two screen points. Does nothing if the stroke has no length or
    /// if both ends are off the map.</summary>
    private void DrawStroke(IShaderProgram shader, MapView view, float x0, float y0, float x1, float y1, float z,
        float widthPx, Vec4f color)
    {
        if (!view.Contains(x0, y0) && !view.Contains(x1, y1)) return;

        double dx = x1 - x0, dy = y1 - y0;
        double lengthPx = Math.Sqrt(dx * dx + dy * dy);
        if (lengthPx < 1e-6) return;

        shader.Uniform("rgbaIn", color);
        DrawMesh(shader, quad!, (float)((x0 + x1) * 0.5), (float)((y0 + y1) * 0.5), z, (float)Math.Atan2(dy, dx),
            (float)(lengthPx * 0.5), widthPx * 0.5f);
    }

    // Isobars are faint background context. They never compete with the front lines, markers and decorations
    // drawn after them. Each entry is one raw marching squares segment (see ComputeIsobars). Isobars need no
    // chaining or order, because no decorations sit along their arc length, unlike front lines.
    private void DrawIsobars(IShaderProgram shader, MapView view)
    {
        foreach (IsobarSegment seg in isobarSegments)
        {
            // Off-screen coordinates stay valid.
            ToScreen(view.Bounds, view.Blocks, seg.A.X, seg.A.Y, out float sx0, out float sy0);
            ToScreen(view.Bounds, view.Blocks, seg.B.X, seg.B.Y, out float sx1, out float sy1);

            Vec4f baseColor = seg.IsLow ? FrontColors.WarmCrimson : FrontColors.ColdBlue;
            float alpha = Math.Max(IsobarMinAlpha, IsobarBaseAlpha - seg.RingIndex * IsobarAlphaStep);
            DrawStroke(shader, view, sx0, sy0, sx1, sy1, 60.5f, IsobarLineWidthPx,
                new Vec4f(baseColor.R, baseColor.G, baseColor.B, alpha));
        }
    }

    // H and L letters, drawn behind the front lines and decorations below. Cell radii are large enough to
    // often put the true center of a system off the map. An off-screen marker then moves to the elliptical
    // edge of the system toward the viewport. That is the same boundary that the leading edge arc of a
    // front traces (FrontComputer.BuildLeadingEdgeArc), not an arbitrary on-screen position. The icon must
    // never show a system farther ahead than its real influence reaches.
    //
    // If that edge is also off screen, the layer skips the marker. The markers draw first, under the front
    // geometry, so this fallback position does not cover the pips and strokes that it labels.
    private void DrawMarkers(IShaderProgram shader, MapView view)
    {
        shader.Uniform("rgbaIn", WHITE);
        float mHalf = MarkerPx * 0.5f;
        foreach (var m in markers)
        {
            bool onscreen = ToScreen(view.Bounds, view.Blocks, m.X, m.Z, out float sx, out float sy);
            if (!onscreen)
            {
                double vcx = (view.Blocks.X1 + view.Blocks.X2) * 0.5, vcz = (view.Blocks.Z1 + view.Blocks.Z2) * 0.5;
                double dx = vcx - m.X, dz = vcz - m.Z;
                double dist = Math.Sqrt(dx * dx + dz * dz);
                if (dist < 1e-6) continue;
                double edgeR = EllipseGeometry.RadiusToward(m.Radius, m.RadiusMinor, m.Orientation, dx, dz);
                // Never step past the viewport center. Cell radii (15k-30k blocks) often exceed the distance to
                // the center. A step with no clamp would put the marker on the opposite side of the map from the
                // system. The storm would then seem to approach from the wrong direction.
                if (edgeR > dist) edgeR = dist;
                double ex = m.X + dx / dist * edgeR, ez = m.Z + dz / dist * edgeR;
                // Skip the marker if the edge of the system is still off screen.
                if (!ToScreen(view.Bounds, view.Blocks, ex, ez, out sx, out sy)) continue;
            }
            shader.BindTexture2D("tex2d", m.IsHigh ? texHigh : texLow, 0);
            DrawMesh(shader, quad!, sx, sy, 60f, 0f, mHalf, mHalf);
        }
        shader.BindTexture2D("tex2d", texWhite, 0); // Restore the texture for the stroke and decoration passes below.
    }

    private void DrawFront(IShaderProgram shader, MapView view, double scaleX, in FrontLine f, LineScratch sc)
    {
        if (f.Points.Length == 0) return;
        double curveLen = FrontComputer.CurveLength(f);
        if (curveLen < 1e-3) return;

        int nFine = ProjectCurve(view, f, curveLen * scaleX, sc);
        double totalLenPx = sc.CumulativePx[nFine];
        if (totalLenPx < 1e-3) return;

        int tileCount = (int)Math.Clamp(Math.Ceiling(totalLenPx / TilePx), 4, 3000);
        double step = totalLenPx / tileCount;
        DrawFrontStroke(shader, view, f.Type, sc, nFine, step, tileCount);
        DrawFrontDecorations(shader, view, f.Type, sc, nFine, step, tileCount);
    }

    /// <summary>Writes the screen points, the facing angles and the arc lengths of a curve into
    /// <paramref name="sc"/>. Returns the index of the last point.</summary>
    private int ProjectCurve(MapView view, in FrontLine f, double lenPx, LineScratch sc)
    {
        // Walk the curve in fine steps from world space to screen space. The polyline then stays smooth at
        // any zoom. The decorations (pass B) also land at even on-screen arc length spacing, independent of
        // the spacing of the control points. The control points are purely elliptical with no wobble (see
        // FrontComputer.BuildLeadingEdgeArc). The stroke pass draws directly between these fine samples, so
        // it always follows the true curve.
        int nFine = (int)Math.Clamp(Math.Ceiling(lenPx / (TilePx * 0.5)), 32, 3000);

        sc.EnsureCapacity(nFine + 1);
        float[] sxs = sc.Sxs, sys = sc.Sys, fas = sc.Fas;
        double[] cumPx = sc.CumulativePx;
        for (int j = 0; j <= nFine; j++)
        {
            double t = (double)j / nFine;
            FrontComputer.SampleAt(f, t, out double wx, out double wz, out double fa);
            fas[j] = (float)fa;
            // Ignore the visibility flag. Off-screen coordinates stay valid.
            ToScreen(view.Bounds, view.Blocks, wx, wz, out sxs[j], out sys[j]);
            if (j > 0)
            {
                double dx = sxs[j] - sxs[j - 1], dy = sys[j] - sys[j - 1];
                cumPx[j] = cumPx[j - 1] + Math.Sqrt(dx * dx + dy * dy);
            }
        }
        return nFine;
    }

    // Pass A: continuous stroke. One thin quad bridges each true fine segment exactly, so the line always
    // follows the curve, at every bend.
    private void DrawFrontStroke(IShaderProgram shader, MapView view, FrontType type, LineScratch sc, int nFine,
        double step, int tileCount)
    {
        float[] sxs = sc.Sxs, sys = sc.Sys;
        double[] cumPx = sc.CumulativePx;
        for (int j = 0; j < nFine; j++)
        {
            double midDist = (cumPx[j] + cumPx[j + 1]) * 0.5;
            int tileIndex = (int)Math.Clamp(midDist / step, 0, tileCount - 1);
            GetFrontStyle(type, tileIndex, out Vec4f color, out _);
            DrawStroke(shader, view, sxs[j], sys[j], sxs[j + 1], sys[j + 1], 61.5f, LineWidthPx, color);
        }
    }

    // Pass B: periodic decorations (triangle and half-disc pips) evenly spaced by on-screen arc length.
    // Each pip is exactly perpendicular to the on-screen line at its own midpoint. The angle comes
    // directly from the screen-space tangent of that segment, the same source as the stroke of pass A.
    // An interpolation between the facing angles of the two nearest fine samples could drift away
    // from 90 deg where the curve bends between them. Of the two perpendiculars of the tangent, the
    // pass takes the one closer to the interpolated FrontComputer.ChooseFacing direction.
    //
    // This keeps the correct outward or travel direction. For a full loop, that is outward. For an open warm
    // or cold curve, it is the perpendicular that best matches the travel direction of the low.
    private void DrawFrontDecorations(IShaderProgram shader, MapView view, FrontType type, LineScratch sc, int nFine,
        double step, int tileCount)
    {
        float[] sxs = sc.Sxs, sys = sc.Sys, fas = sc.Fas;
        double[] cumPx = sc.CumulativePx;
        int seg = 0;
        for (int i = 0; i < tileCount; i++)
        {
            double targetDist = (i + 0.5) * step;
            while (seg < nFine - 1 && cumPx[seg + 1] < targetDist) seg++;
            double segLen = cumPx[seg + 1] - cumPx[seg];
            double segT = segLen > 1e-9 ? (targetDist - cumPx[seg]) / segLen : 0;
            float sx = (float)(sxs[seg] + (sxs[seg + 1] - sxs[seg]) * segT);
            float sy = (float)(sys[seg] + (sys[seg + 1] - sys[seg]) * segT);

            if (!view.Contains(sx, sy)) continue; // Cull tiles far outside the visible map element.

            float screenTangentAngle = (float)Math.Atan2(sys[seg + 1] - sys[seg], sxs[seg + 1] - sxs[seg]);
            float perp1 = screenTangentAngle + GameMath.PIHALF;
            float perp2 = screenTangentAngle - GameMath.PIHALF;
            float facingRef = AngleMath.AngleLerp(fas[seg], fas[seg + 1], (float)segT);
            float angle = Math.Abs(GameMath.AngleRadDistance(perp1, facingRef))
                <= Math.Abs(GameMath.AngleRadDistance(perp2, facingRef)) ? perp1 : perp2;

            GetFrontStyle(type, i, out Vec4f symColor, out bool useSemicircle);
            shader.Uniform("rgbaIn", symColor);
            // The triangle extends farther than its width. An anisotropic scale looks correct for a
            // pointed pip. The half-disc must stay round, so it gets a uniform radius. An anisotropic scale
            // stretched it into an oblong lens along the travel direction.
            float symScaleX = useSemicircle ? SymbolWidthPx * 0.5f : SymbolLengthPx;
            float symScaleY = SymbolWidthPx * 0.5f;
            DrawMesh(shader, useSemicircle ? semiMesh! : triMesh!, sx, sy, 62f, angle, symScaleX, symScaleY);
        }
    }

    #endregion

    #region Resampling and Isobar Computation

    protected override void Resample(GuiElementMap mapElem)
    {
        WindField? field = DynamicWindRuntime.ClientField;
        if (field == null || capi == null) return;
        double totalHours = capi.World.Calendar.TotalHours;
        FrontComputer.Compute(field, totalHours, markers, lines);
        ComputeIsobars(field, mapElem.CurrentBlockViewBounds, totalHours);
    }

    /// <summary>
    /// Traces constant pressure contours across the whole visible viewport with <see cref="MarchingSquares"/>.
    /// It uses the real combined field (<see cref="WindField.CellPressureAt(double,double,double)"/>), cells
    /// only, as the front lines do. It always uses marching squares. Front lines use it only when cells
    /// overlap (see FrontComputer.BuildFrontLine). Isobars show the whole field, and no single-cell analytic
    /// shortcut exists for them.
    ///
    /// As on a real chart, the pressure step is a fixed absolute value (<c>Step</c>). A weak system
    /// shows one or two wide rings, and a strong one shows many tight rings. That density difference is a feature. Do
    /// not normalize it. The grid coarsens like the grid of DopplerRadarMapLayer, so it stays cheap at any zoom.
    /// </summary>
    private void ComputeIsobars(WindField field, Cuboidd vb, double totalHours)
    {
        isobarSegments.Clear();

        double spanX = vb.X2 - vb.X1, spanZ = vb.Z2 - vb.Z1;
        if (spanX < 1e-6 || spanZ < 1e-6) return;

        // Cheap pre-check only. It gives an upper bound for the summed field (|sum| <= sum of |Strength|). It
        // therefore never rejects a viewport that has a contour level in it. The sampled field limits the ring loop
        // below. Overlapping cells of the same sign sum well past the |Strength| of any single cell, and the
        // innermost rings are in exactly that merged core.
        double strengthSum = 0;
        lock (field.CellsLock)
        {
            foreach (PressureCell c in field.Cells) strengthSum += Math.Abs(c.Strength);
        }
        if (strengthSum < IsobarsTuning.Step) return; // Nothing is strong enough to contour.

        double step = CoarsenStep(IsobarsTuning.GridBaseStep, spanX, spanZ, IsobarsTuning.GridMaxCells);

        double originX = vb.X1, originZ = vb.Z1;
        int nx = (int)Math.Ceiling(spanX / step) + 2;
        int nz = (int)Math.Ceiling(spanZ / step) + 2;
        var values = new float[nx * nz];
        double maxAbsField = 0;
        for (int j = 0; j < nz; j++)
            for (int i = 0; i < nx; i++)
            {
                float v = (float)field.CellPressureAt(originX + i * step, originZ + j * step, totalHours);
                values[j * nx + i] = v;
                double av = Math.Abs(v);
                if (av > maxAbsField) maxAbsField = av;
            }

        // The trace runs from the outermost level (weakest |pressure|) inward, but the alpha ramp reads
        // RingIndex as "0 = innermost". The code therefore counts the rings first and emits the inverted index.
        // Otherwise the tight, intense core would render faintest and the weak outer fringe boldest.
        int ringCount = 0;
        while (ringCount < IsobarsTuning.MaxRings && (ringCount + 1) * IsobarsTuning.Step < maxAbsField) ringCount++;

        for (int ring = 0; ring < ringCount; ring++)
        {
            double levelMag = (ring + 1) * IsobarsTuning.Step;
            int ringIndex = ringCount - 1 - ring;

            List<MarchingSquares.Segment> lowSegs = MarchingSquares.Trace(values, nx, nz, originX, originZ, step, levelMag);
            foreach (MarchingSquares.Segment s in lowSegs) isobarSegments.Add(new IsobarSegment(s.A, s.B, true, ringIndex));

            List<MarchingSquares.Segment> highSegs = MarchingSquares.Trace(values, nx, nz, originX, originZ, step, -levelMag);
            foreach (MarchingSquares.Segment s in highSegs) isobarSegments.Add(new IsobarSegment(s.A, s.B, false, ringIndex));
        }
    }

    #endregion
}
