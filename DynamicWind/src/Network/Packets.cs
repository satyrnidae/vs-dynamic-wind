// Network packets of the mod: wind field state, config update request and terrain height grid.

using DynamicWind.Config;
using DynamicWind.PressureSystem;
using DynamicWind.WindSystem;
using ProtoBuf;

namespace DynamicWind.Network;

/// <summary>
/// Server-to-client broadcast of the authoritative wind field: the pressure-cell list plus the base
/// field parameters and the server calendar-time anchor at send. Clients rebuild their local
/// <see cref="WindField"/> from this and interpolate cell positions against their own clock.
/// </summary>
[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class WindFieldState
{
    public PressureCell[] Cells = System.Array.Empty<PressureCell>();
    public double BaseStrength;
    public double MeanderAmplitude;
    public double CyclonicInflowAngle;
    /// <summary>Seasonal N/S jetstream bias factor in [-1, 1] (see <see cref="WindField.SeasonalBiasZ"/>).</summary>
    public double SeasonalBiasZ;
    /// <summary>
    /// Accumulated cloud-texture drift (blocks) at <see cref="TotalHoursAnchor"/>, and the rate it is
    /// currently accumulating at (blocks/game-hour) so the client can extrapolate between snapshots the
    /// same way it extrapolates cell positions - see <see cref="WindField.CloudDriftAt"/>. This has to be
    /// SERVER-ACCUMULATED and synced rather than derived client-side: it is a time integral of the base
    /// flow, and the flow's own seasonal tilt varies over the year, so multiplying an instantaneous
    /// bearing by total elapsed time would shear the whole pattern every time that tilt moved.
    /// Absent on a pre-drift snapshot - protobuf leaves these 0, i.e. no drift. Safe.
    /// </summary>
    public double DriftX;
    public double DriftZ;
    public double DriftVelX;
    public double DriftVelZ;
    /// <summary>Server <c>Calendar.TotalHours</c> when this snapshot was sent.</summary>
    public double TotalHoursAnchor;
}

/// <summary>
/// Client-to-server request to change the live config (e.g. from the ConfigLib GUI). The server
/// validates the sender's privilege before applying. For a non-privileged request, the server sends the
/// current config back to that client at once, which reverts its local edit.
/// </summary>
[ProtoContract(ImplicitFields = ImplicitFields.AllPublic)]
public class ConfigUpdateRequestPacket
{
    public DynamicWindConfig Config = new();
}

/// <summary>
/// Server-to-client terrain-height window (see <c>TerrainHeightGrid</c>) for orographic wind where the
/// client has no chunks loaded. <see cref="Packed"/> is the deflated delta-coded short grid.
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
