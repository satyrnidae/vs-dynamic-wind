// Shared base for the server and client mod systems: config, network channel, wind field and wind speed hook.

using System;
using DynamicWind.Config;
using DynamicWind.Network;
using DynamicWind.PressureSystem;
using DynamicWind.TerrainSystem;
using DynamicWind.WindSystem;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind;

/// <summary>
/// Shared base for the server and client mod systems. The three-class split follows
/// <c>D:\satyrnidae\vs-balladeer-class</c>. This class loads and validates the config. It registers the
/// one dedicated network channel and its message types. It owns the shared deterministic
/// <see cref="WindField"/> and the directional <see cref="OnGetWindSpeed"/> hook.
/// <see cref="ShouldLoad"/> returns false here, so only the server or client subclass loads on its side.
/// </summary>
public abstract class DynamicWindModCommon : ModSystem
{
    public const string Domain = "dynamicwind";
    public const string ChannelName = "dynamicwind";

    protected ICoreAPI Api { get; private set; } = null!;
    public DynamicWindConfig Config { get; protected set; } = new();
    protected INetworkChannel Channel { get; private set; } = null!;
    protected readonly WindField Field = new();
    private RoomRegistry? roomRegistry;

    // Gust intensity by front type. Occluded fronts bring the highest winds, cold fronts heavy gusts and warm
    // fronts light gusts. Stationary fronts stay comparatively calm. This is the same regime split as the
    // precipitation weighting of WeatherCoupling. It multiplies only the front-driven excess wind (see
    // ComputeWindSpeed) and never the vanilla baseline.
    private static MagicNumbers.ClimateGroup Climate => MagicNumbers.Current.Shared.Climate;
    private static double OccludedWindMult => Climate.OccludedWindMult;
    private static double ColdWindMult => Climate.ColdWindMult;
    private static double WarmWindMult => Climate.WarmWindMult;
    private static double StationaryWindMult => Climate.StationaryWindMult;

    // These values come from ModConfig/dynamicwind/magicnumbers.json (see MagicNumbers).
    private static double FrontWindStrength => Climate.FrontWindStrength;
    private static float FrontTemperatureMax => Climate.FrontTemperatureMax;
    private static float ThermalTemperatureMax => Climate.ThermalTemperatureMax;
    private static float HumidityRainfallBlendWeight => MagicNumbers.Current.Shared.Humidity.RainfallBlendWeight;
    private static double OcclusionLightThreshold => Climate.OcclusionLightThreshold;
    private static double OcclusionSharpness => Climate.OcclusionSharpness;
    private static double OcclusionMinFactor => Climate.OcclusionMinFactor;

    public override bool ShouldLoad(EnumAppSide side) => false;

    // Load after the vanilla weather system, so OnGetWindSpeed runs after it. Vanilla sets windSpeed.X to the
    // scalar strength, and the hook reads that value as the magnitude and gives it a direction.
    public override double ExecuteOrder() => 1.0;

    #region Setup

    public override void Start(ICoreAPI api)
    {
        Api = api;
        // The old ConfigLib file held the real client settings, so it goes first. Without ConfigLib, the old
        // config file was the only copy, so the client file starts as a copy of it. The old config file then
        // becomes the synced config. Each class ignores the keys of the other one.
        MagicNumbersLoader.MigrateLegacyFile(ConfigPaths.LegacyConfigLib, ConfigPaths.ClientConfig, Mod.Logger);
        MagicNumbersLoader.MigrateLegacyFile(ConfigPaths.LegacyConfig, ConfigPaths.ClientConfig, Mod.Logger, copy: true);
        MagicNumbersLoader.MigrateLegacyFile(ConfigPaths.LegacyConfig, ConfigPaths.Config, Mod.Logger);
        MagicNumbers.Current = MagicNumbersLoader.Load(Mod.Logger);
        LoadConfig(api);
        ApplyConfigToField();
        roomRegistry = api.ModLoader.GetModSystem<RoomRegistry>();

        // Register message types in the same order on both sides. The version check of the channel compares
        // the ordered type list. Add new types only at the end, never in between, so the client and the
        // server stay compatible.
        Channel = (api.Network.GetChannel(ChannelName) ?? api.Network.RegisterChannel(ChannelName))
            .RegisterMessageType(typeof(DynamicWindConfig))
            .RegisterMessageType(typeof(WindFieldState))
            .RegisterMessageType(typeof(ConfigUpdateRequestPacket))
            .RegisterMessageType(typeof(TerrainGridPacket))
            .RegisterMessageType(typeof(MagicNumbersPacket));
    }

