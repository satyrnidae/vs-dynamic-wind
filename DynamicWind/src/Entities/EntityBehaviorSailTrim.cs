// Entity behavior that makes the sail of a sailboat trimmable and drives the sail animations.

using System;
using DynamicWind.Config;
using DynamicWind.Patches;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace DynamicWind.Entities;

/// <summary>
/// Makes the yard of a sailboat trimmable. The sail swings from 90 deg to port, through square astern, to
/// 90 deg to starboard. The thrust from the wind then depends on how the wind meets the sail, not only the
/// hull (see <c>Patches/SailboatWind</c>).
///
/// The target angle is in <c>WatchedAttributes</c>. It is therefore server-authoritative, synced to every
/// client and saved with the boat, with no extra code. Both sides ease their own copy toward that one
/// target at the same configured rate. This keeps them converged without a stream of the angle on each tick.
///
/// A real shape <c>Animation</c> drives the swing (<see cref="SwingAnimCode"/>, added by
/// <c>patches/boat-sailed-animations.json</c>). The behavior scrubs it through
/// <c>RunningAnimation.CurrentFrame</c>, as vanilla does for the weathervane flag. The swing of the sail
/// roots and the billow effect are hand-authored in the modeling tool. The checked-in export is
/// <c>tools/keyframegen/starting-point.json</c>. <c>tools/keyframegen</c> only bakes the aim-and-stretch
/// solve of the clew ropes on top of that swing. The modeling tool cannot track a fixed hull anchor
/// point through the swing.
///
/// Trim works in all three sail positions, because the source model also has clew ropes for the furled
/// sail. Trim of a furled sail gives no thrust, with no extra code. Vanilla adds no sail force at
/// <c>sailPosition == 0</c>.
/// </summary>
public class EntityBehaviorSailTrim : EntityBehavior
{
    #region Constants and Fields

    public const string Code = "dynamicwindsailtrim";
    public const string SailAngleAttr = "dynamicwind:sailAngle";

    /// <summary>The shape animation code for the sail root swing and the generated clew rope keyframes (see
    /// <c>boat-sailed-animations.json</c>). It has 180 frames (0..179) and is piecewise linear in the swing
    /// angle. Frame 0 is 90 deg (full port), frame 89 is 0 deg (dead ahead) and frame 179 is -90 deg (full
    /// starboard). See <see cref="FrameForAngle"/>.</summary>
    public const string SwingAnimCode = "rotatesail";

    /// <summary>The shape animation code for the sail billow effect (see <c>boat-sailed-animations.json</c>).
    /// It has two endpoint keyframes, 0 (flat, rest) and 99 (full billow), because the billow rotations are
    /// a plain linear function of the intensity. Its element set does not overlap the element set of
    /// <see cref="SwingAnimCode"/>. The two animations therefore run at the same time with no conflict.
    /// Vanilla uses the same pattern to run several animations on one entity.</summary>
    public const string BillowAnimCode = "billowsail";
    private const float BillowMaxFrame = 99f;

    private static float BillowEaseRatePerSec => MagicNumbers.Current.Shared.Sailboat.BillowEaseRatePerSec;

    private static float SailboatTrimStepDeg => MagicNumbers.Current.Shared.Sailboat.TrimStepDeg;
    // A selection box fires about once every six frames.
    private static float SailboatSelectionBoxTrimStepDeg => MagicNumbers.Current.Shared.Sailboat.TrimStepDeg * MagicNumbers.Current.Shared.Sailboat.SelectionBoxTrimStepMult;

    // Selection box input and keyboard input share this rate, so the trim speed is the same for both input methods.
    // 30 deg per second.
    private static float SailboatTrimRateDegPerSec => MagicNumbers.Current.Shared.Sailboat.TrimStepDeg * MagicNumbers.Current.Shared.Sailboat.TrimRateMult;

    private bool warnedMissing;

    /// <summary>The trim intent on the server: -1 to port, 0 idle, +1 to starboard. <c>SailboatWind.HandleCtrlTrim</c>
    /// sets it.</summary>
    private sbyte trimIntent;

    #endregion

    public EntityBehaviorSailTrim(Entity entity) : base(entity) { }

    #region Properties

    public override string PropertyName() => Code;

    /// <summary>The eased sail angle in degrees. + is trimmed to starboard. The thrust model reads this
    /// value.</summary>
    public float CurrentAngleDeg { get; private set; }

    /// <summary>The eased billow intensity in 0..1, which is how full the sail looks. Both sides compute it
    /// independently from the same deterministic wind field and <see cref="CurrentAngleDeg"/>, as in the rest
    /// of the client and server split of this mod. It therefore needs no extra network traffic.</summary>
    public float BillowIntensity { get; private set; }

