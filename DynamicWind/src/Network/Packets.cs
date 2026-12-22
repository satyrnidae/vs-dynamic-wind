// Network packets of the mod. They carry the wind field state, config update requests, terrain and climate grids, and
// magic numbers.

using DynamicWind.Config;
using DynamicWind.PressureSystem;
using DynamicWind.WindSystem;
using DynamicWind.TerrainSystem;
using ProtoBuf;

namespace DynamicWind.Network;

/// <summary>
/// Server-to-client broadcast of the authoritative wind field. It holds the pressure cell list, the seasonal
/// bias, the cloud drift and the server calendar time at send. The base jetstream parameters come from
/// <see cref="MagicNumbersPacket"/>. Each client builds its local
/// <see cref="WindField"/> again from this packet and extrapolates cell positions with its own clock.
/// </summary>
[ProtoContract]
public class WindFieldState
{
    // The server saves this class. Each tag number in this file is permanent. Give a new field the next unused
    // number.
    [ProtoMember(1, IsRequired = true)] public PressureCell[] Cells = [];
    /// <summary>The seasonal N/S jetstream bias factor in [-1, 1] (see <see
    /// cref="WindField.SeasonalBiasZ"/>).</summary>
    [ProtoMember(6, IsRequired = true)] public double SeasonalBiasZ;
    /// <summary>
    /// The accumulated cloud texture drift in blocks at <see cref="TotalHoursAnchor"/>, and its current rate
    /// in blocks per game hour. The client extrapolates the drift between snapshots, as it does for cell
    /// positions (see <see cref="WindField.CloudDriftAt"/>). The server must accumulate and sync the drift.
    /// The client cannot derive it, because the drift is a time integral of the base flow. The seasonal
    /// tilt of the flow changes over the year. An instantaneous bearing times the total elapsed time would
    /// therefore shear the pattern each time the tilt changes.
    ///
    /// A snapshot from before this feature has no drift fields. Protobuf then leaves them at 0, which means no drift
    /// and is safe.
    /// </summary>
    [ProtoMember(4, IsRequired = true)] public double DriftX;
    [ProtoMember(5, IsRequired = true)] public double DriftZ;
    [ProtoMember(2, IsRequired = true)] public double DriftVelX;
    [ProtoMember(3, IsRequired = true)] public double DriftVelZ;
    /// <summary>The server <c>Calendar.TotalHours</c> at the time the server sent this snapshot.</summary>
    [ProtoMember(7, IsRequired = true)] public double TotalHoursAnchor;
}

/// <summary>
/// Client-to-server request to change the live config, for example from the ConfigLib GUI. The server
/// checks the privilege of the sender before it applies the change. For a request with no privilege, the
/// server sends the current config back to that client at once, which reverts the local edit.
/// </summary>
[ProtoContract]
public class ConfigUpdateRequestPacket
{
    [ProtoMember(1, IsRequired = true)] public DynamicWindConfig Config = new();
}

/// <summary>
/// Server-to-client terrain height window (see <c>TerrainHeightGrid</c>) for orographic wind where the
/// client has no loaded chunks. <see cref="Packed"/> is the deflated, delta-coded short grid.
/// </summary>
[ProtoContract]
public class TerrainGridPacket : IGridPacket
{
    [ProtoMember(2, IsRequired = true)] public int OriginTileX { get; set; }
    [ProtoMember(3, IsRequired = true)] public int OriginTileZ { get; set; }
    [ProtoMember(5, IsRequired = true)] public int Width { get; set; }
    [ProtoMember(1, IsRequired = true)] public int Height { get; set; }
    [ProtoMember(4, IsRequired = true, OverwriteList = true)]
    public byte[] Packed { get; set; } = [];
}

/// <summary>
/// Server-to-client worldgen climate window (see <c>ClimateGrid</c>) for rain and snow in map regions that the
/// client did not load.
/// </summary>
[ProtoContract]
public class ClimateGridPacket : IGridPacket
{
    [ProtoMember(2, IsRequired = true)] public int OriginTileX { get; set; }
    [ProtoMember(3, IsRequired = true)] public int OriginTileZ { get; set; }
    [ProtoMember(5, IsRequired = true)] public int Width { get; set; }
    [ProtoMember(1, IsRequired = true)] public int Height { get; set; }
    [ProtoMember(4, IsRequired = true, OverwriteList = true)]
    public byte[] Packed { get; set; } = [];
}

/// <summary>
/// Server-to-client copy of the shared magic numbers (see <see cref="MagicNumbers.SharedSection"/>). The
/// server sends it to each player on join, before the config and the first <see cref="WindFieldState"/>.
/// The client validates it and replaces its own shared section. The server and client sections never go
/// over the network.
/// </summary>
[ProtoContract]
public class MagicNumbersPacket
{
    [ProtoMember(1, IsRequired = true)] public MagicNumbers.SharedSection Shared = new();
}
