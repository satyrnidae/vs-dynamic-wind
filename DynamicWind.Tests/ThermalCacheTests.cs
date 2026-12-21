// Unit tests for the tile and time-bucket cache in ThermalCache.

using DynamicWind.TerrainSystem;
using Xunit;

namespace DynamicWind.Tests;

public class ThermalCacheTests
{
    [Fact]
    public void Get_SameTileAndBucket_SamplesOnce()
    {
        int calls = 0;
        var cache = new ThermalCache((_, _, _) => { calls++; return 7.0; }, tile: 8.0, bucketHours: 1.0);

        Assert.Equal(7.0, cache.Get(1, 1, 0.1));
        Assert.Equal(7.0, cache.Get(6, 7, 0.9));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Get_ValueRejectedByFilter_IsNotStored()
    {
        int calls = 0;
        double next = 0.0;
        var cache = new ThermalCache((_, _, _) => { calls++; return next; }, tile: 8.0, bucketHours: 1e9,
            shouldCache: h => h > 0);

        Assert.Equal(0.0, cache.Get(1, 1, 0));
        next = 64.0;
        Assert.Equal(64.0, cache.Get(1, 1, 0));
        Assert.Equal(64.0, cache.Get(1, 1, 0));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Get_PastMaxEntries_ClearsInsteadOfGrowing()
    {
        int calls = 0;
        var cache = new ThermalCache((_, _, _) => { calls++; return 1.0; }, tile: 1.0, bucketHours: 1e9);

        for (int i = 0; i < ThermalCache.MaxEntries; i++) cache.Get(i, 0, 0);
        Assert.Equal(ThermalCache.MaxEntries, calls);

        // One more tile goes past the cap. The cache then clears the map, so tile 0 samples again.
        cache.Get(ThermalCache.MaxEntries, 0, 0);
        cache.Get(0, 0, 0);
        Assert.Equal(ThermalCache.MaxEntries + 2, calls);
    }
}