    /// <summary>The state of the sail thrust model for this boat. <see cref="OnGameTick"/> refreshes it once
    /// per tick. <see cref="UpdateBillow"/> reads it, and so does the <c>.dwind sailgraph</c> HUD while open.
    /// They do not each run the full <c>GetWindSpeedAt</c> call of <c>SailboatWind.Evaluate</c> on their own
    /// schedule. That call runs the whole <c>OnGetWindSpeed</c> hook chain (front excess, orographic,
    /// occlusion), so it is not a cheap read. The value is a default until the first gated tick below runs.
    /// Its <c>WindMult</c> and <c>TrimMult</c> fields are the names in <c>SailboatWind</c> for the terms that
    /// CLAUDE.md calls "windBoost" and "angleBoost".</summary>
    internal SailboatWind.SailState LastState { get; private set; }

    public float TargetAngleDeg
    {
        get => entity.WatchedAttributes.GetFloat(SailAngleAttr);
        private set => entity.WatchedAttributes.SetFloat(SailAngleAttr, value);
    }

    // Public for `/dwind sail`, which must see each link of the chain to find a fault.
    public sbyte TrimIntent => trimIntent;
    public bool SwingAnimationActive =>
        entity.AnimManager?.Animator != null && entity.AnimManager.IsAnimationActive(SwingAnimCode);

    private DynamicWindConfig? Config => DynamicWindRuntime.ConfigFor(entity.World.Side);

    #endregion

    #region Lifecycle

    public override void Initialize(EntityProperties properties, JsonObject attributes)
    {
        base.Initialize(properties, attributes);
        // Start at the trimmed angle. Do not swing up from square on every load or chunk reload.
        CurrentAngleDeg = TargetAngleDeg;
        entity.WatchedAttributes.RegisterModifiedListener("sailPosition", OnSailPositionChanged);
    }

    // EntityBoat.OnTesselation clones the shape and removes the two inactive sail branches
    // (RemoveElementByName) itself. It does this outside the `shapeIsCloned` out parameter of the engine.
    // Entity.OnTesselation uses that parameter to decide between a new animator
    // (AnimationManager.LoadAnimator) and a cached one (AnimationCache.LoadAnimatorCached). The cache key is
    // only `entity.Code + shape base path`, not sailPosition. The clone of EntityBoat never sets that flag.
    // Every tessellation after the first therefore hits the cache and reuses the RootPoses and RootElems of
    // the first cached sail branch. Elements that exist only in another branch (the clew ropes of each
    // branch, the panel elements of the billow) then get no pose and render at raw rest geometry. A forced
    // clear of the cache on each sailPosition change makes the next tessellation use the correct, uncached
    // LoadAnimator path.

    private void OnSailPositionChanged()
    {
        if (entity.Api != null) AnimationCache.ClearCache(entity.Api, entity);
    }

    #endregion

    #region Angle Easing and Sync

    public override void OnGameTick(float dt)
    {
        base.OnGameTick(dt);

        DynamicWindConfig? cfg = Config;
        if (cfg == null || !cfg.SailboatEnabled || !cfg.SailboatSailAngleEnabled) return;

        if (entity.World.Side == EnumAppSide.Server && trimIntent != 0)
        {
            SetTarget(GameMath.Clamp(
                TargetAngleDeg + trimIntent * SailboatTrimRateDegPerSec * dt,
                -90, 90));
        }

        Ease(dt);
        LastState = entity is EntityBoat boat ? SailboatWind.Evaluate(boat) : default;
        UpdateBillow(dt);
        Pose();
    }

    private void Ease(float dt)
    {
        float target = GameMath.Clamp(TargetAngleDeg, -90, 90);
        float step = SailboatTrimRateDegPerSec * dt;
        float delta = target - CurrentAngleDeg;
        CurrentAngleDeg += Math.Abs(delta) <= step ? delta : Math.Sign(delta) * step;
    }

    #endregion

    #region Sail Billow

