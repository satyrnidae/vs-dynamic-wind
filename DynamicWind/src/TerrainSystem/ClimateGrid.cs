// Coarse worldgen climate window that the server sends to each client for rain and snow far from loaded chunks.

using System;
using System.IO;

namespace DynamicWind.TerrainSystem;

/// <summary>
/// Coarse window of the worldgen climate with one temperature byte and one rainfall byte per node. The client
/// game has no climate data for a map region that it did not load. The server computes the climate from the
/// world generator and syncs this window. It does not change after it is built. Node (tx, tz) holds the
/// climate at the world point (tx * TileSize, tz * TileSize).
///
/// A lookup interpolates bilinearly. It has no game types, so the tests can link it.
/// </summary>
public sealed class ClimateGrid : GridWindow
{
    /// <summary>The distance in world blocks between grid nodes.</summary>
    public const int TileSize = 64;
    /// <summary>The half-extent of the window in tiles (48 x 64 = 3072 blocks) around the center tile.</summary>
    public const int HalfExtentTiles = 48;

    private readonly byte[] temps;
    private readonly byte[] rains;

    private ClimateGrid(int originTileX, int originTileZ, int width, int height, byte[] temps, byte[] rains)
        : base(TileSize, originTileX, originTileZ, width, height)
    {
        this.temps = temps;
        this.rains = rains;
    }

    /// <summary>Samples a window around the center point. <paramref name="sample"/> maps world x and z to a packed
    /// climate value of the game. Temperature is in bits 16 to 23. Rainfall is in bits 8 to 15.</summary>
    public static ClimateGrid Build(double centerX, double centerZ, Func<int, int, int> sample)
    {
        const int side = HalfExtentTiles * 2 + 1;
        var temps = new byte[side * side];
        var rains = new byte[side * side];
        var (ox, oz, n) = SampleAround(centerX, centerZ, TileSize, HalfExtentTiles, (i, x, z) =>
        {
            int climate = sample(x, z);
            temps[i] = (byte)(climate >> 16);
            rains[i] = (byte)(climate >> 8);
        });
        return new ClimateGrid(ox, oz, n, n, temps, rains);
    }

    /// <summary>Returns the raw temperature and rainfall (0 to 255) at a world point. Returns false if the point
    /// is outside the window.</summary>
    public bool TryGet(double x, double z, out int temperature, out int rainfall)
    {
        temperature = 0;
        rainfall = 0;
        if (!TryLocate(x, z, out int i, out double tx, out double tz)) return false;
        temperature = Interpolate(temps, i, tx, tz);
        rainfall = Interpolate(rains, i, tx, tz);
        return true;
    }

    private int Interpolate(byte[] data, int i, double tx, double tz)
        => (int)Math.Round(Bilinear(data[i], data[i + 1], data[i + Width], data[i + Width + 1], tx, tz));

    // The wire form is all temperatures and then all rainfalls.
    protected override void Write(Stream stream)
    {
        stream.Write(temps, 0, temps.Length);
        stream.Write(rains, 0, rains.Length);
    }

    public static ClimateGrid? Decode(int originTileX, int originTileZ, int width, int height, byte[] packed)
        => Inflate(width, height, packed, stream =>
        {
            var temps = new byte[width * height];
            var rains = new byte[width * height];
            stream.ReadExactly(temps);
            stream.ReadExactly(rains);
            return new ClimateGrid(originTileX, originTileZ, width, height, temps, rains);
        });
}
