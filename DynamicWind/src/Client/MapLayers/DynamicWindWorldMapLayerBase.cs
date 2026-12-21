// Shared base for the world map layers of the mod: resample timer, projection, shader setup and legend state.

using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind.Client.MapLayers;

/// <summary>
/// Shared code for the client-side wind and weather map overlays (<see cref="WindArrowMapLayer"/>,
/// <see cref="DopplerRadarMapLayer"/>, <see cref="FrontMapLayer"/>). It holds:
/// - The resample cache timer.
/// - The world-to-screen projection helper.
/// - The standard shader setup.
/// - The guard that limits a layer to the world map and excludes the minimap.
/// - An RGBA lerp helper.
/// - The persistence of the legend toggle for each layer.
/// </summary>
public abstract class DynamicWindWorldMapLayerBase : MapLayer
{
    private static readonly FieldInfo? fSnapToPlayer = AccessTools.Field(typeof(GuiElementMap), "snapToPlayer");

    /// <summary>Seconds between resamples. The default is 2 per second, the same for wind arrows, Doppler and
    /// fronts.</summary>
    protected virtual double RecomputeInterval => 0.5;

    private double accum;
    private bool haveCache;

    // The base MapLayer.Active property exists only in memory. The legend checkbox of the world map dialog
    // sets it directly (see WorldMapManager and GuiDialogWorldMap), with no persistence. This is also true
    // for vanilla layers. A game restart therefore resets each layer to the value that OnLoaded sets.
    // RestoreActiveState and PersistActiveState store the value in a client setting. A layer that the
    // player turns off in the legend then stays off in the next session.
    private string ActiveSettingsKey => "dynamicwind-maplayer-active-" + LayerGroupCode;

    protected DynamicWindWorldMapLayerBase(ICoreAPI api, IWorldMapManager mapSink) : base(api, mapSink) { }

    /// <summary>Sets <see cref="MapLayer.Active"/> from the stored client setting for this layer. If no
    /// setting exists yet, the method uses <paramref name="configDefault"/>, the "visible by default" value
    /// of the mod config. Call it from <c>OnLoaded</c> in place of a direct assignment to <c>Active</c>.</summary>
    protected void RestoreActiveState(bool configDefault)
    {
        Active = api is ICoreClientAPI capi && capi.Settings.Bool.Exists(ActiveSettingsKey)
            ? capi.Settings.Bool[ActiveSettingsKey]
            : configDefault;
        activeAtRestore = Active;
        restored = true;
    }

    private bool activeAtRestore;
    private bool restored;

    /// <summary>Stores the current <see cref="MapLayer.Active"/> value so that it stays after a game restart.
    /// The layer calls it when the world map dialog closes, because the legend checkboxes take effect then.
    /// The method writes only if the value changed since the restore. An unconditional write would store the
    /// config default at the first map close. That stored value would then hide the server-synced "visible
    /// by default" setting for every player who opened the map, also if that player never used the
    /// legend.</summary>
    public override void OnMapClosedClient()
    {
        if (api is not ICoreClientAPI capi) return;
        if (!restored || Active == activeAtRestore) return;
        capi.Settings.Bool.Set(ActiveSettingsKey, Active, false);
        activeAtRestore = Active;
    }

    /// <summary>Returns true if this GUI map element is the minimap HUD, which follows the player. Returns
    /// false for the full world map.</summary>
    protected static bool IsMinimap(GuiElementMap mapElem) => fSnapToPlayer?.GetValue(mapElem) is bool snap && snap;

    /// <summary>Advances the resample cache timer by <paramref name="dt"/>. When the interval is complete,
    /// calls <see cref="Resample"/>.</summary>
    protected void TickResample(float dt, GuiElementMap mapElem)
    {
        accum += dt;
        if (!haveCache || accum >= RecomputeInterval)
        {
            accum = 0;
            Resample(mapElem);
            haveCache = true;
        }
    }

    /// <summary>Computes the cached render data of this layer again for the current map view.</summary>
    protected abstract void Resample(GuiElementMap mapElem);

    /// <summary>Binds the standard flat quad overlay shader (engine shader 17) with the usual uniforms
    /// (extraGlow, applyColor, noTexture), the texture and the current projection matrix.</summary>
    protected static IShaderProgram BindStandardShader(ICoreClientAPI capi, int texId)
    {
        IShaderProgram shader = capi.Render.GetEngineShader(EnumShaderProgram.Gui);
        shader.Uniform("extraGlow", 0);
        shader.Uniform("applyColor", 0);
        shader.Uniform("noTexture", 0f);
        shader.BindTexture2D("tex2d", texId, 0);
        shader.UniformMatrix("projectionMatrix", capi.Render.CurrentProjectionMatrix);
        return shader;
    }

    /// <summary>Converts world (x, z) to screen pixels in the map element. Returns false if the point is outside the
    /// visible bounds.</summary>
    protected static bool ToScreen(ElementBounds b, Cuboidd vb, double wx, double wz, out float sx, out float sy)
    {
        double fx = (wx - vb.X1) / (vb.X2 - vb.X1);
        double fz = (wz - vb.Z1) / (vb.Z2 - vb.Z1);
        sx = (float)(b.renderX + fx * b.InnerWidth);
        sy = (float)(b.renderY + fz * b.InnerHeight);
        return fx >= -0.05 && fx <= 1.05 && fz >= -0.05 && fz <= 1.05;
    }

    /// <summary>The vertex color with no tint.</summary>
    protected static readonly Vec4f White = new(1f, 1f, 1f, 1f);

    protected static Vec4f Lerp(Vec4f a, Vec4f b, float t)
        => new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t, 1f);

    /// <summary>Loads a texture from <c>textures/icons/&lt;name&gt;.png</c> in the assets of this mod.</summary>
    protected static int LoadIconTexture(ICoreClientAPI capi, string name)
        => capi.Render.GetOrLoadTexture(new AssetLocation("dynamicwind", "textures/icons/" + name + ".png"));

    /// <summary>Doubles <paramref name="step"/>, starting at <paramref name="baseStep"/>, until a grid at that
    /// step over the visible <paramref name="spanX"/> x <paramref name="spanZ"/> world area has no more than
    /// <paramref name="maxCells"/> cells. The resolution therefore drops when the player zooms out, and the
    /// sample cost stays limited.</summary>
    protected static double CoarsenStep(double baseStep, double spanX, double spanZ, int maxCells)
    {
        double step = baseStep;
        while (spanX / step * (spanZ / step) > maxCells) step *= 2;
        return step;
    }
}
