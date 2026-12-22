// Shared base for the vane renderers. It holds the shader setup and the drawing helpers.

using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace DynamicWind.Client.Render;

/// <summary>
/// Holds the drawing code that <see cref="WeathervaneRenderer"/> and <see cref="RotorvaneRenderer"/>
/// share. Both draw one or more meshes, centered on a block position and rotated about the vertical axis
/// by an eased yaw. Both use the same prepared standard shader and blend state. Each subclass eases its
/// own yaw and selects its own meshes. It calls <see cref="BeginRender"/>, <see cref="BuildYawMatrix"/>
/// and <see cref="EndRender"/> around its <c>RenderMesh</c> calls.
/// </summary>
public abstract class VaneRendererBase(ICoreClientAPI capi, Vec3d pos) : IRenderer
{
    protected readonly ICoreClientAPI Capi = capi;
    protected readonly Vec3d Pos = pos;
    protected readonly Matrixf ModelMat = new();

    public double RenderOrder => 0.5;
    public int RenderRange => 48;

    /// <summary>Sets up the shared blend state and the prepared shader for the draw calls of this frame.</summary>
    protected IStandardShaderProgram BeginRender()
    {
        IRenderAPI rpi = Capi.Render;
        rpi.GlDisableCullFace();
        rpi.GlToggleBlend(true);

        IStandardShaderProgram prog = rpi.PreparedStandardShader((int)Pos.X, (int)Pos.Y, (int)Pos.Z);
        prog.Tex2D = Capi.BlockTextureAtlas.AtlasTextures[0].TextureId;
        prog.ViewMatrix = rpi.CameraMatrixOriginf;
        prog.ProjectionMatrix = rpi.CurrentProjectionMatrix;
        return prog;
    }

    /// <summary>Returns a translate-rotate-translate matrix, centered on the block of this vane and rotated by
    /// <paramref name="yaw"/>, relative to the camera position. A caller can add more transforms to the
    /// result before it reads <c>.Values</c>. The spinner hub of the rotorvane is an example.</summary>
    protected Matrixf BuildYawMatrix(Vec3d cam, float yaw)
    {
        return ModelMat
            .Identity()
            .Translate(Pos.X - cam.X + 0.5, Pos.Y - cam.Y, Pos.Z - cam.Z + 0.5)
            .RotateY(yaw)
            .Translate(-0.5, 0, -0.5);
    }

    protected void EndRender(IStandardShaderProgram prog) => prog.Stop();

    public abstract void OnRenderFrame(float dt, EnumRenderStage stage);

    public virtual void Dispose()
    {
        Capi.Event.UnregisterRenderer(this, EnumRenderStage.Opaque);
    }
}
