// World map layer that draws precipitation as a radar-style color overlay.

using System;
using System.Collections.Generic;
using Cairo;
using DynamicWind.Client;
using DynamicWind.Config;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind.Client.MapLayers;

/// <summary>
/// "Doppler radar" map overlay. It samples the precipitation noise field
/// (<see cref="WeatherSystemBase.GetPrecipitation(double,double,double,double)"/>) on a grid anchored to
/// world coordinates. The grid has a fixed block step, unlike the fixed screen grid of the wind arrows.
/// Rain cells therefore sit at their true world location and scale with the map zoom.
///
/// The vanilla noise gives the organic texture, and the pressure drives it. The weather coupling patch
/// gates the precipitation by the local pressure, so storms appear inside lows and clear under highs.
///
/// Rain colors go through greens (light to heavy rain) before yellow, orange and red, which are only for
/// the storm core. The response is a concave-up power curve, not a log curve. A power curve keeps light
/// rain and storm fringes green, and only the core with high precipitation turns red. An earlier log curve
/// made faint rain too red.
///
/// Snow cells use a separate blue-to-purple ramp. Where the client has the map region of a cell, the layer
/// reads the real climate (<c>GetClimateAt</c>), as vanilla does. Elsewhere, the client game has no climate, so
/// the layer reads the worldgen climate window of the server (<see cref="FarClimate"/>). That window also feeds
/// the precipitation amount there. A cell with neither source uses a third grayscale ramp with no type
/// (<see cref="GrayStops"/>). The gray stops match the luminance of the snow ramp (the same rec601 luma at
/// each step). The gray bar therefore reads as the snow ramp without color, not as a separate palette.
///
/// The layer shows on the world map only and skips the minimap HUD, as the legend does.
/// A static legend (<see cref="BuildLegendTexture"/>, baked once as a Cairo texture) sits in the
/// bottom-right corner of the map. It draws above every other world map overlay of this mod, so no overlay
/// (for example the wind arrows) can cover it. The map legend toggles the whole layer.
/// </summary>
public class DopplerRadarMapLayer : DynamicWindWorldMapLayerBase
{
    #region Color Ramp Data

    // The base world size of a radar cell, in blocks.
    private static double WorldStep => MagicNumbers.Current.Client.Radar.WorldStep;
    // The scan distance around the player, in blocks.
    private static double RadarRange => MagicNumbers.Current.Client.Radar.Range;
    private static int MaxCells => MagicNumbers.Current.Client.Radar.MaxCells;
    private static float MinPrecip => MagicNumbers.Current.Client.Radar.MinPrecip;
    // The precipitation level at the red (storm core) end.
    private static double RampFullPrecip => MagicNumbers.Current.Client.Radar.RampFullPrecip;
    // An exponent above 1 keeps light and edge rain green. Only intense precipitation turns red.
    private static double RampExponent => MagicNumbers.Current.Client.Radar.RampExponent;
    // The snow threshold in degC. It matches the default of the vanilla WeatherDataSnapshot.snowThresholdTemp.
    private const float SnowThresholdTemp = 4f;

    private static readonly Vec4f LightGreen = Rgb(0x86, 0xF4, 0x68);
    private static readonly Vec4f MedGreen = Rgb(0x3C, 0x93, 0x25);
    private static readonly Vec4f DarkGreen = Rgb(0x1C, 0x5D, 0x0A);
    private static readonly Vec4f DarkestGreen = Rgb(0x0E, 0x41, 0x00);
    private static readonly Vec4f Yellow = Rgb(0xFF, 0xFB, 0x11);
    private static readonly Vec4f Orange = Rgb(0xFF, 0x90, 0x28);
    private static readonly Vec4f Red = Rgb(0xFF, 0x3F, 0x26);

    private static readonly Vec4f SkyBlue = Rgb(0x5F, 0xBE, 0xF5);
    private static readonly Vec4f Cerulean = Rgb(0x34, 0x48, 0xCF);
    private static readonly Vec4f LightPurple = Rgb(0x42, 0x20, 0xA4);

