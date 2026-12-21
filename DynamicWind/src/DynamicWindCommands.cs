// Server chat commands for debugging: /dwind debug, /dwind cells and /dwind sail.

using System;
using System.Linq;
using System.Text;
using DynamicWind.Config;
using DynamicWind.Entities;
using DynamicWind.PressureSystem;
using DynamicWind.WindSystem;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace DynamicWind;

/// <summary>Server debug/inspection commands: <c>/dwind debug</c>, <c>/dwind cells</c>, <c>/dwind sail</c>.
/// Client-side counterparts (<c>.dwind sail</c>, <c>.dwind sailgraph</c>) live in
/// <c>Client/SailDiagnosticsCommands</c> - separate command trees since server (<c>/</c>) and client (<c>.</c>) chat
/// commands are registered on different APIs, but bundled under the same <c>dwind</c> root name for parity.</summary>
internal static class DynamicWindCommands
{
    #region Registration

    public static void Register(ICoreServerAPI api, WindField field, DynamicWindConfig config)
    {
        api.ChatCommands.Create("dwind")
            .WithDescription(Lang.Get("dynamicwind:command-description"))
            .RequiresPrivilege(Privilege.chat)
            .BeginSubCommand("debug")
                .WithDescription(Lang.Get("dynamicwind:command-debug-description"))
                .HandleWith(args => Debug(args, api, field, config))
            .EndSubCommand()
            .BeginSubCommand("cells")
                .WithDescription(Lang.Get("dynamicwind:command-cells-description"))
                .HandleWith(args => Cells(args, api, field))
            .EndSubCommand()
            .BeginSubCommand("sail")
                .WithDescription(Lang.Get("dynamicwind:command-sail-description"))
                .HandleWith(args => Sail(args, api, config))
            .EndSubCommand();
    }

    #endregion

    #region Debug Command

    private static TextCommandResult Debug(TextCommandCallingArgs args, ICoreServerAPI api, WindField field, DynamicWindConfig config)
    {
        Entity? e = args.Caller.Entity;
        if (e == null) return TextCommandResult.Error(Lang.Get("dynamicwind:command-error-not-player"));

        double th = api.World.Calendar.TotalHours;
        Vec2d w = field.WindAt(e.Pos.X, e.Pos.Z, th);
        double mag = w.Length();
        double bearing = Math.Atan2(w.Y, w.X) * GameMath.RAD2DEG; // 0 = East(+X), 90 = South(+Z)
        double pressure = field.PressureAt(e.Pos.X, e.Pos.Y, e.Pos.Z, th);

        var sb = new StringBuilder();
        sb.AppendLine(Lang.Get("dynamicwind:command-debug-bearing", $"{bearing:0.0}"));
        sb.AppendLine(Lang.Get("dynamicwind:command-debug-strength", $"{mag:0.000}"));
        string pressureDesc = Lang.Get(pressure > 0 ? "dynamicwind:command-pressure-low" : pressure < 0 ? "dynamicwind:command-pressure-high" : "dynamicwind:command-pressure-neutral");
        sb.AppendLine(Lang.Get("dynamicwind:command-debug-pressure", $"{pressure:0.000}", pressureDesc));
        string biasDesc = Lang.Get(field.SeasonalBiasZ < -0.05 ? "dynamicwind:command-bias-sw" : field.SeasonalBiasZ > 0.05 ? "dynamicwind:command-bias-nw" : "dynamicwind:command-bias-w");
        sb.AppendLine(Lang.Get("dynamicwind:command-debug-bias", $"{field.SeasonalBiasZ:0.00}", biasDesc));
        double humidity = field.HumidityAt(e.Pos.X, e.Pos.Z, th);
        sb.AppendLine(Lang.Get("dynamicwind:command-debug-humidity", $"{humidity * 100:0}"));
        lock (field.CellsLock) { sb.Append(Lang.Get("dynamicwind:command-debug-active-cells", field.Cells.Count)); }
        return TextCommandResult.Success(sb.ToString());
    }

    #endregion

    #region Sail Command

