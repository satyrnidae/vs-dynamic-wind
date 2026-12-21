// Server mod system: runs the pressure simulation, syncs config and field state, and applies the server patches.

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
/// Server side: owns the pressure-system simulation, is the authoritative source of config + wind
/// field, syncs both to clients, applies the server-side Harmony patches (windmills, sailboats,
/// weather coupling), and applies orographic terrain correction via Algernons Terrain Sampler.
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

// Algernons Terrain Sampler is a hard dependency (see modinfo.json), not actually Windows-only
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
            // Algernons Terrain Sampler gives terrain height at any coordinate without chunk gen.
            var heightCache = new ThermalCache((x, z, _) => sampler.GetBlockColumnHeight((int)x, (int)z), tile: 8.0, bucketHours: 1e9);
            Field.TerrainHeightFunc = (x, z) => heightCache.Get(x, z, 0);
        }
#pragma warning restore CA1416

        sim = new WindFieldSimulation(api, Field, Config);

        api.Event.SaveGameLoaded += () =>
        {
            SetupWorldGeometry(api);
            sim.Load();
            // Prime the player snapshot before the sim thread's very first tick so it doesn't run
            // despawn/spawn logic against an empty player list.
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

        // Optional: Immersive Body Temperature's humidity/wetness compat, only entered if that mod is
        // loaded (soft dependency, no modinfo entry - resolved entirely via AccessTools).
        if (api.ModLoader.IsModEnabled(ImmersiveBodyTemperatureCompat.ModId) && Config.HumidityBodyTempCompatEnabled)
        {
            ImmersiveBodyTemperatureCompat.Apply(harmony, Mod.Logger);
        }

        DynamicWindCommands.Register(api, Field, Config);

        Mod.Logger.Notification("[dynamicwind] Server started.");
    }

    #endregion

    #region Tick and Sync

    // The actual simulation now runs on its own dedicated thread (see WindFieldSimulation.Start); this
    // main-thread tick only refreshes the player-position snapshot the sim thread reads (main-thread-only
    // safe, since AllOnlinePlayers can mutate concurrently with player join/leave) and broadcasts the
    // synced state to clients.
    private void OnServerTick(float dt)
    {
        sim.CapturePlayerSnapshot();
        SyncTerrainGrids();
        double now = sapi.World.Calendar.TotalHours;

        // Fronts are a pure, deterministic function of the synced pressure cells, so the client computes
        // them itself for the overlay; precipitation is coupled directly at GetRainCloudness (see
        // WeatherCoupling), so the server no longer needs to compute fronts here.
        bool heartbeat = now - lastBroadcastHours > 0.25; // ~ every 15 game-minutes
        if (sim.TakeDirty() || heartbeat)
        {
            lastBroadcastHours = now;
            ServerChannel.BroadcastPacket(sim.Snapshot());
        }
    }

    // Per-player center (world x, z) of the terrain window last sent; a uid in `terrainGridPending` has a
    // build in flight. Main-thread only, except the build itself, which runs on the thread pool.
    private readonly Dictionary<string, (double X, double Z)> terrainGridSent = new();
    private readonly HashSet<string> terrainGridPending = new();

    /// <summary>
    /// Keeps each player's terrain window fresh: sends one when they have none, and again once they stray
    /// <see cref="TerrainHeightGrid.ResendDistance"/> from its center. Skipped when orographic wind is off
    /// or there is no sampler. Sampling runs off the main thread (the sim thread already calls the sampler
    /// the same way); the packet is queued back to the main thread to send.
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
                    // Player may have left; Resend rules above handle everything else.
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
        // The map keeps no entry for a player who left. A rejoin sends a fresh window anyway.
        terrainGridSent.Remove(player.PlayerUID);
    }

    private void OnPlayerJoin(IServerPlayer player)
    {
        terrainGridSent.Remove(player.PlayerUID); // fresh client: needs a window even if one was sent before
        ServerChannel.SendPacket(Config, player);
        ServerChannel.SendPacket(sim.Snapshot(), player);
    }

    private void OnConfigUpdateRequest(IServerPlayer fromPlayer, ConfigUpdateRequestPacket packet)
    {
        if (!fromPlayer.HasPrivilege(Privilege.controlserver))
        {
            Mod.Logger.Notification("[dynamicwind] Rejected config change from non-privileged player {0}; reverting.", fromPlayer.PlayerName);
            ServerChannel.SendPacket(Config, fromPlayer); // revert their client
            return;
        }
        if (packet?.Config == null) return;

        Config.CopyFrom(packet.Config);
        Config.Validate();
        ApplyConfigToField();
        DynamicWindRuntime.ServerConfig = Config;
        try { sapi.StoreModConfig(Config, ConfigFileName); }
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
