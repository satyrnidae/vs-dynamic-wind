// Weathervane and rotorvane block. Placement needs solid support below. The block drops when it loses that support.

using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace DynamicWind.Blocks;

/// <summary>
/// Weathervane block. A weathervane needs a support. The player can place it only if the block below has a solid top
/// surface. The surface must cover the central 2x2 voxels of the face.
///
/// The supporting block does the check through <see cref="Block.CanAttachBlockAt"/>, with an attachment area that
/// covers those center voxels. Vanilla floor decorations, for example oil lamps and lanterns, use the same check. The
/// check is therefore exact to the voxel for chiseled and partial blocks. A normal full block uses its
/// <c>SideSolid[UP]</c> flag.
/// </summary>
public class BlockWeathervane : Block
{
    // The central 2x2 voxels of the 16x16 top face (voxels 7 and 8 on each axis), in the top layer.
    // The coordinates are in voxels, and the game reads both bounds as inclusive (see
    // BlockEntityMicroBlock.CanAttachBlockAt).
    private static readonly Cuboidi CENTER_TOP_AREA = new(7, 15, 7, 8, 16, 8);

    public override bool CanPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ref string failureCode)
    {
        if (!base.CanPlaceBlock(world, byPlayer, blockSel, ref failureCode)) return false;

        if (!HasSupport(world.BlockAccessor, blockSel.Position))
        {
            failureCode = "requiresolidground";
            return false;
        }

        return true;
    }

    /// <summary>
    /// If the supporting block below changes and no longer has the central 2x2 solid top, the weathervane
    /// breaks and drops as an item. This occurs, for example, if a player removes the block or chisels away
    /// its top voxels. Torches and lanterns drop themselves in the same way
    /// (<c>BlockGroundAndSideAttachable.OnNeighbourBlockChange</c>).
    /// </summary>
    public override void OnNeighbourBlockChange(IWorldAccessor world, BlockPos pos, BlockPos neibpos)
    {
        if (!HasSupport(world.BlockAccessor, pos))
            world.BlockAccessor.BreakBlock(pos, null);
        else
            base.OnNeighbourBlockChange(world, pos, neibpos);
    }

    /// <summary>Returns true if the block directly below can support a weathervane. The block must be solid
    /// over the central 2x2 voxels of its top face.</summary>
    private bool HasSupport(IBlockAccessor blockAccessor, BlockPos pos)
    {
        BlockPos below = pos.DownCopy();
        Block belowBlock = blockAccessor.GetBlock(below);
        return belowBlock.CanAttachBlockAt(blockAccessor, this, below, BlockFacing.UP, CENTER_TOP_AREA);
    }
}
