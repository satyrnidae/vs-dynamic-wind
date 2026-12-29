// Static bridge that lets Harmony patches reach the wind field and config of their side.

using DynamicWind.Config;
using DynamicWind.WindSystem;
using Vintagestory.API.Common;

namespace DynamicWind;

/// <summary>
/// Static bridge that lets Harmony patches reach the active wind field and config of their side. A Harmony
/// patch cannot receive instance references. In singleplayer, the integrated server and the client run in
/// one process, so both pairs can be set. Each patch selects the pair from the side of its entity or world.
/// </summary>
public static class DynamicWindRuntime
{
    public static WindField? ServerField;
    public static DynamicWindConfig? ServerConfig;

    public static WindField? ClientField;

    /// <summary>The latest worldgen climate window from the server. The client replaces it as a whole, and the
    /// cloud thread reads it with no lock.</summary>
    public static volatile TerrainSystem.ClimateGrid? ClientClimateGrid;
    /// <summary>The client copy of the synced settings. In multiplayer, the server values replace it.</summary>
    public static DynamicWindConfig? ClientSyncedConfig;
    /// <summary>The settings of the local player. They never go over the network.</summary>
    public static DynamicWindClientConfig? ClientConfig;

    /// <summary>The client mod system instance. Client-only callers, for example
    /// <see cref="Client.MapLayers.WindArrowMapLayer"/>, use it to call
    /// <see cref="DynamicWindModCommon.ComputeWindSpeed"/>, so they need no copy of the formula.</summary>
    public static DynamicWindModCommon? ClientModSystem;

    public static WindField? FieldFor(EnumAppSide side)
        => side == EnumAppSide.Server ? ServerField : ClientField;

    public static DynamicWindConfig? ConfigFor(EnumAppSide side)
        => side == EnumAppSide.Server ? ServerConfig : ClientSyncedConfig;
}
