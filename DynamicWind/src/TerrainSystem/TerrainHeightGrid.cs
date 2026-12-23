// Coarse terrain height window that the server sends to each client for orographic wind.

using System;
using System.IO;

namespace DynamicWind.TerrainSystem;

/// <summary>
/// Coarse terrain height window with one short per tile. The server samples it from Algernons Terrain
/// Sampler and syncs it to each client. The client can then run the same orographic math as the server
/// where its own chunks are not loaded. The window does not change after it is built. Tile (tx, tz) holds
/// the height at the world point (tx * TileSize, tz * TileSize). A lookup interpolates bilinearly between
/// the four nearest nodes.
/// </summary>
public sealed class TerrainHeightGrid : GridWindow
{
    /// <summary>The distance in world blocks between grid nodes.</summary>
    public const int TileSize = 32;
    /// <summary>The half-extent of the window in tiles (94 x 32 = 3008 blocks) around the center tile.</summary>
    public const int HalfExtentTiles = 94;

    private readonly short[] data;

    public TerrainHeightGrid(int originTileX, int originTileZ, int width, int height, short[] data)
        : base(TileSize, originTileX, originTileZ, width, height)
    {
        if (width < 2 || height < 2 || data.Length != width * height)
            throw new ArgumentException("Bad terrain grid dimensions.");
        this.data = data;
    }

    /// <summary>Returns the bilinear height at a world point. Returns false if the point is outside the
    /// window.</summary>
    public bool TryGet(double x, double z, out double height)
    {
        height = 0;
        if (!TryLocate(x, z, out int i, out double tx, out double tz)) return false;
        height = Bilinear(data[i], data[i + 1], data[i + Width], data[i + Width + 1], tx, tz);
        return true;
    }

    // The wire form is a row-major list of shorts. Each short is the wrapping difference from the previous
    // one. Terrain is smooth, so the differences are small and compress well. The list is little-endian.
    protected override void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        short prev = 0;
        foreach (short v in data)
        {
            w.Write(unchecked((short)(v - prev)));
            prev = v;
        }
    }

    public static TerrainHeightGrid? Decode(int originTileX, int originTileZ, int width, int height, byte[] packed)
        => Inflate(width, height, packed, stream =>
        {
            var values = new short[width * height];
            using var r = new BinaryReader(stream);
            short prev = 0;
            for (int i = 0; i < values.Length; i++)
            {
                prev = unchecked((short)(prev + r.ReadInt16()));
                values[i] = prev;
            }
            return new TerrainHeightGrid(originTileX, originTileZ, width, height, values);
        });

    /// <summary>Samples a window around the center point with <paramref name="sample"/>, which maps world
    /// x and z to a height.</summary>
    public static TerrainHeightGrid Build(double centerX, double centerZ, Func<int, int, int> sample)
    {
        const int side = HalfExtentTiles * 2 + 1;
        var values = new short[side * side];
        var (ox, oz, n) = SampleAround(centerX, centerZ, TileSize, HalfExtentTiles,
            (i, x, z) => values[i] = (short)Math.Clamp(sample(x, z), short.MinValue, short.MaxValue));
        return new TerrainHeightGrid(ox, oz, n, n, values);
    }
}
