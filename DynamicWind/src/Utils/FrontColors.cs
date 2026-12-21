// Color palette for weather fronts and pressure tints on the map layers.

using Vintagestory.API.MathTools;

namespace DynamicWind.Utils;

/// <summary>
/// Shared color palette for the vector rendering of weather fronts
/// (<see cref="DynamicWind.Client.MapLayers.FrontMapLayer"/>). <see cref="ColdBlue"/> and
/// <see cref="WarmCrimson"/> are the same cobalt and crimson that tint the wind arrows of highs and lows
/// (<c>WindArrowMapLayer.HighColor</c>/<c>LowColor</c>). Fronts sit on the same pressure cells, so the
/// shared values are intentional. <see cref="OccludedPurple"/> is the component average of
/// <see cref="ColdBlue"/> and <see cref="WarmCrimson"/>. It approximates the deep alizarin purple of a real
/// occluded front.
/// </summary>
public static class FrontColors
{
    public static readonly Vec4f ColdBlue = new(0x26 / 255f, 0x51 / 255f, 0xFF / 255f, 1f);
    public static readonly Vec4f WarmCrimson = new(0xFF / 255f, 0x10 / 255f, 0x00 / 255f, 1f);
    public static readonly Vec4f OccludedPurple = new(0x93 / 255f, 0x31 / 255f, 0x80 / 255f, 1f);
}
