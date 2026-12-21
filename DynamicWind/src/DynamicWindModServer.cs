// Server mod system: runs the pressure simulation, syncs config and field state, and applies the server patches.

using DynamicWind.Config;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AlgernonsTerrainSampler;
using DynamicWind.Compat;
using DynamicWind.Network;
using DynamicWind.Patches;
using DynamicWind.TerrainSystem;
using DynamicWind.WindSystem;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace DynamicWind;

/// <summary>
/// Server side of the mod. It owns the pressure system simulation and is the authoritative source of the
/// config and the wind field. It syncs both to the clients. It applies the server-side Harmony patches
/// (windmills, sailboats, weather coupling). It applies the orographic terrain correction through
/// Algernons Terrain Sampler.
/// </summary>
public class DynamicWindModServer : DynamicWindModCommon
{
    private ICoreServerAPI sapi = null!;
    private IServerNetworkChannel ServerChannel => (IServerNetworkChannel)Channel;
    private WindFieldSimulation sim = null!;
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

        api.Event.SaveGameLoaded += () =>
        {
            SetupWorldGeometry(api);
            sim.Load();
            // Fill the player snapshot before the first tick of the simulation thread. Otherwise that tick
            // runs the despawn and spawn logic against an empty player list.
            sim.CapturePlayerSnapshot();
            sim.Start();
        };
        api.Event.GameWorldSave += () => sim.Save();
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

    #endregion

    #region Tick and Sync

    // The simulation runs on its own dedicated thread (see WindFieldSimulation.Start). This main-thread tick
    // does two things. It refreshes the snapshot of player positions that the simulation thread reads. Only
    // the main thread can do this safely, because AllOnlinePlayers changes when players join or leave. It
    // also broadcasts the synced state to the clients.
    private void OnServerTick(float dt)
    {
        sim.CapturePlayerSnapshot();
        SyncTerrainGrids();
        double now = sapi.World.Calendar.TotalHours;

        // Fronts are a pure, deterministic function of the synced pressure cells, so the client computes them
        // for the overlay. WeatherCoupling couples precipitation directly in GetRainCloudness. The server
        // therefore does not compute fronts here.
        bool heartbeat = now - lastBroadcastHours > 0.25; // About every 15 game minutes.
        if (sim.TakeDirty() || heartbeat)
        {
            lastBroadcastHours = now;
            ServerChannel.BroadcastPacket(sim.Snapshot());
        }
    }

    // For each player, the center (world x, z) of the last terrain window that the server sent. A uid in
    // `terrainGridPending` has a build in progress. Only the main thread uses these maps. The build itself
    // runs on the thread pool.
    private readonly Dictionary<string, (double X, double Z)> terrainGridSent = new();
    private readonly HashSet<string> terrainGridPending = new();

    /// <summary>
    /// Keeps the terrain window of each player current. It sends a window to a player who has none. It sends a
    /// new one when the player moves <see cref="TerrainHeightGrid.ResendDistance"/> from its center. The method
    /// does nothing if orographic wind is off or no sampler exists. The sampling runs off the main thread, as
    /// the simulation thread already calls the sampler. The main thread then gets the packet and sends it.
    /// </summary>
    private void SyncTerrainGrids()
    {
        if (sampler == null || !Config.OrographicEnabled) return;
        foreach (IPlayer p in sapi.World.AllOnlinePlayers)
        {
            if (p is not IServerPlayer player || player.ConnectionState != EnumClientState.Playing) continue;
            var entity = player.Entity;
            if (entity == null) continue;
            string uid = player.PlayerUID;
            if (terrainGridPending.Contains(uid)) continue;
            double px = entity.Pos.X, pz = entity.Pos.Z;
            if (terrainGridSent.TryGetValue(uid, out var c))
            {
                double dx = px - c.X, dz = pz - c.Z;
                if (dx * dx + dz * dz < TerrainHeightGrid.ResendDistance * TerrainHeightGrid.ResendDistance) continue;
            }

            terrainGridPending.Add(uid);
            var sam = sampler;
#pragma warning disable CA1416
            Task.Run(() =>
            {
                TerrainHeightGrid? grid = null;
                try { grid = TerrainHeightGrid.Build(px, pz, (x, z) => (int)sam.GetBlockColumnHeight(x, z)); }
                catch (Exception e) { Mod.Logger.Error("[dynamicwind] Terrain grid build failed: {0}", e); }
                sapi.Event.EnqueueMainThreadTask(() =>
                {
                    terrainGridPending.Remove(uid);
                    if (grid == null) return;
                    // The player can be gone. The resend rules above handle every other case.
                    IServerPlayer? target = sapi.World.PlayerByUid(uid) as IServerPlayer;
                    if (target == null || target.ConnectionState != EnumClientState.Playing) return;
                    terrainGridSent[uid] = grid.Centre;
                    ServerChannel.SendPacket(new TerrainGridPacket
                    {
                        OriginTileX = grid.OriginTileX,
                        OriginTileZ = grid.OriginTileZ,
                        Width = grid.Width,
                        Height = grid.Height,
                        Packed = grid.Encode(),
                    }, target);
                }, "dynamicwind-terraingrid");
            });
#pragma warning restore CA1416
        }
    }

    private void OnPlayerDisconnect(IServerPlayer player)
    {
        // The map keeps no entry for a player who left. A rejoin sends a new window.
        terrainGridSent.Remove(player.PlayerUID);
    }

    private void OnPlayerJoin(IServerPlayer player)
    {
        terrainGridSent.Remove(player.PlayerUID); // A new client needs a window, also if the server sent one before.
        // The shared magic numbers go first. OnConfigReceived and OnStateReceived on the client read the field
        // parameters that this packet sets.
        ServerChannel.SendPacket(new MagicNumbersPacket { Shared = MagicNumbers.Current.Shared }, player);
        ServerChannel.SendPacket(Config, player);
        ServerChannel.SendPacket(sim.Snapshot(), player);
    }

    private void OnConfigUpdateRequest(IServerPlayer fromPlayer, ConfigUpdateRequestPacket packet)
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
        try { sapi.StoreModConfig(Config, ConfigPaths.Config); }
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
            sapi.Event.PlayerJoin -= OnPlayerJoin;
            sapi.Event.PlayerDisconnect -= OnPlayerDisconnect;
            sapi.Event.OnGetWindSpeed -= OnGetWindSpeed;
            sapi.Event.OnGetClimate -= OnGetClimate;
            if (tickListenerId != 0) sapi.Event.UnregisterGameTickListener(tickListenerId);
        }
        if (harmony != null) PatchGuard.Release(harmony.Id);
        harmony?.UnpatchAll("dynamicwind.server");
        DynamicWindRuntime.ServerField = null;
        DynamicWindRuntime.ServerConfig = null;
    }

    #endregion
}
