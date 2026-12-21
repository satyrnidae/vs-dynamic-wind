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

    /// <param name="requestServerApply">Called when the user edits a setting. It must send the config to the
    /// server.</param>
    /// <param name="applyLocal">Called to apply the config object to the local state, once at start and on
    /// each ConfigLib server sync.</param>
    public static void TryRegister(ICoreAPI api, DynamicWindConfig config, Action requestServerApply, Action applyLocal, ILogger logger)
    {
        ConfigLibModSystem configLib = api.ModLoader.GetModSystem<ConfigLibModSystem>();
        if (configLib == null) return;

        string domain = DynamicWindModCommon.Domain;

        // This name must differ from DynamicWindModCommon.ConfigFileName. ConfigLib resolves its own `path`
        // to the same ModConfig/<file> location that LoadModConfig and StoreModConfig of this mod use. In
        // singleplayer, the server round trip (see DynamicWindModServer.OnConfigUpdateRequest) writes that
        // file on every settings change. It writes the values in memory for the client-only properties
        // (ProtoIgnore, never sent). That write replaces the values that ConfigLib just wrote for those
        // properties, and the next read of the file reverts them.
        configLib.RegisterCustomManagedConfig(
            domain,
            config,
            path: "dynamicwind-configlib.json",
            onSyncedFromServer: applyLocal,
            onSettingChanged: _ => requestServerApply());

        // ConfigLib writes the parsed file values into the object only on later edits, not at registration.
        // The code therefore reads them once now and applies them locally.
        configLib.GetConfig(domain)?.AssignSettingsValues(config);
        applyLocal();

        logger.Notification("[dynamicwind] ConfigLib integration enabled.");
    }
}
