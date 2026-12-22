// The window math and the wire form that the terrain and climate windows share.

using System;
using System.IO;
using System.IO.Compression;

namespace DynamicWind.TerrainSystem;

/// <summary>The wire fields of a window packet.</summary>
public interface IGridPacket
{
    int OriginTileX { get; set; }
    int OriginTileZ { get; set; }
    int Width { get; set; }
    int Height { get; set; }
    byte[] Packed { get; set; }
}

/// <summary>
/// Square window of values on a world grid. Node (tx, tz) holds the value at the world point
/// (tx * <c>tileSize</c>, tz * <c>tileSize</c>). The window does not change after it is built.
/// </summary>
public abstract class GridWindow(int tileSize, int originTileX, int originTileZ, int width, int height)
{
    public readonly int OriginTileX = originTileX;
    public readonly int OriginTileZ = originTileZ;
    public readonly int Width = width;
    public readonly int Height = height;

    /// <summary>The world-space center of the window.</summary>
    public (double X, double Z) Center =>
        ((OriginTileX + (Width - 1) / 2.0) * tileSize, (OriginTileZ + (Height - 1) / 2.0) * tileSize);

    /// <summary>Returns the deflated wire form of the values.</summary>
    public byte[] Encode()
    {
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            Write(z);
        }
        return ms.ToArray();
    }

    /// <summary>Writes the values of the window to <paramref name="stream"/>.</summary>
    protected abstract void Write(Stream stream);

    /// <summary>Returns a new packet that carries this window.</summary>
    // The server calls this method. The test project compiles this file without the server, so it reports no caller.
    // ReSharper disable once UnusedMember.Global
    public TPacket ToPacket<TPacket>() where TPacket : IGridPacket, new() => new()
    {
        OriginTileX = OriginTileX,
        OriginTileZ = OriginTileZ,
        Width = Width,
        Height = Height,
        Packed = Encode(),
    };

    /// <summary>Finds the grid cell of a world point. <paramref name="index"/> is its north-west node.
    /// <paramref name="tx"/> and <paramref name="tz"/> are the position in the cell. Returns false if the point is
    /// outside the window.</summary>
    protected bool TryLocate(double x, double z, out int index, out double tx, out double tz)
    {
        double fx = x / tileSize - OriginTileX;
        double fz = z / tileSize - OriginTileZ;
        index = 0;
        tx = tz = 0;
        if (fx < 0 || fz < 0 || fx >= Width - 1 || fz >= Height - 1) return false;
        int ix = (int)fx, iz = (int)fz;
        tx = fx - ix;
        tz = fz - iz;
        index = iz * Width + ix;
        return true;
    }

    /// <summary>Interpolates between the four nodes of a cell.</summary>
    protected static double Bilinear(double northWest, double northEast, double southWest, double southEast,
        double tx, double tz)
    {
        double north = northWest + (northEast - northWest) * tx;
        double south = southWest + (southEast - southWest) * tx;
        return north + (south - north) * tz;
    }

    /// <summary>Calls <paramref name="sample"/> with the row-major index and the world x and z of each node of a
    /// window around the center point. Returns the origin tile and the node count of one side.</summary>
    protected static (int OriginX, int OriginZ, int Side) SampleAround(double centerX, double centerZ, int tileSize,
        int halfExtentTiles, Action<int, int, int> sample)
    {
        int ox = (int)Math.Floor(centerX / tileSize) - halfExtentTiles;
        int oz = (int)Math.Floor(centerZ / tileSize) - halfExtentTiles;
        int n = halfExtentTiles * 2 + 1;
        for (int iz = 0; iz < n; iz++)
        {
            for (int ix = 0; ix < n; ix++) sample(iz * n + ix, (ox + ix) * tileSize, (oz + iz) * tileSize);
        }
        return (ox, oz, n);
    }

    /// <summary>Inflates a wire form and passes the stream to <paramref name="read"/>. Returns null if the
    /// dimensions or the data are bad.</summary>
    protected static TGrid? Inflate<TGrid>(int width, int height, byte[] packed, Func<Stream, TGrid> read)
        where TGrid : GridWindow
    {
        if (width < 2 || height < 2 || width > 1024 || height > 1024 || packed.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(packed);
            using var z = new DeflateStream(ms, CompressionMode.Decompress);
            return read(z);
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException or IOException)
        {
            return null;
        }
    }
}
