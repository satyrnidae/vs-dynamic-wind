// HUD graph that scrolls the sailboat wind, trim and combined thrust terms over the last 10 seconds.

using System.Collections.Generic;
using Cairo;
using DynamicWind.Entities;
using DynamicWind.Patches;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Vintagestory.API.Common.Entities;
using Vintagestory.GameContent;

namespace DynamicWind.Client.Gui;

/// <summary>
/// Scrolling Cairo oscilloscope of the sailboat thrust mult terms over time. The mult terms are the raw values in the
/// formula <c>speed = vanillaSpeed * (1.0 + mult)</c>. See <see cref="SailboatWind.WindBoost"/> and
/// <see cref="SailboatWind.AngleBoost"/>. The dialog samples them once per rendered frame over the last
/// <see cref="WindowMs"/>. Repeated <c>.dwind sail</c> calls are a slow way to check the trim curve during turns and
/// trim changes. The numbers alone are also hard to judge.
///
/// This graph shows all three values change live, like a heart rate monitor.
///
/// The graph plots the raw mult terms and does not scale them by <c>sailPosition</c> (furled, half, full).
/// Half sail and full sail do not perform the same. The vanilla base sail force already differs between
/// them, because it is linear in `sailPosition` before the multiplier of this mod runs (see
/// <see cref="SailboatWind.FactorForCosGamma"/>). The factor of this mod must not scale by the sail position
/// a second time.
///
/// A plot of the factor scaled by sailPosition would make the combined line swing hard on every furl and unfurl. It
/// would do so also with flat wind and trim. That would look like a bug in the combined term, but the line would only
/// follow the furl state. It would also count the half-sail penalty twice, once in vanilla and once in this mod.
///
/// The cyan "trim" line plots <see cref="SailboatWind.SailState.TrimMult"/>. That value already includes
/// <see cref="SailboatWind.CrosswindBlendedAngleBoost"/>. Past a trim of 45 deg, the line can therefore
/// flatten toward <c>SailCrosswindEfficiency</c> and does not swing to a raw cosGamma extreme.
///
/// The dialog is a HUD type, like the built-in tick profiler. It never takes input focus, so it stays open
/// while the player steers and trims with the mouse released. Only <c>.dwind sailgraph</c> toggles it
/// (no keybind). It draws again on every frame while open (<see cref="OnRenderGUI"/>), because its purpose
/// is to show live changes.
/// </summary>
internal sealed class GuiDialogSailGraph : GuiDialog
{
    private const int GraphWidth = 340;
    private const int GraphHeight = 204;

    private const long WindowMs = 10_000; // The width of the scrolling time window.

    // The scale is fixed and not automatic. With an automatic scale, the larger swing of the combined line visually
    // flattened the wind and trim lines. Those lines still changed correctly. With the default values, the lowest
    // combined value is -40%, at dead calm and dead headwind. The combined value has no upper limit, so a storm can
    // leave the +-60% scale.
    private const double MultAxisMin = -0.60;
    private const double MultAxisMax = 0.60;

    // Secondary gridlines and labels at these levels, in addition to the 0% baseline.
    private static readonly double[] TICK_MARKS = [-0.25, -0.10, 0.10, 0.25];

    // Each line has its own color. Green is the wind speed term, cyan is the trim (angle) term and orange is
    // the combined term. No line is scaled by the sail position (see the class remarks).
    private static readonly double[] WIND_COLOR = [0.45, 0.9, 0.45, 0.9];
    private static readonly double[] TRIM_COLOR = [0.4, 0.75, 1.0, 0.9];
    private static readonly double[] COMBINED_COLOR = [1.0, 0.6, 0.15, 0.95];

    #region Sample buffer

    private readonly struct Sample(long t, float wind, float trim, float combined)
    {
        public readonly long T = t;
        public readonly float Wind = wind, Trim = trim, Combined = combined;
    }

    // A Queue and not a List. Each frame adds samples at the back and removes expired samples at the front.
    // A Queue removes from the front in O(1) and does not shift an array.
    private readonly Queue<Sample> samples = new();

    private void Expire(long now)
    {
        while (samples.Count > 0 && samples.Peek().T < now - WindowMs) samples.Dequeue();
    }

    #endregion

    private readonly CairoFont axisFont = CairoFont.WhiteDetailText().WithColor([1, 1, 1, 0.6]);

    public override string ToggleKeyCombinationCode => null!;
    public override bool Focusable => false;
    public override EnumDialogType DialogType => EnumDialogType.HUD;

    #region Dialog lifecycle

    public GuiDialogSailGraph(ICoreClientAPI capi) : base(capi)
    {
        ElementBounds inner = ElementBounds.Fixed(EnumDialogArea.None, 0, 0, GraphWidth, GraphHeight);
        ElementBounds bg = inner.ForkBoundingParent(6, 6, 6, 6);
        ElementBounds dialogPos = ElementStdBounds.AutosizedMainDialog
            .WithAlignment(EnumDialogArea.RightMiddle)
            .WithFixedAlignmentOffset(-GuiStyle.DialogToScreenPadding, 0);

        SingleComposer = capi.Gui.CreateCompo("dwindsailgraph", dialogPos)
            .AddGameOverlay(bg)
            .AddDynamicCustomDraw(inner, OnDraw, "graph")
            .Compose();
    }

    /// <summary>Draws again on every frame while the dialog is open. A static custom-draw element (the
    /// default) composes only once, so the plot would freeze at its look when the dialog opened.</summary>
    public override void OnRenderGUI(float deltaTime)
    {
        SingleComposer.GetCustomDraw("graph")?.Redraw();
        base.OnRenderGUI(deltaTime);
    }