    /// <summary>
    /// Returns the target for <see cref="UpdateBillow"/>. It is a direct readout of
    /// <see cref="SailboatWind.SailState.CombinedMult"/> (both terms), so the wind speed still matters. A
    /// becalmed but well-trimmed sail is a different case from a filled sail. The old
    /// <c>lift * SpeedFactor(windSpeed)</c> calculation did not show that.
    /// - A <c>CombinedMult</c> of 0% or less shows no billow.
    /// - <c>BillowMaxMult</c> (45%) shows a fully filled sail. It is 5 points below the realistic ceiling of
    ///   about 50%, so a maxed-out sail clearly reads as full.
    /// The map goes through <c>sqrt</c> and is not linear. Most of the useful range of a modestly trimmed sail
    /// is in the bottom third of [0, 45%]. A linear map made those sails look almost the same as a luffing
    /// sail. <c>sqrt</c> puts the visible growth into that low range and tapers near the maximum. The value
    /// is zero when the sail is furled, because vanilla adds no sail force at <c>sailPosition == 0</c>. It is
    /// also zero when the legacy heading model is active, because no angle mult exists to read.
    /// </summary>
    private static float BillowMaxMult => MagicNumbers.Current.Shared.Sailboat.BillowMaxMult;

    private void UpdateBillow(float dt)
    {
        float target = 0f;
        if (entity is EntityBoat boat && boat.WatchedAttributes.GetInt("sailPosition", 0) > 0
            && LastState.Valid && LastState.AngleModel)
        {
            float fraction = GameMath.Clamp((float)LastState.CombinedMult / BillowMaxMult, 0, 1);
            target = (float)Math.Sqrt(fraction);
        }

        float step = BillowEaseRatePerSec * dt;
        float delta = target - BillowIntensity;
        BillowIntensity += Math.Abs(delta) <= step ? delta : Math.Sign(delta) * step;
    }

    #endregion

    #region Animation Pose Scrubbing

    /// <summary>Maps <see cref="CurrentAngleDeg"/> (-90 port to +90 starboard) to a frame of
    /// <see cref="SwingAnimCode"/>. It is the exact inverse of the three authored keyframes of that animation
    /// (frame 0 = +90, frame 89 = 0, frame 179 = -90). It must stay the algebraic inverse of
    /// <c>AngleForFrame</c> in <c>tools/keyframegen/Program.cs</c>.</summary>
    private static float FrameForAngle(float angleDeg)
    {
        // CurrentAngleDeg uses "+ = starboard" (the SailboatWind convention). The swing animation of the model
        // uses the opposite sign. Frame 0 is full port (+90 deg), and frame 179 is full starboard (-90 deg).
        float modelAngle = -angleDeg;
        return modelAngle >= 0f
            ? (90f - modelAngle) * (89f / 90f)
            : 89f - modelAngle;
    }

    /// <summary>
    /// Scrubs the baked swing animation to the current angle. A call on every tick on both sides is safe. A
    /// scrub of <c>CurrentFrame</c> does not depend on the order of the per-frame blend of the animator,
    /// unlike a live pose write. It only has to happen before the next blend.
    /// </summary>
    private void Pose()
    {
        // AnimationManager.GetAnimationState, StartAnimation and IsAnimationActive dereference Animator with no
        // null check. Animator stays null until the first tessellation of the entity. An early OnGameTick,
        // right after a spawn or chunk load, would therefore crash here.
        IAnimationManager? animManager = entity.AnimManager;
        if (animManager?.Animator == null) return;

        // GetAnimationState reads the static table of every animation that the shape defines. It therefore
        // returns non-null permanently once the animator exists, also if this animation is not active. An
        // earlier version used that check for "already started". StartAnimation then fired only on the first
        // tick and never again after a deactivation. A tessellation, for example, builds the animator again
        // with new, inactive RunningAnimation objects. IsAnimationActive checks the real active flag. Vanilla
        // EntityBoat.OnRenderFrame uses the same pattern to keep the weathervane animation running.
        if (!animManager.IsAnimationActive(SwingAnimCode))
        {
            animManager.StartAnimation(SwingAnimCode);
        }
        RunningAnimation? state = animManager.GetAnimationState(SwingAnimCode);
        if (state == null)
        {
            if (!warnedMissing)
            {
                warnedMissing = true;
                entity.World.Logger.Warning(
                    "[dynamicwind] Sail trim animation '{0}' not found on {1}; the sail will not swing. " +
                    "Is the boat shape patch loaded?", SwingAnimCode, entity.Code);
            }
            return;
        }
        warnedMissing = false;

        state.CurrentFrame = FrameForAngle(CurrentAngleDeg);
        state.BlendedWeight = 1f;
        state.EasingFactor = 1f;

        // The billow runs as a second, independent animation on a separate element set. It needs no mirror,
        // because it is a plain intensity in 0..1 and not a signed swing angle.
        if (!animManager.IsAnimationActive(BillowAnimCode))
        {
            animManager.StartAnimation(BillowAnimCode);
        }
        RunningAnimation? billowState = animManager.GetAnimationState(BillowAnimCode);
        if (billowState != null)
        {
            billowState.CurrentFrame = BillowIntensity * BillowMaxFrame;
            billowState.BlendedWeight = 1f;
            billowState.EasingFactor = 1f;
        }
    }

