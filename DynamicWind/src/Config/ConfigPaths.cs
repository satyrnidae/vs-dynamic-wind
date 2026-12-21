// The files of the mod under ModConfig/.

namespace DynamicWind.Config;

/// <summary>
/// Every file that the mod reads or writes under <c>ModConfig/</c>. The paths are relative to that folder,
/// as <c>LoadModConfig</c>, <c>StoreModConfig</c> and the ConfigLib <c>path</c> argument expect.
///
/// Each file holds one kind of setting:
/// - <see cref="Config"/>: the synced settings (<see cref="DynamicWindConfig"/>). The server copy is the one
///   that counts.
/// - <see cref="ClientConfig"/>: the settings of each player that never go over the network
///   (<see cref="DynamicWindClientConfig"/>).
/// - <see cref="MagicNumbers"/>: the unsupported tuning values, synced and not synced
///   (<see cref="Config.MagicNumbers"/>).
///
/// The mod reads and writes the first two files with or without ConfigLib. If ConfigLib is installed, it
/// registers each class with the same file as its path, so ConfigLib reads and writes the same files.
/// </summary>
public static class ConfigPaths
{
    /// <summary>The folder of the mod under <c>ModConfig/</c>.</summary>
    public const string Folder = "dynamicwind";

    /// <summary>The synced settings.</summary>
    public const string Config = Folder + "/config.json";
    /// <summary>The settings of each player that never go over the network.</summary>
    public const string ClientConfig = Folder + "/client.json";
    /// <summary>The unsupported tuning values.</summary>
    public const string MagicNumbers = Folder + "/magicnumbers.json";

    /// <summary>The file of older versions. It held the synced settings and stale copies of the client
    /// settings.</summary>
    public const string LegacyConfig = "dynamicwind.json";
    /// <summary>The ConfigLib file of older versions. It held the real client settings and copies of the
    /// synced settings.</summary>
    public const string LegacyConfigLib = "dynamicwind-configlib.json";
}
