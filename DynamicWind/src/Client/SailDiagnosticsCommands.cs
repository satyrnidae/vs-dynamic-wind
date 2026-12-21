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

/// <summary>Client-side sail trim diagnostics (<c>.dwind sail</c>, <c>.dwind sailgraph</c>). Trim input
/// itself is <c>SailboatWind.HandleCtrlTrim</c> (Ctrl+A/D repurposing the tiller's own turn keys) - not
/// handled here.</summary>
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
        // Client-side command tree, bundled under the same "dwind" root as the server's `/dwind` (see
        // DynamicWindCommands) but invoked with "." since these are client-only (no round trip) - the
        // client and server chat command registries are entirely separate, so the shared root name is
        // just for parity, not a literal shared namespace.
        capi.ChatCommands.Create("dwind")
            .WithDescription(Lang.Get("dynamicwind:command-description"))
            // Client-side twin of `/dwind sail`. The server command can only see the server's copy of the
            // state; rendering happens here, so a sail that reports a moving angle yet visibly does not
            // budge can only be diagnosed from this side. Invoked as ".dwind sail".
            .BeginSubCommand("sail")
                .WithDescription(Lang.Get("dynamicwind:command-sail-description"))
                .HandleWith(_ => ClientDiagnostics())
            .EndSubCommand()
            // Live Cairo-drawn plot of the trim curve - see GuiDialogSailGraph. Built lazily on first
            // toggle (not in the constructor) since most players will never open it.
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
        DynamicWindConfig? cfg = DynamicWindRuntime.ClientConfig;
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
