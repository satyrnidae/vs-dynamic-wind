// Unsupported tuning values from ModConfig/dynamicwind/magicnumbers.json, with their defaults and validation.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Threading;
using ProtoBuf;

namespace DynamicWind.Config;

/// <summary>
/// The unsupported tuning values of the mod. <c>MagicNumbersLoader</c> fills one instance from
/// <c>ModConfig/dynamicwind/magicnumbers.json</c> at startup. The property initializers are the built-in
/// defaults. ConfigLib never reads this class.
///
/// The values have three sections:
/// - <see cref="Shared"/>: values that both sides must agree on. The server sends this section to each client
///   on join (<c>MagicNumbersPacket</c>), and the client replaces its own copy.
/// - <see cref="Server"/>: values that only the server reads. The server never sends them.
/// - <see cref="Client"/>: values that only the client reads. Each player keeps a local copy.
///
/// The class has no game types, so the test project can compile it.
/// </summary>
public sealed class MagicNumbers
{
    /// <summary>The live values. A reader gets one complete snapshot. A writer replaces the whole object in
    /// one write and never changes a published object. The simulation thread can therefore read it with no
    /// lock. Singleplayer runs both sides in one process, so both sides share this value.</summary>
    [AllowNull]
    public static MagicNumbers Current
    {
        get => Volatile.Read(ref field);
        set => Volatile.Write(ref field, value ?? new MagicNumbers());
    } = new();

    public SharedSection Shared { get; set; } = new();
    public ServerSection Server { get; set; } = new();
    public ClientSection Client { get; set; } = new();

    /// <summary>Returns a copy of this object with <paramref name="shared"/> as its shared section. The
    /// server and client sections are the same objects as in this instance.</summary>
    public MagicNumbers WithShared(SharedSection shared) =>
        new() { Shared = shared, Server = Server, Client = Client };

    #region Validation

    /// <summary>
    /// Checks every numeric value against its <see cref="MagicRangeAttribute"/>, then runs the cross-field
    /// checks. Each value out of range goes back to its default. If a cross-field check fails, every value in
    /// that check goes back to its default. The method adds one message to <paramref name="warnings"/> for
    /// each reset.
    /// </summary>
    public void Validate(List<string> warnings)
    {
        var defaults = new MagicNumbers();
        // A file can set a section to null, whatever the annotations say.
        // ReSharper disable thrice NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
        Shared ??= new SharedSection();
        Server ??= new ServerSection();
        Client ??= new ClientSection();
        Shared.Validate(defaults.Shared, warnings);
        ValidateRanges(Server, defaults.Server, "Server", warnings);
        ValidateRanges(Client, defaults.Client, "Client", warnings);
        Server.ValidateCrossFields(defaults.Server, warnings);
        Client.ValidateCrossFields(defaults.Client, warnings);
    }

