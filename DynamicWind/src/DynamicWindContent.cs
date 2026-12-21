// Registers the block, block entity and entity behavior classes of the mod on both sides.

using DynamicWind.Blocks;
using DynamicWind.Entities;
using Vintagestory.API.Common;

namespace DynamicWind;

/// <summary>
/// Registers content on both sides, unlike the field and simulation systems. It registers the block and
/// block entity classes that the blocktype JSON names. It also registers the entity behaviors that the
/// asset patches of the mod attach to vanilla entities.
/// </summary>
public class DynamicWindContent : ModSystem
{
    public override void Start(ICoreAPI api)
    {
        api.RegisterBlockClass("BlockWeathervane", typeof(BlockWeathervane));
        api.RegisterBlockEntityClass("BlockEntityWeathervane", typeof(BlockEntityWeathervane));
        api.RegisterBlockEntityClass("BlockEntityRotorvane", typeof(BlockEntityRotorvane));
        api.RegisterBlockClass("BlockMapleLeaves", typeof(BlockMapleLeaves));

        // assets/dynamicwind/patches/boat-sailed-sailtrim.json attaches this behavior to the vanilla sailboat.
        api.RegisterEntityBehaviorClass(EntityBehaviorSailTrim.Code, typeof(EntityBehaviorSailTrim));
    }
}
