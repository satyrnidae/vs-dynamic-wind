// Shared base for the weathervane and rotorvane block entities: mesh setup, wind query and renderer registration.

using System.Text;
using DynamicWind.WindSystem;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace DynamicWind.Blocks;

/// <summary>
/// Shared code for the weathervane and rotorvane block entities. Both bake a static "stationary" mesh
/// (the post and the compass letters) into the block model. Both give a separate "rotating" mesh to a
/// client-side <see cref="IRenderer"/>, which eases its yaw toward the current wind bearing.
/// <see cref="WindSystem.VaneWind"/> holds the shared math and the occlusion gate that both vanes use.
/// Each subclass supplies the shape asset and the debug and registration names for tessellation. It builds
/// its own renderer through <see cref="CreateRenderer"/>. That renderer can tessellate more meshes than the
/// shared base, for example the spinner of the rotorvane.
/// </summary>
public abstract class BlockEntityVaneBase : BlockEntity
{
    // "name/*" includes the element and its whole subtree. An exact name matches only that element and
    // passes an empty child filter (VS ShapeTesselator.SelectiveMatch), which drops the children. These
    // groups are zero-size locators, and all their geometry is in their children. Both vane shapes use
    // "stationary" for the static post and compass letters, baked once into the block model.
    protected static readonly string[] BaseElements = { "stationary/*" };

    protected MeshData? baseMesh;
    protected IRenderer? renderer;

    /// <summary>The shape asset of this vane, for example <c>shapes/block/weathervane.json</c>.</summary>
    protected abstract AssetLocation ShapeLocation { get; }

    /// <summary>The tessellator debug name for the static base mesh.</summary>
    protected abstract string BaseMeshDebugName { get; }

    /// <summary>The name for the registration of the renderer of this vane (<see
    /// cref="IEventAPI.RegisterRenderer"/>).</summary>
    protected abstract string RendererRegistrationName { get; }

    /// <summary>Tessellates the additional rotating meshes that this vane needs and builds its renderer.
    /// The base class calls it after it tessellates the shared base mesh.</summary>
    protected abstract IRenderer CreateRenderer(ICoreClientAPI capi, Shape shape, ITexPositionSource tex);

    public override void Initialize(ICoreAPI api)
    {
        base.Initialize(api);
        if (api is ICoreClientAPI capi) BuildMeshesAndRenderer(capi);
    }

    private void BuildMeshesAndRenderer(ICoreClientAPI capi)
    {
        IAsset asset = capi.Assets.TryGet(ShapeLocation);
        if (asset == null) return;
        Shape shape = asset.ToObject<Shape>();
        ITexPositionSource tex = capi.Tesselator.GetTextureSource(Block);

        capi.Tesselator.TesselateShape(BaseMeshDebugName, shape, out baseMesh, tex, null, 0, 0, 0, null, BaseElements);

        renderer = CreateRenderer(capi, shape, tex);
        capi.Event.RegisterRenderer(renderer, EnumRenderStage.Opaque, RendererRegistrationName);

        MarkDirty(true); // Tessellate again now that baseMesh exists, so the static mesh excludes the rotating parts.
    }

    /// <summary>Returns the yaw in radians that points the rotating assembly downwind. Returns NaN if the
    /// wind is calm or occluded, so the assembly holds its position.</summary>
    public float GetTargetYaw()
    {
        SampleWind(out float targetYaw, out _);
        return targetYaw;
    }

    /// <summary>Returns the true directional wind magnitude at this block, or 0 if the wind is calm or
    /// occluded. The value sets how fast the renderer eases the assembly toward its target yaw (see
    /// <see cref="Client.Render.VaneTurnRate"/>). The cave gate is the same as in <see cref="GetTargetYaw"/>.</summary>
    public double GetWindSpeed()
    {
        SampleWind(out _, out double windSpeed);
        return windSpeed;
    }

    /// <summary>Returns <see cref="GetTargetYaw"/> and <see cref="GetWindSpeed"/> from one occlusion check and
    /// one wind sample. Renderers call this once per frame, because each separate call runs the whole
    /// <c>GetWindSpeedAt</c> hook chain.</summary>
    public void SampleWind(out float targetYaw, out double windSpeed)
    {
        // A vane in a cave, or in another place with no sky exposure, gets no wind and holds still. Windmill
        // rotors use the same rule (BEBehaviorWindmillRotor.CheckWindSpeed). The gate is a sun light level
        // below 5. The world config `undergroundWindmills` disables the gate, as it does for windmills.
        if (Api == null || VaneWind.IsOccluded(Api, Pos))
        {
            targetYaw = float.NaN;
            windSpeed = 0.0;
            return;
        }
        Vec3d w = Api.World.BlockAccessor.GetWindSpeedAt(Pos.ToVec3d());
        targetYaw = VaneWind.TargetYawFor(w);
        windSpeed = VaneWind.SpeedOf(w);
    }

    public override void GetBlockInfo(IPlayer forPlayer, StringBuilder dsc)
    {
        base.GetBlockInfo(forPlayer, dsc);
        if (Api == null) return;

        Vec3d w = Api.World.BlockAccessor.GetWindSpeedAt(Pos.ToVec3d());
        dsc.AppendLine(Lang.Get("dynamicwind:blockinfo-windheading", WindCompass.GetName(w.X, w.Z)));
    }

    public override bool OnTesselation(ITerrainMeshPool mesher, ITesselatorAPI tessThreadTesselator)
    {
        if (baseMesh == null) return false; // Not ready. The default code bakes the full shape once.
        mesher.AddMeshData(baseMesh);
        return true; // Skip the default code, so the static mesh excludes the rotating parts.
    }

    public override void OnBlockRemoved()
    {
        base.OnBlockRemoved();
        DisposeRendererAndExtras();
    }

    public override void OnBlockUnloaded()
    {
        base.OnBlockUnloaded();
        DisposeRendererAndExtras();
    }

    private void DisposeRendererAndExtras()
    {
        renderer?.Dispose();
        renderer = null;
        OnDisposeExtras();
    }

    /// <summary>Called for teardown that only a subclass needs, after the shared renderer dispose. The sound
    /// loop of the rotorvane is an example.</summary>
    protected virtual void OnDisposeExtras() { }
}
