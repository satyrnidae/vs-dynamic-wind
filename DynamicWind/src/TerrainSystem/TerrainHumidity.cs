// Humidity baseline from the worldgen rainfall map and the forest density.

using DynamicWind.Config;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace DynamicWind.TerrainSystem;

/// <summary>
/// Terrain humidity baseline. It reads the worldgen rainfall noise map that vanilla already generates
/// (<see cref="ClimateCondition.WorldgenRainfall"/>, a stable value in 0..1 that live weather does not
/// change). It adds a small forest density term, because a denser forest holds more moisture.
/// <see cref="WindSystem.WindField.HumidityAt"/> uses the result as a terrain-shaped start value and adds
/// the pressure and noise terms to it. The same code runs on the server and the client. A far or
/// ungenerated column returns a neutral 0.5.
///
/// A call from inside the re-entrancy guard of <see cref="DynamicWindModCommon.OnGetClimate"/> is safe.
/// That handler returns at once for a <see cref="EnumGetClimateMode.WorldGenValues"/> read. The same
/// reason applies to <see cref="TerrainThermal"/> and <c>TerrainTempFunc</c>.
/// </summary>
internal static class TerrainHumidity
{
    // Small, because the worldgen rainfall noise is the main term.
    private static double ForestWeight => MagicNumbers.Current.Shared.Humidity.ForestWeight;

    public static double WorldgenBaselineAt(IWorldAccessor world, double x, double z)
    {
        var pos = new BlockPos((int)x, 0, (int)z, 0);
        // WorldGenValues mode does not use totalDays (see the IBlockAccessor.GetClimateAt docs), so 0 is correct.
        ClimateCondition cc = world.BlockAccessor.GetClimateAt(pos, EnumGetClimateMode.WorldGenValues, 0.0);
        if (cc == null) return 0.5;

        double rainfall = GameMath.Clamp(cc.WorldgenRainfall, 0f, 1f);
        double forest = GameMath.Clamp(cc.ForestDensity, 0f, 1f);
        return GameMath.Clamp(rainfall + ForestWeight * (forest - 0.5), 0.0, 1.0);
    }
}
