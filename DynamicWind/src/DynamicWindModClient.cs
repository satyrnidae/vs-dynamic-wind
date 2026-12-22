// Client mod system. It mirrors the server config and wind field, and applies the client patches and map layers.

using System;
using System.Collections.Generic;
using DynamicWind.Client;
using DynamicWind.Client.MapLayers;
using DynamicWind.Client.Patches;
using DynamicWind.Config;
using DynamicWind.Network;
using DynamicWind.Patches;
using DynamicWind.TerrainSystem;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace DynamicWind;

/// <summary>
/// Client side of the mod. It mirrors the config and the wind field of the server. It runs the directional
/// wind hook, so local particles, foliage and dropped items follow the wind. It patches the cloud renderer,
/// so clouds drift along the wind vector. It connects the optional ConfigLib GUI.
/// </summary>
public class DynamicWindModClient : DynamicWindModCommon
{
    private ICoreClientAPI? capi; // Null if the client side never started.
    private IClientNetworkChannel ClientChannel => (IClientNetworkChannel)Channel;
    private Harmony? harmony;
    private SailDiagnosticsCommands? sailDiagnostics;
    // The latest terrain window from the server. The code replaces it as a whole (it is immutable), and the wind hook
    // reads it with no lock.
    private volatile TerrainHeightGrid? terrainGrid;

    private void OnTerrainGridReceived(TerrainGridPacket packet)
        => terrainGrid = DecodeGrid(packet, "terrain", TerrainHeightGrid.Decode) ?? terrainGrid;

    private void OnClimateGridReceived(ClimateGridPacket packet)
        => DynamicWindRuntime.ClientClimateGrid =
            DecodeGrid(packet, "climate", ClimateGrid.Decode) ?? DynamicWindRuntime.ClientClimateGrid;

    private TGrid? DecodeGrid<TGrid>(IGridPacket packet, string kind,
        Func<int, int, int, int, byte[], TGrid?> decode) where TGrid : GridWindow
    {
        TGrid? grid = decode(packet.OriginTileX, packet.OriginTileZ, packet.Width, packet.Height, packet.Packed);
        if (grid == null) Mod.Logger.Warning("[dynamicwind] Ignoring malformed {0} grid packet.", kind);
        return grid;
    }

    #region Setup

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

    /// <summary>The settings of the local player, from <see cref="ConfigPaths.ClientConfig"/>.</summary>
    public DynamicWindClientConfig ClientConfig { get; private set; } = new();

    public override void Start(ICoreAPI api)
    {
        base.Start(api);
        LoadClientConfig(api);
    }

    private void LoadClientConfig(ICoreAPI api)
    {
        try
        {
            ClientConfig = api.LoadModConfig<DynamicWindClientConfig>(ConfigPaths.ClientConfig) ?? new DynamicWindClientConfig();
        }
        catch (Exception e)
        {
            Mod.Logger.Error("[dynamicwind] Failed to load the client config, using defaults: {0}", e);
            ClientConfig = new DynamicWindClientConfig();
        }
        try { api.StoreModConfig(ClientConfig, ConfigPaths.ClientConfig); }
        catch (Exception e) { Mod.Logger.Warning("[dynamicwind] Failed to store the client config: {0}", e); }
    }

    private void OnLevelFinalize() => SetupWorldGeometry(capi!);

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        // ReSharper disable once InconsistentlySynchronizedField
        DynamicWindRuntime.ClientField = Field;
        DynamicWindRuntime.ClientSyncedConfig = Config;
        DynamicWindRuntime.ClientConfig = ClientConfig;
        DynamicWindRuntime.ClientModSystem = this;
        api.Event.LevelFinalize += OnLevelFinalize;

        SetupTerrainTempFunc(api);
        SetupTerrainHumidityFunc(api);
        // The client has no terrain sampler. Inside the height window from the server (TerrainGridPacket), it
        // uses that window, so the orographic wind matches the server. Outside the window, it uses the
        // rain-map height, which works only for loaded chunks and returns 0 elsewhere. The cache does not
        // store a 0, so the tile reads its real height when its chunk loads.
        var heightCache = new ThermalCache((x, z, _) => api.World.BlockAccessor.GetRainMapHeightAt((int)x, (int)z),
            tile: 8.0, bucketHours: 1e9, shouldCache: h => h > 0);
        // ReSharper disable once InconsistentlySynchronizedField
        Field.TerrainHeightFunc = (x, z) =>
        {
            TerrainHeightGrid? grid = terrainGrid;
            return grid != null && grid.TryGet(x, z, out double h) ? h : heightCache.Get(x, z, 0);
        };

