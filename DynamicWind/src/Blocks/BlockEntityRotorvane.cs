// Block entity for the rotorvane. It is a weathervane whose rotating part carries a 12-bladed spinner.

using System;
using System.Text;
using DynamicWind.Config;
using DynamicWind.Client.Render;
using DynamicWind.Utils;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace DynamicWind.Blocks;

/// <summary>
/// Rotorvane block entity. A rotorvane is a weathervane variant. Its "rotating" assembly carries a
/// 12-bladed fan (<c>spinner</c>) in place of the arrow. <see cref="BlockEntityVaneBase"/> bakes the static
/// post and compass letters (<c>stationary</c>) into the block model, as usual. The spinner and the mast
/// (<c>rotating</c> without <c>spinner</c>) turn to face the wind, as <see cref="BlockEntityWeathervane"/>
/// does.
///
/// The <c>spinner</c> is a separate mesh, so <see cref="RotorvaneRenderer"/> can also spin it about its own hub axis.
/// Wind speed sets the spin rate, independently of the yaw that points the assembly downwind.
/// </summary>
public class BlockEntityRotorvane : BlockEntityVaneBase
{
    private static MagicNumbers.VanesGroup VanesTuning => MagicNumbers.Current.Client.Vanes;

    // The rotating assembly without the spinner. The spinner has its own mesh and its own spin.
    private static readonly string[] ASSEMBLY_ELEMENTS = ["rotating/topper", "rotating/rod", "rotating/arrow/*"];
    private static readonly string[] SPINNER_ELEMENTS = ["rotating/spinner/*"];

    // Element coordinates are relative to the rotationOrigin of the direct parent. Each zero-size locator
    // starts a new local frame, as in a bone hierarchy. The spinner has its own rotationOrigin ([5.375, 4.15, 0]).
    // Its parent "rotating" locator has one at [8, 8, 8].
    //
    // The absolute hub position is the sum, [13.375, 12.15, 8]. The value is divided by 16 into the 0-1 block space
    // of the mesh and renderer matrices. The local origin alone would spin the fan near a block corner.
    private static readonly Vec3f SPINNER_PIVOT = new(13.375f / 16f, 12.15f / 16f, 8f / 16f);

    private ILoadedSound? sound;
    private ICoreClientAPI? clientApi;
    private float currentPitch = VanesTuning.RotorvaneMinPitch;
    private float currentVolume;

    protected override AssetLocation ShapeLocation => new("dynamicwind", "shapes/block/rotorvane.json");
    protected override string BaseMeshDebugName => "rotorvane-base";
    protected override string RendererRegistrationName => "dynamicwind-rotorvane";

    public override void Initialize(ICoreAPI api)
    {
        base.Initialize(api);
        if (api is ICoreClientAPI capi)
        {
            clientApi = capi;
            StartSound(capi);
            RegisterGameTickListener(UpdateSound, VanesTuning.RotorvaneSoundUpdateMs);
            capi.Event.PauseResume += OnPauseResume;
        }
    }

    #region Sound

    private void StartSound(ICoreClientAPI capi)
    {
        sound = capi.World.LoadSound(new SoundParams
        {
            Location = new AssetLocation("dynamicwind", "sounds/rotorvane.ogg"),
            ShouldLoop = true,
            Position = Pos.ToVec3f().Add(0.5f, 0.5f, 0.5f),
            DisposeOnFinish = false,
            Volume = 0f,
            Range = 16f,
        });
        sound.Start();
    }

    /// <summary>The volume and the pitch follow the wind strength continuously. The loop does not stop and
    /// start, so a calm period fades the sound to silence with no audible restart click.</summary>
    private void UpdateSound(float dt)
    {
        if (sound == null || sound.IsDisposed) return;
        if (clientApi is { IsGamePaused: true }) return;

        SampleWind(out float targetYaw, out double windSpeed);
        double frac = windSpeed / WindReference.Speed;
        if (frac > 1) frac = 1;

        float dtSeconds = VanesTuning.RotorvaneSoundUpdateMs / 1000f;

        float targetVolume = (float)(VanesTuning.RotorvaneMaxVolume * frac);
        currentVolume += (targetVolume - currentVolume) * Math.Min(1f,
            dtSeconds * VanesTuning.RotorvaneVolumeEaseRatePerSecond);
        sound.SetVolume(currentVolume);

        float targetPitch = (float)(VanesTuning.RotorvaneMinPitch
            + (VanesTuning.RotorvaneMaxPitch - VanesTuning.RotorvaneMinPitch) * frac)
            * Math.Abs(GetDirectionalMod(targetYaw));
        currentPitch += (targetPitch - currentPitch) * Math.Min(1f,
            dtSeconds * VanesTuning.RotorvanePitchEaseRatePerSecond);
        sound.SetPitch(currentPitch);
    }