    // Grayscale ramp for cells with no climate data, so rain and snow are unknown (see the class remarks).
    // Each stop is the rec601 luma (0.299R + 0.587G + 0.114B) of the matching SnowStops entry.
    // The ramp therefore reads as the snow ramp without color, not as a separate gray scale. The values are
    // SkyBlue 168, Cerulean 81 and LightPurple 57.
    private static readonly Vec4f LightGray = Rgb(0xA8, 0xA8, 0xA8);
    private static readonly Vec4f MedGray = Rgb(0x51, 0x51, 0x51);
    private static readonly Vec4f DarkGray = Rgb(0x39, 0x39, 0x39);

    private static readonly Vec4f[] RainStops = { LightGreen, MedGreen, DarkGreen, DarkestGreen, Yellow, Orange, Red };
    private static readonly Vec4f[] SnowStops = { SkyBlue, Cerulean, LightPurple };
    private static readonly Vec4f[] GrayStops = { LightGray, MedGray, DarkGray };

    #endregion

    #region Legend Layout

    // Legend panel. The layer bakes it once as a Cairo texture, as PlayerMapLayer does. It draws it again
    // each frame as a fixed screen-space quad in the bottom-right corner of the map element. It is a static
    // reference for the RainStops and SnowStops ramps above, so it needs no rebuild for each frame, unlike
    // the radar cells. It has no title row, because a title overlapped the "Rain" label. The real ascent and
    // descent of the label font set the height (see BuildLegendTexture). The gap above the "Rain" label then
    // equals the gap below the Light/Heavy snow labels exactly, with no hand-tuned constants.
    private const int LegendWidth = 190;
    private const int LegendMargin = 10;   // The gap in pixels from the corner of the map element.
    private const int LegendPad = 12;      // The inset in pixels of the bar and text from each panel edge.
    private const int LegendBarWidth = 166;
    private const int LegendBarHeight = 14;
    private const double LegendLabelToBarGap = 6;  // From the row label baseline to the bar top.
    private const double LegendBarToTextGap = 12;  // From the bar bottom to the endpoint label baseline.
    // The gap from the bottom of the endpoint labels to the top of the next row label.
    private const double LegendRowGap = 14;

    #endregion

    private DynamicWindClientConfig? cfg;
    private ICoreClientAPI? capi;
    private MeshRef? quad;
    private int whiteTexId;
    private WeatherSystemBase? weather;
    private readonly Matrixf mvMat = new();
    private LoadedTexture? legendTexture;

    private struct Cell { public double X, Z; public Vec4f Color; }
    private readonly List<Cell> cells = new();
    private double cellStep = WorldStep;

    public DopplerRadarMapLayer(ICoreAPI api, IWorldMapManager mapSink) : base(api, mapSink) { }

    public override string Title => Lang.Get("game:maplayer-dynamicwindradar");
    public override string LayerGroupCode => "dynamicwindradar";
    public override EnumMapAppSide DataSide => EnumMapAppSide.Client;
    public override bool RequireChunkLoaded => false;

    public override void OnLoaded()
    {
        if (api.Side != EnumAppSide.Client) return;
        cfg = DynamicWindRuntime.ClientConfig;
        capi = (ICoreClientAPI)api;
        quad = capi.Render.UploadMesh(QuadMeshUtil.GetQuad());
        whiteTexId = LoadIconTexture(capi, "doppler-cell");
        weather = capi.ModLoader.GetModSystem<WeatherSystemClient>();
        RestoreActiveState(cfg?.DopplerRadarMapLayerVisibleByDefault ?? false);
        BuildLegendTexture();
    }

    #region Rendering