        api.Event.OnGetWindSpeed += OnGetWindSpeed;
        api.Event.OnGetClimate += OnGetClimate;

        // The vanilla rain particle template does not opt into continuous wind effects, as the snow, dust and
        // splash templates do (the static templates of WeatherSimulationParticles). A raindrop gets its
        // velocity once at spawn, from the GetWindSpeedAt sample of that tick. The velocity does not turn in
        // flight. Under the vanilla due-East wind, the spawn direction always equals the flight direction, so
        // nobody sees the gap. With this mod, the field bearing rotates. Falling rain then keeps its spawn
        // direction, and snow turns with the wind.
        //
        // WeatherParticleProps.BeginParticle sets ParentVelocity again for each particle if WindAffectednes > 0. The
        // source is GlobalConstants.CurrentWindSpeedClient, which comes from GetWindSpeedAt and is already
        // directional. The snow value therefore turns this on for rain. rainParticle is a public static field, so no
        // Harmony patch is necessary.
        WeatherSimulationParticles.rainParticle.WindAffected = true;
        WeatherSimulationParticles.rainParticle.WindAffectednes = 1f;

        ClientChannel.SetMessageHandler<DynamicWindConfig>(OnConfigReceived);
        ClientChannel.SetMessageHandler<WindFieldState>(OnStateReceived);
        ClientChannel.SetMessageHandler<TerrainGridPacket>(OnTerrainGridReceived);
        ClientChannel.SetMessageHandler<ClimateGridPacket>(OnClimateGridReceived);
        ClientChannel.SetMessageHandler<MagicNumbersPacket>(OnMagicNumbersReceived);

        // Sail trim diagnostics (".dwind sail" and ".dwind sailgraph"). Trim input comes from Ctrl+A/D
        // (SailboatWind.HandleCtrlTrim), read from the synced EntityControls, so no client input needs a connection
        // here.
        sailDiagnostics = new SailDiagnosticsCommands(api);
        sailDiagnostics.Register();

        harmony = new Harmony("dynamicwind.client");
        CloudRendererPatch.Apply(harmony, api, Mod.Logger);
        FarCloudRainPatch.Apply(harmony, Mod.Logger);
        // Sailboat thrust runs on both sides. EntityBoat drives SeatsToMotion from OnRenderFrame on the client
        // for prediction and from OnGameTick on the server. Trim makes any difference between the two visible,
        // so the client must evaluate the same model and not the vanilla constant.
        SailboatWind.Apply(harmony, Mod.Logger);
        // Gate precipitation by pressure on the client too, so the Doppler radar, which reads GetPrecipitation
        // of the client, matches the clouds and the rain. In singleplayer, the server already patched the
        // shared base method, so PatchGuard makes this call do nothing there.
        WeatherCoupling.Apply(harmony, Mod.Logger);

        // Optional fix for the wind readout of the HUD Clock mod. That mod reads the raw vanilla scalar wind
        // and skips the directional hook. The patch also adds an 8-point cardinal direction.
        if (api.ModLoader.IsModEnabled(HudClockWindPatch.HudClockModId))
        {
            HudClockWindPatch.Apply(harmony, api, Mod.Logger);
            // The patch reads ClientConfig.HumidityHudClockLineEnabled live, so it is not a gate here. It is a
            // client-only setting that the player can change without a restart.
            HudClockHumidityPatch.Apply(harmony, api, Mod.Logger);
        }

        // Wind direction arrow overlay on the world map (all layers skip the minimap). The registration happens
        // before the map manager creates its layers (OnLvlFinalize), so the manager finds the layer.
        WorldMapManager? mapManager = api.ModLoader.GetModSystem<WorldMapManager>();
        mapManager?.RegisterMapLayer<WindArrowMapLayer>("dynamicwindarrows", 1.0);
        mapManager?.RegisterMapLayer<DopplerRadarMapLayer>("dynamicwindradar", 0.9);
        mapManager?.RegisterMapLayer<FrontMapLayer>("dynamicwindfronts", 0.95);

