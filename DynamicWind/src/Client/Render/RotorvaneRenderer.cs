// Client renderer for the rotorvane: turns the vane to the wind and spins the hub.

using DynamicWind.Config;
using System;
using DynamicWind.Blocks;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace DynamicWind.Client.Render;

/// <summary>
/// Renders the rotating parts of a rotorvane. The arrow and mast assembly eases its yaw toward the wind
/// bearing, as <see cref="WeathervaneRenderer"/> does. The 12-bladed spinner also spins about its own hub
/// axis, which is the local X axis of the shape at the spinner locator. Wind speed sets the spin rate.
/// The blades sweep the local Y-Z plane of the shape, because rotorvane.json places each blade with
/// <c>rotationX</c>. The spin is therefore a second RotateX about the hub pivot. The renderer applies it
/// before the shared yaw and does not compose it with the yaw.
/// </summary>
public class RotorvaneRenderer : VaneRendererBase
{
    // The spin rate eases and does not snap, so gusty wind readings do not make the spinner jerk.
    private static float SpinSpeedEaseRatePerSecond => MagicNumbers.Current.Client.Vanes.RotorvaneSpinEaseRatePerSecond;

    private readonly BlockEntityRotorvane be;
    private readonly Vec3f spinnerPivot;
    private MeshRef? assemblyMeshref;
    private MeshRef? spinnerMeshref;
    private float currentYaw;
    private float spinAngle;
    private float currentSpinSpeed;
    private readonly TurnSqueakSound turnSqueak;

    /// <summary>The current eased yaw of the assembly, in radians. <see cref="BlockEntityRotorvane"/> reads
    /// it. The lag behind the true wind bearing sets the spin and pitch modulator for the facing.</summary>
    public float CurrentYaw => currentYaw;

    public RotorvaneRenderer(ICoreClientAPI capi, BlockEntityRotorvane be, Vec3f spinnerPivot) : base(capi, be.Pos.ToVec3d())
    {
        this.be = be;
        this.spinnerPivot = spinnerPivot;
        turnSqueak = new TurnSqueakSound(capi, pos);
    }

    public void SetMeshes(MeshRef assemblyMesh, MeshRef spinnerMesh)
    {
        assemblyMeshref = assemblyMesh;
        spinnerMeshref = spinnerMesh;
    }

    public override void OnRenderFrame(float dt, EnumRenderStage stage)
    {
        if (assemblyMeshref == null || assemblyMeshref.Disposed) return;
        if (spinnerMeshref == null || spinnerMeshref.Disposed) return;

        if (!capi.IsGamePaused)
        {
            be.SampleWind(out float targetYaw, out double windSpeed);
            currentYaw = VaneTurnRate.EaseYaw(currentYaw, targetYaw, windSpeed, dt, turnSqueak);

            float targetSpinSpeed = be.GetSpinSpeed(targetYaw, windSpeed);
            currentSpinSpeed += (targetSpinSpeed - currentSpinSpeed) * Math.Min(1f, dt * SpinSpeedEaseRatePerSecond);
            spinAngle += currentSpinSpeed * dt;
            spinAngle = GameMath.Mod(spinAngle, GameMath.TWOPI);
        }

        Vec3d cam = capi.World.Player.Entity.CameraPos;
        IStandardShaderProgram prog = BeginRender();

        prog.ModelMatrix = BuildYawMatrix(cam, currentYaw).Values;
        capi.Render.RenderMesh(assemblyMeshref);

        prog.ModelMatrix = BuildYawMatrix(cam, currentYaw)
            .Translate(spinnerPivot.X, spinnerPivot.Y, spinnerPivot.Z)
            .RotateX(spinAngle)
            .Translate(-spinnerPivot.X, -spinnerPivot.Y, -spinnerPivot.Z)
            .Values;
        capi.Render.RenderMesh(spinnerMeshref);

        EndRender(prog);
    }

    public override void Dispose()
    {
        base.Dispose();
        assemblyMeshref?.Dispose();
        assemblyMeshref = null;
        spinnerMeshref?.Dispose();
        spinnerMeshref = null;
    }
}