    public override void Render(GuiElementMap mapElem, float dt)
    {
        if (!Active || capi == null || quad == null || weather == null) return;
        if (IsMinimap(mapElem)) return; // World map only.

        TickResample(dt, mapElem);

        ElementBounds b = mapElem.Bounds;
        Cuboidd vb = mapElem.CurrentBlockViewBounds;
        double spanX = vb.X2 - vb.X1, spanZ = vb.Z2 - vb.Z1;
        if (spanX < 1e-6 || spanZ < 1e-6) return;
        double scaleX = b.InnerWidth / spanX, scaleZ = b.InnerHeight / spanZ;
        float halfW = (float)(cellStep * 0.5 * scaleX);
        float halfH = (float)(cellStep * 0.5 * scaleZ);

        IShaderProgram shader = BindStandardShader(capi, whiteTexId);

        for (int i = 0; i < cells.Count; i++)
        {
            Cell c = cells[i];
            if (!ToScreen(b, vb, c.X, c.Z, out float sx, out float sy)) continue;
            shader.Uniform("rgbaIn", c.Color);
            mvMat.Set(capi.Render.CurrentModelviewMatrix)
                .Translate(sx, sy, 58f)
                .Scale(halfW, halfH, 0f);
            shader.UniformMatrix("modelViewMatrix", mvMat.Values);
            capi.Render.RenderMesh(quad);
        }

        // Legend. It stays in the bottom-right corner of the map element at every pan and zoom, because it is a
        // fixed screen-space overlay and not a world position. Z = 65 draws it above every other world map
        // overlay of this mod (wind arrows at 60, front lines and symbols at 61.5 and 62), so they never
        // cover it.
        if (legendTexture != null)
        {
            shader.Uniform("rgbaIn", White);
            shader.BindTexture2D("tex2d", legendTexture.TextureId, 0);
            float lHalfW = legendTexture.Width * 0.5f;
            float lHalfH = legendTexture.Height * 0.5f;
            float lcx = (float)(b.renderX + b.InnerWidth) - LegendMargin - lHalfW;
            float lcy = (float)(b.renderY + b.InnerHeight) - LegendMargin - lHalfH;
            mvMat.Set(capi.Render.CurrentModelviewMatrix)
                .Translate(lcx, lcy, 65f)
                .Scale(lHalfW, lHalfH, 0f);
            shader.UniformMatrix("modelViewMatrix", mvMat.Values);
            capi.Render.RenderMesh(quad);
        }
    }

    #endregion

    #region Legend Baking

    /// <summary>Bakes the legend panel (rain ramp, snow ramp, row and endpoint labels) once into a Cairo
    /// texture, as PlayerMapLayer does. It is static reference art, not data for each frame. The real ascent
    /// and descent of the label font set the panel height. The gap from the top edge to the top of the
    /// "Rain" label then equals the gap from the bottom edge to the bottom of the Light/Heavy snow labels.
    /// Both gaps are exactly <see cref="LegendPad"/>, with no tuning by eye.</summary>
    private void BuildLegendTexture()
    {
        if (capi == null) return;

        CairoFont labelFont = CairoFont.WhiteSmallText().WithFontSize(10);
        FontExtents fe = labelFont.GetFontExtents();
        double ascent = fe.Ascent, descent = fe.Descent;

        (string label, string low, string high, Vec4f[] stops)[] rows =
        {
            (Lang.Get("dynamicwind:maplegend-doppler-rain"), Lang.Get("dynamicwind:maplegend-light"), Lang.Get("dynamicwind:maplegend-storm"), RainStops),
            (Lang.Get("dynamicwind:maplegend-doppler-snow"), Lang.Get("dynamicwind:maplegend-light"), Lang.Get("dynamicwind:maplegend-heavy"), SnowStops),
            (Lang.Get("dynamicwind:maplegend-doppler-unloaded"), Lang.Get("dynamicwind:maplegend-light"), Lang.Get("dynamicwind:maplegend-heavy"), GrayStops),
        };

        // Lay out each row from top to bottom first, with the same relations as before in a chain. The exact
        // surface height is then known before Cairo allocates the surface.
        var layouts = new (double rowLabelBaseline, double barTop, double textBaseline)[rows.Length];
        double y = LegendPad;
        for (int i = 0; i < rows.Length; i++)
        {
            double rowLabelBaseline = y + ascent;
            double barTop = rowLabelBaseline + LegendLabelToBarGap;
            double textBaseline = barTop + LegendBarHeight + LegendBarToTextGap;
            layouts[i] = (rowLabelBaseline, barTop, textBaseline);
            y = textBaseline + descent + LegendRowGap;
        }
        int legendHeight = (int)Math.Ceiling(y - LegendRowGap + LegendPad);

        ImageSurface surface = new(Format.Argb32, LegendWidth, legendHeight);
        Context ctx = new(surface);

        ctx.SetSourceRGBA(0, 0, 0, 0.55);
        ctx.Rectangle(0, 0, LegendWidth, legendHeight);
        ctx.Fill();

        for (int i = 0; i < rows.Length; i++)
        {
            var (label, low, high, stops) = rows[i];
            var (rowLabelBaseline, barTop, textBaseline) = layouts[i];
            DrawLegendBar(ctx, labelFont, rowLabelBaseline, barTop, textBaseline, stops, label, low, high);
        }

        legendTexture?.Dispose();
        legendTexture = new LoadedTexture(capi, capi.Gui.LoadCairoTexture(surface, false), LegendWidth, legendHeight);
        ctx.Dispose();
        surface.Dispose();
    }