    protected void LoadConfig(ICoreAPI api)
    {
        try
        {
            Config = api.LoadModConfig<DynamicWindConfig>(ConfigPaths.Config) ?? new DynamicWindConfig();
        }
        catch (Exception e)
        {
            Mod.Logger.Error("[dynamicwind] Failed to load config, using defaults: {0}", e);
            Config = new DynamicWindConfig();
        }
        Config.Validate();
        try { api.StoreModConfig(Config, ConfigPaths.Config); }
        catch (Exception e) { Mod.Logger.Warning("[dynamicwind] Failed to store config: {0}", e); }
    }

    /// <summary>Connects <see cref="WindField.TerrainTempFunc"/> to a cached lookup of
    /// <see cref="TerrainThermal.TemperatureAnomalyAt"/>. Both sides use it. The terrain height cache still
    /// differs for each side and has its own setup.</summary>
    protected void SetupTerrainTempFunc(ICoreAPI api)
    {
        var thermalCache = new ThermalCache((x, z, th) => TerrainThermal.TemperatureAnomalyAt(api.World, x, z, th));
        Field.TerrainTempFunc = thermalCache.Get;
    }

    /// <summary>Connects <see cref="WindField.TerrainHumidityFunc"/> to a cached lookup of
    /// <see cref="TerrainHumidity.WorldgenBaselineAt"/>. Both sides use it. The worldgen rainfall map is
    /// stable, so a coarse tile and an almost static time bucket keep the lookup cheap on the hot wind path.
    /// The terrain height caches use the same setup.</summary>
    protected void SetupTerrainHumidityFunc(ICoreAPI api)
    {
        var humidityCache = new ThermalCache((x, z, _) => TerrainHumidity.WorldgenBaselineAt(api.World, x, z), tile: 32.0, bucketHours: 1e9);
        Field.TerrainHumidityFunc = humidityCache.Get;
    }

    /// <summary>Sets <see cref="WindField.SeaLevel"/>, <see cref="WindField.WorldHeight"/> and
    /// <see cref="WindField.MapCenterZ"/>. Connects <see cref="WindField.LatitudeFunc"/> to the real climate
    /// latitude, a repeating triangle wave (see "Real latitude" in CLAUDE.md). The wrapper checks
    /// <c>Calendar.OnGetLatitude</c> on every call and does not capture it once, because world generation
    /// connects it and it can still be unassigned. Until then, the wrapper uses the old map-midline
    /// heuristic. Both sides use this method. Call it when the world geometry is available, which is
    /// <c>SaveGameLoaded</c> on the server and <c>LevelFinalize</c> on the client.</summary>
    protected void SetupWorldGeometry(ICoreAPI api)
    {
        Field.SeaLevel = api.World.SeaLevel;
        Field.WorldHeight = api.World.BlockAccessor.MapSizeY;
        Field.MapCenterZ = api.World.BlockAccessor.MapSizeZ / 2.0;
        Field.LatitudeFunc = z => api.World.Calendar.OnGetLatitude != null
            ? api.World.Calendar.OnGetLatitude(z)
            : (z < Field.MapCenterZ ? 1.0 : -1.0);
    }