    #endregion

    #region Cairo drawing

    private void OnDraw(Context ctx, ImageSurface surface, ElementBounds currentBounds)
    {
        const double marginL = 34, marginR = 8, marginT = 8, marginB = 34;
        const double plotW = GraphWidth - marginL - marginR;
        const double plotH = GraphHeight - marginT - marginB;

        long now = capi.ElapsedMilliseconds;
        Expire(now);

        SailboatWind.SailState diag = default;
        bool tracking = false;
        Entity? mount = capi.World?.Player?.Entity?.MountedOn?.Entity;
        if (mount is EntityBoat boat)
        {
            // Use the cache of the behavior, which it fills once per tick. GetWindSpeedAt runs the whole
            // OnGetWindSpeed hook chain (front excess, orographic, occlusion). This draw runs on every frame
            // while the dialog is open. A full computation here would triple that cost, in addition to the
            // call that SailboatWind.Postfix makes on each tick.
            EntityBehaviorSailTrim? trim = boat.GetBehavior<EntityBehaviorSailTrim>();
            diag = trim?.LastState ?? SailboatWind.Evaluate(boat);
            // No sail angle exists with the response off or with the legacy heading model.
            tracking = diag is { Valid: true, AngleModel: true };
        }

        // Sample only while the model applies. A gap in the scrolling lines then shows that no value is
        // tracked at the moment. A flat line at the last value would be misleading.
        if (tracking)
        {
            samples.Enqueue(new Sample(now, (float)diag.WindMult, (float)diag.TrimMult, (float)diag.CombinedMult));
        }

        double Px(long t) => marginL + (double)(t - (now - WindowMs)) / WindowMs * plotW;
        double Py(double v) => marginT + plotH - (v - MultAxisMin) / (MultAxisMax - MultAxisMin) * plotH;

        DrawAxes(ctx, marginL, marginT, plotW, plotH, Py);

        if (samples.Count >= 2)
        {
            PlotLine(ctx, WIND_COLOR, Px, Py, s => s.Wind);
            PlotLine(ctx, TRIM_COLOR, Px, Py, s => s.Trim);
            PlotLine(ctx, COMBINED_COLOR, Px, Py, s => s.Combined);
        }

        DrawLegend(ctx, marginL, GraphHeight - 22);
    }

    private void PlotLine(Context ctx, double[] color, System.Func<long, double> px, System.Func<double, double> py,
        System.Func<Sample, float> value)
    {
        ctx.SetSourceRGBA(color[0], color[1], color[2], color[3]);
        ctx.LineWidth = 1.5;
        bool first = true;
        foreach (Sample s in samples)
        {
            double p = px(s.T), q = py(value(s));
            if (first) { ctx.MoveTo(p, q); first = false; } else ctx.LineTo(p, q);
        }
        ctx.Stroke();
    }

    private void DrawLegend(Context ctx, double x, double y)
    {
        x = DrawLegendEntry(ctx, x, y, WIND_COLOR, Lang.Get("dynamicwind:sailgraph-wind"));
        x = DrawLegendEntry(ctx, x, y, TRIM_COLOR, Lang.Get("dynamicwind:sailgraph-trim"));
        DrawLegendEntry(ctx, x, y, COMBINED_COLOR, Lang.Get("dynamicwind:sailgraph-combined"));
    }

    private double DrawLegendEntry(Context ctx, double x, double y, double[] color, string text)
    {
        ctx.SetSourceRGBA(color[0], color[1], color[2], color[3]);
        ctx.Rectangle(x, y - 6, 10, 3);
        ctx.Fill();

        axisFont.SetupContext(ctx);
        ctx.MoveTo(x + 14, y);
        ctx.ShowText(text);
        return x + 14 + axisFont.GetTextExtents(text).Width + 10;
    }

    private void DrawAxes(Context ctx, double marginL, double marginT, double plotW, double plotH,
        System.Func<double, double> py)
    {
        ctx.SetSourceRGBA(1, 1, 1, 0.3);
        ctx.LineWidth = 1.0;

        // The 0% baseline is the strongest gridline. It is the unmodified vanilla thrust.
        double yZero = py(0.0);
        ctx.MoveTo(marginL, yZero);
        ctx.LineTo(marginL + plotW, yZero);
        ctx.Stroke();

        // Secondary gridlines at -25%, -10%, 10% and 25%, each fainter and with a label.
        ctx.SetSourceRGBA(1, 1, 1, 0.12);
        foreach (double tick in TICK_MARKS)
        {
            double y = py(tick);
            ctx.MoveTo(marginL, y);
            ctx.LineTo(marginL + plotW, y);
            ctx.Stroke();
        }

        ctx.SetSourceRGBA(1, 1, 1, 0.3);
        ctx.Rectangle(marginL, marginT, plotW, plotH);
        ctx.Stroke();

        axisFont.SetupContext(ctx);
        ctx.MoveTo(2, py(MultAxisMax) + 8);
        ctx.ShowText("+60%");
        ctx.MoveTo(2, py(MultAxisMin));
        ctx.ShowText("-60%");
        foreach (double tick in TICK_MARKS)
        {
            ctx.MoveTo(2, py(tick) + 3);
            ctx.ShowText($"{tick * 100:+0;-0}%");
        }
        ctx.MoveTo(2, yZero + 3);
        ctx.ShowText("0%");

        ctx.MoveTo(marginL + plotW - 30, marginT + plotH + 12);
        ctx.ShowText(Lang.Get("dynamicwind:sailgraph-timeaxis"));
    }

    #endregion
}
