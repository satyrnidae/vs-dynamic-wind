// Settings of each player that never go over the network.

using System.ComponentModel;

namespace DynamicWind.Config;

/// <summary>
/// The settings of each player. The client reads them from <see cref="ConfigPaths.ClientConfig"/>. The
/// server never sees them, and they never go over the network. Each player therefore keeps their own
/// values, also in multiplayer.
///
/// If ConfigLib is installed, the client registers this class as its own ConfigLib config
/// (<c>DynamicWindConfigLib.ClientDomain</c>). <c>[Category("clientside")]</c> tells ConfigLib that a
/// multiplayer client may change and save each value with no <c>controlserver</c> privilege.
/// </summary>
public class DynamicWindClientConfig
{
    [Category("clientside")]
    [Description("description-HumidityHudClockLineEnabled")]
    public bool HumidityHudClockLineEnabled { get; set; } = true;

    [Category("clientside")]
    [Description("description-CloudsFollowWind")]
    public bool CloudsFollowWind { get; set; } = true;

    [Category("clientside")]
    [Description("description-DopplerRadarMapLayerVisibleByDefault")]
    public bool DopplerRadarMapLayerVisibleByDefault { get; set; } = false;

    [Category("clientside")]
    [Description("description-FrontMapLayerVisibleByDefault")]
    public bool FrontMapLayerVisibleByDefault { get; set; } = false;

    [Category("clientside")]
    [Description("description-WindDirectionMapLayerVisibleByDefault")]
    public bool WindDirectionMapLayerVisibleByDefault { get; set; } = false;
}