    #endregion

    #region Trim Intent Input

    /// <summary>
    /// Writes the synced target and skips writes that change nothing. <c>SyncedTreeAttribute.SetFloat</c>
    /// calls <c>MarkPathDirty</c> on every call. An unconditional write on each tick would broadcast the angle
    /// again and fire the modified listeners again, also while the sail sits against its +/- limit with the
    /// key still held.
    /// </summary>
    private void SetTarget(float value)
    {
        if (Math.Abs(value - TargetAngleDeg) < 0.01f) return;
        TargetAngleDeg = value;
    }

    /// <summary>
    /// Sets the held trim direction for this boat on the server. <c>SailboatWind.HandleCtrlTrim</c> calls it
    /// for Ctrl+A/D on the turn keys of the tiller. This is the only keyboard input path. The earlier
    /// bracket-key hotkeys and packet were removed after this path worked.
    /// </summary>
    public void SetTrimIntent(sbyte dir) => trimIntent = (sbyte)Math.Sign(dir);

    /// <summary>Moves the sail by one selection-box step on the server, for a click on a sheet handle box.
    /// It uses <c>SailboatSelectionBoxTrimStepDeg</c> and not the keyboard step
    /// <see cref="SailboatTrimStepDeg"/>, because <see cref="OnInteract"/> fires only once every few ticks.
    /// With the constant-rate catch-up of <see cref="Ease"/>, both input methods then give the same
    /// effective trim speed.</summary>
    public void StepTrim(int dir)
    {
        SetTarget(GameMath.Clamp(TargetAngleDeg + Math.Sign(dir) * SailboatSelectionBoxTrimStepDeg,
            -90, 90));
    }

    public override void OnInteract(EntityAgent byEntity, ItemSlot itemslot, Vec3d hitPosition,
                                    EnumInteractMode mode, ref EnumHandling handled)
    {
        base.OnInteract(byEntity, itemslot, hitPosition, mode, ref handled);
        if (mode != EnumInteractMode.Interact) return;

        DynamicWindConfig? cfg = Config;
        if (cfg == null || !cfg.SailboatEnabled || !cfg.SailboatSailAngleEnabled) return;

        int dir = SheetDirection(byEntity);
        if (dir == 0) return;

        // Change the target on the server only. The WatchedAttribute syncs the result to every client.
        if (entity.World.Side == EnumAppSide.Server) StepTrim(dir);
        handled = EnumHandling.PreventSubsequent;
    }

    public override WorldInteraction[]? GetInteractionHelp(IClientWorldAccessor world, EntitySelection es,
                                                           IClientPlayer player, ref EnumHandling handled)
    {
        DynamicWindConfig? cfg = Config;
        if (cfg == null || !cfg.SailboatEnabled || !cfg.SailboatSailAngleEnabled) return null;

        EntityBehaviorSelectionBoxes? boxes = entity.GetBehavior<EntityBehaviorSelectionBoxes>();
        if (boxes == null) return null;

        if (boxes.IsAPCode(es, SheetLAP))
        {
            return new[] { Help("dynamicwind:sailboat-trimport") };
        }
        if (boxes.IsAPCode(es, SheetRAP))
        {
            return new[] { Help("dynamicwind:sailboat-trimstarboard") };
        }
        return null;
    }

    private static WorldInteraction Help(string langCode) => new()
    {
        ActionLangCode = langCode,
        MouseButton = EnumMouseButton.Right,
    };

    /// <summary>Returns -1 if the player looks at the port sheet handle, +1 for starboard and 0 for neither.</summary>
    private int SheetDirection(EntityAgent byEntity)
    {
        EntityBehaviorSelectionBoxes? boxes = entity.GetBehavior<EntityBehaviorSelectionBoxes>();
        EntitySelection? es = (byEntity as EntityPlayer)?.EntitySelection;
        if (boxes == null || es == null) return 0;
        // IsAPCode is safe for these two codes. It skips selection box index 0, and the entity patch of the mod
        // appends both codes to the vanilla list, so neither code can be at index 0.
        if (boxes.IsAPCode(es, SheetLAP)) return -1;
        if (boxes.IsAPCode(es, SheetRAP)) return 1;
        return 0;
    }

    private const string SheetLAP = "SheetLAP";
    private const string SheetRAP = "SheetRAP";

    #endregion
}