        Mod.Logger.Notification("[dynamicwind] Client started.");
    }

    public override void AssetsLoaded(ICoreAPI api)
    {
        base.AssetsLoaded(api);

        // Optional ConfigLib GUI. Register it here and not in StartClientSide. ConfigLib takes a snapshot of
        // its mod list once, when it builds the config window at the config sync on world join. AssetsLoaded is
        // the only phase that runs after the lang assets load and before that snapshot. The setting labels
        // then get their translations.
        //
        // A later registration, for example in StartClientSide, leaves this mod off the list. The code is isolated
        // and guarded, so a missing configlib.dll cannot cause a type-load failure (see DynamicWindConfigLib).
        if (api.ModLoader.IsModEnabled(DynamicWindConfigLib.ConfigLibModId))
        {
            DynamicWindConfigLib.TryRegister(api, Config, ClientConfig, OnConfigEditedLocally, ApplyConfigToField, Mod.Logger);
        }
    }

    #endregion

    #region Tick and Sync

    private void OnConfigReceived(DynamicWindConfig packet)
    {
        Config.CopyFrom(packet);
        Config.Validate();
        ApplyConfigToField();
    }

    /// <summary>Replaces the local shared magic numbers with the copy of the server. The client keeps its own
    /// client section. The client validates the copy too, so a modified server cannot send values that crash
    /// the client.</summary>
    private void OnMagicNumbersReceived(MagicNumbersPacket? packet)
    {
        if (packet?.Shared == null) return;
        var warnings = new List<string>();
        MagicNumbers next = MagicNumbers.Current.WithShared(packet.Shared);
        next.Validate(warnings);
        foreach (string w in warnings) Mod.Logger.Warning("[dynamicwind] Server magic numbers: {0}", w);
        MagicNumbers.Current = next;
        ApplyConfigToField();
    }

    // Sets SeasonalBiasZ and the cloud drift. ApplyConfigToField sets only other fields, so the order of the
    // config and state packets does not matter.
    private void OnStateReceived(WindFieldState? s)
    {
        if (s?.Cells == null) return;
        // Cells and AnchorHours must change together. WindAt combines them (elapsed = totalHours - AnchorHours)
        // to extrapolate the position of each cell. A reader must therefore never see new cells with an old
        // anchor, or old cells with a new anchor.
        lock (Field.CellsLock)
        {
            Field.Cells.Clear();
            Field.Cells.AddRange(s.Cells);
            Field.AnchorHours = s.TotalHoursAnchor;
            Field.SeasonalBiasZ = s.SeasonalBiasZ;
            // The cloud drift arrives relative to the same anchor as the cells (see
            // WindFieldSimulation.Snapshot). The client extrapolates it from there, as it extrapolates cell
            // positions.
            Field.CloudDriftX = s.DriftX;
            Field.CloudDriftZ = s.DriftZ;
            Field.CloudDriftVelX = s.DriftVelX;
            Field.CloudDriftVelZ = s.DriftVelZ;
            Field.CloudDriftHours = s.TotalHoursAnchor;
        }
    }

    /// <summary>
    /// Called when the player edits the config in the ConfigLib GUI. The config is server-authoritative, so
    /// the client does not apply the change. It sends a request. The server checks the privilege, applies the
    /// change and broadcasts it. In singleplayer, the host is privileged, so the round trip completes at once.
    /// </summary>
    private void OnConfigEditedLocally()
    {
        ClientChannel.SendPacket(new ConfigUpdateRequestPacket { Config = Config });
    }

    #endregion

    #region Lifecycle

    public override void Dispose()
    {
        if (capi != null)
        {
            capi.Event.LevelFinalize -= OnLevelFinalize;
            capi.Event.OnGetWindSpeed -= OnGetWindSpeed;
            capi.Event.OnGetClimate -= OnGetClimate;
        }
        sailDiagnostics = null;
        if (harmony != null) PatchGuard.Release(harmony.Id);
        harmony?.UnpatchAll(harmony.Id);
        DynamicWindRuntime.ClientField = null;
        DynamicWindRuntime.ClientClimateGrid = null;
        DynamicWindRuntime.ClientSyncedConfig = null;
        DynamicWindRuntime.ClientConfig = null;
        DynamicWindRuntime.ClientModSystem = null;
    }

    #endregion
}
