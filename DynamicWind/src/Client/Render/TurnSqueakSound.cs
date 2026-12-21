// One-shot squeak sound that a vane plays when it starts to turn to a new wind bearing.

using DynamicWind.Config;
using System;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace DynamicWind.Client.Render;

/// <summary>
/// Plays a one-shot metal squeak when the eased yaw of a vane starts to swing toward a new wind bearing.
/// <see cref="WeathervaneRenderer"/> and <see cref="RotorvaneRenderer"/> both use it. The trigger is an
/// edge from "aligned" to "turning", so a steady wind does not trigger it again every frame. Each play
/// takes the first or the last second of the clip at random. The volume scales with the remaining swing
/// angle at the trigger. A larger swing makes the vane ease faster and the squeak louder. A 180 deg
/// reversal gives full volume, and a small correction gives almost no sound.
/// </summary>
internal sealed class TurnSqueakSound
{
    // Radians. A smaller angle counts as aligned, not turning.
    private static float TurnThreshold => MagicNumbers.Current.Client.Vanes.SqueakTurnThreshold;
    private static float SegmentSeconds => MagicNumbers.Current.Client.Vanes.SqueakSegmentSeconds;
    private static float MaxVolume => MagicNumbers.Current.Client.Vanes.SqueakMaxVolume;
    private static readonly AssetLocation SoundLocation = new("dynamicwind", "sounds/metalcreak.ogg");

    private readonly ICoreClientAPI capi;
    private readonly Vec3d pos;
    private bool wasTurning;

    public TurnSqueakSound(ICoreClientAPI capi, Vec3d pos)
    {
        this.capi = capi;
        this.pos = pos;
    }

    /// <summary>Call this once per frame while the game is not paused. Pass the current eased yaw of the
    /// vane and its target yaw. The target yaw can be NaN.</summary>
    public void Update(float currentYaw, float target)
    {
        float delta = float.IsNaN(target) ? 0f : GameMath.AngleRadDistance(currentYaw, target);
        bool isTurning = Math.Abs(delta) > TurnThreshold;
        if (isTurning && !wasTurning) Play(Math.Abs(delta));
        wasTurning = isTurning;
    }

    private void Play(float delta)
    {
        float volume = MaxVolume * Math.Min(1f, delta / GameMath.PI);

        ILoadedSound sound = capi.World.LoadSound(new SoundParams
        {
            Location = SoundLocation,
            ShouldLoop = false,
            DisposeOnFinish = false,
            Position = new Vec3f((float)pos.X + 0.5f, (float)pos.Y + 0.5f, (float)pos.Z + 0.5f),
            Volume = volume,
            Range = 16f,
        });

        if (capi.World.Rand.NextDouble() < 0.5)
        {
            sound.PlaybackPosition = Math.Max(0f, sound.SoundLengthSeconds - SegmentSeconds);
        }
        sound.Start();

        capi.Event.RegisterCallback(_ =>
        {
            sound.Stop();
            sound.Dispose();
        }, (int)(SegmentSeconds * 1000));
    }
}
