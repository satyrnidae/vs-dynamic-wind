// Network packets of the mod: wind field state, config update request, terrain and climate grids, magic numbers.

using DynamicWind.Config;
using DynamicWind.PressureSystem;
using DynamicWind.WindSystem;
using ProtoBuf;

namespace DynamicWind.Network;

/// <summary>
/// Server-to-client broadcast of the authoritative wind field. It holds the pressure cell list, the seasonal
/// bias, the cloud drift and the server calendar time at send. The base jetstream parameters come from
/// <see cref="MagicNumbersPacket"/>. Each client builds its local
/// <see cref="WindField"/> again from this packet and extrapolates cell positions with its own clock.
/// </summary>
[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class WindFieldState
{
    public PressureCell[] Cells = System.Array.Empty<PressureCell>();
    /// <summary>The seasonal N/S jetstream bias factor in [-1, 1] (see <see
    /// cref="WindField.SeasonalBiasZ"/>).</summary>
    public double SeasonalBiasZ;
    /// <summary>
    /// The accumulated cloud texture drift in blocks at <see cref="TotalHoursAnchor"/>, and its current rate
    /// in blocks per game hour. The client extrapolates the drift between snapshots, as it does for cell
    /// positions (see <see cref="WindField.CloudDriftAt"/>). The server must accumulate and sync the drift.
    /// The client cannot derive it, because the drift is a time integral of the base flow. The seasonal
    /// tilt of the flow changes over the year. An instantaneous bearing times the total elapsed time would
    /// therefore shear the pattern each time the tilt changes.
    /// A snapshot from before this feature has no drift fields. Protobuf then leaves them at 0, which means
    /// no drift and is safe.
    /// </summary>
    public double DriftX;
    public double DriftZ;
    public double DriftVelX;
    public double DriftVelZ;
    /// <summary>The server <c>Calendar.TotalHours</c> at the time the server sent this snapshot.</summary>
    public double TotalHoursAnchor;
}

/// <summary>
/// Client-to-server request to change the live config, for example from the ConfigLib GUI. The server
/// checks the privilege of the sender before it applies the change. For a request with no privilege, the
/// server sends the current config back to that client at once, which reverts the local edit.
/// </summary>
[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class ConfigUpdateRequestPacket
{
    public DynamicWindConfig Config = new();
}

/// <summary>
/// Server-to-client terrain height window (see <c>TerrainHeightGrid</c>) for orographic wind where the
/// client has no loaded chunks. <see cref="Packed"/> is the deflated, delta-coded short grid.
/// </summary>
[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class TerrainGridPacket
{
    public int OriginTileX;
    public int OriginTileZ;
    public int Width;
    public int Height;
    public byte[] Packed = System.Array.Empty<byte>();
}

/// <summary>
/// Server-to-client worldgen climate window (see <c>ClimateGrid</c>) for rain and snow in map regions that the
/// client did not load.
/// </summary>
[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class ClimateGridPacket
{
    public int OriginTileX;
    public int OriginTileZ;
    public int Width;
    public int Height;
    public byte[] Packed = System.Array.Empty<byte>();
}

/// <summary>
/// Server-to-client copy of the shared magic numbers (see <see cref="MagicNumbers.SharedSection"/>). The
/// server sends it to each player on join, before the config and the first <see cref="WindFieldState"/>.
/// The client validates it and replaces its own shared section. The server and client sections never go
/// over the network.
/// </summary>
[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class MagicNumbersPacket
{
    public MagicNumbers.SharedSection Shared = new();
}
