// One-shot squeak sound that a vane plays when it starts to turn to a new wind bearing.

using System;
using DynamicWind.Config;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace DynamicWind.Client.Render;

/// <summary>
/// Plays a one-shot metal squeak when the eased yaw of a vane starts to swing toward a new wind bearing.
/// <see cref="WeathervaneRenderer"/> and <see cref="RotorvaneRenderer"/> both use it. The trigger is an
/// edge from "aligned" to "turning", so a steady wind does not trigger it again every frame. Each play
/// takes the first or the last second of the clip at random.
///
/// The volume scales with the remaining swing angle at the trigger. A larger swing makes the vane ease faster and the
/// squeak louder. A 180 deg reversal gives full volume, and a small correction gives almost no sound.
/// </summary>
internal sealed class TurnSqueakSound(ICoreClientAPI capi, Vec3d pos)
{
    private static MagicNumbers.VanesGroup VanesTuning => MagicNumbers.Current.Client.Vanes;

    private static readonly AssetLocation SOUND_LOCATION = new("dynamicwind", "sounds/metalcreak.ogg");

    private bool wasTurning;

    /// <summary>Call this once per frame while the game is not paused. Pass the current eased yaw of the
    /// vane and its target yaw. The target yaw can be NaN.</summary>
    public void Update(float currentYaw, float target)
    {
        float delta = float.IsNaN(target) ? 0f : GameMath.AngleRadDistance(currentYaw, target);
        bool isTurning = Math.Abs(delta) > VanesTuning.SqueakTurnThreshold;
        if (isTurning && !wasTurning) Play(Math.Abs(delta));
        wasTurning = isTurning;
    }

    private void Play(float delta)
    {
        float volume = VanesTuning.SqueakMaxVolume * Math.Min(1f, delta / GameMath.PI);

        ILoadedSound sound = capi.World.LoadSound(new SoundParams
        {
            Location = SOUND_LOCATION,
            ShouldLoop = false,
            DisposeOnFinish = false,
            Position = new Vec3f((float)pos.X + 0.5f, (float)pos.Y + 0.5f, (float)pos.Z + 0.5f),
            Volume = volume,
            Range = 16f,
        });

        if (capi.World.Rand.NextDouble() < 0.5)
        {
            sound.PlaybackPosition = Math.Max(0f, sound.SoundLengthSeconds - VanesTuning.SqueakSegmentSeconds);
        }
        sound.Start();

        capi.Event.RegisterCallback(_ =>
        {
            sound.Stop();
            sound.Dispose();
        }, (int)(VanesTuning.SqueakSegmentSeconds * 1000));
    }
}
