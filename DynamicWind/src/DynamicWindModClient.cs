// Client mod system: mirrors the server config and wind field, and applies the client patches and map layers.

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
/// Client side: mirrors the server's config + wind field, runs the directional wind hook (so local
/// particles/foliage/dropped items follow the wind), patches the cloud renderer so clouds drift along
/// the wind vector, and wires the optional ConfigLib GUI.
/// </summary>
public class DynamicWindModClient : DynamicWindModCommon
{
    private ICoreClientAPI capi = null!;
    private IClientNetworkChannel ClientChannel => (IClientNetworkChannel)Channel;
    private Harmony? harmony;
    private SailDiagnosticsCommands? sailDiagnostics;
    // Latest server-synced terrain window; swapped whole (immutable), read lock-free from the wind hook.
    private volatile TerrainHeightGrid? terrainGrid;

    private void OnTerrainGridReceived(TerrainGridPacket packet)
    {
        TerrainHeightGrid? grid = TerrainHeightGrid.Decode(packet.OriginTileX, packet.OriginTileZ, packet.Width, packet.Height, packet.Packed);
        if (grid == null)
        {
            Mod.Logger.Warning("[dynamicwind] Ignoring malformed terrain grid packet.");
            return;
        }
        terrainGrid = grid;
    }

    #region Setup

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI api)
    {
        capi = api;
        DynamicWindRuntime.ClientField = Field;
        DynamicWindRuntime.ClientConfig = Config;
        DynamicWindRuntime.ClientModSystem = this;
        api.Event.LevelFinalize += () => SetupWorldGeometry(api);

        SetupTerrainTempFunc(api);
        SetupTerrainHumidityFunc(api);
        // Client has no terrain sampler. Inside the server-synced height window (TerrainGridPacket) use that,
        // so orographic wind matches the server's; outside it fall back to the rain-map height, which only
        // works for loaded chunks (and returns 0 elsewhere). A 0 is not cached, so the tile reads its real
        // height once its chunk loads.
        var heightCache = new ThermalCache((x, z, _) => api.World.BlockAccessor.GetRainMapHeightAt((int)x, (int)z),
            tile: 8.0, bucketHours: 1e9, shouldCache: h => h > 0);
        Field.TerrainHeightFunc = (x, z) =>
        {
            TerrainHeightGrid? grid = terrainGrid;
            return grid != null && grid.TryGet(x, z, out double h) ? h : heightCache.Get(x, z, 0);
        };

        api.Event.OnGetWindSpeed += OnGetWindSpeed;
        api.Event.OnGetClimate += OnGetClimate;

        // Vanilla's rain particle template never opts into continuous wind-affectedness the way
        // snow/dust/splash do (WeatherSimulationParticles' static particle-prop templates) - a raindrop's
        // velocity is fixed at spawn from that tick's GetWindSpeedAt sample and never re-oriented in
        // flight. That's invisible under vanilla's own always-due-East wind (spawn direction == in-flight
        // direction, always), but becomes a visible bug here: as the field's bearing rotates, already-
        // falling rain keeps the direction it spawned with instead of turning with the wind like snow
        // does. WeatherParticleProps.BeginParticle re-seeds ParentVelocity from
        // GlobalConstants.CurrentWindSpeedClient (itself sourced from GetWindSpeedAt, so already
        // directional) once per particle whenever WindAffectednes > 0 - matching snow's own value turns
        // that on for rain too. rainParticle is a public static field, so no Harmony patch is needed.
        WeatherSimulationParticles.rainParticle.WindAffected = true;
        WeatherSimulationParticles.rainParticle.WindAffectednes = 1f;

        ClientChannel.SetMessageHandler<DynamicWindConfig>(OnConfigReceived);
        ClientChannel.SetMessageHandler<WindFieldState>(OnStateReceived);
        ClientChannel.SetMessageHandler<TerrainGridPacket>(OnTerrainGridReceived);

        // Sail trim diagnostics (".dwind sail" / ".dwind sailgraph"). Trim itself now comes from Ctrl+A/D
        // (SailboatWind.HandleCtrlTrim), read directly off synced EntityControls - no client input to wire up here.
        sailDiagnostics = new SailDiagnosticsCommands(api);
        sailDiagnostics.Register();

        harmony = new Harmony("dynamicwind.client");
        CloudRendererPatch.Apply(harmony, api, Mod.Logger);
        // Sailboat thrust runs on BOTH sides: EntityBoat drives SeatsToMotion from OnRenderFrame on the
        // client for prediction and from OnGameTick on the server. Trim makes any divergence between the
        // two visible, so the client has to evaluate the same model rather than vanilla's constant.
        SailboatWind.Apply(harmony, Mod.Logger);
        // Gate precipitation by pressure on the client too, so the Doppler radar (which reads the
        // client's GetPrecipitation) matches the clouds/rain. In singleplayer the server already patched the
        // shared base method, so PatchGuard makes this call a no-op there.
        WeatherCoupling.Apply(harmony, Mod.Logger);

        // Optional: fix the locally-installed HUD Clock mod's wind readout (it reads vanilla's raw
        // scalar wind, bypassing the directional hook) and add an 8-point cardinal direction.
        if (api.ModLoader.IsModEnabled(HudClockWindPatch.HudClockModId))
        {
            HudClockWindPatch.Apply(harmony, api, Mod.Logger);
            // Config.HumidityHudClockLineEnabled is checked live inside the patch (a clientside-only
            // setting, toggleable without restart), not gated here.
            HudClockHumidityPatch.Apply(harmony, api, Mod.Logger);
        }

        // Wind-direction arrow overlay on the world map (all layers skip the minimap). Registered before the
        // map manager instantiates layers (OnLvlFinalize), so it is picked up automatically.
        WorldMapManager? mapManager = api.ModLoader.GetModSystem<WorldMapManager>();
        mapManager?.RegisterMapLayer<WindArrowMapLayer>("dynamicwindarrows", 1.0);
        mapManager?.RegisterMapLayer<DopplerRadarMapLayer>("dynamicwindradar", 0.9);
        mapManager?.RegisterMapLayer<FrontMapLayer>("dynamicwindfronts", 0.95);

        Mod.Logger.Notification("[dynamicwind] Client started.");
    }

    public override void AssetsLoaded(ICoreAPI api)
    {
        base.AssetsLoaded(api);

        // Optional ConfigLib GUI. Register HERE, not in StartClientSide: ConfigLib snapshots its mod
        // list once, when it builds the config window at world-join config sync. AssetsLoaded is the
        // one phase that runs both AFTER lang assets load (so setting labels localize) and BEFORE that
        // snapshot - registering any later (e.g. StartClientSide) leaves this mod off the list entirely.
        // Isolated + guarded so a missing configlib.dll can never trip a type-load failure (see
        // DynamicWindConfigLib).
        if (api.ModLoader.IsModEnabled(DynamicWindConfigLib.ConfigLibModId))
        {
            DynamicWindConfigLib.TryRegister(api, Config, OnConfigEditedLocally, ApplyConfigToField, Mod.Logger);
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

    // Sets BaseStrength/MeanderAmplitude/CyclonicInflowAngle/SeasonalBiasZ. ApplyConfigToField sets other
    // fields only, so the order of the config and state packets does not matter.
    private void OnStateReceived(WindFieldState s)
    {
        if (s?.Cells == null) return;
        // Cells and AnchorHours must update together: WindAt combines them (elapsed = totalHours -
        // AnchorHours) to extrapolate each cell's effective position, so a reader must never see new
        // cells paired with a stale anchor (or vice versa).
        lock (Field.CellsLock)
        {
            Field.Cells.Clear();
            Field.Cells.AddRange(s.Cells);
            Field.AnchorHours = s.TotalHoursAnchor;
        }
        Field.BaseStrength = s.BaseStrength;
        Field.MeanderAmplitude = s.MeanderAmplitude;
        Field.CyclonicInflowAngle = s.CyclonicInflowAngle;
        Field.SeasonalBiasZ = s.SeasonalBiasZ;
        // Cloud drift arrives re-based to the same anchor as the cells (see WindFieldSimulation.Snapshot),
        // so the client extrapolates it from there exactly as it extrapolates cell positions.
        Field.CloudDriftX = s.DriftX;
        Field.CloudDriftZ = s.DriftZ;
        Field.CloudDriftVelX = s.DriftVelX;
        Field.CloudDriftVelZ = s.DriftVelZ;
        Field.CloudDriftHours = s.TotalHoursAnchor;
    }

    /// <summary>
    /// Called when the player edits config in the ConfigLib GUI. Config is server-authoritative, so the client
    /// does not apply the change. It sends a request, and the server checks privilege, applies and broadcasts. In
    /// singleplayer the host is privileged so this round-trips immediately.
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
            capi.Event.OnGetWindSpeed -= OnGetWindSpeed;
            capi.Event.OnGetClimate -= OnGetClimate;
        }
        sailDiagnostics = null;
        if (harmony != null) PatchGuard.Release(harmony.Id);
        harmony?.UnpatchAll("dynamicwind.client");
        DynamicWindRuntime.ClientField = null;
        DynamicWindRuntime.ClientConfig = null;
        DynamicWindRuntime.ClientModSystem = null;
    }

    #endregion
}
