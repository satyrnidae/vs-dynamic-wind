// Thread-safe cache that stores slow terrain lookups by coarse tile and time bucket.

using System;
using System.Collections.Generic;
using DynamicWind.WindSystem;

namespace DynamicWind.TerrainSystem;

/// <summary>
/// Coarse, time-bucketed cache around an expensive terrain lookup: the terrain temperature anomaly, the
/// terrain height, or the humidity baseline. These vary slowly in space and time, but
/// <see cref="WindField.WindAt"/> samples them several times per call (numeric gradients) on a hot path,
/// and the temperature lookup calls <c>GetClimateAt</c>.
/// Quantizing to a block tile + a game-hour bucket turns almost every sample into an O(1) dictionary
/// hit, which also avoids repeatedly re-entering the weather-coupling <c>OnGetClimate</c> handler.
/// Thread-safe (item physics may query wind off the main thread).
/// The map clears itself at <see cref="MaxEntries"/>. A cache with a very long time bucket (a static
/// field, such as terrain height) otherwise grows with every tile that any wind query ever touched.
/// </summary>
internal sealed class ThermalCache
{
    private readonly Func<double, double, double, double> inner;
    private readonly double tile;
    private readonly double bucketHours;
    private readonly Func<double, bool>? shouldCache;
    private readonly Dictionary<long, double> map = new();
    private readonly object sync = new();
    private double curBucket = double.NaN;

    /// <summary>Upper bound on cached tiles. 65536 tiles of 8 blocks cover about a 2048-block square.</summary>
    public const int MaxEntries = 65536;

    /// <param name="shouldCache">Optional filter. A sampled value for which it returns false is returned
    /// but not stored, so the next query samples again. Use it for a placeholder value, such as the
    /// height 0 that an unloaded chunk reports.</param>
    public ThermalCache(Func<double, double, double, double> inner, double tile = 32.0, double bucketHours = 0.1,
        Func<double, bool>? shouldCache = null)
    {
        this.inner = inner;
        this.tile = tile;
        this.bucketHours = bucketHours;
        this.shouldCache = shouldCache;
    }

    public double Get(double x, double z, double totalHours)
    {
        double bucket = Math.Floor(totalHours / bucketHours);
        long kx = (long)Math.Floor(x / tile);
        long kz = (long)Math.Floor(z / tile);
        long key = (kx & 0xFFFFFFFFL) | ((kz & 0xFFFFFFFFL) << 32);

        lock (sync)
        {
            if (bucket != curBucket)
            {
                map.Clear();
                curBucket = bucket;
            }
            if (map.TryGetValue(key, out double v)) return v;
        }

        double sampled = inner((kx + 0.5) * tile, (kz + 0.5) * tile, totalHours);
        if (shouldCache != null && !shouldCache(sampled)) return sampled;

        lock (sync)
        {
            if (map.Count >= MaxEntries) map.Clear();
            map[key] = sampled;
        }
        return sampled;
    }
}
