// Coarse terrain height window that the server sends to each client for orographic wind.

using DynamicWind.Config;
using System;
using System.IO;
using System.IO.Compression;

namespace DynamicWind.TerrainSystem;

/// <summary>
/// Coarse terrain height window with one short per tile. The server samples it from Algernons Terrain
/// Sampler and syncs it to each client. The client can then run the same orographic math as the server
/// where its own chunks are not loaded. The window does not change after it is built. Tile (tx, tz) holds
/// the height at the world point (tx * TileSize, tz * TileSize). A lookup interpolates bilinearly between
/// the four nearest nodes.
/// </summary>
public sealed class TerrainHeightGrid
{
    /// <summary>The distance in world blocks between grid nodes.</summary>
    public const int TileSize = 32;
    /// <summary>The half-extent of the window in tiles (94 x 32 = 3008 blocks) around the center tile.</summary>
    public const int HalfExtentTiles = 94;
    /// <summary>The distance in blocks from the window center at which the server sends a new window.</summary>
    public static double ResendDistance => MagicNumbers.Current.Server.TerrainGrid.ResendDistance;

    public readonly int OriginTileX;
    public readonly int OriginTileZ;
    public readonly int Width;
    public readonly int Height;
    private readonly short[] data;

    public TerrainHeightGrid(int originTileX, int originTileZ, int width, int height, short[] data)
    {
        if (width < 2 || height < 2 || data.Length != width * height)
            throw new ArgumentException("Bad terrain grid dimensions.");
        OriginTileX = originTileX;
        OriginTileZ = originTileZ;
        Width = width;
        Height = height;
        this.data = data;
    }

    /// <summary>The world-space center of the window.</summary>
    public (double X, double Z) Centre =>
        ((OriginTileX + (Width - 1) / 2.0) * TileSize, (OriginTileZ + (Height - 1) / 2.0) * TileSize);

    public short NodeAt(int ix, int iz) => data[iz * Width + ix];

    /// <summary>Returns the bilinear height at a world point. Returns false if the point is outside the
    /// window.</summary>
    public bool TryGet(double x, double z, out double height)
    {
        double fx = x / TileSize - OriginTileX;
        double fz = z / TileSize - OriginTileZ;
        height = 0;
        if (fx < 0 || fz < 0 || fx >= Width - 1 || fz >= Height - 1) return false;
        int ix = (int)fx, iz = (int)fz;
        double tx = fx - ix, tz = fz - iz;
        int i = iz * Width + ix;
        double h0 = data[i] + (data[i + 1] - data[i]) * tx;
        double h1 = data[i + Width] + (data[i + Width + 1] - data[i + Width]) * tx;
        height = h0 + (h1 - h0) * tz;
        return true;
    }

    /// <summary>
    /// The wire form is a row-major list of shorts. Each short is the wrapping difference from the previous
    /// one. Terrain is smooth, so the differences are small and compress well. The list is little-endian
    /// and then deflated.
    /// </summary>
    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        using (var w = new BinaryWriter(z))
        {
            short prev = 0;
            foreach (short v in data)
            {
                w.Write(unchecked((short)(v - prev)));
                prev = v;
            }
        }
        return ms.ToArray();
    }

    public static TerrainHeightGrid? Decode(int originTileX, int originTileZ, int width, int height, byte[] packed)
    {
        if (width < 2 || height < 2 || width > 1024 || height > 1024 || packed.Length == 0) return null;
        try
        {
            var values = new short[width * height];
            using var ms = new MemoryStream(packed);
            using var z = new DeflateStream(ms, CompressionMode.Decompress);
            using var r = new BinaryReader(z);
            short prev = 0;
            for (int i = 0; i < values.Length; i++)
            {
                prev = unchecked((short)(prev + r.ReadInt16()));
                values[i] = prev;
            }
            return new TerrainHeightGrid(originTileX, originTileZ, width, height, values);
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException or IOException)
        {
            return null;
        }
    }

    /// <summary>Samples a window around the center point with <paramref name="sample"/>, which maps world
    /// x and z to a height.</summary>
    public static TerrainHeightGrid Build(double centreX, double centreZ, Func<int, int, int> sample)
    {
        int cx = (int)Math.Floor(centreX / TileSize);
        int cz = (int)Math.Floor(centreZ / TileSize);
        int ox = cx - HalfExtentTiles, oz = cz - HalfExtentTiles;
        int n = HalfExtentTiles * 2 + 1;
        var values = new short[n * n];
        for (int iz = 0; iz < n; iz++)
        {
            for (int ix = 0; ix < n; ix++)
            {
                int h = sample((ox + ix) * TileSize, (oz + iz) * TileSize);
                values[iz * n + ix] = (short)Math.Clamp(h, short.MinValue, short.MaxValue);
            }
        }
        return new TerrainHeightGrid(ox, oz, n, n, values);
    }
}
