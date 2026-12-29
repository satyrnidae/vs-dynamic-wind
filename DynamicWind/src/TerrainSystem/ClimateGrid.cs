// Coarse worldgen climate window that the server sends to each client for rain and snow far from loaded chunks.

using System;
using System.IO;
using System.IO.Compression;

namespace DynamicWind.TerrainSystem;

/// <summary>
/// Coarse window of the worldgen climate with one temperature byte and one rainfall byte per node. The client
/// game has no climate data for a map region that it did not load. The server computes the climate from the
/// world generator and syncs this window. It does not change after it is built. Node (tx, tz) holds the
/// climate at the world point (tx * TileSize, tz * TileSize). A lookup interpolates bilinearly. It has no
/// game types, so the tests can link it.
/// </summary>
public sealed class ClimateGrid
{
    /// <summary>The distance in world blocks between grid nodes.</summary>
    public const int TileSize = 64;
    /// <summary>The half-extent of the window in tiles (48 x 64 = 3072 blocks) around the center tile.</summary>
    public const int HalfExtentTiles = 48;

    public readonly int OriginTileX;
    public readonly int OriginTileZ;
    public readonly int Width;
    public readonly int Height;
    private readonly byte[] temps;
    private readonly byte[] rains;

    private ClimateGrid(int originTileX, int originTileZ, int width, int height, byte[] temps, byte[] rains)
    {
        OriginTileX = originTileX;
        OriginTileZ = originTileZ;
        Width = width;
        Height = height;
        this.temps = temps;
        this.rains = rains;
    }

    /// <summary>The world-space center of the window.</summary>
    public (double X, double Z) Center =>
        ((OriginTileX + (Width - 1) / 2.0) * TileSize, (OriginTileZ + (Height - 1) / 2.0) * TileSize);

    /// <summary>Samples a window around the center point. <paramref name="sample"/> maps world x and z to a
    /// packed climate value of the game: temperature in bits 16 to 23 and rainfall in bits 8 to 15.</summary>
    public static ClimateGrid Build(double centerX, double centerZ, Func<int, int, int> sample)
    {
        int ox = (int)Math.Floor(centerX / TileSize) - HalfExtentTiles;
        int oz = (int)Math.Floor(centerZ / TileSize) - HalfExtentTiles;
        int n = HalfExtentTiles * 2 + 1;
        var temps = new byte[n * n];
        var rains = new byte[n * n];
        for (int iz = 0; iz < n; iz++)
        {
            for (int ix = 0; ix < n; ix++)
            {
                int climate = sample((ox + ix) * TileSize, (oz + iz) * TileSize);
                temps[iz * n + ix] = (byte)(climate >> 16);
                rains[iz * n + ix] = (byte)(climate >> 8);
            }
        }
        return new ClimateGrid(ox, oz, n, n, temps, rains);
    }

    /// <summary>Returns the raw temperature and rainfall (0 to 255) at a world point. Returns false if the point
    /// is outside the window.</summary>
    public bool TryGet(double x, double z, out int temperature, out int rainfall)
    {
        double fx = x / TileSize - OriginTileX;
        double fz = z / TileSize - OriginTileZ;
        temperature = 0;
        rainfall = 0;
        if (fx < 0 || fz < 0 || fx >= Width - 1 || fz >= Height - 1) return false;
        int ix = (int)fx, iz = (int)fz;
        double tx = fx - ix, tz = fz - iz;
        int i = iz * Width + ix;
        temperature = Bilinear(temps, i, tx, tz);
        rainfall = Bilinear(rains, i, tx, tz);
        return true;
    }

    private int Bilinear(byte[] data, int i, double tx, double tz)
    {
        double top = data[i] + (data[i + 1] - data[i]) * tx;
        double bottom = data[i + Width] + (data[i + Width + 1] - data[i + Width]) * tx;
        return (int)Math.Round(top + (bottom - top) * tz);
    }

    /// <summary>The wire form is all temperatures and then all rainfalls, deflated.</summary>
    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(temps, 0, temps.Length);
            z.Write(rains, 0, rains.Length);
        }
        return ms.ToArray();
    }

    public static ClimateGrid? Decode(int originTileX, int originTileZ, int width, int height, byte[] packed)
    {
        if (width < 2 || height < 2 || width > 1024 || height > 1024 || packed.Length == 0) return null;
        try
        {
            var temps = new byte[width * height];
            var rains = new byte[width * height];
            using var ms = new MemoryStream(packed);
            using var z = new DeflateStream(ms, CompressionMode.Decompress);
            z.ReadExactly(temps);
            z.ReadExactly(rains);
            return new ClimateGrid(originTileX, originTileZ, width, height, temps, rains);
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException or IOException)
        {
            return null;
        }
    }
}
