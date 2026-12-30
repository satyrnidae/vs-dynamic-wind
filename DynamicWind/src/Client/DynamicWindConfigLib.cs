// Optional ConfigLib integration. All code that touches ConfigLib types is in this file.

using System;
using ConfigLib;
using DynamicWind.Config;
using Vintagestory.API.Common;

namespace DynamicWind.Client;

/// <summary>
/// Optional integration with the <c>configlib</c> mod. This class is the only code that uses ConfigLib
/// types. The CLR resolves the type references of a method when it first compiles that method. The mod
/// calls <see cref="TryRegister"/> only if ConfigLib is present (the <c>IsModEnabled</c> check in
/// <see cref="DynamicWindModClient"/>). A missing <c>configlib.dll</c> therefore cannot cause a type-load
/// failure. The dependency is optional and has no modinfo entry.
///
/// The config is server-authoritative, so a GUI edit does not apply locally. The GUI sends a privileged
/// request to the server. The server validates the request, applies it and broadcasts the result. The
/// normal config sync path of the client receives it. In singleplayer, the host is privileged, so the
/// round trip completes at once.
/// </summary>
internal static class DynamicWindConfigLib
{
    public const string ConfigLibModId = "configlib";

    /// <summary>The ConfigLib domain of <see cref="DynamicWindClientConfig"/>. ConfigLib keeps one config
    /// object for each domain, so the client settings need a domain of their own. The GUI shows it as a
    /// second entry. Its lang keys use this domain as an explicit prefix in <c>dynamicwind/lang/en.json</c>,
    /// and <c>game:dynamicwind-client</c> holds its display name.</summary>
    public const string ClientDomain = "dynamicwind-client";

    /// <summary>Registers the synced and the client config with ConfigLib.</summary>
    /// <param name="api">The API of this side.</param>
    /// <param name="config">The synced config object.</param>
    /// <param name="clientConfig">The config object of the local player.</param>
    /// <param name="requestServerApply">Called when the user edits a synced setting.
    /// It sends the config to the server.</param>
    /// <param name="applyLocal">Called to apply the synced config object to the local state.
    /// It runs once at start and on each ConfigLib server sync.</param>
    /// <param name="logger">The logger of the mod.</param>
    public static void TryRegister(ICoreAPI api, DynamicWindConfig config, DynamicWindClientConfig clientConfig,
        Action requestServerApply, Action applyLocal, ILogger logger)
    {
        ConfigLibModSystem configLib = api.ModLoader.GetModSystem<ConfigLibModSystem>();
        if (configLib == null) return;

        // Each registration uses the real file of its class as its path, so ConfigLib and the mod read and
        // write the same two files. Neither file holds settings of the other class. A server write of the
        // synced file therefore cannot replace client values, which was the reason for the separate
        // ConfigLib file of older versions. ConfigLib reloads a file when it changes on disk. It raises a change
        // event only for a value that differs. A write by the mod therefore does not start a save loop.
        //
        // A multiplayer client saves only "clientside" settings, so it never writes server values into its own
        // config.json.
        string domain = DynamicWindModCommon.Domain;
        configLib.RegisterCustomManagedConfig(
            domain,
            config,
            path: ConfigPaths.Config,
            onSyncedFromServer: applyLocal,
            onSettingChanged: _ => requestServerApply());

        // ConfigLib applies each edit to the object itself (AssignSettingValue) and writes client.json. The
        // readers of these settings read them live, so no callback is necessary.
        configLib.RegisterCustomManagedConfig(
            ClientDomain,
            clientConfig,
            path: ConfigPaths.ClientConfig);

        // ConfigLib writes the parsed file values into the object only on later edits, not at registration.
        // The code therefore reads them once now and applies them locally.
        configLib.GetConfig(domain)?.AssignSettingsValues(config);
        configLib.GetConfig(ClientDomain)?.AssignSettingsValues(clientConfig);
        applyLocal();

        logger.Notification("[dynamicwind] ConfigLib integration enabled.");
    }
}
