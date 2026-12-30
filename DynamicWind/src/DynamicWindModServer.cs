// Server mod system. It runs the pressure simulation, syncs config and field state, and applies the server patches.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DynamicWind.Config;
using AlgernonsTerrainSampler;
using DynamicWind.Compat;
using DynamicWind.Network;
using DynamicWind.Patches;
using DynamicWind.TerrainSystem;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace DynamicWind;

/// <summary>
/// Server side of the mod. It owns the pressure system simulation and is the authoritative source of the
/// config and the wind field. It syncs both to the clients. It applies the server-side Harmony patches
/// (windmills, sailboats, weather coupling). It applies the orographic terrain correction through
/// Algernons Terrain Sampler.
/// </summary>
// Resharper disable once UnusedMember.Global
public class DynamicWindModServer : DynamicWindModCommon
{
    private ICoreServerAPI? sapi; // Null if the server side never started.
    private IServerNetworkChannel ServerChannel => (IServerNetworkChannel)Channel;
    private WindFieldSimulation? sim;
    private TerrainSamplerMod? sampler;
    private Harmony? harmony;
    private long tickListenerId;
    private double lastBroadcastHours;

    #region Setup

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        DynamicWindRuntime.ServerField = Field;
        DynamicWindRuntime.ServerConfig = Config;

// Algernons Terrain Sampler is a hard dependency (see modinfo.json). The platform warning is wrong, because the code is
// not Windows-only.
#pragma warning disable CA1416
        sampler = api.ModLoader.GetModSystem<TerrainSamplerMod>();
        if (sampler == null)
        {
            Mod.Logger.Error("[dynamicwind] Algernons Terrain Sampler not found - orographic effects disabled. (It is a required dependency.)");
        }

        SetupTerrainTempFunc(api);
        SetupTerrainHumidityFunc(api);
        if (sampler != null)
        {
            // Algernons Terrain Sampler gives the terrain height at any coordinate, with no chunk generation.
            var heightCache = new ThermalCache((x, z, _) => sampler.GetBlockColumnHeight((int)x, (int)z), tile: 8.0, bucketHours: 1e9);
            Field.TerrainHeightFunc = (x, z) => heightCache.Get(x, z, 0);
        }
#pragma warning restore CA1416

        sim = new WindFieldSimulation(api, Field, Config);

        api.Event.SaveGameLoaded += OnSaveGameLoaded;
        api.Event.GameWorldSave += OnGameWorldSave;
        api.Event.PlayerJoin += OnPlayerJoin;
        api.Event.PlayerDisconnect += OnPlayerDisconnect;
        api.Event.OnGetWindSpeed += OnGetWindSpeed;
        api.Event.OnGetClimate += OnGetClimate;

        ServerChannel.SetMessageHandler<ConfigUpdateRequestPacket>(OnConfigUpdateRequest);

        tickListenerId = api.Event.RegisterGameTickListener(OnServerTick, 2000);

        harmony = new Harmony("dynamicwind.server");
        WindmillDirectionality.Apply(harmony, Mod.Logger);
        SailboatWind.Apply(harmony, Mod.Logger);
        WeatherCoupling.Apply(harmony, Mod.Logger);

        // Optional humidity and wetness compat with Immersive Body Temperature. The code enters it only if
        // that mod is loaded. It is a soft dependency with no modinfo entry, and AccessTools finds all members.
        if (api.ModLoader.IsModEnabled(ImmersiveBodyTemperatureCompat.ModId) && Config.HumidityBodyTempCompatEnabled)
        {
            ImmersiveBodyTemperatureCompat.Apply(harmony, Mod.Logger);
        }

        DynamicWindCommands.Register(api, Field, Config);

