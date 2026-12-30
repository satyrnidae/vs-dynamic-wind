// Maple leaf block that drops a samara (maple seed) for the wind to carry.

using System;
using System.Collections.Generic;
using DynamicWind.Config;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind.Blocks;

/// <summary>
/// Maple branchy leaf block that drops a samara (maple seed) on the wind. It subclasses the vanilla
/// <see cref="BlockLeaves"/>. A <c>classByType</c> patch assigns it only to the maple and crimson king
/// maple variants. A subclass is necessary, because the engine sends the random leaf tick directly to
/// <see cref="Block.ShouldReceiveServerGameTicks"/> and <see cref="Block.OnServerGameTick"/>. The engine
/// does not forward these calls to block behaviors, so a behavior cannot receive them. This class keeps
/// the vanilla decay tick and adds a very rare seed drop that depends on wind and season.
///
/// Rules:
///  - The local wind speed at the leaf must be more than <c>MinWindSpeed</c>.
///  - The date must be in season. A regular maple (sugar or Norway) drops from late summer to the end of
///    October. A crimson king maple also drops in late spring (mid-May to early June).
///  - The windows use the hemisphere-aware <see cref="IGameCalendar.GetSeasonRel"/> (0..1). A tree in the
///    southern hemisphere therefore drops in its own local autumn and spring.
///  - The chance per tick is very low. Each position also has a cooldown.
/// </summary>
public class BlockMapleLeaves : BlockLeaves
{
    private static MagicNumbers.MapleLeavesGroup MapleLeavesTuning => MagicNumbers.Current.Server.MapleLeaves;

    // Marker that the random tick passes, so that OnServerGameTick can tell the seed drop check from decay.
    // It is a boxed string, as in the "melt" marker convention of vanilla BlockLeaves, and not a bare
    // reference object. The check is then a clear value comparison, and it stays valid after the tick
    // moves from the worker thread to the main thread.
    private const string MapleDropMarker = "mapledrop";

    // Drop cooldown per position (server, main thread only). The key is (x, y, z). The value is the game hour of the
    // last drop.
    private static readonly Dictionary<(int, int, int), double> LAST_DROP_HOUR = new();

    private bool isMapleLeaf;
    private bool isCrimson;
    private AssetLocation? seedCode;

    // The name "api" hides the base field. It stays, because it matches the parameter of the base method.
    // ReSharper disable once ParameterHidesMember
    public override void OnLoaded(ICoreAPI api)
    {
        base.OnLoaded(api);
        string wood = LastCodePart();  // The code is leavesbranchy-<type>-<wood>.
        string type = LastCodePart(1);
        isCrimson = wood == "crimsonkingmaple";
        isMapleLeaf = (wood == "maple" || isCrimson) && type.StartsWith("grown");
        if (isMapleLeaf) seedCode = new AssetLocation(Code.Domain, "treeseed-" + wood);
    }

    public override bool ShouldReceiveServerGameTicks(IWorldAccessor world, BlockPos pos, Random offThreadRandom, out object extra)
    {
        // Keep the vanilla decay tick. On a rare independent roll, also schedule a wind drop check on the
        // main thread. This method runs on a worker thread, so only the random roll happens here.
        bool baseWants = base.ShouldReceiveServerGameTicks(world, pos, offThreadRandom, out extra);
        if (isMapleLeaf && offThreadRandom.NextDouble() < MapleLeavesTuning.DropChancePerTick)
        {
            extra = MapleDropMarker;
            return true;
        }
        return baseWants;
    }

    public override void OnServerGameTick(IWorldAccessor world, BlockPos pos, object? extra = null)
    {
        if (extra is MapleDropMarker)
        {
            TryWindDrop(world, pos);
            return;
        }
        base.OnServerGameTick(world, pos, extra);
    }

    private void TryWindDrop(IWorldAccessor world, BlockPos pos)
    {
        if (seedCode == null) return;

        // Check that the date is in season for this maple type.
        float seasonRel = world.Calendar.GetSeasonRel(pos);
        if (!InSeason(seasonRel)) return;

        // The local wind must be stronger than <c>MinWindSpeed</c>. On the server, this query goes through the
        // directional wind hook, so it gives the real field magnitude at the leaf.
        if (world.BlockAccessor.GetWindSpeedAt(pos).Length() < MapleLeavesTuning.MinWindSpeed) return;

        // Each leaf waits for the cooldown between drops.
        double now = world.Calendar.TotalHours;
        var key = (pos.X, pos.Y, pos.Z);
        // The table is static and survives a world change. A time later than now is from another world.
        if (LAST_DROP_HOUR.TryGetValue(key, out double last) && now >= last
            && now - last < MapleLeavesTuning.CooldownHours) return;
        LAST_DROP_HOUR[key] = now;
        PruneCooldowns(now);

        Item? seed = world.GetItem(seedCode);
        if (seed == null) return;
        // Spawn the seed just below the leaf. Vanilla EntityItem then moves the low-density samara on the wind.
        world.SpawnItemEntity(new ItemStack(seed), pos.ToVec3d().Add(0.5, 0.0, 0.5));
    }

    private bool InSeason(float s)
    {
        if (isCrimson)
            return (s >= MapleLeavesTuning.CrimsonSpringStart && s <= MapleLeavesTuning.CrimsonSpringEnd)
                || (s >= MapleLeavesTuning.CrimsonFallStart && s <= MapleLeavesTuning.CrimsonFallEnd);
        return s >= MapleLeavesTuning.MapleStart && s <= MapleLeavesTuning.MapleEnd;
    }

    /// <summary>Removes expired cooldown entries when the table grows, so the table has a size limit.</summary>
    private static void PruneCooldowns(double now)
    {
        if (LAST_DROP_HOUR.Count < 4096) return;
        var stale = new List<(int, int, int)>();
        foreach (KeyValuePair<(int, int, int), double> kv in LAST_DROP_HOUR)
            if (now < kv.Value || now - kv.Value >= MapleLeavesTuning.CooldownHours) stale.Add(kv.Key);
        foreach ((int, int, int) k in stale) LAST_DROP_HOUR.Remove(k);
    }
}
