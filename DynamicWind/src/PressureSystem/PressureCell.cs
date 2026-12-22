// A moving pressure system. It is a low or a high with a position, velocity, size and strength.

using ProtoBuf;

namespace DynamicWind.PressureSystem;

/// <summary>
/// A moving pressure system. A positive <see cref="Strength"/> is low pressure. It is cyclonic, pulls wind
/// inward and circulates counter-clockwise. A negative value is high pressure. It is anticyclonic, pushes
/// wind outward and circulates clockwise. Cells advect approximately west to east on the jetstream and
/// expire after some time.
/// </summary>
[ProtoContract]
public class PressureCell
{
    // The network sync and the save both use this class. Each tag number is permanent. Give a new field the
    // next unused number, and never change or reuse a number. IsRequired makes protobuf-net write a value of 0.

    #region Core Fields

    [ProtoMember(15, IsRequired = true)] public double X;
    [ProtoMember(16, IsRequired = true)] public double Z;
    /// <summary>+ is low pressure, - is high pressure. The magnitude scales the induced wind speed.</summary>
    [ProtoMember(11, IsRequired = true)] public float Strength;
    /// <summary>The influence radius in blocks (see <c>WindField.PressureFalloff</c>).</summary>
    [ProtoMember(8, IsRequired = true)] public float Radius;
    [ProtoMember(12, IsRequired = true)] public double VelX;
    [ProtoMember(13, IsRequired = true)] public double VelZ;
    [ProtoMember(2, IsRequired = true)] public double BornTotalHours;
    [ProtoMember(4, IsRequired = true)] public double DiesTotalHours;

    #endregion

    #region Appended Fields

    /// <summary>The influence radius along the direction of travel of the cell (the along-stream, minor
    /// semi-axis). It is always &lt;= <see cref="Radius"/> (the cross-stream, major semi-axis). Real fronts
    /// are long across the flow and not circular. This value therefore starts a little below
    /// <see cref="Radius"/> and grows more slowly as the cell ages, so the eccentricity increases.</summary>
    [ProtoMember(9, IsRequired = true)] public float RadiusMinor;

    /// <summary>The world-space angle in radians of the major (cross-stream) axis. The simulation stores it and
    /// eases it toward the velocity bearing of the cell (see WindFieldSimulation.Advect). It is not computed
    /// live, so the ellipse rotates smoothly and does not snap when the velocity changes.</summary>
    [ProtoMember(7, IsRequired = true)] public float Orientation;

    /// <summary>The storm likelihood of the cell, in [0,1]. It starts at a random value at spawn and slowly
    /// rises over the lifetime of the cell (see WindFieldSimulation.Advect). When the cold front of the cell
    /// catches another cell and occludes (see WindFieldSimulation.ApplyOcclusion), the value drops hard, and
    /// the storm weakens. It scales the front regime weight of this low in the weather coupling (see
    /// <c>WindField.FrontRegimeBiasAt</c>). A cell from a save before this field existed loads with the
    /// protobuf default 0. WindFieldSimulation.Load changes such a value to 1.0 (full storm likelihood).</summary>
    [ProtoMember(10, IsRequired = true)] public float StormLikelihood;

    /// <summary>The total-hours timestamp until which this low renders as an occluded front symbol and not as
    /// separate warm and cold fronts (see FrontComputer.Compute and WindFieldSimulation.ApplyOcclusion). The
    /// default 0, or a past timestamp, means "not occluded". The value is also a one-shot latch. A non-zero
    /// value means that the cell already occluded once, so it does not occlude again.</summary>
    [ProtoMember(5, IsRequired = true)] public double OccludedUntilTotalHours;

    /// <summary>The air-mass character of this system in [-1, 1], from -1 (cold, polar) to +1 (warm,
    /// tropical). It does not depend on low or high, so a cold low and a warm high can both exist. The spawn
    /// sets it once from the birth latitude, the season and a random jitter
    /// (WindFieldSimulation.ComputeAirMassTemp). It drives the climate temperature shift
    /// (WindField.CellTemperatureAt) and the occlusion kind. It also biases the advection bearing of the cell
    /// toward the pole or the equator.</summary>
    [ProtoMember(1, IsRequired = true)] public float AirMassTemp;

    /// <summary>The radial reach multiplier for the cold (equatorward) front contour of this low. It scales
    /// the base ellipse of <see cref="Radius"/> and <see cref="RadiusMinor"/>. It starts at 1 and grows faster
    /// than <see cref="WarmFrontReach"/>, because real cold fronts move faster
    /// (WindFieldSimulation.ApplyOcclusion). The similarity between the <see cref="AirMassTemp"/> of this cell
    /// and of the cell on that side modulates the growth. When the front reaches another cell on its
    /// equatorward side, it catches that cell, and this low occludes (see
    /// WindFieldSimulation.ApplyOcclusion).</summary>
    [ProtoMember(3, IsRequired = true)] public float ColdFrontReach = 1f;

    /// <summary>The radial reach multiplier for the warm (poleward) front contour of this low. See
    /// <see cref="ColdFrontReach"/>.</summary>
    [ProtoMember(14, IsRequired = true)] public float WarmFrontReach = 1f;

    /// <summary>The occlusion kind of this low. WindFieldSimulation.ApplyOcclusion sets it once, when it first
    /// sets <see cref="OccludedUntilTotalHours"/>. The value is <see cref="OcclusionKindUnset"/>,
    /// <see cref="OcclusionKindCold"/> or <see cref="OcclusionKindWarm"/>. It has a meaning only while
    /// <see cref="OccludedUntilTotalHours"/> is active.</summary>
    [ProtoMember(6, IsRequired = true)] public byte OcclusionKind;

    /// <summary>Not occluded yet, or occluded before this field existed. A save from before the migration uses
    /// the generic occluded symbol.</summary>
    public const byte OcclusionKindUnset = 0;
    /// <summary>The air mass of the catching cold front was colder than or equal to the caught cell. The
    /// occlusion acts like a cold front, as a real cold-type occlusion does.</summary>
    public const byte OcclusionKindCold = 1;
    /// <summary>The catching air was warmer than the caught cell. The occlusion acts like a warm front, as a
    /// real warm-type occlusion does.</summary>
    public const byte OcclusionKindWarm = 2;

    #endregion

    #region Computed

    public bool IsLow => Strength > 0f;

    /// <summary>Returns the center X after <paramref name="elapsed"/> game hours of linear advection from the
    /// anchor.</summary>
    public double XAt(double elapsed) => X + VelX * elapsed;

    /// <summary>Returns the center Z after <paramref name="elapsed"/> game hours of linear advection from the
    /// anchor.</summary>
    public double ZAt(double elapsed) => Z + VelZ * elapsed;

    /// <summary>Returns an independent copy. Every field is a value type, so a shallow copy is a full copy.</summary>
    public PressureCell Clone() => (PressureCell)MemberwiseClone();

    #endregion
}