    /// <summary>Copies the scalar field parameters from the config and from
    /// <see cref="MagicNumbers.Current"/> into the shared WindField. The cells do not change. Call it again
    /// after the shared magic numbers change.</summary>
    public void ApplyConfigToField()
    {
        MagicNumbers.JetstreamGroup jet = MagicNumbers.Current.Shared.Jetstream;
        Field.BaseStrength = jet.BaseStrength;
        Field.MeanderAmplitude = jet.MeanderAmplitude;
        Field.MeanderFrequency = jet.MeanderFrequency;
        Field.CyclonicInflowAngle = jet.CyclonicInflowAngle;
        Field.CirculationStrength = jet.CirculationStrength;
        Field.JetNoiseAmplitude = jet.JetNoiseAmplitude;
        Field.SeasonalBiasMaxAngle = Config.SeasonalBias ? jet.SeasonalBiasMaxAngleDeg * GameMath.DEG2RAD : 0.0;
        Field.OrographicEnabled = Config.OrographicEnabled;
    }

    #endregion

    #region Wind speed hook

    /// <summary>
    /// Directional wind hook. The vanilla weather system runs first and stores its scalar wind speed in
    /// <c>windSpeed.X</c>. That speed is SimplexNoise over time, not a diurnal curve. The hook keeps it as the
    /// baseline jetstream speed and points it along the true direction from <see cref="WindField.WindAt"/>.
    ///
    /// Pressure cells (fronts, highs and lows) then add their excess above the calm baseline. The terrain
    /// thermal sea breeze gradient steers the direction but does not add to this excess (see
    /// <see cref="ComputeWindSpeed"/>). The excess is additive, not multiplicative, for three reasons:
    ///   - A calm vanilla pattern cannot zero the wind everywhere.
    ///   - Fronts still blow when vanilla is calm.
    ///   - An area with no cell falls back to the vanilla speed, which can be near zero.
    /// Every <c>GetWindSpeedAt</c> consumer (particles, foliage, blowing snow, dropped items, ground
    /// movement) follows the result with no extra code.
    /// </summary>
    protected void OnGetWindSpeed(Vec3d pos, ref Vec3d windSpeed)
    {
        double th = Api.World.Calendar.TotalHours;
        Vec3d result = ComputeWindSpeed(pos, windSpeed.X, th, applyOcclusion: true);
        windSpeed.X = result.X;
        windSpeed.Z = result.Z;
    }

    /// <summary>
    /// Core directional wind formula behind <see cref="OnGetWindSpeed"/>. Some callers need the true wind
    /// speed but must not pay for the occlusion check at each position. For example,
    /// <see cref="Client.MapLayers.WindArrowMapLayer"/> samples a 24x24 world map grid. "Indoors" has no
    /// meaning there, and the room and light lookups would be the largest cost. Such a caller passes
    /// <paramref name="applyOcclusion"/> = false and gets the same speed and direction without that factor.
    /// <paramref name="vsSpeed"/> is the raw vanilla wind speed noise at <paramref name="pos"/>, for example
    /// <c>WeatherSystemBase.WeatherDataSlowAccess.GetWindSpeed(pos)</c>. A caller outside the hook chain does
    /// not receive the precomputed vanilla value, so it supplies the value through this parameter.
    /// </summary>
    public Vec3d ComputeWindSpeed(Vec3d pos, double vsSpeed, double totalHours, bool applyOcclusion)
    {
        // One pass gives the full wind vector (the direction) and the cells-only magnitude for the front excess
        // below. The two differ only in the pressure source of the down-gradient term. Two WindAt calls would
        // walk the cell list and run the orographic step twice. This path is very hot. Every GetWindSpeedAt
        // call for each dropped item, particle, foliage sample and windmill tick comes through it.
        Vec2d w = Field.WindAt(pos.X, pos.Z, totalHours, out double oroFactor, out double preOroCellMag);

        double mag = w.Length();
        if (mag < 1e-6) return new Vec3d(vsSpeed, 0, 0); // A degenerate field keeps the vanilla value.

        // The code measures the front-driven excess from the pressure cells only (excludeTerrainGradient). The
        // full field above, which gives the direction, also holds the sea breeze term. That term is the
        // gradient of the temperature anomaly of TerrainThermal, applied in WindField. It is real and steers the
        // wind near any land, water or terrain contrast, but it is not a front. In frontExcess, it would raise
        // the speed near every coastline, also with no active pressure cell nearby. preOroCellMag comes from
        // the single WindAt call above (see its remarks).

        // The baseline jetstream speed is the vanilla speed, modulated by a slow jet streak noise. The noise
        // gives faster and slower segments and is never zero. Pressure fronts then add wind to that baseline.
        // The orographic interaction (windward climb, lee wake) then scales the whole total down, so terrain
        // also slows the baseline wind and not only the front-driven excess.
        double frontExcess = preOroCellMag - Field.BaseStrength;
        if (frontExcess < 0) frontExcess = 0;

        // Weight that excess by the front regimes that affect this position (see the *WindMult constants
        // above). Where no low reaches, the weight is a neutral 1x. Plain jetstream wind and the gradient wind
        // of a high are not fronts, so they get no gust weighting.
        double frontTypeWindMult = Field.FrontRegimeBiasAt(pos.X, pos.Z, totalHours)
            .WeightedMean(OccludedWindMult, ColdWindMult, WarmWindMult, StationaryWindMult);

        double speed = (vsSpeed * Field.JetStreak(pos.X, pos.Z, totalHours) + FrontWindStrength * frontExcess * frontTypeWindMult) * oroFactor;

        if (applyOcclusion && Config.OcclusionEnabled && !IsAmbientPlayerQuery(pos)) speed *= OcclusionFactor(pos);

        return new Vec3d(speed * w.X / mag, 0, speed * w.Y / mag);
    }

