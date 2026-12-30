// Reads the worldgen climate at any position, also where no map region exists.

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Datastructures;
using Vintagestory.ServerMods;

namespace DynamicWind.TerrainSystem;

/// <summary>
/// Computes the worldgen climate of a map region with a private copy of the climate generator of
/// <see cref="GenMaps"/>. It generates no chunks and no map regions. It makes the same call as
/// <c>GenMaps.OnMapRegionGen</c>, so the values match the climate map that the region gets later. It does not
/// apply the climate that story locations force around themselves.
///
/// The generator holds its random seed in a field and the world generation thread uses it at the same time.
/// The sampler therefore copies each object of the generator chain. Do not share one instance between threads.
/// </summary>
public sealed class WorldgenClimateSampler
{
    // The climate map padding in GenMaps.OnMapRegionGen.
    private const int Padding = 2;

    private static readonly MethodInfo MEMBERWISE_CLONE_METHOD = AccessTools.Method(typeof(object), "MemberwiseClone");

    private readonly MapLayerBase generator;
    private readonly int noiseSize;
    private readonly int regionSize;
    private readonly int mapSizeX;
    private readonly int mapSizeZ;
    private readonly Dictionary<(int, int), IntDataMap2D> regions = new();

    private WorldgenClimateSampler(MapLayerBase generator, int noiseSize, int regionSize, int mapSizeX, int mapSizeZ)
    {
        this.generator = generator;
        this.noiseSize = noiseSize;
        this.regionSize = regionSize;
        this.mapSizeX = mapSizeX;
        this.mapSizeZ = mapSizeZ;
    }

    /// <summary>Returns null if the world has no climate generator, for example with a world type that this
    /// game mod does not generate.</summary>
    public static WorldgenClimateSampler? TryCreate(GenMaps? genMaps, int regionSize, int mapSizeX, int mapSizeZ)
    {
        if (genMaps?.climateGen == null || genMaps.noiseSizeClimate <= 0 || regionSize <= 0) return null;
        return new WorldgenClimateSampler(Copy(genMaps.climateGen), genMaps.noiseSizeClimate, regionSize, mapSizeX, mapSizeZ);
    }

    // Copies a generator, its parent layer and its climate noise. The generator reads its seed from those objects.
    private static T Copy<T>(T source) where T : class
    {
        T copy = (T)MEMBERWISE_CLONE_METHOD.Invoke(source, null)!;
        foreach (string name in new[] { "parent", "noiseMap" })
        {
            FieldInfo? field = null;
            for (Type? t = copy.GetType(); t != null && field == null; t = t.BaseType)
            {
                field = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            }
            object? child = field?.GetValue(copy);
            if (child is NoiseBase) field!.SetValue(copy, Copy(child));
        }
        return copy;
    }

    /// <summary>Returns the packed climate value at a block position. A position outside the map reads the
    /// nearest edge.</summary>
    public int ClimateAt(int x, int z)
    {
        x = Math.Clamp(x, 0, mapSizeX - 1);
        z = Math.Clamp(z, 0, mapSizeZ - 1);
        var key = (x / regionSize, z / regionSize);
        if (!regions.TryGetValue(key, out IntDataMap2D? map))
        {
            int size = noiseSize + 2 * Padding;
            map = new IntDataMap2D
            {
                Data = generator.GenLayer(key.Item1 * noiseSize - Padding, key.Item2 * noiseSize - Padding, size, size),
                Size = size,
                TopLeftPadding = Padding,
                BottomRightPadding = Padding,
            };
            regions[key] = map;
        }
        float fx = (float)(x % regionSize) / regionSize * map.InnerSize;
        float fz = (float)(z % regionSize) / regionSize * map.InnerSize;
        return map.GetColorLerpedCorrectly(fx, fz);
    }
}
