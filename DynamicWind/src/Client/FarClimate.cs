// Worldgen climate on the client for positions in map regions that the client did not load.

using Vintagestory.API.Common;

namespace DynamicWind.Client;

/// <summary>
/// Reads the synced <see cref="TerrainSystem.ClimateGrid"/> as a <see cref="ClimateCondition"/>. The Doppler radar
/// and the far cloud patch use it. Both run only where <see cref="HasRegion"/> is false, because a loaded map
/// region has the exact climate.
/// </summary>
internal static class FarClimate
{
    public static bool HasRegion(IBlockAccessor blocks, double x, double z)
        => blocks.GetMapRegion((int)x / blocks.RegionSize, (int)z / blocks.RegionSize) != null;

    /// <summary>Returns the worldgen climate at a position, in the form that the game gives for a loaded region
    /// before any climate event. Returns null if no window arrived or the position is outside it.</summary>
    public static ClimateCondition? WorldgenAt(IWorldAccessor world, double x, double y, double z)
    {
        var grid = DynamicWindRuntime.ClientClimateGrid;
        if (grid == null || !grid.TryGet(x, z, out int temperature, out int rainfall)) return null;

        float temp = Climate.GetScaledAdjustedTemperatureFloatClient(temperature, (int)y - world.SeaLevel);
        float rain = Climate.GetRainFall(rainfall, (int)y) / 255f;
        return new ClimateCondition
        {
            Temperature = temp,
            WorldGenTemperature = temp,
            Rainfall = rain,
            WorldgenRainfall = rain,
        };
    }
}