    /// <summary>Draws one legend row at precomputed baselines. The row has a label, a smooth gradient bar and
    /// a text label under each end of the bar. The bar uses the same RampColor interpolation between
    /// <paramref name="stops"/> as the radar.</summary>
    private static void DrawLegendBar(Context ctx, CairoFont labelFont, double rowLabelBaseline, double barTop,
        double textBaseline, Vec4f[] stops, string rowLabel, string lowText, string highText)
    {
        labelFont.SetupContext(ctx);
        ctx.MoveTo(LegendPad, rowLabelBaseline);
        ctx.ShowText(rowLabel);

        double barX = LegendPad;
        using (LinearGradient grad = new(barX, 0, barX + LegendBarWidth, 0))
        {
            for (int i = 0; i < stops.Length; i++)
            {
                Vec4f s = stops[i];
                grad.AddColorStop((double)i / (stops.Length - 1), new Color(s.R, s.G, s.B, 1.0));
            }
            ctx.SetSource(grad);
            ctx.Rectangle(barX, barTop, LegendBarWidth, LegendBarHeight);
            ctx.Fill();
        }

        labelFont.SetupContext(ctx);
        ctx.MoveTo(barX, textBaseline);
        ctx.ShowText(lowText);
        TextExtents highExtents = labelFont.GetTextExtents(highText);
        ctx.MoveTo(barX + LegendBarWidth - highExtents.Width, textBaseline);
        ctx.ShowText(highText);
    }

    #endregion

    #region Sampling

