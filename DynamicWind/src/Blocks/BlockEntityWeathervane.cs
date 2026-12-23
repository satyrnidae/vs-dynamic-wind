// Block entity for the weathervane. The client renderer turns the arrow to the wind.

using DynamicWind.Client.Render;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace DynamicWind.Blocks;

/// <summary>
/// Weathervane block entity. The <c>stationary</c> group of the block model holds the post and compass letters.
/// <see cref="WeathervaneRenderer"/> renders the <c>rotating</c> group (the arrow) and rotates it to point downwind.
/// At yaw 0, the arrow points north (-Z), as in the model. The class samples the wind through the directional
/// <c>GetWindSpeedAt</c> hook. <see cref="BlockEntityVaneBase"/> holds the shared mesh, tessellation, dispose and
/// block info code.
/// </summary>
public class BlockEntityWeathervane : BlockEntityVaneBase
{
    // The model has two top-level groups. The base class bakes "stationary" (the post and compass letters)
    // into a static mesh. WeathervaneRenderer draws "rotating" (the arrow assembly that tracks the wind) and
    // rotates it about the block center.
    private static readonly string[] ARROW_ELEMENTS = ["rotating/*"];

    protected override AssetLocation ShapeLocation => new("dynamicwind", "shapes/block/weathervane.json");
    protected override string BaseMeshDebugName => "weathervane-base";
    protected override string RendererRegistrationName => "dynamicwind-weathervane";

    protected override IRenderer CreateRenderer(ICoreClientAPI capi, Shape shape, ITexPositionSource tex)
    {
        capi.Tesselator.TesselateShape("weathervane-arrow", shape, out MeshData arrowMesh, tex, null, 0, 0, 0, null, ARROW_ELEMENTS);

        WeathervaneRenderer arrowRenderer = new(capi, this);
        arrowRenderer.SetMesh(capi.Render.UploadMesh(arrowMesh));
        return arrowRenderer;
    }
}
