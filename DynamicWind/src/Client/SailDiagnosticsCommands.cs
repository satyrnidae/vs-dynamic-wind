// Client chat commands for sail diagnostics: .dwind sail and .dwind sailgraph.

using System.Text;
using DynamicWind.Client.Gui;
using DynamicWind.Config;
using DynamicWind.Entities;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;

namespace DynamicWind.Client;

/// <summary>Client-side sail trim diagnostics (<c>.dwind sail</c>, <c>.dwind sailgraph</c>). This class
/// does not handle trim input. <c>SailboatWind.HandleCtrlTrim</c> handles it, with Ctrl+A/D on the turn
/// keys of the tiller.</summary>
internal sealed class SailDiagnosticsCommands
{
    private readonly ICoreClientAPI capi;
    private GuiDialogSailGraph? sailGraph;

    public SailDiagnosticsCommands(ICoreClientAPI capi)
    {
        this.capi = capi;
    }

    public void Register()
    {
        // Client-side command tree. It uses the same "dwind" root as the server command `/dwind` (see
        // DynamicWindCommands). The player starts it with ".", because it runs on the client only, with no
        // round trip. The client and the server have separate chat command registries. The shared root
        // name is only for consistency and is not a shared namespace.
        capi.ChatCommands.Create("dwind")
            .WithDescription(Lang.Get("dynamicwind:command-description"))
            // Client-side twin of `/dwind sail`, started as ".dwind sail". The server command sees only the
            // server copy of the state. Rendering happens on the client, so only this side can diagnose a sail
            // that reports a moving angle but does not move on screen.
            .BeginSubCommand("sail")
                .WithDescription(Lang.Get("dynamicwind:command-sail-description"))
                .HandleWith(_ => ClientDiagnostics())
            .EndSubCommand()
            // Live Cairo plot of the trim curve (see GuiDialogSailGraph). The command builds the dialog at the
            // first toggle and not in the constructor, because most players never open it.
            .BeginSubCommand("sailgraph")
                .WithDescription(Lang.Get("dynamicwind:command-sailgraph-description"))
                .HandleWith(_ =>
                {
                    sailGraph ??= new GuiDialogSailGraph(capi);
                    sailGraph.Toggle();
                    return TextCommandResult.Success();
                })
            .EndSubCommand();
    }

    private TextCommandResult ClientDiagnostics()
    {
        var sb = new StringBuilder();
        DynamicWindConfig? cfg = DynamicWindRuntime.ClientSyncedConfig;
        sb.AppendLine(cfg == null
            ? Lang.Get("dynamicwind:command-sail-client-config-missing")
            : Lang.Get("dynamicwind:command-sail-client-config", cfg.SailboatEnabled, cfg.SailboatSailAngleEnabled));

        Entity? boat = (capi.World?.Player?.Entity?.MountedOn as IMountableSeat)?.Entity;
        var trim = boat?.GetBehavior<EntityBehaviorSailTrim>();
        if (trim == null)
        {
            sb.Append(Lang.Get("dynamicwind:command-sail-client-behavior-missing"));
            return TextCommandResult.Success(sb.ToString());
        }

        sb.AppendLine(Lang.Get("dynamicwind:command-sail-client-behavior-state", boat!.WatchedAttributes.GetInt("sailPosition"),
            trim.TargetAngleDeg.ToString("0.0"), trim.CurrentAngleDeg.ToString("0.0")));
        sb.Append(Lang.Get("dynamicwind:command-sail-client-swing", EntityBehaviorSailTrim.SwingAnimCode, trim.SwingAnimationActive));
        return TextCommandResult.Success(sb.ToString());
    }
}
