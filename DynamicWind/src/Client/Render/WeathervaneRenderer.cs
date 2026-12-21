// Client renderer that turns the weathervane arrow to point downwind.

using DynamicWind.Blocks;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace DynamicWind.Client.Render;

/// <summary>
/// Renders the rotating upper part (the arrow) of a weathervane. Each frame, it eases the yaw toward the
/// current wind direction, so the arrow points downwind, away from the wind source. The block model holds
/// the static base and the compass letters. This class draws only the arrow, rotated about the vertical
/// center axis of the block.
/// </summary>
public class WeathervaneRenderer : VaneRendererBase
{
    private readonly BlockEntityWeathervane be;
    private MeshRef? meshref;
    private float currentYaw;
    private readonly TurnSqueakSound turnSqueak;

    public WeathervaneRenderer(ICoreClientAPI capi, BlockEntityWeathervane be) : base(capi, be.Pos.ToVec3d())
    {
        this.be = be;
        turnSqueak = new TurnSqueakSound(capi, pos);
    }

    public void SetMesh(MeshRef mesh) => meshref = mesh;

    public override void OnRenderFrame(float dt, EnumRenderStage stage)
    {
        if (meshref == null || meshref.Disposed) return;

        if (!capi.IsGamePaused)
        {
            be.SampleWind(out float targetYaw, out double windSpeed);
            currentYaw = VaneTurnRate.EaseYaw(currentYaw, targetYaw, windSpeed, dt, turnSqueak);
        }

        Vec3d cam = capi.World.Player.Entity.CameraPos;
        IStandardShaderProgram prog = BeginRender();
        prog.ModelMatrix = BuildYawMatrix(cam, currentYaw).Values;
        capi.Render.RenderMesh(meshref);
        EndRender(prog);
    }

    public override void Dispose()
    {
        base.Dispose();
        meshref?.Dispose();
        meshref = null;
    }
}