    /// <summary>
    /// Reports the whole sail-trim chain for the boat the caller is sitting on, so a broken control traces
    /// to a specific link rather than a guess: is the behavior attached (entity patch applied), is the
    /// baked <c>rotatesail</c> swing animation active (shape patch applied), and is the angle actually
    /// moving when a key is held. Server-side state only - the client runs its own copy for rendering.
    /// </summary>
    private static TextCommandResult Sail(TextCommandCallingArgs args, ICoreServerAPI api, DynamicWindConfig config)
    {
        Entity? caller = args.Caller.Entity;
        if (caller is not EntityPlayer player) return TextCommandResult.Error(Lang.Get("dynamicwind:command-error-not-player"));

        var sb = new StringBuilder();
        sb.AppendLine(Lang.Get("dynamicwind:command-sail-config", config.SailboatEnabled, config.SailboatSailAngleEnabled));

        IMountableSeat? seat = player.MountedOn;
        if (seat == null)
        {
            sb.AppendLine(Lang.Get("dynamicwind:command-sail-not-mounted"));
            return TextCommandResult.Success(sb.ToString().TrimEnd());
        }

        Entity? boat = seat.Entity;
        sb.AppendLine(Lang.Get("dynamicwind:command-sail-mounted", boat?.Code, boat?.EntityId, seat.Config?.Controllable == true));
        if (boat == null) return TextCommandResult.Success(sb.ToString().TrimEnd());

        var trim = boat.GetBehavior<EntityBehaviorSailTrim>();
        if (trim == null)
        {
            sb.AppendLine(Lang.Get("dynamicwind:command-sail-behavior-missing"));
            return TextCommandResult.Success(sb.ToString().TrimEnd());
        }

        sb.AppendLine(Lang.Get("dynamicwind:command-sail-behavior-state", boat.WatchedAttributes.GetInt("sailPosition"),
            trim.TargetAngleDeg.ToString("0.0"), trim.CurrentAngleDeg.ToString("0.0"), trim.TrimIntent.ToString("+0;-0;0")));
        sb.AppendLine(Lang.Get(trim.SwingAnimationActive
            ? "dynamicwind:command-sail-swing-active"
            : "dynamicwind:command-sail-swing-inactive", EntityBehaviorSailTrim.SwingAnimCode));

        var boxes = boat.GetBehavior<EntityBehaviorSelectionBoxes>();
        string codes = boxes?.selectionBoxes == null
            ? ""
            : string.Join(", ", boxes.selectionBoxes
                .Select(b => b.AttachPoint?.Code ?? "?")
                .Where(c => c.StartsWith("Sheet", StringComparison.Ordinal)));
        sb.AppendLine(Lang.Get("dynamicwind:command-sail-sheet-boxes",
            codes.Length == 0 ? Lang.Get("dynamicwind:command-sail-none") : codes));
        return TextCommandResult.Success(sb.ToString().TrimEnd());
    }

    #endregion

    #region Cells Command

    private static TextCommandResult Cells(TextCommandCallingArgs args, ICoreServerAPI api, WindField field)
    {
        double th = api.World.Calendar.TotalHours;
        var sb = new StringBuilder();
        lock (field.CellsLock)
        {
            if (field.Cells.Count == 0) return TextCommandResult.Success(Lang.Get("dynamicwind:command-cells-none"));
            double elapsed = th - field.AnchorHours;
            sb.AppendLine(Lang.Get("dynamicwind:command-cells-header", field.Cells.Count));
            foreach (PressureCell c in field.Cells)
            {
                double cx = c.XAt(elapsed);
                double cz = c.ZAt(elapsed);
                string typeDesc = Lang.Get(c.IsLow ? "dynamicwind:command-cell-low" : "dynamicwind:command-cell-high");
                sb.AppendLine(Lang.Get("dynamicwind:command-cells-row", typeDesc, $"{c.Strength:0.00}", $"{c.Radius:0}", $"{c.RadiusMinor:0}", $"{cx:0}", $"{cz:0}", $"{Math.Max(0, c.DiesTotalHours - th):0.0}", $"{c.AirMassTemp:+0.00;-0.00}"));
            }
        }
        return TextCommandResult.Success(sb.ToString().TrimEnd());
    }

    #endregion
}