    /// <summary>Walks the public properties of <paramref name="target"/>. A null group goes back to its default
    /// object. A number out of its range goes back to its default value. An array is left to the cross-field
    /// checks.</summary>
    internal static void ValidateRanges(object target, object defaults, string path, List<string> warnings)
    {
        foreach (PropertyInfo p in target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!p.CanRead || !p.CanWrite) continue;
            Type t = p.PropertyType;
            string name = path + "." + p.Name;
            if (t == typeof(double) || t == typeof(float) || t == typeof(int))
            {
                var range = p.GetCustomAttribute<MagicRangeAttribute>();
                double v = Convert.ToDouble(p.GetValue(target), CultureInfo.InvariantCulture);
                if (range == null || range.Contains(v)) continue;
                object def = p.GetValue(defaults)!;
                warnings.Add(string.Format(CultureInfo.InvariantCulture,
                    "{0} = {1} is outside {2}. The default {3} is used.", name, v, range, def));
                p.SetValue(target, def);
            }
            else if (t is { IsClass: true, IsArray: false } && t != typeof(string))
            {
                object? value = p.GetValue(target);
                object def = p.GetValue(defaults)!;
                if (value == null)
                {
                    warnings.Add(name + " is null. The default group is used.");
                    p.SetValue(target, def);
                    continue;
                }
                ValidateRanges(value, def, name, warnings);
            }
        }
    }

    /// <summary>Runs <paramref name="reset"/> and records a warning if <paramref name="ok"/> is false.</summary>
    private static void Check(bool ok, string rule, List<string> warnings, Action reset)
    {
        if (Fails(ok, rule, warnings)) reset();
    }

    /// <summary>Adds a warning and returns true if <paramref name="ok"/> is false. The caller then resets
    /// the values of the check.</summary>
    internal static bool Fails(bool ok, string check, List<string> warnings)
    {
        if (ok) return false;
        warnings.Add("Cross-field check failed: " + check + ". The defaults of these values are used.");
        return true;
    }

    #endregion

    #region Shared

    /// <summary>Values that the server and the client must agree on. Both sides evaluate the deterministic
    /// wind field, the weather coupling, the climate shift and the sailboat model. Different values would make
    /// the client radar, fronts and sail prediction disagree with the server.
    ///
    /// Each protobuf tag number in this section is permanent. Give a new value the next unused number of its
    /// group. IsRequired makes protobuf-net send a value of 0.</summary>
    [ProtoContract]
    public sealed class SharedSection
    {
        [ProtoMember(3, IsRequired = true)]
        public JetstreamGroup Jetstream { get; set; } = new();
        [ProtoMember(8, IsRequired = true)]
        public WindFieldGroup WindField { get; set; } = new();
        [ProtoMember(4, IsRequired = true)]
        public OrographicGroup Orographic { get; set; } = new();
        [ProtoMember(2, IsRequired = true)]
        public HumidityGroup Humidity { get; set; } = new();
        [ProtoMember(6, IsRequired = true)]
        public ThermalGroup Thermal { get; set; } = new();
        [ProtoMember(1, IsRequired = true)]
        public ClimateGroup Climate { get; set; } = new();
        [ProtoMember(7, IsRequired = true)]
        public WeatherGroup Weather { get; set; } = new();
        [ProtoMember(5, IsRequired = true)]
        public SailboatGroup Sailboat { get; set; } = new();

        public void Validate(SharedSection defaults, List<string> warnings)
        {
            ValidateRanges(this, defaults, "Shared", warnings);
            Humidity.ValidateArrays(defaults.Humidity, warnings);
        }
    }

    /// <summary>Base flow of the jetstream (see <c>WindField.WindAt</c>).</summary>
    [ProtoContract]
    public sealed class JetstreamGroup
    {
        /// <summary>The magnitude of the calm baseline jetstream.</summary>
        [ProtoMember(1, IsRequired = true)]
        [MagicRange(0, 10, MinExclusive = true)] public double BaseStrength { get; set; } = 0.7;
        /// <summary>The maximum meander of the jetstream bearing, in radians.</summary>
        [ProtoMember(8, IsRequired = true)]
        [MagicRange(0, Math.PI)] public double MeanderAmplitude { get; set; } = 0.9;
        /// <summary>The frequency multiplier of the meander in space and time.</summary>
        [ProtoMember(12, IsRequired = true)]
        [MagicRange(0, 100)] public double MeanderFrequency { get; set; } = 2.0;
        /// <summary>The spatial frequency of the meander sine along X, per block.</summary>
        [ProtoMember(10, IsRequired = true)]
        [MagicRange(0, 1)] public double MeanderFreqX { get; set; } = 0.0005;
        /// <summary>The time frequency of the meander sine along X, per hour.</summary>
        [ProtoMember(14, IsRequired = true)]
        [MagicRange(0, 10)] public double MeanderTimeFreqX { get; set; } = 0.012;
        /// <summary>The spatial frequency of the meander sine along Z, per block.</summary>
        [ProtoMember(11, IsRequired = true)]
        [MagicRange(0, 1)] public double MeanderFreqZ { get; set; } = 0.0009;
        /// <summary>The time frequency of the meander sine along Z, per hour.</summary>
        [ProtoMember(15, IsRequired = true)]
        [MagicRange(0, 10)] public double MeanderTimeFreqZ { get; set; } = 0.020;
        /// <summary>The spatial frequency of the diagonal meander sine, per block.</summary>
        [ProtoMember(9, IsRequired = true)]
        [MagicRange(0, 1)] public double MeanderFreqDiagonal { get; set; } = 0.0004;
        /// <summary>The time frequency of the diagonal meander sine, per hour.</summary>
        [ProtoMember(13, IsRequired = true)]
        [MagicRange(0, 10)] public double MeanderTimeFreqDiagonal { get; set; } = 0.010;
        /// <summary>The inflow and outflow tilt of the cyclonic circulation, in radians.</summary>
        [ProtoMember(3, IsRequired = true)]
        [MagicRange(0, Math.PI / 2)] public double CyclonicInflowAngle { get; set; } = 0.35;
        /// <summary>The multiplier on the circulation of each pressure cell.</summary>
        [ProtoMember(2, IsRequired = true)]
        [MagicRange(0, 100)] public double CirculationStrength { get; set; } = 2.5;
        /// <summary>The amplitude of the jet streak speed noise. 0 means no noise.</summary>
        [ProtoMember(4, IsRequired = true)]
        [MagicRange(0, 1)] public double JetNoiseAmplitude { get; set; } = 0.3;
        /// <summary>The spatial frequency of the jet streak noise, per block.</summary>
        [ProtoMember(5, IsRequired = true)]
        [MagicRange(0, 1)] public double JetNoiseFreq { get; set; } = 0.0006;
        /// <summary>The time frequency of the jet streak noise along X, per hour.</summary>
        [ProtoMember(6, IsRequired = true)]
        [MagicRange(0, 10)] public double JetNoiseTimeFreqX { get; set; } = 0.008;
        /// <summary>The time frequency of the jet streak noise along Z, per hour.</summary>
        [ProtoMember(7, IsRequired = true)]
        [MagicRange(0, 10)] public double JetNoiseTimeFreqZ { get; set; } = 0.006;
        /// <summary>The maximum N/S tilt of the jetstream at peak summer or winter, in degrees.</summary>
        [ProtoMember(16, IsRequired = true)]
        [MagicRange(0, 90)] public double SeasonalBiasMaxAngleDeg { get; set; } = 60.0;
    }

    /// <summary>Pressure, steering, sea breeze and front geometry terms of <c>WindField</c>.</summary>
    [ProtoContract]
    public sealed class WindFieldGroup
    {
        /// <summary>
        /// A cell with a falloff weight below this value adds nothing at a position.
        ///
        /// A cell with a falloff weight below this value at a position adds nothing there, so the loop skips it.
        /// </summary>
        [ProtoMember(4, IsRequired = true)]
        [MagicRange(0, 0.1)] public double FalloffCutoff { get; set; } = 1e-4;
        /// <summary>The strength of the down-gradient pressure flow.</summary>
        [ProtoMember(7, IsRequired = true)]
        [MagicRange(0, 10000)] public double GradientWindScale { get; set; } = 150.0;
        /// <summary>The sample spacing of the pressure gradient, in blocks.</summary>
        [ProtoMember(6, IsRequired = true)]
        [MagicRange(0, 10000, MinExclusive = true)] public double GradSampleDist { get; set; } = 48.0;
        /// <summary>The cap on the pressure-gradient wind.</summary>
        [ProtoMember(5, IsRequired = true)]
        [MagicRange(0, 100, MinExclusive = true)] public double GradMaxWind { get; set; } = 1.5;
        /// <summary>
        /// The clamp on pressure before the circulation, humidity and weather terms use it.
        ///
        /// The symmetric limit for signed pressure where a consumer needs a bounded value.
        /// </summary>
        [ProtoMember(10, IsRequired = true)]
        [MagicRange(0, 100, MinExclusive = true)] public double PressureClamp { get; set; } = 1.5;
        /// <summary>
        /// The sample spacing of the sea breeze temperature gradient, in blocks.
        ///
        /// Sea breeze. The sample distance is wider than for the pressure gradient. The thermal contrast of a
        /// coastline is a feature at terrain scale. A 48-block probe pair covers too little of it to read the
        /// transition.
        ///
        /// The gain converts a normalized anomaly gradient (per block, after the division by
        /// TerrainThermal.Amplitude) into wind units. A typical coast has the full contrast over a few hundred
        /// blocks, about 0.005 per block. A strong shoreline breeze then lands near the cap, and ordinary terrain
        /// stays below it.
        /// </summary>
        [ProtoMember(14, IsRequired = true)]
        [MagicRange(0, 10000, MinExclusive = true)] public double SeaBreezeSampleDist { get; set; } = 96.0;
        /// <summary>The gain from the normalized temperature gradient to sea breeze wind.</summary>
        [ProtoMember(12, IsRequired = true)]
        [MagicRange(0, 100000)] public double SeaBreezeGain { get; set; } = 150.0;
        /// <summary>The cap on the sea breeze wind.</summary>
        [ProtoMember(13, IsRequired = true)]
        [MagicRange(0, 100, MinExclusive = true)] public double SeaBreezeMaxWind { get; set; } = 1.0;
        /// <summary>
        /// The width factor of the steering falloff. A value below 1 makes it wider than the speed falloff.
        ///
        /// Directional steering. A pressure cell must bend the direction of the ambient wind far beyond the range
        /// where it adds real speed. Real large-scale steering flow around a system reaches much farther than its
        /// local wind speed footprint. The code blends the wind bearing toward the circulation direction of each cell
        /// and keeps the magnitude. The weight uses a wider falloff than the speed push below.
        ///
        /// The steering therefore never adds speed by itself. It only turns the speed that the rest of the field
        /// produced. A value below 1 makes the steering falloff wider than the speed falloff (exp(-norm2 * factor)).
        /// </summary>
        [ProtoMember(2, IsRequired = true)]
        [MagicRange(0, 10, MinExclusive = true)] public double DirectionalFalloffFactor { get; set; } = 0.2;
        /// <summary>The conversion from weighted steering influence to a bearing blend fraction.</summary>
        [ProtoMember(3, IsRequired = true)]
        [MagicRange(0, 100)] public double DirectionalSteeringStrength { get; set; } = 1.2;
        /// <summary>The cap on the bearing pull of one cell pass.</summary>
        [ProtoMember(9, IsRequired = true)]
        [MagicRange(0, 1)] public double MaxDirectionalBlend { get; set; } = 0.6;
        /// <summary>The fractional pressure drop at the build ceiling, toward low.</summary>
        [ProtoMember(1, IsRequired = true)]
        [MagicRange(0, 1)] public double AltitudeMaxDrop { get; set; } = 0.5;
        /// <summary>
        /// The Z step of the numeric latitude derivative, in blocks.
        ///
        /// The Z step for the numeric derivative of <c>LatitudeFunc</c> in <c>PolewardZSign</c>. The real latitude
        /// curve is piecewise linear. Any small step away from a fold point (a pole or an equator) therefore gives
        /// the correct local slope.
        /// </summary>
        [ProtoMember(8, IsRequired = true)]
        [MagicRange(0, 10000, MinExclusive = true)] public double LatitudeSampleDist { get; set; } = 8.0;
        /// <summary>
        /// The cell speed below which a low counts as stationary, in blocks per hour.
        ///
        /// The |velocity| in blocks per hour below which a low counts as "stationary" and not as a moving open-wave
        /// system. <c>FrontRegimeBiasAt</c> and <c>FrontComputer</c> both use it, so they agree on the threshold. For
        /// this regime, FrontComputer draws one stationary front toward the nearest neighbor.
        /// </summary>
        [ProtoMember(15, IsRequired = true)]
        [MagicRange(0, 100000)] public double StationarySpeed { get; set; } = 60.0;
        /// <summary>The poleward or equatorward tilt of the warm and cold front axes, in degrees.</summary>
        [ProtoMember(16, IsRequired = true)]
        [MagicRange(0, 90)] public double WaveFrontTiltAngleDeg { get; set; } = 20.0;
        /// <summary>
        /// The width of the blend between front regimes, as a fraction of the cell radius.
        ///
        /// The half-width (times the <c>Radius</c> of the low) of the smooth blend band between Warm and Cold in
        /// <c>FrontRegimeBiasAt</c>. The band centers on the midline between the two front axes. A plain sign test
        /// there would switch the weather intensity multiplier abruptly at that line. The result would be a sharp
        /// jump between stormy and calm weather. <c>Math.Tanh</c> over this width splits the weight gradually.
        /// </summary>
        [ProtoMember(11, IsRequired = true)]
        [MagicRange(0, 10, MinExclusive = true)] public double RegimeBlendWidthFactor { get; set; } = 0.6;
    }

    /// <summary>Terrain interaction of the wind (see "Terrain (orographic)" in CLAUDE.md).</summary>
    [ProtoContract]
    public sealed class OrographicGroup
    {
        /// <summary>The windward speed loss when the wind climbs into terrain.</summary>
        [ProtoMember(5, IsRequired = true)]
        [MagicRange(0, 1)] public double OroSlowdown { get; set; } = 0.5;
        /// <summary>How strongly the flow curves around obstacles.</summary>
        [ProtoMember(1, IsRequired = true)]
        [MagicRange(0, 100)] public double OroDeflection { get; set; } = 1.0;
        /// <summary>The lee speed loss in the shadow of a hill.</summary>
        [ProtoMember(6, IsRequired = true)]
        [MagicRange(0, 1)] public double OroWake { get; set; } = 0.5;
        /// <summary>The terrain height in blocks below which orographic effects do not apply.</summary>
        [ProtoMember(3, IsRequired = true)]
        [MagicRange(0, 10000)] public double OroHeightThreshold { get; set; } = 130;
        /// <summary>The sample spacing of the terrain gradient, in blocks.</summary>
        [ProtoMember(2, IsRequired = true)]
        [MagicRange(0, 10000, MinExclusive = true)] public double OroGradDist { get; set; } = 24.0;
        /// <summary>The conversion from slope (blocks per block) to a climb factor.</summary>
        [ProtoMember(4, IsRequired = true)]
        [MagicRange(0, 1000)] public double OroSlopeSens { get; set; } = 3.0;
        /// <summary>How far upwind to look for a sheltering rise, in blocks.</summary>
        [ProtoMember(8, IsRequired = true)]
        [MagicRange(0, 10000, MinExclusive = true)] public double OroWakeProbe { get; set; } = 48.0;
        /// <summary>The minimum height of upwind terrain that counts as shelter, in blocks.</summary>
        [ProtoMember(7, IsRequired = true)]
        [MagicRange(0, 10000)] public double OroWakeMinRise { get; set; } = 8.0;
        /// <summary>
        /// The rise in blocks that gives the full wake.
        ///
        /// A rise of this height or more gives the full wake.
        /// </summary>
        [ProtoMember(9, IsRequired = true)]
        [MagicRange(0, 10000, MinExclusive = true)] public double OroWakeScale { get; set; } = 40.0;
    }

    /// <summary>Terms of <c>WindField.HumidityAt</c>. The arrays need explicit protobuf tags with
    /// <c>OverwriteList</c>. With an initializer, protobuf-net otherwise appends the received items to the
    /// default items.</summary>
    [ProtoContract]
    public sealed class HumidityGroup
    {
        /// <summary>
        /// The weight of the water proximity term.
        ///
        /// Strengths of the humidity terms (see HumidityAt).
        /// </summary>
        [ProtoMember(1, IsRequired = true)]
        [MagicRange(0, 1)] public double WaterProximityStrength { get; set; } = 0.25;
        /// <summary>The weight of the pressure term.</summary>
        [ProtoMember(2, IsRequired = true)]
        [MagicRange(0, 1)] public double PressureStrength { get; set; } = 0.15;
        /// <summary>The amplitude of the humidity noise.</summary>
        [ProtoMember(3, IsRequired = true)]
        [MagicRange(0, 1)] public double NoiseAmplitude { get; set; } = 0.1;
        /// <summary>
        /// The radii of the water sample rings, in blocks, ascending.
        ///
        /// The ring radii in blocks for the water proximity samples, nearest first. They follow the style of the
        /// orographic constants above (named, tuned by feel). A flood search for each block would cost far too much
        /// on the same hot path as WindAt. If any point of a ring has water, the water counts as found at that
        /// radius. Closer rings dominate the falloff below.
        /// </summary>
        [ProtoMember(4, IsRequired = true, OverwriteList = true)]
        public double[] WaterProximityRadii { get; set; } = [32.0, 96.0, 200.0];
        /// <summary>The weight of each water sample ring. The length must equal the radii length.</summary>
        [ProtoMember(5, IsRequired = true, OverwriteList = true)]
        public double[] WaterProximityWeights { get; set; } = [1.0, 0.6, 0.3];
        /// <summary>The number of samples on each water ring.</summary>
        [ProtoMember(6, IsRequired = true)]
        [MagicRange(1, 64)] public int WaterProximitySamplesPerRing { get; set; } = 8;
        /// <summary>
        /// The spatial salt that decorrelates the humidity noise from the jetstream meander.
        ///
        /// Salt for the fine noise term. The offsets keep the Meander call of HumidityAt from correlating 1:1 with
        /// the Meander(x, z, totalHours, MeanderFrequency) call of the jetstream.
        /// </summary>
        [ProtoMember(7, IsRequired = true)]
        [MagicRange(-1000, 1000)] public double NoiseSpatialSalt { get; set; } = 1.7;
        /// <summary>The time salt that decorrelates the humidity noise from the jetstream meander.</summary>
        [ProtoMember(8, IsRequired = true)]
        [MagicRange(-1000, 1000)] public double NoiseTimeSalt { get; set; } = 0.35;
        /// <summary>The frequency multiplier of the humidity noise.</summary>
        [ProtoMember(9, IsRequired = true)]
        [MagicRange(0, 100)] public double NoiseFreq { get; set; } = 1.3;
        /// <summary>
        /// The weight of the forest density nudge in the terrain baseline.
        ///
        /// Small, because the worldgen rainfall noise is the main term.
        /// </summary>
        [ProtoMember(10, IsRequired = true)]
        [MagicRange(0, 1)] public double ForestWeight { get; set; } = 0.15;

        internal void ValidateArrays(HumidityGroup defaults, List<string> warnings)
        {
            double[]? r = WaterProximityRadii;
            double[]? w = WaterProximityWeights;
            // A file can set either array to null.
            // ReSharper disable twice ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            bool ok = r != null && w != null && r.Length == w.Length && r.Length is >= 1 and <= 8;
            for (int i = 0; ok && i < r!.Length; i++)
            {
                ok = r[i] > 0 && r[i] <= 10000 && (i == 0 || r[i] > r[i - 1]) && w![i] >= 0 && w[i] <= 1;
            }
            if (Fails(ok, "Shared.Humidity.WaterProximityRadii and WaterProximityWeights have the same length "
                    + "(1 to 8), ascending radii in (0, 10000] and weights in [0, 1]", warnings))
            {
                WaterProximityRadii = defaults.WaterProximityRadii;
                WaterProximityWeights = defaults.WaterProximityWeights;
            }
        }
    }

    /// <summary>Terms of <c>TerrainThermal.TemperatureAnomalyAt</c>.</summary>
    [ProtoContract]
    public sealed class ThermalGroup
    {
        /// <summary>
        /// The nominal peak magnitude of the anomaly, in deg C. A strong land and water contrast reads about this far
        /// from ambient. A caller that needs a normalized [-1, 1] shape divides by this value.
        /// </summary>
        [ProtoMember(1, IsRequired = true)]
        [MagicRange(0, 100, MinExclusive = true)] public double Amplitude { get; set; } = 6.0;
        /// <summary>The water depth in blocks that gives the full water term.</summary>
        [ProtoMember(8, IsRequired = true)]
        [MagicRange(0, 1000, MinExclusive = true)] public double WaterFullDepth { get; set; } = 20.0;
        /// <summary>The magnitude of the water term relative to land.</summary>
        [ProtoMember(9, IsRequired = true)]
        [MagicRange(0, 10)] public double WaterMagnitude { get; set; } = 0.6;
        /// <summary>The extra strength of the water term at night. The term is 1 + this value at night and 1 at
        /// noon.</summary>
        [ProtoMember(10, IsRequired = true)]
        [MagicRange(0, 10)] public double WaterNightBoost { get; set; } = 0.6;
        /// <summary>The land coefficient at full humidity.</summary>
        [ProtoMember(2, IsRequired = true)]
        [MagicRange(0, 10)] public double AridityBase { get; set; } = 0.2;
        /// <summary>The extra land coefficient at full aridity.</summary>
        [ProtoMember(3, IsRequired = true)]
        [MagicRange(0, 10)] public double AridityGain { get; set; } = 0.8;
        /// <summary>The land magnitude at the coolest hour of the day.</summary>
        [ProtoMember(4, IsRequired = true)]
        [MagicRange(0, 10)] public double DiurnalBase { get; set; } = 0.45;
        /// <summary>The extra land magnitude at the warmest hour of the day.</summary>
        [ProtoMember(5, IsRequired = true)]
        [MagicRange(0, 10)] public double DiurnalGain { get; set; } = 0.55;
        /// <summary>The land magnitude at the coldest temperature.</summary>
        [ProtoMember(6, IsRequired = true)]
        [MagicRange(0, 10)] public double TemperatureBase { get; set; } = 0.3;
        /// <summary>The extra land magnitude at the warmest temperature.</summary>
        [ProtoMember(7, IsRequired = true)]
        [MagicRange(0, 10)] public double TemperatureGain { get; set; } = 0.7;
    }

    /// <summary>Wind speed hook and climate shift terms of <c>DynamicWindModCommon</c>.</summary>
    [ProtoContract]
    public sealed class ClimateGroup
    {
        /// <summary>The gain on the wind excess that pressure cells add above the calm baseline.</summary>
        [ProtoMember(3, IsRequired = true)]
        [MagicRange(0, 100)] public double FrontWindStrength { get; set; } = 0.15;
        /// <summary>The gust multiplier of an occluded front.</summary>
        [ProtoMember(4, IsRequired = true)]
        [MagicRange(0, 100)] public double OccludedWindMult { get; set; } = 1.6;
        /// <summary>The gust multiplier of a cold front.</summary>
        [ProtoMember(1, IsRequired = true)]
        [MagicRange(0, 100)] public double ColdWindMult { get; set; } = 1.3;
        /// <summary>The gust multiplier of a warm front.</summary>
        [ProtoMember(10, IsRequired = true)]
        [MagicRange(0, 100)] public double WarmWindMult { get; set; } = 0.6;
        /// <summary>The gust multiplier of a stationary front.</summary>
        [ProtoMember(8, IsRequired = true)]
        [MagicRange(0, 100)] public double StationaryWindMult { get; set; } = 0.3;
        /// <summary>The peak air mass temperature shift, in deg C.</summary>
        [ProtoMember(2, IsRequired = true)]
        [MagicRange(0, 100)] public float FrontTemperatureMax { get; set; } = 3.0f;
        /// <summary>The peak terrain temperature shift, in deg C.</summary>
        [ProtoMember(9, IsRequired = true)]
        [MagicRange(0, 100)] public float ThermalTemperatureMax { get; set; } = 1.0f;
        /// <summary>The sun light level that gives full wind indoors and underground.</summary>
        [ProtoMember(5, IsRequired = true)]
        [MagicRange(0, 32, MinExclusive = true)] public double OcclusionLightThreshold { get; set; } = 10.0;
        /// <summary>The shape exponent of the occlusion curve.</summary>
        [ProtoMember(7, IsRequired = true)]
        [MagicRange(0, 100, MinExclusive = true)] public double OcclusionSharpness { get; set; } = 3.0;
        /// <summary>The floor of the occlusion factor.</summary>
        [ProtoMember(6, IsRequired = true)]
        [MagicRange(0, 1)] public double OcclusionMinFactor { get; set; } = 0.0;
    }

    /// <summary>Precipitation coupling terms of <c>WeatherCoupling</c>.</summary>
    [ProtoContract]
    public sealed class WeatherGroup
    {
        /// <summary>
        /// The cloudness exponent per unit of clamped pressure.
        ///
        /// Precipitation is multiplicative, not additive. A low scales the vanilla cloudness pattern up, and a high
        /// scales it down. This reuses the organic broad-scale texture of vanilla. It gives patchy storm bands and
        /// patchy clearing with no separate noise map for each cell.
        ///
        /// The coupling is also sign-safe. A high can only scale cloudness down. A subtracted zero-mean noise could
        /// raise it over half of the footprint of a high.
        ///
        /// exp() keeps the result strictly positive and makes low and high exact reciprocals. Pressure +p multiplies
        /// by k, and -p divides by the same k. The exponent per unit of clamped pressure.
        /// </summary>
        [ProtoMember(3, IsRequired = true)]
        [MagicRange(0, 10)] public double PrecipLogGain { get; set; } = 0.55;
        /// <summary>
        /// The precipitation multiplier of an occluded front.
        ///
        /// Intensity depends on the front type, as in real synoptic behavior. The order is occluded > cold > warm >
        /// stationary. It scales the low side of the exponent below through WindField.FrontRegimeBiasAt.
        /// StormLikelihood weights that function, so an immature low does not get the full intensity.
        /// </summary>
        [ProtoMember(2, IsRequired = true)]
        [MagicRange(0, 100)] public double OccludedPrecipMult { get; set; } = 1.4;
        /// <summary>The precipitation multiplier of a cold front.</summary>
        [ProtoMember(1, IsRequired = true)]
        [MagicRange(0, 100)] public double ColdPrecipMult { get; set; } = 1.2;
        /// <summary>The precipitation multiplier of a warm front.</summary>
        [ProtoMember(5, IsRequired = true)]
        [MagicRange(0, 100)] public double WarmPrecipMult { get; set; } = 0.7;
        /// <summary>The precipitation multiplier of a stationary front.</summary>
        [ProtoMember(4, IsRequired = true)]
        [MagicRange(0, 100)] public double StationaryPrecipMult { get; set; } = 0.8;
    }

    /// <summary>Sail thrust and trim terms. The server and the client run the boat physics, so both need
    /// the same values.</summary>
    [ProtoContract]
    public sealed class SailboatGroup
    {
        /// <summary>
        /// The slope of the wind boost per unit of reference wind speed.
        ///
        /// The wind speed term is windBoost = f*Slope - Base, with f = windSpeed/WindReference.Speed. The value f has
        /// no clamp above 1, so a storm keeps raising the boost. It has a floor of 0.
        /// </summary>
        [ProtoMember(13, IsRequired = true)]
        [MagicRange(-1, 1)] public float WindBoostSlope { get; set; } = 0.4f;
        /// <summary>The negative wind boost in dead calm.</summary>
        [ProtoMember(12, IsRequired = true)]
        [MagicRange(-1, 1)] public float WindBoostBase { get; set; } = 0.15f;
        /// <summary>
        /// The angle boost at pure tailwind, and its negative at pure headwind.
        ///
        /// The sail angle term is +SailboatAngleBoostMax at pure tailwind and -SailboatAngleBoostMax at pure
        /// headwind. It is 0 at pure crosswind. The half from headwind to crosswind also overshoots to a "tacking"
        /// peak through SailboatTackBonusCoefficient (see AngleBoost below). A turn away from dead headwind rewards
        /// the trim before the boost returns to 0 at crosswind. A real helmsman gains ground upwind in the same way.
        /// </summary>
        [ProtoMember(1, IsRequired = true)]
        [MagicRange(-1, 1)] public float AngleBoostMax { get; set; } = 0.25f;
        /// <summary>The coefficient of the tacking bonus parabola.</summary>
        [ProtoMember(8, IsRequired = true)]
        [MagicRange(0, 10)] public float TackBonusCoefficient { get; set; } = 1.05f;
        /// <summary>The angle boost that a fully feathered sail blends toward.</summary>
        [ProtoMember(4, IsRequired = true)]
        [MagicRange(-1, 1)] public float CrosswindEfficiency { get; set; } = 0f;
        /// <summary>The trim angle in degrees where the crosswind blend starts. The code divides by 90 minus
        /// this value, so 90 is not allowed.</summary>
        [ProtoMember(9, IsRequired = true)]
        [MagicRange(0, 90, MinExclusive = true, MaxExclusive = true)] public float TackBoostAngleDeg { get; set; } = 45f;
        /// <summary>
        /// The legacy heading model boost at pure tailwind.
        ///
        /// The values come from magicnumbers.json (see MagicNumbers).
        /// </summary>
        [ProtoMember(6, IsRequired = true)]
        [MagicRange(-1, 1)] public float LegacyTailwindMaxBoost { get; set; } = 0.5f;
        /// <summary>The legacy heading model penalty at pure headwind.</summary>
        [ProtoMember(5, IsRequired = true)]
        [MagicRange(-1, 1)] public float LegacyHeadwindMaxPenalty { get; set; } = 0.1f;
        /// <summary>The trim step in degrees for one tick of Ctrl+A/D.</summary>
        [ProtoMember(11, IsRequired = true)]
        [MagicRange(0, 90, MinExclusive = true)] public float TrimStepDeg { get; set; } = 1.0f;
        /// <summary>The multiplier on <see cref="TrimStepDeg"/> for one click on a sheet handle.</summary>
        [ProtoMember(7, IsRequired = true)]
        [MagicRange(0, 90, MinExclusive = true)] public float SelectionBoxTrimStepMult { get; set; } = 6f;
        /// <summary>The trim rate in degrees per second, as a multiple of <see cref="TrimStepDeg"/>.</summary>
        [ProtoMember(10, IsRequired = true)]
        [MagicRange(0, 1000, MinExclusive = true)] public float TrimRateMult { get; set; } = 30f;
        /// <summary>The ease rate of the billow intensity, per second.</summary>
        [ProtoMember(2, IsRequired = true)]
        [MagicRange(0, 100, MinExclusive = true)] public float BillowEaseRatePerSec { get; set; } = 1.5f;
        /// <summary>The combined thrust mult that shows a fully filled sail.</summary>
        [ProtoMember(3, IsRequired = true)]
        [MagicRange(0, 10, MinExclusive = true)] public float BillowMaxMult { get; set; } = 0.45f;
    }

    #endregion

    #region Server

    /// <summary>Values that only the server reads. The server never sends this section.</summary>
    public sealed class ServerSection
    {
        public CellsGroup Cells { get; set; } = new();
        public FrontsGroup Fronts { get; set; } = new();
        public SpawnGroup Spawn { get; set; } = new();
        public WindmillGroup Windmill { get; set; } = new();
        public MapleLeavesGroup MapleLeaves { get; set; } = new();
        public BodyTemperatureGroup BodyTemperature { get; set; } = new();
        public TerrainGridGroup TerrainGrid { get; set; } = new();

        internal void ValidateCrossFields(ServerSection d, List<string> warnings)
        {
            // The order matters. The spawn check can reset the cell strengths that the cell check read.
            ValidateCells(d, warnings);
            ValidateSpawn(d, warnings);
            ValidateMapleLeaves(d.MapleLeaves, warnings);
        }

        private void ValidateCells(ServerSection d, List<string> warnings)
        {
            CellsGroup c = Cells;
            Check(c.CellRadiusMin <= c.CellRadiusMax && c.CellRadiusMax <= c.MaxRadius,
                "Server.Cells.CellRadiusMin <= CellRadiusMax <= MaxRadius", warnings, () =>
                {
                    c.CellRadiusMin = d.Cells.CellRadiusMin;
                    c.CellRadiusMax = d.Cells.CellRadiusMax;
                    c.MaxRadius = d.Cells.MaxRadius;
                });
            Check(c.MinStrength < c.MaxStrength,
                "Server.Cells.MinStrength < MaxStrength", warnings, () =>
                {
                    c.MinStrength = d.Cells.MinStrength;
                    c.MaxStrength = d.Cells.MaxStrength;
                });
            Check(Fronts.OcclusionCatchMinReach <= Fronts.MaxFrontReach,
                "Server.Fronts.OcclusionCatchMinReach <= MaxFrontReach", warnings, () =>
                {
                    Fronts.OcclusionCatchMinReach = d.Fronts.OcclusionCatchMinReach;
                    Fronts.MaxFrontReach = d.Fronts.MaxFrontReach;
                });
        }

        private void ValidateSpawn(ServerSection d, List<string> warnings)
        {
            CellsGroup c = Cells;
            SpawnGroup s = Spawn;
            Check(s.SpawnMinorRatioMin <= s.SpawnMinorRatioMax,
                "Server.Spawn.SpawnMinorRatioMin <= SpawnMinorRatioMax", warnings, () =>
                {
                    s.SpawnMinorRatioMin = d.Spawn.SpawnMinorRatioMin;
                    s.SpawnMinorRatioMax = d.Spawn.SpawnMinorRatioMax;
                });
            Check(s.SpawnAdvectSpeedMin <= s.SpawnAdvectSpeedMax,
                "Server.Spawn.SpawnAdvectSpeedMin <= SpawnAdvectSpeedMax", warnings, () =>
                {
                    s.SpawnAdvectSpeedMin = d.Spawn.SpawnAdvectSpeedMin;
                    s.SpawnAdvectSpeedMax = d.Spawn.SpawnAdvectSpeedMax;
                });
            Check(s.LowLifetimeHoursMin <= s.LowLifetimeHoursMax,
                "Server.Spawn.LowLifetimeHoursMin <= LowLifetimeHoursMax", warnings, () =>
                {
                    s.LowLifetimeHoursMin = d.Spawn.LowLifetimeHoursMin;
                    s.LowLifetimeHoursMax = d.Spawn.LowLifetimeHoursMax;
                });
            Check(s.HighLifetimeHoursMin <= s.HighLifetimeHoursMax,
                "Server.Spawn.HighLifetimeHoursMin <= HighLifetimeHoursMax", warnings, () =>
                {
                    s.HighLifetimeHoursMin = d.Spawn.HighLifetimeHoursMin;
                    s.HighLifetimeHoursMax = d.Spawn.HighLifetimeHoursMax;
                });
            Check(s.SpawnStrengthMin <= s.SpawnStrengthMax && s.SpawnStrengthMin > c.MinStrength,
                "MinStrength < Server.Spawn.SpawnStrengthMin <= SpawnStrengthMax", warnings, () =>
                {
                    s.SpawnStrengthMin = d.Spawn.SpawnStrengthMin;
                    s.SpawnStrengthMax = d.Spawn.SpawnStrengthMax;
                    // MinStrength is part of the check. MaxStrength resets with it, so their own check still holds.
                    c.MinStrength = d.Cells.MinStrength;
                    c.MaxStrength = d.Cells.MaxStrength;
                });
            Check(s.SpawnDespawnSafetyMargin < s.DespawnMargin,
                "Server.Spawn.SpawnDespawnSafetyMargin < DespawnMargin", warnings, () =>
                {
                    s.SpawnDespawnSafetyMargin = d.Spawn.SpawnDespawnSafetyMargin;
                    s.DespawnMargin = d.Spawn.DespawnMargin;
                });
            Check(s.SpawnPlayerAvoidRadius < s.SpawnDistanceBlocks - s.SpawnDistanceJitter,
                "Server.Spawn.SpawnPlayerAvoidRadius < SpawnDistanceBlocks - SpawnDistanceJitter", warnings, () =>
                {
                    s.SpawnPlayerAvoidRadius = d.Spawn.SpawnPlayerAvoidRadius;
                    s.SpawnDistanceBlocks = d.Spawn.SpawnDistanceBlocks;
                    s.SpawnDistanceJitter = d.Spawn.SpawnDistanceJitter;
                });
        }

        private void ValidateMapleLeaves(MapleLeavesGroup d, List<string> warnings)
        {
            MapleLeavesGroup m = MapleLeaves;
            Check(m.MapleStart < m.MapleEnd,
                "Server.MapleLeaves.MapleStart < MapleEnd", warnings, () =>
                {
                    m.MapleStart = d.MapleStart;
                    m.MapleEnd = d.MapleEnd;
                });
            Check(m.CrimsonSpringStart < m.CrimsonSpringEnd,
                "Server.MapleLeaves.CrimsonSpringStart < CrimsonSpringEnd", warnings, () =>
                {
                    m.CrimsonSpringStart = d.CrimsonSpringStart;
                    m.CrimsonSpringEnd = d.CrimsonSpringEnd;
                });
            Check(m.CrimsonFallStart < m.CrimsonFallEnd,
                "Server.MapleLeaves.CrimsonFallStart < CrimsonFallEnd", warnings, () =>
                {
                    m.CrimsonFallStart = d.CrimsonFallStart;
                    m.CrimsonFallEnd = d.CrimsonFallEnd;
                });
        }
    }

    /// <summary>Life cycle of the pressure cells in <c>WindFieldSimulation</c>.</summary>
    public sealed class CellsGroup
    {
        /// <summary>
        /// The radius growth in blocks per hour.
        ///
        /// Dispersal values (radius growth and strength decay per game hour). A cell spawns at a strength of 0.4 to
        /// 2.6 and expires below MinStrength. The decay rate therefore gives a natural lifespan of about 150 to 280
        /// h. That covers the 95 to 190 h that a cell needs to advect in from SpawnDistanceBlocks. A faster decay
        /// makes systems fade before they reach a player.
        /// </summary>
        [MagicRange(0, 100000)] public double DispersalSpreadPerHour { get; set; } = 36.0;
        /// <summary>The e-folding rate of the strength, per hour.</summary>
        [MagicRange(0, 10)] public double DispersalDecayPerHour { get; set; } = 0.015;
        /// <summary>The strength push per unit of excess speed per hour.</summary>
        [MagicRange(0, 100)] public double BernoulliPerHour { get; set; } = 0.15;
        /// <summary>The cap on the strength of a cell.</summary>
        [MagicRange(0, 100, MinExclusive = true)] public double MaxStrength { get; set; } = 3.0;
        /// <summary>The strength below which a cell expires. 0 would let cells live forever.</summary>
        [MagicRange(0, 100, MinExclusive = true)] public double MinStrength { get; set; } = 0.04;
        /// <summary>The cap on the radius of a cell, in blocks.</summary>
        [MagicRange(0, 10000000, MinExclusive = true)] public double MaxRadius { get; set; } = 80000.0;
        /// <summary>The smallest spawn radius, in blocks.</summary>
        [MagicRange(0, 10000000, MinExclusive = true)] public float CellRadiusMin { get; set; } = 15000f;
        /// <summary>The largest spawn radius, in blocks.</summary>
        [MagicRange(0, 10000000, MinExclusive = true)] public float CellRadiusMax { get; set; } = 30000f;
        /// <summary>The gain of the weather to pressure feedback.</summary>
        [MagicRange(0, 100)] public float WeatherPressureCoupling { get; set; } = 0.3f;
        /// <summary>The advection speed in blocks per game hour per unit of wind.</summary>
        [MagicRange(0, 100000)] public float AdvectionSpeed { get; set; } = 400f;
        /// <summary>
        /// The exponential ease rate of the cell velocity, per hour.
        ///
        /// Velocity easing (AdvectWithWind). On each tick, a cell does not jump to the local background wind. It
        /// eases its own velocity toward that target exponentially. This gives real inertia. A cell therefore
        /// responds to nearby circulation and the base jetstream over several hours and does not jump to a new
        /// velocity in one tick.
        /// </summary>
        [MagicRange(0, 100, MinExclusive = true)] public double VelocityEaseRatePerHour { get; set; } = 0.15;
        /// <summary>The maximum advection bias from air mass temperature, in degrees.</summary>
        [MagicRange(0, 90)] public double AirMassTempMoveBiasMaxAngleDeg { get; set; } = 25.0;
        /// <summary>
        /// The growth rate of the minor axis as a fraction of the major axis.
        ///
        /// Ellipse shape. The along-stream (minor) axis grows slower than the cross-stream (major) axis, so cells
        /// become more eccentric as they age. A cell is already slightly elliptical at spawn and not a perfect
        /// circle. The growth rate of the minor axis as a fraction of the major.
        /// </summary>
        [MagicRange(0, 1)] public double MinorDispersalFactor { get; set; } = 0.4;
        /// <summary>The ease rate of the ellipse orientation toward the velocity bearing, per hour.</summary>
        [MagicRange(0, 100)] public double OrientationEaseRate { get; set; } = 0.4;
        /// <summary>The speed in blocks per hour below which the orientation stays fixed.</summary>
        [MagicRange(0, 100000)] public double MinSpeedForOrientation { get; set; } = 10.0;
        /// <summary>
        /// The growth of the storm likelihood per hour.
        ///
        /// Storm likelihood. It builds slowly over the life of a low, as its fronts sharpen with the maturity of the
        /// system. It then drops at occlusion (see ApplyOcclusion), as the storm weakens.
        /// </summary>
        [MagicRange(0, 10)] public double StormLikelihoodGrowthPerHour { get; set; } = 0.04;
        /// <summary>
        /// The cloud cover below which the sky counts as clear.
        ///
        /// Weather to pressure feedback. The weather map pushes the strength of each cell. Clear skies push toward
        /// high (-), clouds toward low (+) and storms strongly toward low. Cloud cover below this value is clear.
        /// </summary>
        [MagicRange(0, 1)] public double ClearCloudThreshold { get; set; } = 0.4;
        /// <summary>The extra push toward low per unit of precipitation.</summary>
        [MagicRange(0, 100)] public double StormForcingGain { get; set; } = 1.5;
        /// <summary>
        /// The weight of the birth latitude in the air mass temperature.
        ///
        /// Air mass temperature. This is the intrinsic warm or cold character of each cell, independent of low or
        /// high pressure. The spawn sets it once from the birth latitude, the season and random jitter. See
        /// ComputeAirMassTemp. A birth nearer a pole gives a colder air mass.
        /// </summary>
        [MagicRange(0, 1)] public double AirMassLatitudeWeight { get; set; } = 0.6;
        /// <summary>
        /// The weight of the birth season in the air mass temperature.
        ///
        /// Summer in the birth hemisphere is warmer, and winter is colder.
        /// </summary>
        [MagicRange(0, 1)] public double AirMassSeasonWeight { get; set; } = 0.4;
        /// <summary>
        /// The random spread (+/-) of the air mass temperature.
        ///
        /// The random spread (+/-) in addition to the terms above.
        /// </summary>
        [MagicRange(0, 1)] public double AirMassJitter { get; set; } = 0.3;
        /// <summary>
        /// The cloud drift speed per unit of base strength, in blocks per hour.
        ///
        /// Cloud texture drift, in blocks per game hour per unit of wind magnitude. This is the speed at which the
        /// vanilla precipitation noise moves across the world. It matches the scale of AdvectionSpeed, because the
        /// cells and the cloud field must travel together. The rain band of a storm must not lag its own low by 30x.
        /// It is a separate constant, so a change to it does not move the pressure systems.
        /// </summary>
        [MagicRange(0, 100000)] public double CloudDriftSpeed { get; set; } = 400.0;
    }

    /// <summary>Front reach and occlusion in <c>WindFieldSimulation.ApplyOcclusion</c>.</summary>
    public sealed class FrontsGroup
    {
        /// <summary>
        /// The growth of the cold front reach per hour.
        ///
        /// Front reach. The cold (equatorward) and warm (poleward) front sides of each low carry their own radial
        /// reach multiplier (PressureCell.ColdFrontReach and WarmFrontReach). Both grow every hour. At the base rate,
        /// the cold side grows faster than the warm side, because real cold fronts advect and extend faster. The two
        /// sides therefore move and expand at different rates and do not form one symmetric contour.
        ///
        /// DeltaTSlowdownScale in ApplyOcclusion also changes the base rate of each side. A similar air mass ahead
        /// offers little resistance, so the front advances near its base rate. A very different air mass slows it.
        /// </summary>
        [MagicRange(0, 10)] public double ColdReachGrowthPerHour { get; set; } = 0.08;
        /// <summary>The growth of the warm front reach per hour.</summary>
        [MagicRange(0, 10)] public double WarmReachGrowthPerHour { get; set; } = 0.02;
        /// <summary>The cap on the front reach.</summary>
        [MagicRange(1, 100)] public double MaxFrontReach { get; set; } = 3.0;
        /// <summary>
        /// The cold front reach that a catch needs at minimum.
        ///
        /// Occlusion. The faster cold front of one low catches another pressure cell (low or high) on its equatorward
        /// side. This is a real two-cell event, not a fixed ratio against its own warm front and not an age timer.
        /// The reach of the cold front must exceed OcclusionCatchMinReach before a catch can occur. Cells are sized
        /// to overlap into broad blobs, so the radius of a new cell can already overlap a neighbor at reach 1.
        ///
        /// This guard prevents an instant catch.
        ///
        /// The growth rate on a side scales with |delta AirMassTemp| to the cell on that side. A small delta (similar
        /// air masses) barely slows the base rate. A large delta (very different air masses) slows it much more. See
        /// DeltaTSlowdownScale.
        /// </summary>
        [MagicRange(1, 100)] public float OcclusionCatchMinReach { get; set; } = 1.15f;
        /// <summary>The catch distance factor on reach x own radius.</summary>
        [MagicRange(0, 100)] public double OcclusionCatchRadiusFactor { get; set; } = 0.6;
        /// <summary>The catch distance factor on the radius of the caught cell.</summary>
        [MagicRange(0, 100)] public double OcclusionCatchTargetRadiusFactor { get; set; } = 0.3;
        /// <summary>
        /// The minimum |strength| of a catch or reach target.
        ///
        /// Weaker cells are not catch or reach targets.
        /// </summary>
        [MagicRange(0, 100)] public float OcclusionNeighborMinStrength { get; set; } = 0.15f;
        /// <summary>
        /// The slowdown of reach growth per unit of air mass contrast.
        ///
        /// growth / (1 + this x |delta AirMassTemp|).
        /// </summary>
        [MagicRange(0, 100)] public double DeltaTSlowdownScale { get; set; } = 1.5;
        /// <summary>How long a cell renders the occluded symbol, in hours.</summary>
        [MagicRange(0, 10000)] public double OccludedVisualHours { get; set; } = 8.0;
        /// <summary>The fraction of the remaining lifetime that is left after occlusion.</summary>
        [MagicRange(0, 1)] public double OcclusionDeathSpeedup { get; set; } = 0.4;
        /// <summary>
        /// The storm likelihood after occlusion.
        ///
        /// Storms drop hard after occlusion.
        /// </summary>
        [MagicRange(0, 1)] public float OcclusionAftermathStormLikelihood { get; set; } = 0.1f;
    }

    /// <summary>Spawn and despawn of the pressure cells in <c>WindFieldSimulation.Spawn</c>.</summary>
    public sealed class SpawnGroup
    {
        /// <summary>The expected number of low spawns per game day.</summary>
        [MagicRange(0, 100)] public float LowSpawnRatePerDay { get; set; } = 1.5f;
        /// <summary>The expected number of high spawns per game day.</summary>
        [MagicRange(0, 100)] public float HighSpawnRatePerDay { get; set; } = 1.0f;
        /// <summary>
        /// The cap on spawns in one tick.
        ///
        /// Cap the spawns per tick, so a huge calendar jump (for example, sleep through several days) cannot fill the
        /// world in one tick. Evolution can still speed up with world time.
        /// </summary>
        [MagicRange(1, 100)] public int MaxSpawnPerTick { get; set; } = 12;
        /// <summary>The smallest minor/major axis ratio at spawn.</summary>
        [MagicRange(0, 1, MinExclusive = true)] public double SpawnMinorRatioMin { get; set; } = 0.75;
        /// <summary>The largest minor/major axis ratio at spawn.</summary>
        [MagicRange(0, 1, MinExclusive = true)] public double SpawnMinorRatioMax { get; set; } = 0.95;
        /// <summary>
        /// The smallest fallback advection speed in blocks per hour, scaled by base strength.
        ///
        /// Spawn ranges, each [min, max). The lifetime is a hard cap past the lifespan from decay (see
        /// DispersalDecayPerHour), so decay ends most cells. Highs spawn as strong as lows. A weak high decays below
        /// the marker and front threshold before it reaches the populated area. A strength range of 0.4 to 2.6 gives
        /// a 6.5x spread against MaxStrength, so weak and intense systems feel different.
        ///
        /// Blocks per hour, scaled by BaseStrength.
        /// </summary>
        [MagicRange(0, 100000)] public double SpawnAdvectSpeedMin { get; set; } = 300.0;
        /// <summary>The largest fallback advection speed in blocks per hour, scaled by base strength.</summary>
        [MagicRange(0, 100000)] public double SpawnAdvectSpeedMax { get; set; } = 600.0;
        /// <summary>The floor on the base strength in the fallback advection speed.</summary>
        [MagicRange(0, 10)] public double SpawnAdvectMinBaseStrength { get; set; } = 0.2;
        /// <summary>The shortest lifetime of a low, in hours.</summary>
        [MagicRange(0, 100000, MinExclusive = true)] public double LowLifetimeHoursMin { get; set; } = 100.0;
        /// <summary>The longest lifetime of a low, in hours.</summary>
        [MagicRange(0, 100000, MinExclusive = true)] public double LowLifetimeHoursMax { get; set; } = 200.0;
        /// <summary>The shortest lifetime of a high, in hours.</summary>
        [MagicRange(0, 100000, MinExclusive = true)] public double HighLifetimeHoursMin { get; set; } = 150.0;
        /// <summary>The longest lifetime of a high, in hours.</summary>
        [MagicRange(0, 100000, MinExclusive = true)] public double HighLifetimeHoursMax { get; set; } = 300.0;
        /// <summary>
        /// The smallest |strength| at spawn.
        ///
        /// |strength|. Highs take the negative value.
        /// </summary>
        [MagicRange(0, 100, MinExclusive = true)] public double SpawnStrengthMin { get; set; } = 0.4;
        /// <summary>The largest |strength| at spawn.</summary>
        [MagicRange(0, 100, MinExclusive = true)] public double SpawnStrengthMax { get; set; } = 2.6;
        /// <summary>
        /// The target spawn distance from the anchor player, in blocks.
        ///
        /// Spawn placement. A new front starts far from a random player, like a real system that approaches from a
        /// distance. It spawns mostly upwind, so it drifts back through the area of the player. The bearing scatters
        /// across a spread and is not pinned to the exact upwind line.
        ///
        /// The radius of the cell caps the distance. The cell therefore never lands close enough to the DespawnMargin
        /// threshold to vanish on its spawn tick (see IsTooFarFromAllPlayers). A bigger cell can therefore spawn a
        /// little farther out.
        ///
        /// The target distance from the anchor player.
        /// </summary>
        [MagicRange(0, 10000000, MinExclusive = true)] public double SpawnDistanceBlocks { get; set; } = 40000.0;
        /// <summary>The random spread (+/-) of the spawn distance, in blocks.</summary>
        [MagicRange(0, 10000000)] public double SpawnDistanceJitter { get; set; } = 8000.0;
        /// <summary>The distance in blocks that a spawn stays inside the despawn threshold.</summary>
        [MagicRange(0, 10000000)] public double SpawnDespawnSafetyMargin { get; set; } = 10000.0;
        /// <summary>The scatter (+/-) around the pure upwind bearing, in degrees.</summary>
        [MagicRange(0, 180)] public double SpawnAngleSpreadDeg { get; set; } = 60.0;
        /// <summary>
        /// The distance in blocks inside which no cell spawns near any online player.
        ///
        /// Never spawn this close to any online player.
        /// </summary>
        [MagicRange(0, 10000000)] public double SpawnPlayerAvoidRadius { get; set; } = 6000.0;
        /// <summary>The extra clearance in blocks past the avoid radius.</summary>
        [MagicRange(0, 10000000)] public double SpawnPlayerAvoidPush { get; set; } = 1500.0;
        /// <summary>
        /// The distance in blocks past its own radius at which a cell despawns.
        ///
        /// A cell despawns when it is farther than this distance plus its own radius from every online player.
        /// </summary>
        [MagicRange(0, 10000000, MinExclusive = true)] public double DespawnMargin { get; set; } = 30000.0;
    }

    /// <summary>Directional windmill behavior of <c>WindmillDirectionality</c>.</summary>
    public sealed class WindmillGroup
    {
        /// <summary>
        /// The ease rate of rotor speed and alignment, per second.
        ///
        /// Windmills have real rotational inertia. The rotor eases toward the raw wind reading of each tick and does
        /// not snap to it (see the class remarks).
        /// </summary>
        [MagicRange(0, 100, MinExclusive = true)] public double SpeedEaseRatePerSecond { get; set; } = 0.4;
        /// <summary>
        /// The |alignment| below which the side of the wind sets the direction.
        ///
        /// Edge-on dead band. Exactly perpendicular, the alignment cosine is 0. Its sign selects the spin direction,
        /// but there it is pure numerical noise. A rotor square to the wind would therefore chatter between forward
        /// and reverse from rounding alone. Inside this band, the side on which the wind passes (the cross product)
        /// sets the direction.
        ///
        /// Wind from the left of the rotor turns it counter-clockwise, and wind from the right turns it clockwise.
        ///
        /// Outside the band, the alignment sign decides as before, so head-on and rear wind behave the same as
        /// before.
        /// </summary>
        [MagicRange(0, 1)] public double PerpendicularDeadBand { get; set; } = 0.02;
        /// <summary>
        /// The rate of the reversal output ramp, per second.
        ///
        /// A reversal first ramps the output of the rotor down through zero. Only then does the patch publish the
        /// network flip, and the output ramps back up to the target. Sails have rotational inertia and cannot reverse
        /// at once. A flip at full power would snap a geared assembly from +x to -x speed in one tick.
        /// </summary>
        [MagicRange(0, 100, MinExclusive = true)] public double ReversalRampRatePerSecond { get; set; } = 0.5;
        /// <summary>The |ramp| below which the output counts as through zero.</summary>
        [MagicRange(0, 1, MinExclusive = true)] public double ReversalRampFloor { get; set; } = 0.02;
        /// <summary>
        /// The efficiency at exactly perpendicular wind.
        ///
        /// The value comes from magicnumbers.json (see MagicNumbers).
        /// </summary>
        [MagicRange(0, 1)] public float WindmillMinEfficiency { get; set; } = 0.5f;
    }

    /// <summary>Seed drops and leaf color seasons of <c>BlockMapleLeaves</c>. Seasons are a fraction of the
    /// year.</summary>
    public sealed class MapleLeavesGroup
    {
        /// <summary>The chance of a seed drop on each random tick.</summary>
        [MagicRange(0, 1)] public double DropChancePerTick { get; set; } = 0.0001;
        /// <summary>The minimum time between drops of one block, in hours.</summary>
        [MagicRange(0, 10000)] public double CooldownHours { get; set; } = 1.0;
        /// <summary>
        /// The minimum wind speed for a drop. Late August to early October. Mid-May to early June.
        ///
        /// Season windows in GetSeasonRel (0..1). In the north, seasonRel == YearRel, so Month = ceil(seasonRel*12).
        /// The windows match the requested calendar months. The engine offsets the south by half a year. Late summer
        /// to end of October.
        /// </summary>
        [MagicRange(0, 100)] public double MinWindSpeed { get; set; } = 0.1;
        [MagicRange(0, 1)] public float MapleStart { get; set; } = 0.62f;
        [MagicRange(0, 1)] public float MapleEnd { get; set; } = 0.835f;
        [MagicRange(0, 1)] public float CrimsonSpringStart { get; set; } = 0.37f;
        [MagicRange(0, 1)] public float CrimsonSpringEnd { get; set; } = 0.45f;
        [MagicRange(0, 1)] public float CrimsonFallStart { get; set; } = 0.62f;
        [MagicRange(0, 1)] public float CrimsonFallEnd { get; set; } = 0.78f;
    }

    /// <summary>Humidity compat with Immersive Body Temperature.</summary>
    public sealed class BodyTemperatureGroup
    {
        /// <summary>
        /// The temperature in deg C above which humidity adds discomfort.
        ///
        /// Below this temperature, humidity does not reduce evaporative cooling. The effect applies only when the
        /// body tries to lose heat.
        /// </summary>
        [MagicRange(-100, 100)] public double WarmThresholdC { get; set; } = 20.0;
        /// <summary>
        /// The range in deg C over which the discomfort fades in.
        ///
        /// The effect fades in over this many degC above the threshold.
        /// </summary>
        [MagicRange(0, 100, MinExclusive = true)] public double WarmFadeRangeC { get; set; } = 8.0;
        /// <summary>The peak humidity discomfort.</summary>
        [MagicRange(0, 100)] public float HumidityDiscomfortMax { get; set; } = 1.5f;
        /// <summary>The fraction by which full humidity slows wetness drying.</summary>
        [MagicRange(0, 1)] public float HumidityWetnessDryingSuppression { get; set; } = 0.5f;
    }

    /// <summary>Server side of the client terrain height window.</summary>
    public sealed class TerrainGridGroup
    {
        /// <summary>The distance in blocks from the window center at which the server sends a new window.</summary>
        [MagicRange(32, 3000)] public double ResendDistance { get; set; } = 1000.0;
    }

    #endregion

    #region Client

    /// <summary>Values that only the client reads. Each player keeps a local copy, also in multiplayer.</summary>
    public sealed class ClientSection
    {
        public FrontMapGroup FrontMap { get; set; } = new();
        public IsobarsGroup Isobars { get; set; } = new();
        public RadarGroup Radar { get; set; } = new();
        public WindArrowsGroup WindArrows { get; set; } = new();
        public VanesGroup Vanes { get; set; } = new();

        internal void ValidateCrossFields(ClientSection d, List<string> warnings)
        {
            VanesGroup v = Vanes;
            Check(v.TurnRateMin <= v.TurnRateMax,
                "Client.Vanes.TurnRateMin <= TurnRateMax", warnings, () =>
                {
                    v.TurnRateMin = d.Vanes.TurnRateMin;
                    v.TurnRateMax = d.Vanes.TurnRateMax;
                });
            Check(v.RotorvaneMinPitch <= v.RotorvaneMaxPitch,
                "Client.Vanes.RotorvaneMinPitch <= RotorvaneMaxPitch", warnings, () =>
                {
                    v.RotorvaneMinPitch = d.Vanes.RotorvaneMinPitch;
                    v.RotorvaneMaxPitch = d.Vanes.RotorvaneMaxPitch;
                });
        }
    }

    /// <summary>Front geometry of <c>FrontComputer</c>.</summary>
    public sealed class FrontMapGroup
    {
        /// <summary>The smallest |strength| that gets a marker and fronts.</summary>
        [MagicRange(0, 100)] public float MarkerMinStrength { get; set; } = 0.15f;
        /// <summary>The half-span of the leading edge arc, in degrees.</summary>
        [MagicRange(0, 180, MinExclusive = true)] public double ArcHalfAngleDeg { get; set; } = 50.0;
        /// <summary>The number of arc sample steps.</summary>
        [MagicRange(4, 360)] public int ArcStepCount { get; set; } = 24;
        /// <summary>
        /// The overlap trigger, as a factor on the sum of the two radii.
        ///
        /// Overlap fallback. The single-cell analytic arc above ignores the pressure of every other cell. It is exact
        /// when systems are isolated. It is wrong when two footprints overlap, because the real combined field
        /// pinches and merges between them. If the code finds an overlap, it traces the real combined field
        /// (WindField.CellPressureAt, summed over every cell) with marching squares (see BuildFrontLine and
        /// BuildFrontLineViaOverlap).
        ///
        /// Isolated systems are the common case, because MaxActiveCells is low and the spawn logic keeps new cells
        /// apart.
        ///
        /// This path runs only when an overlap occurs. The overlap threshold, times (radius_i + radius_j).
        /// </summary>
        [MagicRange(0, 100)] public double OverlapDistanceFactor { get; set; } = 1.3;
        /// <summary>The grid divisions along the longer axis of the overlap box.</summary>
        [MagicRange(8, 512)] public int OverlapGridResolution { get; set; } = 64;
        /// <summary>The cap on the total overlap grid points.</summary>
        [MagicRange(100, 100000)] public int OverlapGridMaxCells { get; set; } = 6000;
        /// <summary>The minimum margin around a lone cell box, as a factor on its radius.</summary>
        [MagicRange(0, 100, MinExclusive = true)] public double OverlapBoxMarginFactor { get; set; } = 1.5;
        /// <summary>
        /// The box half-extent at high reach. It is the radius times the sum of reach and this value.
        ///
        /// The traced contour sits at radius x reach, and reach grows to MaxFrontReach (3), so the box must grow with
        /// it. A fixed 1.5x margin left the target contour outside the box for any front past reach 1.5, which is
        /// about 6 game hours of growth. The trace then fell back to the analytic arc with no message, after it paid
        /// for the full grid sample. Added to reach, times the radius, for the box half-extent.
        /// </summary>
        [MagicRange(0, 100)] public double OverlapBoxReachPad { get; set; } = 0.5;
        /// <summary>
        /// The distance past which traced segments are discarded, as a factor on the radius.
        ///
        /// The trace drops segments farther from the center than this value times the radius.
        /// </summary>
        [MagicRange(0, 100, MinExclusive = true)] public double OverlapWedgeMaxDistFactor { get; set; } = 3.0;
        /// <summary>
        /// The merge distance for chained segments, as a factor on the grid step.
        ///
        /// The endpoint merge tolerance for chaining. MarchingSquares.Trace emits exactly coincident endpoints for
        /// the segments of one contour, so this tolerance only absorbs floating-point error. A large fraction of the
        /// grid step would weld endpoints of two separate branches through one ambiguous saddle cell. Such a saddle
        /// forms in the pinch between two overlapping systems. The result would be a false stroke across the saddle,
        /// with pips along it.
        ///
        /// Times the grid step.
        /// </summary>
        [MagicRange(0, 1, MinExclusive = true)] public double OverlapChainMergeStepFactor { get; set; } = 1e-3;
    }

    /// <summary>Isobar trace of <c>FrontMapLayer</c>.</summary>
    public sealed class IsobarsGroup
    {
        /// <summary>
        /// The base world step of the isobar grid, in blocks.
        ///
        /// The isobar grid covers the whole visible viewport. The overlap fallback for front lines uses a small local
        /// grid instead (see FrontComputer.BuildFrontLineViaOverlap). Isobars must cover possibly huge, mostly empty
        /// areas at a low cost. The grid coarsens like the grid of DopplerRadarMapLayer.
        ///
        /// It has a fixed base step, doubled whenever the visible area would exceed the cell budget, so resolution
        /// drops at far zoom.
        /// </summary>
        [MagicRange(8, 100000)] public double GridBaseStep { get; set; } = 512.0;
        /// <summary>The cell budget before the grid step doubles.</summary>
        [MagicRange(100, 100000)] public int GridMaxCells { get; set; } = 4000;
        /// <summary>
        /// The absolute pressure step between isobar levels.
        ///
        /// The isobar step is a fixed absolute pressure value, as on a real chart (see the remarks below).
        /// </summary>
        [MagicRange(0, 100, MinExclusive = true)] public double Step { get; set; } = 0.2;
        /// <summary>
        /// The cap on isobar rings for each sign.
        ///
        /// A safety cap for a cell near maximum strength.
        /// </summary>
        [MagicRange(1, 100)] public int MaxRings { get; set; } = 12;
    }

    /// <summary>Precipitation sampling of <c>DopplerRadarMapLayer</c>.</summary>
    public sealed class RadarGroup
    {
        /// <summary>The base world size of a radar cell, in blocks.</summary>
        [MagicRange(4, 100000)] public double WorldStep { get; set; } = 48.0;
        /// <summary>The scan range around the player, in blocks.</summary>
        [MagicRange(16, 1000000)] public double Range { get; set; } = 1200.0;
        /// <summary>The cell budget before the grid step doubles.</summary>
        [MagicRange(100, 100000)] public int MaxCells { get; set; } = 1600;
        /// <summary>The precipitation below which a cell shows nothing.</summary>
        [MagicRange(0, 10)] public float MinPrecip { get; set; } = 0.04f;
        /// <summary>The precipitation that maps to the red end of the ramp.</summary>
        [MagicRange(0, 10, MinExclusive = true)] public double RampFullPrecip { get; set; } = 3.0;
        /// <summary>
        /// The power curve exponent of the color ramp.
        ///
        /// An exponent above 1 keeps light and edge rain green. Only intense precipitation turns red.
        /// </summary>
        [MagicRange(0, 10, MinExclusive = true)] public double RampExponent { get; set; } = 1.5;
    }

    /// <summary>Wind arrow overlay of <c>WindArrowMapLayer</c>.</summary>
    public sealed class WindArrowsGroup
    {
        /// <summary>The number of arrows along each side of the screen grid.</summary>
        [MagicRange(4, 64)] public int Grid { get; set; } = 24;
    }

    /// <summary>Weathervane and rotorvane motion and sound.</summary>
    public sealed class VanesGroup
    {
        /// <summary>The vane turn rate coefficient at near-calm wind, in rad/s.</summary>
        [MagicRange(0, 100, MinExclusive = true)] public float TurnRateMin { get; set; } = 0.6f;
        /// <summary>The vane turn rate coefficient at full wind, in rad/s.</summary>
        [MagicRange(0, 100, MinExclusive = true)] public float TurnRateMax { get; set; } = 3f;
        /// <summary>The yaw error in radians below which a vane counts as aligned.</summary>
        [MagicRange(0, 3.2)] public float SqueakTurnThreshold { get; set; } = 0.03f;
        /// <summary>The length of one creak segment, in seconds.</summary>
        [MagicRange(0, 60, MinExclusive = true)] public float SqueakSegmentSeconds { get; set; } = 1f;
        /// <summary>The creak volume at the largest swing.</summary>
        [MagicRange(0, 1)] public float SqueakMaxVolume { get; set; } = 1f;
        /// <summary>The spin rate of the rotorvane hub per unit of aligned wind.</summary>
        [MagicRange(0, 1000)] public float RotorvaneSpeedMult { get; set; } = 24f;
        /// <summary>
        /// The ease rate of the rotorvane spin speed, per second.
        ///
        /// The spin rate eases and does not snap, so gusty wind readings do not make the spinner jerk.
        /// </summary>
        [MagicRange(0, 100, MinExclusive = true)] public float RotorvaneSpinEaseRatePerSecond { get; set; } = 2f;
        /// <summary>The whirring volume at full wind.</summary>
        [MagicRange(0, 1)] public float RotorvaneMaxVolume { get; set; } = 0.25f;
        /// <summary>The whirring pitch at calm.</summary>
        [MagicRange(0.1, 4)] public float RotorvaneMinPitch { get; set; } = 0.6f;
        /// <summary>The whirring pitch at full wind.</summary>
        [MagicRange(0.1, 4)] public float RotorvaneMaxPitch { get; set; } = 1.4f;
        /// <summary>The update interval of the whirring sound, in milliseconds.</summary>
        [MagicRange(16, 60000)] public int RotorvaneSoundUpdateMs { get; set; } = 150;
        /// <summary>
        /// The ease rate of the whirring pitch, per second.
        ///
        /// The raw wind speed changes noisily from tick to tick, especially in gusts. GetDirectionalMod also changes,
        /// because it depends on the yaw of the swinging assembly. The pitch and the volume therefore ease toward the
        /// target and do not snap, so the whirring sound does not warble.
        /// </summary>
        [MagicRange(0, 100, MinExclusive = true)] public float RotorvanePitchEaseRatePerSecond { get; set; } = 2f;
        /// <summary>The ease rate of the whirring volume, per second.</summary>
        [MagicRange(0, 100, MinExclusive = true)] public float RotorvaneVolumeEaseRatePerSecond { get; set; } = 2f;
    }

    #endregion
}

/// <summary>The allowed range of one magic number. <see cref="MagicNumbers.Validate"/> resets a value
/// outside this range to its default. NaN and infinity are always outside.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class MagicRangeAttribute(double min, double max) : Attribute
{
    public double Min { get; } = min;
    public double Max { get; } = max;
    public bool MinExclusive { get; set; }
    public bool MaxExclusive { get; set; }

    public bool Contains(double v) =>
        !double.IsNaN(v) && !double.IsInfinity(v)
        && (MinExclusive ? v > Min : v >= Min)
        && (MaxExclusive ? v < Max : v <= Max);

    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "{0}{1}, {2}{3}",
        MinExclusive ? "(" : "[", Min, Max, MaxExclusive ? ")" : "]");
}
