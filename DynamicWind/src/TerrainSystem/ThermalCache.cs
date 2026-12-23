// Thread-safe cache that stores slow terrain lookups by coarse tile and time bucket.

using System;
using System.Collections.Generic;
using System.Threading;
using DynamicWind.WindSystem;

namespace DynamicWind.TerrainSystem;

/// <summary>
/// Coarse cache with time buckets for an expensive terrain lookup. The lookup is the terrain temperature
/// anomaly, the terrain height or the humidity baseline. These values change slowly in space and time.
/// <see cref="WindField.WindAt(double,double,double)"/>
/// samples them several times per call for numeric gradients, on a hot
/// path. The temperature lookup also calls <c>GetClimateAt</c>.
///
/// The cache quantizes each query to a block tile and a game-hour bucket. Almost every sample then becomes an O(1)
/// dictionary hit. This also prevents many calls back into the weather coupling handler <c>OnGetClimate</c>. The
/// cache is thread-safe, because item physics can query the wind from another thread.
///
/// The map clears itself at <see cref="MaxEntries"/>. Without this limit, a cache with a very long time bucket grows
/// with every tile that any wind query touches. Terrain height is such a static field.
/// </summary>
internal sealed class ThermalCache
{
    private readonly Func<double, double, double, double> inner;
    private readonly double tile;
    private readonly double bucketHours;
    private readonly Func<double, bool>? shouldCache;
    private readonly Dictionary<long, double> map = new();
    private readonly Lock sync = new();
    private long curBucket = long.MinValue;

    /// <summary>The maximum number of cached tiles. 65536 tiles of 8 blocks cover a square of about 2048
    /// blocks.</summary>
    public const int MaxEntries = 65536;

    /// <summary>Wraps a lookup of (x, z, totalHours) in the cache.</summary>
    /// <param name="inner">The expensive lookup.</param>
    /// <param name="tile">The size of a cache tile in blocks.</param>
    /// <param name="bucketHours">The length of a time bucket in game hours.</param>
    /// <param name="shouldCache">Optional filter. If it returns false for a sampled value, the cache returns
    /// the value but does not store it, so the next query samples again. Use it for a placeholder value,
    /// for example the height 0 that an unloaded chunk reports.</param>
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
        long bucket = (long)Math.Floor(totalHours / bucketHours);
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
