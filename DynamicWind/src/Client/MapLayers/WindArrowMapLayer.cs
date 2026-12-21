// World map layer that draws a grid of wind arrows, tinted by pressure.

using System;
using DynamicWind.Config;
using DynamicWind.Utils;
using DynamicWind.WindSystem;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind.Client.MapLayers;

/// <summary>
/// World map overlay that draws wind direction as a fixed 24x24 grid of arrows. The minimap HUD does not
/// show it. Each arrow samples once per cell, at its world midpoint and the player Y.
///
/// The sample starts from the raw vanilla wind noise
/// (<c>WeatherSystemBase.WeatherDataSlowAccess.GetWindSpeed</c>). It then goes through
/// <see cref="DynamicWindModCommon.ComputeWindSpeed"/> with <c>applyOcclusion: false</c>. The result is the
/// directional speed that <c>GetWindSpeedAt</c> gives, without the indoor and underground occlusion check.
/// That check (room-registry flood fill and light lookups) has no meaning at this scale, because a regional
/// arrow is never indoors. It is also the largest cost per sample when many of the 576 cells are in loaded
/// chunks. The layer needs chunk-loaded map region data (<see cref="RequireChunkLoaded"/>), as the vanilla
/// wind-speed reader does.
///
/// Arrow length scales logarithmically with wind speed, so low speeds stay legible. The base footprint is
/// half a grid cell. Cells with no wind show no arrow. The layer resamples every 0.5 s and caches the
/// result, so the cost per frame stays low.
/// </summary>
public class WindArrowMapLayer : DynamicWindWorldMapLayerBase
{
    #region Grid Setup

    public static int Grid => MagicNumbers.Current.Client.WindArrows.Grid;

    private DynamicWindClientConfig? cfg;
    private ICoreClientAPI? capi;
    private WeatherSystemBase? weather;
    private MeshRef? quadModel;
    private int arrowTexId;
    private readonly Matrixf mvMat = new();

    // End colors of the pressure tint. The arrow art is grayscale, and rgbaIn multiplies it.
    private static readonly Vec4f LowColor = FrontColors.WarmCrimson; // Same color as the warm front rendering.
    private static readonly Vec4f HighColor = FrontColors.ColdBlue; // Same color as the cold front rendering.

    // Cache per cell (index = row*Grid + col), sampled over the world view bounds at the last Resample. The
    // render grid is fixed on the screen. Between resamples, the layer maps each fixed screen slot onto the
    // nearest cell of this cached world grid (see NearestCachedIndex). When the player pans the map, each
    // arrow that stays in place shows a different cached measurement, at full frame rate.
    private readonly float[] cAngle = new float[Grid * Grid];
    private readonly float[] cVScale = new float[Grid * Grid];
    private readonly Vec4f[] cColor = new Vec4f[Grid * Grid];
    private readonly bool[] cVisible = new bool[Grid * Grid];
    private Cuboidd cachedVb = new();

    public WindArrowMapLayer(ICoreAPI api, IWorldMapManager mapSink) : base(api, mapSink) { }

    public override string Title => Lang.Get("game:maplayer-dynamicwind");
    public override string LayerGroupCode => "dynamicwind";
    public override EnumMapAppSide DataSide => EnumMapAppSide.Client;
    public override bool RequireChunkLoaded => true;

    public override void OnLoaded()
    {
        if (api.Side != EnumAppSide.Client) return;
        cfg = DynamicWindRuntime.ClientConfig;
        capi = (ICoreClientAPI)api;
        weather = capi.ModLoader.GetModSystem<WeatherSystemClient>();
        quadModel = capi.Render.UploadMesh(QuadMeshUtil.GetQuad());
        arrowTexId = LoadIconTexture(capi, "wind-direction");
        // The layer is hidden by default. The map legend can still turn it on.
        RestoreActiveState(cfg?.WindDirectionMapLayerVisibleByDefault ?? false);
    }

    #endregion

    #region Rendering

    public override void Render(GuiElementMap mapElem, float dt)
    {
        if (!Active || capi == null || quadModel == null) return;

        // Draw only on the full world map, not on the minimap HUD, which follows the player.
        if (IsMinimap(mapElem)) return;

        TickResample(dt, mapElem);

        ElementBounds b = mapElem.Bounds;
        double cellW = b.InnerWidth / Grid;
        double cellH = b.InnerHeight / Grid;
        float baseHalf = (float)(0.25 * Math.Min(cellW, cellH)); // The half-extent of a footprint of 0.5 cells.
        if (baseHalf < 0.5f) return; // The arrows are too small to see.
        float renderX = (float)b.renderX;
        float renderY = (float)b.renderY;

        IShaderProgram shader = BindStandardShader(capi, arrowTexId);

        Cuboidd vb = mapElem.CurrentBlockViewBounds;
        double cvbSpanX = cachedVb.X2 - cachedVb.X1, cvbSpanZ = cachedVb.Z2 - cachedVb.Z1;

        for (int row = 0; row < Grid; row++)
        {
            for (int col = 0; col < Grid; col++)
            {
                // The screen slot does not move. Only the cached sample that it shows changes. The code maps
                // the current world position of this fixed slot into the world grid of the last resample and
                // snaps to the nearest cell of that grid. The measurements therefore move between arrows when
                // the player pans the map, and the arrows stay in place.
                int idx = NearestCachedIndex(row, col, vb, cvbSpanX, cvbSpanZ);
                if (!cVisible[idx]) continue;

                float px = renderX + (float)((col + 0.5) * cellW);
                float py = renderY + (float)((row + 0.5) * cellH);

                shader.Uniform("rgbaIn", cColor[idx]); // The pressure tint multiplies the grayscale art.
                mvMat.Set(capi.Render.CurrentModelviewMatrix)
                    .Translate(px, py, 60f)
                    .RotateZ(cAngle[idx])
                    .Scale(baseHalf, baseHalf * cVScale[idx], 0f);
                shader.UniformMatrix("modelViewMatrix", mvMat.Values);
                capi.Render.RenderMesh(quadModel);
            }
        }
    }