    /// <summary>
    /// Returns true if the X/Z of <paramref name="pos"/> equals the position of the client player. The
    /// vanilla <c>WeatherSystemClient.OnRenderFrame</c> calls <c>GetWindSpeedAt</c> at the exact X/Z of the
    /// player on every frame. It uses the result only to smooth <c>GlobalConstants.CurrentWindSpeedClient</c>
    /// and <c>CurrentSurfaceWindSpeedClient</c>. Vanilla then uses that single value for the whole world, for
    /// example as the foliage sway shader uniform, and does not query it again for each leaf or block.
    /// Occlusion of that call would freeze the foliage sway of the whole visible world when the player stands
    /// in one shed. Real per-position callers (dropped items, particles, weathervanes) almost never pass the
    /// exact X/Z of the player, so this exemption does not affect real occlusion elsewhere.
    /// </summary>
    private bool IsAmbientPlayerQuery(Vec3d pos)
    {
        if (Api is not ICoreClientAPI capi) return false;
        Entity? plr = capi.World.Player?.Entity;
        if (plr == null) return false;
        double dx = pos.X - plr.Pos.X;
        double dz = pos.Z - plr.Pos.Z;
        return dx * dx + dz * dz < 0.01;
    }

    /// <summary>
    /// Returns the shielding factor from roofs, walls and the ground.
    /// - A position inside a fully enclosed vanilla "room" (<see cref="RoomRegistry"/>) gets zero wind.
    ///   Cellars and greenhouses use the same detection. <c>ExitCount == 0</c> means that the room has no
    ///   gap to open air. A greenhouse with a glass roof still reads bright on <c>OnlySunLight</c>, so the
    ///   light falloff below would miss it. It has no opening, so air cannot move through it.
    /// - Elsewhere, the factor follows a power curve on the sun exposure light level. 0 is fully enclosed,
    ///   and <see cref="OcclusionLightThreshold"/> or more is fully open. A <see cref="OcclusionSharpness"/>
    ///   above 1 keeps near-open spots near full speed and cuts hard only when a spot is mostly enclosed.
    /// Outside loaded terrain, the method skips both lookups and treats the position as fully open. Both
    /// lookups need chunk data. The world map wind overlay samples everywhere, mostly over unloaded chunks
    /// that it cannot occlude.
    /// </summary>
    private double OcclusionFactor(Vec3d pos)
    {
        BlockPos bp = new((int)pos.X, (int)pos.Y, (int)pos.Z, 0);
        if (Api.World.BlockAccessor.GetChunkAtBlockPos(bp) == null) return 1.0;

        if (Config.OcclusionRoomsZeroWind && roomRegistry != null)
        {
            Room room = roomRegistry.GetRoomForPosition(bp);
            if (room != null && room.ExitCount == 0 && room.SkylightCount + room.NonSkylightCount > 0) return 0.0;
        }

        int sunLight = Api.World.BlockAccessor.GetLightLevel(bp, EnumLightLevelType.OnlySunLight);

        double t = sunLight / OcclusionLightThreshold;
        if (t < 0) t = 0; else if (t > 1) t = 1;

        return OcclusionMinFactor + (1.0 - OcclusionMinFactor) * Math.Pow(t, OcclusionSharpness);
    }