    /// <summary>The tick listener that drives <see cref="UpdateSound"/> stops while the game is paused. A
    /// singleplayer pause stops the game tick of the client and the internal server that it steps. A check of
    /// <c>IsGamePaused</c> in that listener therefore never runs, and the sound loops on behind the frozen
    /// game. The pause and resume event of the engine fires directly from <c>ClientMain.PauseGame</c>,
    /// outside the tick loop, so it reaches this handler.</summary>
    private void OnPauseResume(bool isPaused)
    {
        if (sound == null || sound.IsDisposed) return;
        if (isPaused) sound.Pause();
        else sound.Start();
    }

    private void StopSound()
    {
        if (clientApi != null) clientApi.Event.PauseResume -= OnPauseResume;
        if (sound == null) return;
        sound.Stop();
        sound.Dispose();
        sound = null;
    }

    #endregion

    #region Mesh and renderer setup

    protected override IRenderer CreateRenderer(ICoreClientAPI capi, Shape shape, ITexPositionSource tex)
    {
        capi.Tesselator.TesselateShape("rotorvane-assembly", shape, out MeshData assemblyMesh, tex, null, 0, 0, 0, null, ASSEMBLY_ELEMENTS);
        capi.Tesselator.TesselateShape("rotorvane-spinner", shape, out MeshData spinnerMesh, tex, null, 0, 0, 0, null, SPINNER_ELEMENTS);

        RotorvaneRenderer spinnerRenderer = new(capi, this, SPINNER_PIVOT);
        spinnerRenderer.SetMeshes(capi.Render.UploadMesh(assemblyMesh), capi.Render.UploadMesh(spinnerMesh));
        return spinnerRenderer;
    }

    #endregion

    #region Wind query API

    /// <summary>Returns the angular speed in radians per second for the spinner. The value is the wind
    /// strength, scaled by how well the current facing of the assembly catches the wind (see
    /// <see cref="GetDirectionalMod"/>). A head-on facing spins the fan forward at the full rate. A facing
    /// away from the wind reverses it. The caller passes the values from <see
    /// cref="BlockEntityVaneBase.SampleWind"/>.</summary>
    public float GetSpinSpeed(float targetYaw, double windSpeed)
    {
        float speed = (float)windSpeed * VanesTuning.RotorvaneSpeedMult;
        return speed * GetDirectionalMod(targetYaw);
    }

    /// <summary>Returns the cosine of the angle between the current eased yaw of the assembly and its target
    /// yaw. The value is +1 when the assembly faces the wind head-on and 0 when it is perpendicular (stalled). It is
    /// -1 when the assembly faces the opposite way and spins backwards. The windmill rotor patch uses the same
    /// convention. If the wind is calm or occluded, the value is 1 (no change), because the speed is already
    /// 0.</summary>
    private float GetDirectionalMod(float target)
    {
        if (Renderer is not RotorvaneRenderer rotorRenderer) return 1f;
        if (float.IsNaN(target)) return 1f;
        return GameMath.Cos(GameMath.AngleRadDistance(rotorRenderer.CurrentYaw, target));
    }

    public override void GetBlockInfo(IPlayer forPlayer, StringBuilder dsc)
    {
        base.GetBlockInfo(forPlayer, dsc);
        if (Api == null) return;

        dsc.AppendLine(Lang.Get("dynamicwind:blockinfo-windspeed", (int)Math.Round(GetWindSpeed() / WindReference.Speed * 100)));
    }

    #endregion

    protected override void OnDisposeExtras() => StopSound();
}