    protected override void Resample(GuiElementMap mapElem)
    {
        cells.Clear();
        Cuboidd vb = mapElem.CurrentBlockViewBounds;
        double playerX = capi!.World.Player?.Entity?.Pos.X ?? 0;
        double playerZ = capi.World.Player?.Entity?.Pos.Z ?? 0;
        double playerY = capi.World.Player?.Entity?.Pos.Y ?? capi.World.SeaLevel;

        // Scan only where data exists, which is the view intersected with the radar range around the player.
        double minX = Math.Max(vb.X1, playerX - RadarRange), maxX = Math.Min(vb.X2, playerX + RadarRange);
        double minZ = Math.Max(vb.Z1, playerZ - RadarRange), maxZ = Math.Min(vb.Z2, playerZ + RadarRange);
        if (maxX <= minX || maxZ <= minZ) return;

        // The world step is fixed. It becomes coarser only if the area would exceed the cell budget at far zoom.
        cellStep = CoarsenStep(WorldStep, maxX - minX, maxZ - minZ, MaxCells);

        double startX = Math.Floor(minX / cellStep) * cellStep;
        double startZ = Math.Floor(minZ / cellStep) * cellStep;
        double th = capi.World.Calendar.TotalDays;

        // The WeatherCoupling patch on GetRainCloudness gates precipitation by the pressure field at its
        // source. GetPrecipitation therefore already includes the moving lows and highs. This layer samples it
        // directly, with no extra drift or gate. The radar then matches the clouds and the real rain, which
        // read the same gated value. The pattern still moves, because the gating pressure cells advect with
        // the wind.
        for (double wx = startX; wx < maxX; wx += cellStep)
        {
            double cx = wx + cellStep * 0.5;
            for (double wz = startZ; wz < maxZ; wz += cellStep)
            {
                double cz = wz + cellStep * 0.5;
                float precip = SamplePrecipitation(cx, playerY, cz, th, out Vec4f[] stops);
                if (precip < MinPrecip) continue;

                // Concave-up response. Normalize to the precipitation level of the storm core, then raise to a
                // power > 1. Light rain and storm fringes then stay near 0 (green), and only high precipitation
                // climbs toward 1 (red). t = (p / full)^k, clamped.
                double norm = precip / RampFullPrecip;
                if (norm > 1) norm = 1;
                double t = Math.Pow(norm, RampExponent);

                Vec4f color = RampColor(stops, (float)t, (float)(0.3 + 0.5 * t));
                cells.Add(new Cell { X = cx, Z = cz, Color = color });
            }
        }
    }

    /// <summary>
    /// Returns the precipitation of a radar cell and selects its ramp. A cell in a map region that the client has
    /// uses the real climate. The rain and snow split of vanilla reads it, so the overlay must not paint snow
    /// while rain falls on the roof of the player. A cell in another region uses the worldgen climate of the
    /// server, with the season and the weather of that position. Without that climate, the cell keeps the vanilla
    /// amount and gets the ramp with no type.
    /// </summary>
    private float SamplePrecipitation(double x, double y, double z, double totalDays, out Vec4f[] stops)
    {
        IBlockAccessor blocks = capi!.World.BlockAccessor;
        var probe = new BlockPos((int)x, (int)y, (int)z, 0);
        if (FarClimate.HasRegion(blocks, x, z))
        {
            var surface = new BlockPos((int)x, capi.World.SeaLevel, (int)z, 0);
            if (blocks.GetChunkAtBlockPos(probe) != null) surface.Y = blocks.GetRainMapHeightAt(probe);
            ClimateCondition? cc = blocks.GetClimateAt(surface, EnumGetClimateMode.NowValues, totalDays);
            stops = cc == null ? GrayStops : StopsFor(cc.Temperature);
            return weather!.GetPrecipitation(x, y, z, totalDays);
        }

        ClimateCondition? far = FarClimate.WorldgenAt(capi.World, x, y, z);
        if (far == null)
        {
            stops = GrayStops;
            return weather!.GetPrecipitation(x, y, z, totalDays);
        }

        // GetClimateAt overwrites the values of `far`, so the precipitation reads the worldgen values first.
        float precip = weather!.GetPrecipitation(probe, totalDays, far);
        ClimateCondition now = blocks.GetClimateAt(probe, far, EnumGetClimateMode.ForSuppliedDateValues, totalDays);
        stops = StopsFor(now.Temperature);
        return precip;
    }

    private static Vec4f[] StopsFor(float temperature) => temperature < SnowThresholdTemp ? SnowStops : RainStops;

    private static Vec4f RampColor(Vec4f[] stops, float t, float alpha)
    {
        float scaled = t * (stops.Length - 1);
        int i = Math.Min((int)scaled, stops.Length - 2);
        Vec4f c = Lerp(stops[i], stops[i + 1], scaled - i);
        return new Vec4f(c.R, c.G, c.B, alpha);
    }

    private static Vec4f Rgb(int r, int g, int b) => new(r / 255f, g / 255f, b / 255f, 1f);

    #endregion

    public override void Dispose()
    {
        quad?.Dispose();
        quad = null;
        legendTexture?.Dispose();
        legendTexture = null;
    }
}