        Mod.Logger.Notification("[dynamicwind] Server started.");
    }

    private void OnSaveGameLoaded()
    {
        SetupWorldGeometry(sapi!);
        sim!.Load();
        // Fill the player snapshot before the first tick of the simulation thread. Otherwise that tick
        // runs the despawn and spawn logic against an empty player list.
        sim.CapturePlayerSnapshot();
        sim.Start();
    }

    private void OnGameWorldSave() => sim!.Save();

    #endregion

    #region Tick and Sync

    // The simulation runs on its own dedicated thread (see WindFieldSimulation.Start). This main-thread tick
    // does two things. It refreshes the snapshot of player positions that the simulation thread reads. Only
    // the main thread can do this safely, because AllOnlinePlayers changes when players join or leave. It
    // also broadcasts the synced state to the clients.
    private void OnServerTick(float dt)
    {
        sim!.CapturePlayerSnapshot();
        SyncTerrainGrids();
        SyncClimateGrids();
        double now = sapi!.World.Calendar.TotalHours;

        // Fronts are a pure, deterministic function of the synced pressure cells, so the client computes them
        // for the overlay. WeatherCoupling couples precipitation directly in GetRainCloudness. The server
        // therefore does not compute fronts here.
        // About every 15 game minutes. Math.Abs covers a calendar that moves back.
        bool heartbeat = Math.Abs(now - lastBroadcastHours) > 0.25;
        if (sim.TakeDirty() || heartbeat)
        {
            lastBroadcastHours = now;
            ServerChannel.BroadcastPacket(sim.Snapshot());
        }
    }

    // The state of one kind of player window. `Sent` holds, for each player, the center (world x, z) of the last
    // window that the server sent. A uid in `Pending` has a build in progress. `RetryAt` holds the tick count
    // before which a failed build does not run again. Only the main thread uses these maps. The build itself
    // runs on the thread pool.
    private sealed class WindowState
    {
        public readonly Dictionary<string, (double X, double Z)> Sent = new();
        public readonly HashSet<string> Pending = [];
        public readonly Dictionary<string, long> RetryAt = new();

        public void Forget(string uid)
        {
            Sent.Remove(uid);
            RetryAt.Remove(uid);
        }
    }

    private const long FailedBuildRetryMs = 60_000;

    private readonly WindowState terrainWindows = new();
    private readonly WindowState climateWindows = new();

    /// <summary>Keeps the terrain window of each player current. It does nothing if orographic wind is off or no
    /// sampler exists. The sampling runs off the main thread, as the simulation thread already calls the
    /// sampler.</summary>
    private void SyncTerrainGrids()
    {
        if (sampler == null || !Config.OrographicEnabled) return;
        var sam = sampler;
        SyncWindows<TerrainGridPacket>(terrainWindows, "terrain", (px, pz) =>
        {
#pragma warning disable CA1416
            TerrainHeightGrid grid = TerrainHeightGrid.Build(px, pz, sam.GetBlockColumnHeight);
#pragma warning restore CA1416
            return (grid.ToPacket<TerrainGridPacket>(), grid.Center);
        });
    }

    /// <summary>Keeps the worldgen climate window of each player current. Each build gets its own sampler,
    /// because a sampler is not safe to share between threads.</summary>
    private void SyncClimateGrids()
    {
        var genMaps = sapi!.ModLoader.GetModSystem<GenMaps>();
        if (genMaps?.climateGen == null) return; // This world type has no climate generator.
        int regionSize = sapi.WorldManager.RegionSize;
        int mapSizeX = sapi.WorldManager.MapSizeX, mapSizeZ = sapi.WorldManager.MapSizeZ;
        SyncWindows<ClimateGridPacket>(climateWindows, "climate", (px, pz) =>
        {
            var climate = WorldgenClimateSampler.TryCreate(genMaps, regionSize, mapSizeX, mapSizeZ);
            if (climate == null) return null;
            ClimateGrid grid = ClimateGrid.Build(px, pz, climate.ClimateAt);
            return (grid.ToPacket<ClimateGridPacket>(), grid.Center);
        });
    }

    /// <summary>
    /// Sends a window to each player who has none. A player also gets a new window after a move of
    /// <c>ResendDistance</c> from its center. The build delegate runs off the main thread
    /// and gets the position of the player. The main thread then sends the packet.
    /// </summary>
    private void SyncWindows<TPacket>(WindowState state, string kind,
        System.Func<double, double, (TPacket Packet, (double X, double Z) Center)?> build)
    {
        foreach (IPlayer p in sapi!.World.AllOnlinePlayers)
        {
            if (p is not IServerPlayer player || player.ConnectionState != EnumClientState.Playing) continue;
            var entity = player.Entity;
            if (entity == null) continue;
            string uid = player.PlayerUID;
            if (state.Pending.Contains(uid)) continue;
            if (state.RetryAt.TryGetValue(uid, out long retryAt) && Environment.TickCount64 < retryAt) continue;
            double px = entity.Pos.X, pz = entity.Pos.Z;
            if (state.Sent.TryGetValue(uid, out var c))
            {
                double dx = px - c.X, dz = pz - c.Z;
                if (dx * dx + dz * dz < MagicNumbers.Current.Server.TerrainGrid.ResendDistance
                    * MagicNumbers.Current.Server.TerrainGrid.ResendDistance) continue;
            }

            state.Pending.Add(uid);
            Task.Run(() =>
            {
                (TPacket Packet, (double X, double Z) Center)? window = null;
                try { window = build(px, pz); }
                catch (Exception e) { Mod.Logger.Error("[dynamicwind] The {0} grid build failed: {1}", kind, e); }
                sapi.Event.EnqueueMainThreadTask(() =>
                {
                    state.Pending.Remove(uid);
                    if (window is not { } built)
                    {
                        state.RetryAt[uid] = Environment.TickCount64 + FailedBuildRetryMs;
                        return;
                    }
                    state.RetryAt.Remove(uid);
                    // The player can be gone. The resend rules above handle every other case.
                    IServerPlayer? target = sapi.World.PlayerByUid(uid) as IServerPlayer;
                    if (target == null || target.ConnectionState != EnumClientState.Playing) return;
                    state.Sent[uid] = built.Center;
                    ServerChannel.SendPacket(built.Packet, target);
                }, "dynamicwind-" + kind + "grid");
            });
        }
    }

    private void OnPlayerDisconnect(IServerPlayer player)
    {
        // The maps keep no entry for a player who left. A rejoin sends new windows.
        terrainWindows.Forget(player.PlayerUID);
        climateWindows.Forget(player.PlayerUID);
    }

    private void OnPlayerJoin(IServerPlayer player)
    {
        // A new client needs its windows, also if the server sent them before.
        terrainWindows.Forget(player.PlayerUID);
        climateWindows.Forget(player.PlayerUID);
        // The shared magic numbers go first. OnConfigReceived and OnStateReceived on the client read the field
        // parameters that this packet sets.
        ServerChannel.SendPacket(new MagicNumbersPacket { Shared = MagicNumbers.Current.Shared }, player);
        ServerChannel.SendPacket(Config, player);
        ServerChannel.SendPacket(sim!.Snapshot(), player);
    }

    private void OnConfigUpdateRequest(IServerPlayer fromPlayer, ConfigUpdateRequestPacket? packet)
    {
        if (!fromPlayer.HasPrivilege(Privilege.controlserver))
        {
            Mod.Logger.Notification("[dynamicwind] Rejected config change from non-privileged player {0}; reverting.", fromPlayer.PlayerName);
            ServerChannel.SendPacket(Config, fromPlayer); // Reverts the edit on that client.
            return;
        }
        if (packet?.Config == null) return;

        Config.CopyFrom(packet.Config);
        Config.Validate();
        ApplyConfigToField();
        DynamicWindRuntime.ServerConfig = Config;
        try { sapi!.StoreModConfig(Config, ConfigPaths.Config); }
        catch (Exception e)
        {
            // The new config still applies and broadcasts. Only the file on disk keeps its old values.
            Mod.Logger.Error("[dynamicwind] Could not store the updated config file: {0}", e);
        }

        ServerChannel.BroadcastPacket(Config);
        Mod.Logger.Notification("[dynamicwind] Config updated by {0} and broadcast to all clients.", fromPlayer.PlayerName);
    }

    #endregion

    #region Lifecycle

    public override void Dispose()
    {
        sim?.Stop();
        if (sapi != null)
        {
            sapi.Event.SaveGameLoaded -= OnSaveGameLoaded;
            sapi.Event.GameWorldSave -= OnGameWorldSave;
            sapi.Event.PlayerJoin -= OnPlayerJoin;
            sapi.Event.PlayerDisconnect -= OnPlayerDisconnect;
            sapi.Event.OnGetWindSpeed -= OnGetWindSpeed;
            sapi.Event.OnGetClimate -= OnGetClimate;
            if (tickListenerId != 0) sapi.Event.UnregisterGameTickListener(tickListenerId);
        }
        if (harmony != null) PatchGuard.Release(harmony.Id);
        harmony?.UnpatchAll(harmony.Id);
        DynamicWindRuntime.ServerField = null;
        DynamicWindRuntime.ServerConfig = null;
    }

    #endregion
}