    #endregion

    #region Climate hook

    // Re-entrancy guard. The terrain thermal term below calls TerrainTempFunc, which calls TerrainThermal, which
    // calls GetClimateAt. That call fires OnGetClimate again. Without the guard, the call recurses until a
    // stack overflow. A nested call skips the shift. The inner climate only derives the terrain temperature
    // anomaly, so it must not carry the temperature delta of this mod.
    [ThreadStatic] private static bool inClimateHandler;

    /// <summary>
    /// Converts the air mass of the pressure cells into an air temperature shift. Each system carries its own
    /// warm or cold character (<see cref="PressureCell.AirMassTemp"/>). The spawn sets it from the birth
    /// latitude, the season and a jitter. It does not depend on low or high. A cold low and a warm high can
    /// both exist, like a real polar low or subtropical high. The air mass shifts the local temperature by up
    /// to <see cref="FrontTemperatureMax"/> deg C toward its character. The terrain thermal field (warm dry
    /// land, cool deep water) adds a smaller shift of up to <see cref="ThermalTemperatureMax"/> deg C. Both
    /// terms come from the same synced <see cref="WindField"/> as everywhere else, so the server and the
    /// client agree. The worldgen base climate does not change. Only live ("now" and dated) lookups shift.
    /// </summary>
    protected void OnGetClimate(ref ClimateCondition climate, BlockPos pos, EnumGetClimateMode mode, double totalDays)
    {
        if (climate == null || mode == EnumGetClimateMode.WorldGenValues) return;
        if (inClimateHandler) return;
        bool humidityActive = Config.HumidityEnabled;

        inClimateHandler = true;
        try
        {
            double totalHours = totalDays * Api.World.Calendar.HoursPerDay;

            // Front term. The blended air-mass character is in [-1, 1] and does not depend on the pressure sign.
            double t = Field.CellTemperatureAt(pos.X, pos.Z, totalHours);
            double frontDelta = FrontTemperatureMax * GameMath.Clamp(t, -1, 1);

            // Terrain thermal term: + for warm land, - for cool water. TerrainThermal already gives deg C, so
            // this step only scales its nominal amplitude to the configured maximum shift.
            double thermalDelta = 0;
            if (Field.TerrainTempFunc != null)
            {
                double anomaly = Field.TerrainTempFunc(pos.X, pos.Z, totalHours);
                thermalDelta = ThermalTemperatureMax * GameMath.Clamp(anomaly / TerrainThermal.Amplitude, -1, 1);
            }

            climate.Temperature += (float)(frontDelta + thermalDelta);

            // Humidity. Blend the vanilla Rainfall toward the value from terrain, pressure and noise. Everything
            // that already reads the live Rainfall then gets dynamic humidity with no extra code. This includes
            // crop growth, farmland moisture, the climate lookups of other mods and the Rainfall line of HUD
            // Clock. See WindField.HumidityAt and "Humidity" in CLAUDE.md.
            if (humidityActive)
            {
                double humidity = Field.HumidityAt(pos.X, pos.Z, totalHours);
                climate.Rainfall = climate.Rainfall + (float)(HumidityRainfallBlendWeight * (humidity - climate.Rainfall));
            }
        }
        finally
        {
            inClimateHandler = false;
        }
    }

    #endregion
}