    #endregion

    #region Sampling

    /// <summary>Maps a fixed screen slot (row, col) to the nearest cell index in the world grid of the last
    /// Resample. If the cached bounds are degenerate, for example on the first frame, it returns the same
    /// slot.</summary>
    private int NearestCachedIndex(int row, int col, Cuboidd vb, double cvbSpanX, double cvbSpanZ)
    {
        if (cvbSpanX < 1e-6 || cvbSpanZ < 1e-6) return row * Grid + col;

        double wx = vb.X1 + (col + 0.5) / Grid * (vb.X2 - vb.X1);
        double wz = vb.Z1 + (row + 0.5) / Grid * (vb.Z2 - vb.Z1);

        double oldFx = (wx - cachedVb.X1) / cvbSpanX;
        double oldFz = (wz - cachedVb.Z1) / cvbSpanZ;

        int oldCol = (int)Math.Clamp(Math.Round(oldFx * Grid - 0.5), 0, Grid - 1);
        int oldRow = (int)Math.Clamp(Math.Round(oldFz * Grid - 0.5), 0, Grid - 1);
        return oldRow * Grid + oldCol;
    }

    /// <summary>Samples the wind at the world midpoint of each cell (player Y) and caches the angle and the
    /// length scale. Each arrow takes exactly one wind speed sample.</summary>
    protected override void Resample(GuiElementMap mapElem)
    {
        Cuboidd vb = mapElem.CurrentBlockViewBounds;
        WindField? field = DynamicWindRuntime.ClientField;
        DynamicWindModCommon? mod = DynamicWindRuntime.ClientModSystem;
        if (field == null || mod == null || weather == null) return;

        cachedVb = vb;
        double playerY = capi!.World.Player?.Entity?.Pos.Y ?? capi.World.SeaLevel;
        double th = capi.World.Calendar.TotalHours;
        var pos = new Vec3d();

        for (int row = 0; row < Grid; row++)
        {
            double fz = (row + 0.5) / Grid;
            double wz = vb.Z1 + fz * (vb.Z2 - vb.Z1);
            for (int col = 0; col < Grid; col++)
            {
                double fx = (col + 0.5) / Grid;
                double wx = vb.X1 + fx * (vb.X2 - vb.X1);
                int idx = row * Grid + col;

                pos.Set(wx, playerY, wz);
                double vsSpeed = weather.WeatherDataSlowAccess.GetWindSpeed(pos);
                Vec3d w = mod.ComputeWindSpeed(pos, vsSpeed, th, applyOcclusion: false);
                double speed = Math.Sqrt(w.X * w.X + w.Z * w.Z);
                if (speed < 0.005) { cVisible[idx] = false; continue; }

                double f = speed / WindReference.Speed;
                if (f > 1) f = 1;
                // The length is logarithmic, so low wind speeds stay legible. A linear scale made speeds below 50% too
                // small.
                double g = Math.Log(1 + 9 * f) / Math.Log(10); // A value in 0..1 that boosts the low end.
                double vfrac = 0.1 + 0.9 * g;
                if (vfrac > 1) vfrac = 1;

                // The arrow art points up (north, screen -Y). +X = East is screen right, and +Z = South is
                // screen down. The code rotates the model up vector (0,-1) onto the wind screen vector (w.X, w.Z).
                cAngle[idx] = (float)Math.Atan2(w.X, -w.Z);
                cVScale[idx] = (float)vfrac;

                // Pressure tint: low (+) gives crimson, high (-) gives cobalt, and neutral gives white. The map is
                // a horizontal slice, so the tint uses the 2D field without the vertical altitude lapse. The lapse
                // depends on Y, so it would only shift every tile by a constant playerY offset.
                double p = field?.CellPressureAt(wx, wz, th) ?? 0.0;
                float t = (float)Math.Min(1.0, Math.Abs(p));
                cColor[idx] = Lerp(White, p >= 0 ? LowColor : HighColor, t);

                cVisible[idx] = true;
            }
        }
    }

    #endregion

    public override void Dispose()
    {
        quadModel?.Dispose();
        quadModel = null;
    }
}
