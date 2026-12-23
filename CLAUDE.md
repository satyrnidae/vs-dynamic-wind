# CLAUDE.md - Dynamic Wind

Guidance for Claude Code in this repo. The repo holds a Vintage Story **1.22.3** code mod.

## What this mod does

Vanilla wind is a scalar that always blows due **East (+X)**. This mod gives wind a real **direction** that
changes slowly. A west-to-east jetstream and moving low and high pressure systems drive it. The rest of the
world follows that direction.

### Wind consumers that need no patch

- Particles, foliage sway, blowing snow, dropped items (maple seeds included) and ground-movement wind follow
  the true wind vector with no extra code.
- Vanilla routes all of them through `GetWindSpeedAt`. The `OnGetWindSpeed` hook of this mod rewrites the X/Z
  of that vector.

### Rain

- Rain is the one exception. The vanilla rain particle template (`WeatherSimulationParticles.rainParticle`)
  does not opt into continuous wind-affectedness, as snow, dust and splash do.
- A raindrop gets its velocity once, at spawn, from the `GetWindSpeedAt` sample of that tick. The velocity
  does not turn in flight.
- `WeatherParticleProps.BeginParticle` seeds `ParentVelocity` again at each spawn for every other particle
  type with `WindAffectednes > 0`. The source is `GlobalConstants.CurrentWindSpeedClient`, which comes from
  `GetWindSpeedAt` and is already directional.
- Under the vanilla due-East wind, the spawn direction always equals the flight direction, so nobody sees
  the gap. When the direction rotates, falling rain keeps its spawn bearing while snow turns with the wind.
- `DynamicWindModClient.StartClientSide` sets `rainParticle.WindAffected`/`WindAffectednes` to the value of
  snow. These are public static fields on a vanilla class, so no Harmony patch is necessary.

### Wind speed is additive, not multiplicative

- The hook keeps the vanilla wind speed as the baseline jetstream speed. That speed is SimplexNoise over
  time. It is natural variation, not a diurnal curve.
- The hook points that speed along the direction of this mod and then adds front wind:
  `FrontWindStrength * max(0, |cell-only WindAt| - BaseStrength)`. This is the amount by which pressure
  cells (fronts, highs, lows) push the field above its calm baseline.
- The excess leaves out the terrain-thermal sea-breeze gradient (see "Terrain thermal temperature and sea
  breeze"). The one-pass `WindField.WindAt` overload returns the cells-only magnitude, taken before the
  sea-breeze term.
- The sea-breeze gradient still steers the direction everywhere through the normal `WindAt` call. It exists
  near almost any coastline or terrain contrast, also far from a pressure system. If it counted toward
  `frontExcess`, average speed would rise far outside any real front.
- Results:
  - A calm vanilla pattern cannot zero the wind everywhere.
  - Fronts still blow when vanilla is calm.
  - An area with no active pressure cell falls back to the vanilla speed, which can be near zero. Local
    calm is acceptable. A global calm at night is not.

### Clouds

- A Harmony postfix on `CloudRenderer.CloudTick` and on `FluffyClouds.CloudRendererMap.CloudTick` sets the
  cloud speed to the velocity of the precipitation drift (see "Cloud and precipitation drift"). The clouds and
  the rain therefore move together.
- The cloud-quality setting selects one of the two renderers, so the mod patches both.
- The renderer advances its offset by `speed x seconds x SpeedOfTime / 60`. The speed is therefore
  `drift per hour x CalendarSpeedMul / 60` (`Utils/CloudMotion`).
- The cloud velocity is global. It does not use the local circulation of a pressure cell.
- A Harmony postfix on `WeatherDataReaderBase.LoadLerp` (`Client/Patches/FarCloudRainPatch`) adds rain clouds
  over map regions that the client did not load (see "Worldgen climate window"). Vanilla draws none there.

### Windmills

- A Harmony postfix on `BEBehaviorWindmillRotor.CheckWindSpeed` sets power to the wind speed times
  cos(angle between wind and rotor axle).
- The postfix replaces the vanilla `windSpeed`, so it applies the vanilla cave gate itself
  (`VaneWind.IsOccluded`). If sun light is below 5 and `undergroundWindmills` is off, the rotor reads calm.
- Head-on wind gives full power. Wind from behind gives negative power, so the rotor spins backwards.
- `WindmillMinEfficiency` is the efficiency at exactly perpendicular. The code rescales the alignment curve
  onto `[MinEfficiency, 1]`.
  - It does not clamp the result. The first implementation used `max(|dot|, min)`. That flattened every
    angle below the threshold to one speed and held that power up to the crossing.
- The speed and the alignment of each rotor ease toward the raw reading of each tick
  (`WindmillDirectionality.SpeedEaseRatePerSecond`). Real sails have rotational inertia. The eased alignment
  also decides reversal.
- Perpendicular power is `MinEfficiency`, not zero. Easing the alignment alone therefore never carries the
  mill through zero. An explicit output ramp (`ReversalRampRatePerSecond`) defers each reversal:
  1. The output of the rotor drives down through zero.
  2. The patch then publishes `MechanicalNetwork.DirectionHasReversed`.
  3. The output accelerates back up to the target in the other direction.
  Without the ramp, a geared assembly would snap from full speed to full reverse in one tick.
- Exactly edge-on, the alignment sign is numerical noise, and a square-on rotor would chatter every tick.
  Inside `PerpendicularDeadBand`, the side on which the wind passes (the cross product) sets the direction.

### Weathervane and rotorvane blocks

- Two decorative floor-standing indicators: `Blocks/BlockWeathervane`, `BlockEntityWeathervane` and
  `BlockEntityRotorvane`. The client renders them with `WeathervaneRenderer` and `RotorvaneRenderer`.
- They read the same directional field as everything else, through `GetWindSpeedAt`.
- Shared math:
  - `WindSystem/VaneWind.cs`: target yaw, speed, and the occlusion gate that the windmill patch also uses.
    If sun light is below 5 and the world config `undergroundWindmills` is off, the vane holds still.
  - `WindSystem/WindCompass.cs`: 8-point cardinal names. `HudClockWindPatch` also uses it.
- Shared bases:
  - `Blocks/BlockEntityVaneBase` owns the mesh and renderer setup and the wind query.
  - `Client/Render/VaneRendererBase` owns the yaw easing and the drawing.
  - Subclasses supply only their shape asset and any extra meshes, for example the spinner hub of the
    rotorvane.
- Interaction is limited to placement and the tooltip (`GetBlockInfo`). The tooltip shows the heading, and
  for the rotorvane also the speed in percent.
- The rotorvane also spins a 12-bladed hub about its own axis.
  - Rate and direction come from wind speed x `cos(angle to wind)`. Head-on is full, perpendicular is zero
    and wind from behind reverses it. This is the same curve as the windmill patch.
  - A continuous whirring sound eases every 150 ms and does not snap, so gusts do not cause a warble.
- The turn rate of both vanes rises in stronger wind (`VaneTurnRate`, 0.6 to 3.0 rad/s by the fraction of
  the calm-baseline `RefSpeed`).
- An edge-triggered creak (`TurnSqueakSound`) plays once per change from aligned to turning. Its volume
  scales with the size of the swing.
- The whirring sound listens to the `PauseResume` event of the engine and stops while the game is paused.
  The tick listener also stops during pause, so a sound that started just before a pause would otherwise
  loop through it. The creak is a one-shot sound and has no pause handler.
- Rendering and sound run on the client only. The server tracks placement and support. If the support
  block disappears, the vane drops itself, as a torch does.
- The vanes have no config knobs. `RotorvaneSpeedMult` and similar values are magic numbers (see
  "Conventions").

### Sailboats

The sail is **trimmable**. Thrust comes from how the wind meets the sail, not only the hull.
`EntityBehaviorSailTrim` (`src/Entities/`, both sides) attaches to the vanilla boat through
`patches/boat-sailed-sailtrim.json`. It swings the rig through ±`SailboatMaxTrimAngleDeg` (90° = fully
feathered).

#### The swing is a baked shape animation

- The whole swing is a real shape `Animation` with code `rotatesail`. It covers the sail branch roots
  (`SailFurled`, `SailHalf`, `SailUnfurled`), `SparORIGIN`, both clew rope sheets and the pulleys.
  `patches/boat-sailed-animations.json` adds it.
- `patches/boat-sailed-shape.json` covers only the static geometry. The animation patch is a separate file.
  Its two operations must stay together in one file and in order: the `addmerge /animations` and the
  trailing weathervane flag fix (`rotShortestDistanceY`, see "Weathervane flag"). The second operation
  indexes into the array that the first creates.
- A live pose write each frame does not work, for two reasons:
  1. An element that inherits its joint id from an ancestor is skinned from the transform of that
     ancestor. A direct `ElementPose.degOff*` write on such an element renders as nothing.
  2. The old live clew rope solve reused scratch `Mat4f` matrices without a reset to identity. The output
     was wrong but looked plausible (see "Clew ropes").
- Shape keyframes avoid both problems. An element that a keyframe references gets its own joint through
  the animation-joint path of the engine. `tools/keyframegen` bakes the clew rope geometry offline. It uses
  the real `VintagestoryAPI.dll` primitives (`Mat4f`, `Quaternionf`, `ShapeElement`), so it matches how the
  game poses the model.
- The sail roots have three hand-authored keyframes each, at frames 0, 89 and 179. The engine interpolates
  linearly between them. Frame 0 = +90° (full port), frame 89 = 0° (dead ahead), frame 179 = -90° (full
  starboard). The range is not split evenly around frame 89, so the mapping is piecewise.
- The tool-baked clew rope portion samples a 15° grid and adds extra keyframes where the rope moves fastest
  (see "Bounce near full feather"). It bakes every sampled frame, not only the endpoints, because the solve
  is nonlinear. Elements that are absent from the current branch are not resolved, like any other
  unreferenced element in a keyframe.

#### Posing

- `EntityBehaviorSailTrim.Pose()` starts the animation and sets `RunningAnimation.CurrentFrame` to
  `FrameForAngle(CurrentAngleDeg)`.
- `FrameForAngle` is the piecewise inverse of the three authored keyframes, applied to the mirrored angle
  `-CurrentAngleDeg`. The authored keyframes swing the visual sail normal opposite to the cos/sin convention
  of `SailboatWind`. The mirrored lookup flips the sail and both clew sheets together and consistently,
  because each sheet was baked against the actual sail pose at that frame. The baked data stays unchanged.
- Vanilla uses the same technique to drive the weathervane flag frame from live wind. The mod therefore has
  no per-frame matrix math for the swing.
- The clew rope elements must still be listed in `requireJointsForElements`. They are the target of the
  animation, so their own keyframes do not trigger a joint. `requireJointsForElements` and a keyframe
  reference are two independent paths to the same joint assignment. Each element needs only one.
- The target angle is in `WatchedAttributes` (`dynamicwind:sailAngle`). It is therefore
  server-authoritative, synced and persisted with no extra code.
- Both sides ease their own copy toward the target at `SailboatTrimRateDegPerSec`. This keeps them
  converged without streaming the angle.
- Both sides scrub the same animation in `OnGameTick`. A frame scrub has no ordering race with the blend of
  the animator. It only has to happen before the next blend.
- `Pose()` checks `IAnimationManager.IsAnimationActive` every tick before the scrub.
  - Do not test `GetAnimationState(...) == null` instead. `GetAnimationState` reads the static table of
    every animation in the shape, so it stays non-null once the animator exists.
  - An earlier version gated `StartAnimation` on that null check. The animation then started only on the
    first tick. A re-tessellation rebuilds the animator with inactive `RunningAnimation` objects, and the
    animation never started again, with no crash and no log.
  - `IsAnimationActive` reads the real active flag. Vanilla `EntityBoat.OnRenderFrame` uses the same pattern
    to keep the weathervane animation running.

#### Trim controls

- **Ctrl+A/D while steering** is the only keyboard trim input. The old `[` / `]` keybinds are removed.
  - `SailboatWind.HandleCtrlTrim` reads `EntityBehaviorSeatable.ControllingControls`, the synced control
    state that the vanilla turn term also uses.
  - While Ctrl is held, it zeroes the turn term and sends A/D to `EntityBehaviorSailTrim.SetTrimIntent`.
  - It zeroes `trimIntent` whenever Ctrl is not held.
  - It runs before the furl gate, because trim works in every sail position.
  - The input is an **intent** (-1/0/+1), not an increment. The server integrates it. A lost packet
    therefore cannot accumulate drift, and the sail stops by itself on dismount or disconnect.
- **Right-click on a sheet handle** (`SheetLAP`/`SheetRAP`) nudges the trim by
  `SailboatSelectionBoxTrimStepDeg` (6x `SailboatTrimStepDeg`).
  - `boat-sailed-shape.json` adds the invisible elements `AngleSailsL`/`AngleSailsR` under `ORIGIN`. Their
    attachment points carry the two selection boxes.
  - The boxes hang on the hull, not on the rope. The knots are pinned to fixed anchors, so a hull box
    covers them at every trim angle and never swings away from the cursor. Two attachment points serve all
    branches.
  - Size matters. `EntityBehaviorSelectionBoxes` takes the box from the parent element of the attachment
    point. The knots alone are about 4x2.5x3 px, less than a third of a block, and easy to miss while the
    boat rocks.
  - `EntityBoat.OnInteract` already walks `SidedProperties.Behaviors`, so `EntityBehaviorSailTrim.OnInteract`
    receives the clicks with no patch.
- **Diagnostics:**
  - `/dwind sail` (client twin: `.dwind sail`) reports the whole chain for the boat that you sit in:
    behavior attached, swing animation active, angle moving. An inert control therefore points to one
    link.
  - `.dwind sailgraph` toggles a live Cairo HUD graph (`Client/Gui/GuiDialogSailGraph`). It scrolls the wind,
    trim and combined mult terms over the last 10 s, so you can check the trim curve while you sweep the
    sail.

#### Thrust model

- A Harmony postfix on `EntityBoat.SeatsToMotion` (`SailboatWind.TrimmedFactor`/`FactorForCosGamma`)
  multiplies the constant vanilla sail force by `1 + windBoost + angleBoost`. The two terms are independent
  of each other and of the boat travel direction.
- **windBoost** (`SailboatWind.WindBoost`) is linear in wind speed only. It is -15% in dead calm and +25% at
  the reference wind. It is not clamped above the "100%" reference speed, so a storm keeps raising it.
- **angleBoost** (`SailboatWind.AngleBoost`) is a function of `cosGamma` only. `cosGamma` is the alignment
  between the wind and the sail normal (`SailNormal`, hull-forward rotated by
  `EntityBehaviorSailTrim.CurrentAngleDeg`). The boat heading does not affect it.
  - +25% at pure tailwind, -25% at pure headwind, 0% at pure crosswind.
  - The headwind-to-crosswind half overshoots to a "tacking" bonus with a peak near +15%. A parabola gives
    this shape, and it is zero at both ends by construction.
- **Crosswind blend.** Past the tacking peak (`SailboatWind.SailboatTackBoostAngleDeg`, 45° trim),
  `SailboatWind.CrosswindBlendedAngleBoost` blends angleBoost toward `SailCrosswindEfficiency` (default 0%)
  as `|CurrentAngleDeg|` approaches full feather (90°).
  - The blend uses a square-root ramp. It leaves the raw curve quickly past 45° and flattens near 90°.
  - Reason: `cosGamma` reduces to `cos(psi - theta)`. `psi` is the wind angle relative to the ship yaw and
    `theta` is the trim angle. If `theta` is near 90° and `psi` is near ±90° (a real crosswind on the hull),
    `cosGamma` swings to a false ±1 from geometry alone. A nearly feathered sail catches almost no wind
    either way.
  - `SailCrosswindEfficiency` is the single knob for this behavior, for example a mild `-25%` penalty in
    place of a neutral `0%`.
- Vanilla zeroes `paddleForce` whenever the sails are up. With `sailPosition > 0`, the whole of
  `__result.X` is the sail term, so the scale is a complete substitution.
- `SailboatSailAngleEnabled = false` restores the old heading-vs-wind curve (tailwind +50%, headwind -10%,
  `LegacyFactor`) for existing worlds.
- Trim works in all three sail positions. Tacking is out of scope.
- `FactorForCosGamma` does not scale by `sailPosition`.
  - Half sail and full sail do differ. The vanilla base sail force (`EntityBoat.SeatsToMotion`) is already
    linear in `sailPosition`: `num4 * dt * sailPosition * 1.5f`. Half sail gets 1x and full sail gets 2x
    before the postfix runs.
  - An earlier version also multiplied by `sailPosition / 2.0`. Half sail then gave about a quarter of the
    full-sail thrust, and players saw a half sail that barely moved.
  - Furled (`sailPosition == 0`) is a pure on/off gate. `Postfix` returns before the sail force is replaced.

#### Shared readout

- `SailboatWind.Evaluate(boat)` is the general readout of this model for one boat. It returns
  `SailboatWind.SailState`: the raw `WindMult` and `TrimMult` and `CombinedMult = WindMult + TrimMult`.
  Neither term includes the `1.0 +` baseline that `FactorForCosGamma` applies for thrust.
- The `.dwind sailgraph` HUD and `EntityBehaviorSailTrim.UpdateBillow` (see "Sail billow intensity") both
  read it.
- `GetWindSpeedAt` runs the whole `OnGetWindSpeed` hook chain (front excess, orographic, occlusion), so it is
  not cheap. `EntityBehaviorSailTrim` computes the state once per tick (`LastState`). Callers do not
  evaluate it again.
- `Evaluate` and the thrust `Postfix` share one sample (`SailboatWind.SampleWind`). The speed comes from
  `GetWindSpeedAt` and the direction from `field.WindAt`. The `GetWindSpeedAt` vector can reach zero
  magnitude, which would zero the direction and `TrimMult` with it, at any trim or heading.

### Sail billow intensity

Do not confuse this with "Removed: panel billow" below, an abandoned approach.

- `EntityBehaviorSailTrim.BillowIntensity` (eased, 0..1) drives the `billowsail` frame-scrub animation.
- It reads `LastState.CombinedMult`, both terms. Wind speed still matters, because a becalmed but
  well-trimmed sail is a different case from a filled sail. Wind speed is just not the only factor, as it
  was in the old `lift * SpeedFactor(windSpeed)` calculation.
- 0% `CombinedMult` or less (bad trim, no wind, or both) shows no billow.
- `BillowMaxMult` (45%) shows a fully filled sail. It is 5 points below the realistic ceiling of about 50%,
  so a maxed-out sail clearly reads as full.
- The map goes through `sqrt`, not a linear curve. Most of the useful range of a modestly trimmed sail is in
  the bottom third of `[0, 45%]`. A linear map made those sails look almost the same as a luffing sail.
- Billow is zero when furled and when the legacy heading model is active, because there is no angle mult to
  read.
- Each sail-state change force-clears the `AnimationCache` of the entity.
  - `AnimationCache.LoadAnimatorCached` keys only on `entity.Code + shape base path`, not on
    `sailPosition`.
  - Without the clear, every re-tessellation after the first reuses the cached `RootPoses`/`RootElems` of
    one branch. Elements unique to another branch (its clew ropes, the billow panels) then get no pose and
    render at raw rest geometry.

### Mast and halyard

- The mast does not swing. `rotatesail` keys only the sail branch roots, `SparORIGIN`, the clew ropes and
  the pulleys.
- The halyard rope (`RopeKnot`/`HalyardForeMast*`) and the weathervane flag (`FlagWrap`/`Flag`) stay fixed
  with the mast. Earlier revisions swung `MastORIGIN` and counter-rotated `Mast7`. That rig is gone.

### Weathervane flag

- The flag (`FlagWrap`/`Flag`, on top of the mast) follows the true wind with no code of the mod's own.
- Vanilla `EntityBoat.OnRenderFrame` scrubs this animation to
  `atan2(CurrentWindSpeedClient.X, CurrentWindSpeedClient.Z) - boat.Yaw` every client frame. It does so only
  if the entity attribute `weatherVaneAnimCode` is set.
- The base `boat-sailed.json` ships `disabledweatherVaneAnimCode`, a key that vanilla never reads. This is how
  vanilla ships the feature switched off. `boat-sailed-sailtrim.json` adds `weatherVaneAnimCode: "weathervane"`
  to turn it on.
- `CurrentWindSpeedClient` is the vector that the client `OnGetWindSpeed` postfix of the mod rewrites. This
  is the same pattern as particles, foliage and snow.
- The flag is client-side and cosmetic.
- **Loop-wrap fix.** The vanilla `weathervane` animation (`shapes/entity/nonliving/boat/sailed.json`) has
  two keyframes: frame 0 (`FlagWrap.rotationY = -180`) and frame 35 (`rotationY = +180`), with
  `quantityframes: 36`.
  - The wrap segment of the engine (`ClientAnimator`, from the last keyframe back to the first) lerps the
    raw stored degree values, not the shortest path. From frame 35 to 0 it therefore spins the flag through
    a full 360° in one frame unit. -180 and +180 are the same angle.
  - The trailing `add` operation in `patches/boat-sailed-animations.json` sets
    `rotShortestDistanceX/Y/Z = true` on the `FlagWrap` of frame 35 only. This is a real
    `AnimationKeyFrameElement` field. `ElementPose.Add` then uses `GameMath.AngleDegDistance` in place of a
    raw lerp.
  - Frame 35 is the "current" side (`tf`) of the wrap segment, so the flag collapses that segment to its
    true distance of 0°. The main 0-to-35 span keeps its raw -180-to-+180 lerp, which sweeps the real 360°
    turn.
  - The flag must not go on frame 0. That would zero the main span and freeze the flag for most of the
    loop.

### Removed: panel billow

- A first attempt animated the curvature of the cloth by rotating panel joints of `SailUnfurled`/`SailHalf`
  from `lift`. Several panels went missing or misshapen, so it was removed.
- Do not bring back panel rotation without a remodel of those sections. The problem needs a redesign, not
  tuning.

### Clew ropes

The `rotatesail` animation holds the baked clew rope rig (see "Sailboats"). The old live solver,
`src/Entities/ClewRopeRig.cs`, is removed.

#### Rig layout

- Each sheet runs from a lower corner of the sail down to a fixed knot on the deck.
- In the shape, the root of the chain is at the clew, under the sail. It swings with the sail. The free end
  must stay pinned. This is the easy direction: aim the root at the fixed anchor and stretch it to reach. No
  inverse kinematics is necessary.
- One rotation and one `stretchY` keyframe on the root drive every segment. The bones below it are plain
  `[0,16,0]` steps with no rotation of their own. Rotation and scale propagate down the pose tree to
  everything under the root.
- That propagation also hits the pulley block partway down the chain, so the pulley has its own keyframe
  track.

#### Pulley block

- The pulley gets the reciprocal of the root stretch (`1/scale`) as its own `stretchY`. It rides the rope
  and does not stretch with it.
- The pulley also gets an `OffsetY`: `PulleyLiftPerScaleUnit * (scale - 1)`. The ramp is symmetric and not
  clamped. The chain runs `[0,16,0]`, so +Y points down the rope.
  - Negative moves the pulley up the chain, toward the root.
  - Positive moves it down the chain, away from the root.
- Reason: a fixed `[0,16,0]` step cannot absorb the length change of the rope.
  - When the rope compresses near one trim extreme, the pulley rides into the deck knot or post.
  - When the rope extends near the other extreme, the pulley clips through a different post farther fore.
  - Both are one problem in opposite directions. An earlier version clamped to the compression side only
    and left the extension side unsolved.
- The pulley is keyed at every sampled frame, like the root. Neither its scale nor its offset is linear in
  the trim angle.
- The terminal knot mesh has no keyframe. It rides the rope. An earlier version counter-rotated it to a
  fixed rest orientation (see the header comment of `tools/keyframegen/Program.cs`).

#### Keyframe axis rule

- A keyframed offset, rotation or stretch must always give all three axes. Write the identity value for an
  unused axis (0 for offset and rotation, 1 for stretch).
- `AnimationKeyFrameElement.PositionSet`/`RotationSet`/`StretchSet` become true when any one axis of the
  group is present. `Animation.lerpKeyFrameElement` then reads `.Value` on all three `double?` fields of
  that group.
- If only `offsetY` is present, `lerpKeyFrameElement` throws `Nullable object must have a value` on every
  tick that interpolates the element. For a swinging rig that is constant, not rare.
- `tools/keyframegen/Program.cs` always writes the full axis triple. Do not drop an all-zero or all-one
  axis when you edit baked keyframes by hand.

#### Exact solve

- The solve of the root is exact, not axial. Aiming the local +Y of the root at the anchor leaves each knot
  up to a third of a block off at full trim, because the knots hang a few pixels off the centerline.
- The aim targets a vector `u`:
  1. The scale follows from `|S*u| = |d|`.
  2. The rotation is the rest orientation composed with the minimal rotation that carries the scaled offset
     onto the target.
- **`u` is the natural, unstretched reach of the chain, not the anchor position.**
  - An earlier version derived `u` from `anchor position - root pivot`. That is valid only if the natural
    rest length of the rope already matches the anchor. It does not.
  - A direct measurement composed the real element chain: the authored rest transform of the root, the
    plain `[0,16,0]` segments, down to the true terminal element. The gap between rope and anchor was about
    0.4 to 1.5 blocks for every branch. It was present at frame 89 (angle 0, scale 1), so the cause was not
    "too little stretch". The detachment grew away from rest, because the error scaled with `s`.
  - The fix derives `u` from the natural rest position of the chain. The rotation now carries the true
    chain direction onto the true anchor direction. The scale stretches the true rest length to the true
    anchor distance.
- `WalkToTrueLeaf` finds the end of the chain. It walks down from the root through the real children.
  - At a fork, it takes the child that is not the pulley. In `SailFurled`, the pulley branches off as a
    sibling of the true terminal segment, so it is not always an ancestor of the end. A naive "always take
    child[0]" walk picks the wrong branch there.
  - It never descends into the pulley, even if the pulley is the only child. The pulley is a decorative
    rider grouped under a real rope segment, as on a real block and tackle. That segment is the terminus.
  - An earlier walk treated a lone pulley child as the terminus and needed a `Sheet.FixedTail` split to
    compensate. That reduced but never closed the `SailUnfurled` gap (about 0 to 0.28 blocks), because it
    solved for the wrong point.
  - The same `RestChainMatrix` helper that composes the ancestor chain also composes the descendant path
    down to the leaf.
- The reach uses the **far corner** (`To`) of the leaf, not its origin. A terminal segment is a box with
  real size past its origin (about 4 px), and that extent stretches with the rest of the chain. An
  origin-only reach under-counts the natural reach. `Solve()` then over-stretches, and the rope visibly
  overshoots the anchor.
- `Sheet.FixedTail` and the quadratic scale solve in `Solve()` remain for a future topology. With a zero
  tail they reduce to the simple ratio. Nothing sets the tail now.
- **The anchor end had the same corner mistake.** The anchor capture used the local origin `(0,0,0)` of the
  anchor element, which is one corner of the deck knot box.
  - The fix uses the center of the face of the anchor box that is closest to the natural rest position of
    the rope root. The code compares all 6 face centers.
  - The two deck anchors are rotated about 10° and are not identical, so a hardcoded "fore" axis would differ
    per anchor.
- Result: the gap is exactly zero for all three branches at every baked frame. The true-chain check (below)
  confirms this, not only the self-consistency of `Solve()`.
- The rest pose (frame 89, angle 0) reproduces vanilla exactly for all three keyframed elements (rotation
  about 1e-6°, scale about 1.0000000). Nothing shifts on load. This holds against the real chain too.

#### Frames, anchors and units in keyframegen

- The tool captures anchors once per branch, at rest. It lifts them into the parent space of `MastORIGIN`,
  the nearest frame that does not move when the rig swings, so a deck knot is fixed there by definition.
- It walks the parent links from the clew root up to the rotator. The nesting of the shape can therefore
  change without the tool knowing the bone names in between.
- The deck ends of the three branches differ by about 1 px. One shared anchor would make the knot jump when
  the sail furls, so each branch has its own capture and its own keyframe track.
- Frame math goes through the primitives of the engine (`ShapeElement.GetLocalTransformMatrix`, `Mat4f`,
  `Quaternionf.RotationTo`), so it matches how the renderer poses the model. All values are therefore in
  blocks, not shape pixels.
- The one exception is the Rx*Ry*Rz Euler extraction. The engine has `Quaternionf.ToEulerAngles`, but it
  returns a ZYX yaw-pitch-roll triple, while `ShapeElement` composes Rx*Ry*Rz. Feeding one into the other
  would skew the rope.
- **`GetLocalTransformMatrix` does not reset its `output` matrix to identity.** It multiplies Translate,
  Rotate and Scale onto the current contents.
  - A scratch matrix reused across loop iterations compounds stale data from the previous element. The
    result looks reasonable but is wrong, for example a small nonzero rotation at rest where the correct
    value is exactly zero.
  - The old live `ClewRopeRig` and the first draft of `keyframegen` both had this bug.
  - Every `GetLocalTransformMatrix` call in `keyframegen` calls `Mat4f.Identity()` on its scratch matrix
    first.

#### The SailRoot offset

- The hand-authored `rotatesail` keyframes swing `SailFurled`/`SailHalf`/`SailUnfurled` directly, three
  keyframes each at frames 0, 89 and 179. `MastORIGIN` has no keyframes.
- Each of those keyframes sets a `rotationY` and also a small `offsetX`/`offsetY`/`offsetZ` of up to 4 px.
  The offsets differ between frame 0 and frame 179. Example for `SailHalf`: `(-4,0,0)` at frame 0 and
  `(0.6,0,-4)` at frame 179. The offset corrects for the pivot. These elements turn about their own
  `rotationOrigin`, not the true mast axis.
- `keyframegen` first injected only `degOffY = angleDeg` at this node. The rotation was correct, because
  `FrameForAngle` is the exact inverse of the linear `rotationY` lerp of the engine. The offset was missing.
  - That matched only at frame 89, where the offset is zero. Elsewhere the solve aimed from a rope root that
    was not where the mesh rendered, worst near the extremes. In game, the clew ropes detached from their
    deck knots except dead ahead.
  - The fix interpolates the same offset (`Branch.Frame0Offset`/`Frame179Offset`) with the frame-fraction
    lerp of the engine. It sets the offset as `translateX/Y/Z` with `degOffY` on the same injected
    `ElementPose`, as the real keyframe does.
  - The values are hardcoded per branch from `boat-sailed-animations.json`. Keep both in sync if the swing
    is authored again.
  - The corrected curve is sharper than the old one, so the bake needed adaptive density (next section).

#### Bounce near full feather

- The tool recovers the rotation of the root with a raw Rx*Ry*Rz Euler decomposition. If `cos(degY) != 0`,
  it has two valid solutions. The other one is `degY' = 180-degY`, `degX' = degX+180`, `degZ' = degZ+180`, all
  wrapped.
- `ToEulerXYZ` picks the solution closer to the previous baked frame of the same element. The walk starts at
  the stable rest pose (angle 0) and goes outward in each direction separately. It never starts at an
  extreme, where nothing anchors the choice.
- This fix is necessary. The port sheet of `SailHalf` has a `dirFrom`/`dirTo` dot product as low as 0.24
  mid-sweep.
- It did not cause the visible bounce near ±90°, however. The wrong solution is always several hundred
  degrees away and is never picked.
  - The correct solution itself changes up to 85° within one 15° step near full feather on one side. There,
    the `dirFrom`/`dirTo` dot product drops from about 0.6 to about -0.4 over the last two 15° steps.
  - This is real, accelerating motion as the rope runs out of slack. The coarse grid under-samples it.
- `BakeStepDeg` (15°, 13 base keyframes) is not tightened uniformly. Each sail-state change rebuilds the
  `AnimationCache` of the entity and processes the full keyframe set again (see "Sail billow intensity"). The
  keyframe count is therefore a recurring cost during play, not a one-time load cost.
- `RefineSide` densifies the grid locally. It is an adaptive bisection pass, run for each branch and each side
  (positive and negative) from the angle-0 anchor.
  - The criterion is the rendered position gap that the linear interpolation of the engine produces between
    two adjacent baked keyframes (`PositionThresholdBlocks`, 0.04 blocks).
  - For each adjacent pair, `SolveAngle` solves the exact midpoint frame. `LerpRaw` reproduces what
    `lerpKeyFrameElement` renders there: a linear interpolation of the baked rootRx/Y/Z and scale of the two
    neighbors at the true fractional frame. `ReconstructPos` turns both into 3D positions for comparison.
  - If the gap exceeds the threshold, the pass inserts the midpoint angle. It skips a midpoint that rounds
    to the same integer frame as a neighbor, because frame resolution is exhausted there. It repeats until
    stable or until `MaxRefineIterationsPerSide`.
- An earlier pass measured the summed |Δrotation| in Euler degrees (threshold about 15°). That proxy failed
  both ways.
  - Euler angles can change sharply near a near-singular aim even when the true position error is small.
    The pass then wasted keyframes.
  - A bounded angular step does not bound the rendered position step, because of the lever arm and the
    interpolation nonlinearity. The pass then left a visible detachment. This caused a reported "clew rope
    detaches from its knot" bug.
  - The position criterion fixed the detachment and cut the keyframe count to about 29 across all three
    branches. The degree pass had 47, and the original fixed scheme had 19.
- The density follows what each branch, side and sheet needs. Curvature is not symmetric between port and
  starboard, and its location is not fixed. Each sheet goes taut on a different side of the swing.
- `KFGEN_RESIDUAL=1` (any value) makes the tool check two things at every baked frame:
  1. The emitted rotation and scale reconstruct the target of `Solve()` within 1 mm. This is a tautology by
     construction. It catches only an implementation bug in `Solve()`.
  2. A true-chain check composes the real element chain (solved root rotation and scale, plain intermediate
     segments, the leaf from `WalkToTrueLeaf`) and compares its position with the anchor. This check found
     the `u` bug above, while check 1 passed. Self-consistency is not correctness.

### Weather coupling

- `WeatherCoupling` is a Harmony postfix on `WeatherSystemBase.GetRainCloudness`. It raises cloudness and
  rain inside lows and lowers them in highs. Storms form in **low** pressure, and highs are fair-weather
  subsidence, as on real synoptic charts (see [noaa.gov/jetstream/wxmaps](https://www.noaa.gov/jetstream/wxmaps)).
- Lows also add circulation, so storms come with stronger, swirlier wind.
- The coupling is **multiplicative**, not additive:
  `__result *= exp(clamp(P) * typeMult * PrecipLogGain)`. A low scales the vanilla
  cloudness up, and a high scales it down. Low and high are exact reciprocals.
- The vanilla field already has organic broad-scale texture. Modulating it gives patchy bands inside a storm
  and patchy clearing inside a high with no extra noise map. `WindField.CellWeatherNoise` is removed, and so
  is `WindField.StormBiasAt` before it.
- The coupling is sign-safe by construction. A high can only scale cloudness down. A subtracted zero-mean
  noise could raise it over half of the footprint of a high, which was a real bug.
- `WindField.FrontRegimeBiasAt` weights the low side of the exponent by front type: occluded > cold > warm >
  stationary. `StormLikelihood` scales that weight, so an immature low does not get full intensity.
- **Consequence:** the coupling is proportional, so a region that vanilla left dry stays dry. A pressure
  system modulates an existing moisture pattern. It does not invent one.
- There is **no upper clamp** on the result.
  - Vanilla clamps where it needs to. `Event_OnGetClimate` writes `Clamp(cloudness, 0, 1)` into
    `RainCloudOverlay` and `Clamp(cloudness - 0.5, 0, 1)` into `Rainfall`.
  - `GetPrecipitation` is `Max(0, cloudness - 0.5)` with no ceiling. A cloudness cap of 1 here would cap
    precipitation at 0.5 and flatten every storm core and the red band of the radar.
  - Headroom above 1 makes an intense low read as intense. The lightning rate is
    `distantLightningRate x RainCloudOverlay`, linear in cloudness, so this also sets how often distant
    thunderstorms fire.

### Humidity

- `WindField.HumidityAt` is a deterministic sum in [0,1]:
  - A terrain baseline (`TerrainHumidity.WorldgenBaselineAt`): the stable vanilla `WorldgenRainfall` and a
    small forest-density nudge. It uses worldgen values, not live weather, so it does not count the
    coupling above twice.
  - Water proximity.
  - The signed pressure term (+ low, - high).
  - Low-amplitude noise, salted differently from the `Meander` call of the jetstream so the two do not
    correlate.
- **Humidity does not write `climate.Rainfall`.** In a live lookup, vanilla stores the precipitation
  intensity there, and the rain particles read it. An earlier version blended humidity into it (0.7). Rain then
  fell under a clear radar, and storms fell weaker than the radar showed.
- Two consumers, each with its own gate:
  - `Client/Patches/HudClockHumidityPatch` adds a separate "RH: NN%" line to the third-party HUD Clock mod
    (config `HumidityHudClockLineEnabled`).
  - `Compat/ImmersiveBodyTemperatureCompat` feeds humidity into the discomfort and wetness-drying math of
    that mod (config `HumidityBodyTempCompatEnabled`, see "Dependencies").

### Cloud and precipitation drift

`WeatherCoupling.DriftPrefix` and `WindField.CloudDriftAt` move the precipitation pattern with the wind.
`CloudRendererPatch` moves the clouds at the same velocity.

- The vanilla precipitation noise barely moves and never follows the wind.
  - `getPrecipNoise` samples at `posX/18 + totalDays*18` and has **no time term on Z**. The pattern
    therefore slides due West at a hardcoded **324 blocks/day** (13.5/hour). It never moves north or south
    and ignores the wind.
  - That is about 30x slower than cells advect (`AdvectionSpeed`, 400 blocks/**hour**).
  - The third noise axis (`totalDays*4` at octave frequency 1/150) decorrelates only over **about 37
    game-days**, so one pattern can sit overhead for months.
  - This became visible once precipitation went multiplicative, because the vanilla noise is now the
    visible texture.
- A Harmony **prefix** shifts `posX`/`posZ` by the accumulated wind drift before vanilla samples. Sampling
  upwind makes the pattern travel downwind. The prefix also subtracts the vanilla westward term, so the
  wind is the only thing that moves the pattern.
- `conds`/`wgenRain` stay unchanged. The underlying climate of a region stays put. Only the weather over it
  moves.
- The drift is a time integral of the base flow, so the server accumulates it
  (`WindFieldSimulation.AccumulateCloudDrift`). It samples the global jetstream bearing at a reference
  position. An offset that depends on position would shear the noise field instead of moving it.
- `WindFieldState` syncs it (`DriftX/Z` and `DriftVelX/Z`, re-based to the cell anchor on the wire). The
  client extrapolates it linearly, as it does cell positions, so the radar and the real rain agree.
- The drift has its own timestamp (`WindField.CloudDriftHours`). It does not use `AnchorHours`, because the
  cell anchor moves on every spawn and expiry.
- `Save`/`Load` persist the drift, and it re-anchors with the cells on reload or after an empty-server gap.
  Otherwise the texture would snap back to its origin or jump thousands of blocks on the first tick after a
  gap.
- The postfix reads the true position through Harmony `__state`. Pressure cells live in world space, not in
  the drifting frame of the noise field.

### Worldgen climate window

The client game has no climate for a map region that it did not load. A lookup there returns one fixed value.

- The server computes the worldgen climate with a private copy of `GenMaps.climateGen`
  (`TerrainSystem/WorldgenClimateSampler`). It makes the same call as `GenMaps.OnMapRegionGen`, so the values
  match the climate map that the region gets later. It does not apply the climate that story locations force.
- **The copy is necessary.** The generator holds its random seed in a field, and the world generation thread
  uses the original. A call on the shared object can corrupt world generation. One sampler serves one thread.
- `TerrainSystem/ClimateGrid` holds one temperature byte and one rainfall byte per 64-block node, ±48 tiles.
  The server sends it on join and again after `ResendDistance`, as it does for the terrain window.
- `Client/FarClimate` turns a node into a `ClimateCondition`. The season and the weather come from the
  `GetClimateAt(pos, baseClimate, mode, totalDays)` overload.
- `ClimateGrid` and `TerrainHeightGrid` share the window math and the wire form through `TerrainSystem/GridWindow`.
- Consumers: the Doppler radar and `FarCloudRainPatch`. Both use the window only where the client has no map
  region.

### Fronts

`FrontComputer` and `FrontMapLayer` draw the fronts.

- `FrontComputer` traces pure contour geometry: points, arc length and a facing reference for each
  `FrontLine`.
- `FrontMapLayer` renders the geometry procedurally as vector shapes, not icon sprites.
  - The stroke is continuous. Thin quads bridge every fine-sampled segment, so the line follows the curve
    exactly at any bend. Angle-lerped fixed-size icon tiles gap or overlap there.
  - Periodic decorations come from procedural `MeshData` (`Utils/ShapeMeshUtil.cs`) and
    `Utils/FrontColors.cs`. Cold fronts get cobalt triangles (`FrontColors.ColdBlue`). Warm fronts get
    crimson half-discs (`FrontColors.WarmCrimson`). Stationary fronts alternate both. Occluded variants use
    alizarin purple (`FrontColors.OccludedPurple`, a blend of the two). The cobalt and crimson are the same
    colors that tint high and low pressure wind arrows.
- Only **low** cells carry fronts. A high is fair-weather subsidence with no frontal boundary. It still gets
  an H marker.
- A moving, open-wave low renders the classic Norwegian cyclone pair:
  - A warm front that leads the direction of travel of the low (`atan2(VelZ, VelX)`).
  - A cold front that trails it.
  - An earlier design drew only one of the two, or used a fixed compass or jetstream direction.
- `WindField.WaveFrontTiltAngle` tilts each front off the travel axis toward its real-world side. The warm
  front tilts poleward, where warm air overruns. The cold front tilts equatorward, where cold air digs in.
  `WindField.PolewardZSign` and the real latitude set the sides. The result is the asymmetric "comma"
  shape, not two lines exactly opposite each other.
- Each line is the elliptical **edge** of its side of the low (`EllipseGeometry.RadiusToward`, with
  `RadiusMinor` and `Orientation`). No line splits through the middle of the low or starts at a point.
  - `FrontComputer.BuildLeadingEdgeArc` traces the edge across ±`ArcHalfAngle` around the bias angle of the
    side: a cap over the whole front-facing side of the low.
  - For an isolated cell, its own reach (`WarmFrontReach`/`ColdFrontReach`) scales the boundary radius.
- If the cell overlaps another significant cell (`FrontComputer.HasSignificantOverlap`, a plain
  distance-vs-combined-radius check), the single-cell ellipse no longer matches the summed field.
  - `FrontComputer.BuildFrontLineViaOverlap` then traces the real combined pressure field with marching
    squares over a small local grid around the pair (`Utils/MarchingSquares.cs`).
  - The level is `|Strength| * PressureFalloff(reach²)`. That equals the analytic radius scaling, and the two
    agree exactly at reach = 1.
  - The trace keeps the same bias-angle wedge and chains the segments into one polyline
    (`MarchingSquares.ChainSegments`). Front lines need arc-length order for their decorations.
  - Isolated systems are the common case, because `MaxActiveCells` is low and the spawn logic keeps new
    cells apart. They never take this path.
- Two earlier approaches failed. Do not bring them back without a fix for why they broke:
  - A Bezier join between neighboring fronts self-intersected or collapsed when systems sat close together.
  - A free march with a sine "wobble" for texture read as jagged noise at synoptic scale.
- Stationary and occluded fronts render a **single** line. A real stationary or occluded front is one
  boundary, not a warm and cold pair.
  - They take their bias angle from a nearby cell: the bearing to the neighbor, or the catch direction.
  - They never draw an explicit curve to that cell.
  - They use the same isolated/overlap dispatch as warm and cold fronts.
- `WindField.FrontRegimeBiasAt` weights precipitation type toward exactly the axes that the front lines draw
  (`WindField.MovingFrontAngles`, which `FrontComputer` also calls):
  - Occluded: the single catch or equatorward axis.
  - Stationary: the bearing to its nearest other significant cell.
  - Moving: both the leading (warm) and trailing (cold) axes.
  A separately chosen geography split could drift out of sync with the drawn fronts. The old
  poleward/equatorward convention did, once fronts switched to leading and trailing the travel of the low.
  See "Weather coupling" for how this weighting scales the low side of the cloudness exponent.

### Pressure falloff shape

- `WindField.PressureFalloff` decays the pressure of a cell as `exp(-√norm2)`. It is not the gaussian
  `exp(-norm2)` that the circulation and steering terms use.
- Both agree exactly on the elliptical boundary of the cell (`norm2` = 1, e⁻¹ ≈ 0.37). They differ in the
  tail.
- Front lines are drawn at `radius x reach`, and reach grows to `MaxFrontReach` = 3, so `norm2` = 9.
  - A gaussian gives e⁻⁹ ≈ 0.0001 there. The pressure differential along a mature front was four orders of
    magnitude down. Weather coupling, isobars, map tint and gradient wind were all effectively dead there.
  - `exp(-√norm2)` gives e⁻³ ≈ 0.05, about 500x stronger.
- The falloff was already elliptical (`EllipseGeometry.Norm2` divides along-stream by `RadiusMinor` and
  cross-stream by `Radius`). The dead far edge came from the gaussian tail, not from a circular shape.
- The overlap-trace level in `FrontComputer` must go through `PressureFalloff`
  (level = `|Strength| * PressureFalloff(reach²)`). A hardcoded formula would put the traced contour at a
  different radius than the analytic arc that it falls back to.

### Isobars

- `FrontMapLayer` draws the isobars, in the same layer as the fronts. `FrontMapLayer.ComputeIsobars`
  computes them, separately from markers and fronts (`FrontComputer.Compute`).
- Isobars cover the whole viewport, so no single-cell analytic shortcut exists. Marching squares
  (`Utils/MarchingSquares.cs`) traces them over the real combined pressure field (`WindField.CellPressureAt`,
  cells only). That is the whole horizontal pressure field minus the altitude lapse.
- The grid coarsens like the grid of `DopplerRadarMapLayer`: a fixed base step, doubled whenever the visible
  area would exceed a cell budget. Resolution therefore drops when you zoom out.
- Isobars surround every significant cell, highs included, as on a real chart. Both signs are traced at
  each level.
- Levels are a fixed absolute pressure step apart (`FrontMapLayer.IsobarStep`), as on a real chart. A weak
  system shows one or two wide rings, and a strong one shows many tight rings. That density difference is a
  feature. Do not normalize it.
- Raw marching-squares segments are drawn directly. Isobars have no decorations along their arc length, so
  they need no chaining.
- `FrontMapLayer` draws them first, faint, with alpha fading per ring outward from the innermost. They read
  as background behind the front lines and markers.

### Front reach

- The cold and warm sides of each low carry their own radial reach multiplier
  (`PressureCell.ColdFrontReach`/`WarmFrontReach`, starting at 1).
- `WindFieldSimulation.ApplyOcclusion` grows them every hour. The cold side grows faster
  (`ColdReachGrowthPerHour`) than the warm side (`WarmReachGrowthPerHour`), because real cold fronts move
  faster. The two sides therefore expand at different rates.
- `DeltaTSlowdownScale` scales the growth of each side against the `AirMassTemp` of the other cell on that
  side (`FindNearestCellOnSide`).
  - A similar air mass offers little resistance, so the front advances near its base rate.
  - A very different air mass slows it.
  - With no cell on a side, the side grows at the base rate.
- `FrontComputer.BuildLeadingEdgeArc` scales the arc radius of each front by the reach of its side (see
  "Fronts"). A moving wave low always draws both fronts, so both reaches are visible at once.
- `ColdFrontReach` also drives the occlusion catch check below.

### Front occlusion

- Occlusion is a real two-cell event. The advancing cold front of a low catches another pressure cell (low
  or high) that `FindNearestCellOnSide` finds equatorward of it. It is not a fixed ratio against its own warm
  front and not an age timer.
- `WindFieldSimulation.ApplyOcclusion` registers a catch when both conditions hold:
  - `ColdFrontReach` exceeds `OcclusionCatchMinReach` (1.15x). Cells are sized to overlap into broad blobs,
    so a fresh cell can already overlap a neighbor at reach 1. This guard prevents an instant catch.
  - The distance to the equatorward cell is less than
    `OcclusionCatchRadiusFactor x ColdFrontReach x own Radius + OcclusionCatchTargetRadiusFactor x target Radius`.
- The relative `AirMassTemp` of the two cells sets `PressureCell.OcclusionKind` (1 = cold, 2 = warm), as in
  real synoptic classification.
  - If the catching air is colder than or equal to the caught cell, the occlusion acts like a cold front
    and draws triangle pips.
  - If it is warmer, the occlusion acts like a warm front and draws half-disc bumps.
  - Both use `FrontColors.OccludedPurple`, not cobalt or crimson.
  - `OcclusionKind` 0 (unset, for example in an old save) falls back to alternating triangles and half-discs,
    in purple.
- After the catch, storm likelihood drops hard, and the remaining lifetime is cut to `OcclusionDeathSpeedup`
  (40%). Occluded lows die faster, like real decaying cyclones.
- `PressureCell.OccludedUntilTotalHours` is also a one-shot latch, so a cell occludes only once.
- This is not related to indoor and underground occlusion below. Only the name is shared.

### Indoor and underground occlusion

- This mechanic is separate from front occlusion. Config `OcclusionEnabled` gates it.
- `DynamicWindModCommon.ComputeWindSpeed` multiplies wind speed by `OcclusionFactor(pos)`, which reduces or
  zeroes wind for enclosed or underground positions.
- If `OcclusionRoomsZeroWind` is set and the room registry puts the position inside a room, the wind is
  zero.
- Otherwise the factor comes from the sun-exposure light level, scaled against `OcclusionLightThreshold` and
  shaped by `OcclusionSharpness`. A value above 1 keeps near-open spots closer to full wind.
- `OcclusionMinFactor` is the floor, so a fully enclosed space never reaches exactly zero through this path.
- Ambient and UI wind queries skip it (`IsAmbientPlayerQuery`).

### Air-mass temperature

- Each `PressureCell` carries an intrinsic `AirMassTemp` in [-1, 1] (cold to warm). It does not depend on
  whether the cell is a low or a high. A cold low and a warm high can both exist, like a polar low or a
  subtropical high.
- The spawn sets it once, from three inputs:
  - Birth latitude: colder toward the poles.
  - Season at the birth position (`Calendar.GetSeasonRel`, already hemisphere-aware).
  - Random jitter.
- `WindField.CellTemperatureAt` blends the `AirMassTemp` of nearby cells, weighted by falloff x |strength|.
  It drives the temperature shift in `DynamicWindModCommon.OnGetClimate` (`FrontTemperatureMax`). The old
  assumption that low pressure is always hot is gone.
- Same-type cell merging is removed. It interfered with the occlusion catch-target search. Spawn rate and
  despawn distance already bound the active cell count.
- `AirMassTemp` also biases advection. `WindFieldSimulation.Advect` (through `AirMassBiasedAngle`) rotates
  the target advection bearing of a cell toward the pole (warm) or the equator (cold).
  - The maximum is `AirMassTempMoveBiasMaxAngle` (about 25°), scaled by `AirMassTemp` and
    `WindField.PolewardZSign`.
  - This mirrors how `SeasonalBiasZ` tilts the base jetstream angle. It does not push a raw Z velocity, so
    the bias stays relative to the local flow.
  - It applies to every cell, low or high, whenever `AdvectWithWind` is on.
- `WindFieldSimulation.Spawn` pre-biases its upwind aim the same way. It estimates the `AirMassTemp` of the
  new cell at the anchor. A cell that is always warm or cold therefore still drifts back through the player.

### Removed: terrain-thermal seeding and heat and cold waves

- Mobile cells used to spawn at terrain and water thermal hotspots. Rare heat-wave and cold-wave highs used
  the same water-only siting path.
- Both were deleted. Terrain-driven cell formation made no sense once cells became synoptic-scale, and the
  water-only gate locked out inland players.
- **Every mobile cell now comes from the jetstream spawner (`WindFieldSimulation.Spawn`).** `TerrainThermal`
  is a static temperature field (next section) and spawns nothing.
- Do not bring back either feature without a new design.

### Terrain thermal temperature and sea breeze

`TerrainThermal` and `WindField.TerrainTempFunc` provide the terrain signal.

- The terrain signal is a near-surface **temperature anomaly in °C** (`TerrainThermal.TemperatureAnomalyAt`,
  + = warmer than ambient). It is not a pressure term.
- Warm, sun-exposed dry land is always warmer than its surroundings.
- The sign of water is **seasonal**, as in real air and water contrast:
  - In the warm season, water is cooler than the land beside it. This gives the marine layer and the sea
    breeze.
  - In the cold season, relatively warm water is warmer than the frozen land beside it. This gives real
    nor'easters, polar lows and lake-effect systems.
  - `TerrainThermal.SeasonWarmthAt` blends the two continuously with the same cosine as the other seasonal
    lookups. Shoulder seasons taper toward neutral and do not flip.
- Time of day and temperature modulate the anomaly.
- The magnitude for water scales with **depth**: sea level minus the `GetTerrainMapheightAt` seabed, full at
  `WaterFullDepth` (about 20 blocks). Shallow coasts read near neutral.
- The water term is **stronger at night**, when the land stops radiating. That reverses the coastal flow into
  a night-time land breeze with no extra code.
- Two consumers read `WindField.TerrainTempFunc`. Each side sets it from its own surface height and
  `GetClimateAt`/season, cached (see `ThermalCache` below).
  - The climate temperature shift in `DynamicWindModCommon.OnGetClimate` (`ThermalTemperatureMax`).
  - The **sea-breeze wind** term in `WindField.WindAt`. It is a thermally direct circulation that blows
    toward warmer air, up the temperature gradient and into the thermal low. `SeaBreezeGain` scales it and
    `SeaBreezeMaxWind` caps it.
- **It no longer feeds `WindField.PressureAt`.** The old static pressure baseline (`ThermalPressureFunc`,
  `ThermalStaticScale`) is removed. A pressure system pinned to the ground is unphysical. The temperature
  field drives the coastal flow directly, which is the primary physical form and one fewer indirection.
- Horizontal pressure is therefore purely synoptic (moving cells), with the altitude lapse on top.
- For speed accounting, the sea breeze counts as direction only. `ComputeWindSpeed` measures the front
  excess from the cells-only magnitude, so the ever-present coastal gradient steers the wind everywhere
  without raising average speed outside a real pressure system.
- `DynamicWindModCommon.OnGetClimate` calls the thermal lookup, which calls `GetClimateAt`. A `[ThreadStatic]`
  re-entrancy guard prevents infinite recursion.

### Real latitude

- The climate latitude of Vintage Story is not one equator at the map center with poles at the edges. It is
  a repeating triangle wave in world Z.
  - The period is `4 x polarEquatorDistance`. That world-config value defaults to 50000 blocks.
  - A per-seed offset shifts the phase.
  - Poles and equators therefore alternate across the map.
- `WindField.LatitudeFunc` is a thin wrapper around the game's own `Calendar.OnGetLatitude(z)` on each side.
  The period and phase cannot be derived from `MapSizeZ`, so the mod never reimplements it.
- World generation connects the function asynchronously, so the wrapper checks it on every call. It does not
  capture it once.
- `WindField.PolewardZSign(z)` differentiates it numerically to find which local direction increases
  `|latitude|`. "Poleward" therefore flips correctly every `2 x polarEquatorDistance` blocks, not once at the
  map midline.
- The birth-latitude term of `WindFieldSimulation.ComputeAirMassTemp` uses the same function.
- If `LatitudeFunc` is not connected yet, the code falls back to the old map-midline heuristic
  (`MapCenterZ`).

### Seasonal jetstream bias

- The westerly base flow tilts north or south with the seasons: poleward in summer, equatorward in winter. A
  northern-hemisphere section is southwesterly in summer and northwesterly in winter. A southern section is
  the mirror.
- One signed factor, `WindField.SeasonalBiasZ` in [-1,1], adds to the base jetstream angle. The maximum
  (`SeasonalBiasMaxAngle`) is a magic number of 60°. Only the `SeasonalBias` on/off toggle is config.
- The server computes it each tick from `Calendar.GetSeasonRel` and `GetHemisphere` at a reference position:
  `summerness = cos(2π*(seasonRel - 0.597))`, times the poleward Z sign (north pole = -Z, south pole = +Z).
  `WindFieldState` syncs it.
- It is **globally uniform**. VS offsets southern-hemisphere seasons by half a year (`GetSeasonRel` returns
  `(YearRel+0.5)%1` there), so the hemisphere flip and the season offset cancel. One reference sample is
  correct everywhere.
- `/dwind debug` shows it.

### Pressure dynamics

`WindFieldSimulation` evolves the cells. Nearly every rate and strength below is a magic number, not config
(see "Conventions"). The cells are a living field, not static gaussians.

- **Advection.** Each server tick, a cell eases its velocity toward the local background wind
  (`WindAt(x,z,t,excludeCell)`, without itself). The approach is exponential at `VelocityEaseRatePerHour`,
  which gives real inertia. The cell stores its current velocity, so the client extrapolates linearly between
  snapshots. `AdvectionSpeed` is blocks per game hour per unit of wind. If advection is off, cells use the
  fixed jetstream velocity.
- **Dispersal.** Each hour, the radius of a cell grows and its strength decays. A cell expires when its
  strength falls below `MinStrength` or when it reaches its lifetime limit. Systems therefore spread out and
  fade.
- **Bernoulli.** Flow faster than nominal lowers the pressure of a cell (toward low, +). Stagnant air raises
  it. The simulation samples it once per tick from the same background wind, with no recursion.
- **Altitude lapse.** `WindField.PressureAt(x,y,z,t)` adds a vertical term. Real air pressure falls with
  height, which reads as "more low" (+). The term reaches +`AltitudeMaxDrop` (0.5 = -50%) at the build ceiling
  and is 0 at or below sea level.
  - It is vertical only, so it never changes the wind. It changes only the displayed and weather-coupled
    pressure. The map tint, `WeatherCoupling` and `/dwind debug` all pass their Y.
  - Each side sets `SeaLevel`, `WorldHeight` and `MapCenterZ` (= `MapSizeZ / 2`) from world geometry. They
    are not synced. `MapCenterZ` is only a fallback for `PolewardZSign` (see "Real latitude").

### Directional steering

- The circulation of a pressure cell bends the direction of the ambient wind far beyond the range where it
  still adds speed. Real large-scale steering flow reaches farther than the local wind-speed footprint.
- `WindField.WindAt` gates the speed contribution of the circulation term with the normal falloff.
- It also accumulates a target bearing that ignores magnitude: the circulation direction of each cell, sign
  only, under a wider falloff (`DirectionalFalloffFactor` < 1).
- It then blends the current wind bearing toward that weighted target. The blend is a pure rotation. It keeps
  the magnitude, so it changes the direction without adding speed.
- It applies only to the jetstream and circulation part, before the pressure-gradient term below.

### Pressure-gradient wind

- Wind flows down the pressure gradient, from high to low, so the synoptic cells push the air.
- `WindField.WindAt` adds the clamped numeric gradient of the cell pressure, scaled by
  `GradientWindScale`. It runs on both sides.
- The coastal sea breeze is not part of this term. It is a separate thermally direct term on the temperature
  gradient (see "Terrain thermal temperature and sea breeze").

### Terrain (orographic)

- `WindField.WindAt` applies it on both sides through a `TerrainHeightFunc` for each side.
  - Server: Algernons Terrain Sampler, at any coordinate.
  - Client: the synced terrain height window, with the rain-map height outside it (see "Known limitations").
- Wind that climbs into a slope slows down (stagnation) and curves along the contour around the obstacle.
- Wind behind higher terrain upwind slows in the lee wake.
- Magic numbers: `OroSlowdown`, `OroDeflection`, `OroWake`, `OroHeightThreshold`.

### ThermalCache

- `ThermalCache` wraps the terrain temperature, terrain height and humidity baseline lookups. It quantizes to
  a coarse tile and a time bucket, and it is thread-safe.
- `WindAt` samples these lookups several times per call on a hot path. The cache also keeps re-entry into
  the weather coupling rare.
- The cache clears itself at `MaxEntries`. A `shouldCache` filter can skip placeholder values. The client
  height cache does not store heights of 0 or less, which mean "chunk not loaded".

### Map layers

- **Shared base.** `WindArrowMapLayer`, `DopplerRadarMapLayer` and `FrontMapLayer` (which also draws isobars)
  extend `Client/MapLayers/DynamicWindWorldMapLayerBase`. The base owns:
  - The resample-cache timer.
  - The world-to-screen projection (`ToScreen`).
  - The flat-quad shader setup and the shared `White` color.
  - The world-map-only guard (`IsMinimap`, through the `GuiElementMap.snapToPlayer` reflection).
  - An RGBA lerp helper and the coarsen-on-zoom grid step that Doppler radar and isobars share.
  - Persistence of the legend toggle for each layer (`RestoreActiveState`/`OnMapClosedClient` round-trip a
    client setting). The base `MapLayer.Active` that the legend checkbox writes has no persistence.
- **Wind overlay** (`WindArrowMapLayer`):
  - A fixed 24x24 grid of arrows on the **full world map only**. It skips the minimap HUD through the
    `GuiElementMap.snapToPlayer` flag.
  - Each arrow samples `GetWindSpeedAt` at the world midpoint of its cell (player Y) and turns to the bearing.
  - Arrow length scales **logarithmically** with wind speed, from about 10% at 1% speed to 100% at full
    speed. Cells at 0% show no arrow.
  - The grayscale arrow art is tinted by pressure (`CellPressureAt` of the synced field): low → crimson
    `#FF1000`, high → cobalt `#2651FF`, neutral → white.
  - The screen grid is fixed, so each arrow covers more world distance when you zoom out.
  - `WorldMapManager.RegisterMapLayer` registers it. The arrow art is at
    `assets/dynamicwind/textures/icons/wind-direction.png`.
  - It resamples every 0.5 s (`RecomputeInterval`) and caches the result.
- **Doppler radar** (`Client/MapLayers/DopplerRadarMapLayer`):
  - World map only, like the fronts and isobars layer. Client only, because it reads the weather-coupled
    pressure field of the client.
  - It samples `GetPrecipitation` on a grid that coarsens like the isobar grid.
  - Rain colors come from a 7-stop green→yellow→orange→red ramp with intensity raised to a power curve
    (`RampExponent` = 1.5, red at `RampFullPrecip` = 3.0). It is not logarithmic, because an earlier log curve made faint rain
    too red. Light
    rain and storm fringes stay green, and only the storm core turns red, as on real radar.
  - Snow cells use a 3-stop blue→cerulean→light-purple ramp. Where the client has the map region, the layer
    reads the real climate. Elsewhere it reads the worldgen climate window for both the type and the amount.
  - Cells with neither source use a third grayscale ramp (`GrayStops`) with no precipitation type.
  - Config `DopplerRadarMapLayerVisibleByDefault` sets only the initial visibility. The toggle then persists
    to a client setting.

## Axis convention

- `+X = East` and `+Z = South`, so North = -Z and West = -X. The jetstream base flow is +X.
- The bearing in `/dwind debug` is `atan2(Z, X)` in degrees: 0 = E, 90 = S, ±180 = W, -90 = N.
- The map is north-up, and +Z points down (south). The screen counter-clockwise tangent is therefore
  `(rz, -rx)`. Lows circulate **counter-clockwise** and highs **clockwise** (Northern Hemisphere convention).

## Pressure cell size and spawning

- Cell radii come directly from `[CellRadiusMin, CellRadiusMax]`, magic numbers of about 15,000 to 30,000
  blocks. These are large, synoptic-scale systems. The loaded-chunk extent of the server does not affect
  them. `WindFieldSimulation.Spawn` is the only spawner and samples the full range.
- A new cell spawns about 40,000 blocks (`SpawnDistanceBlocks` ± `SpawnDistanceJitter`) from a random
  online player. It spawns upwind, scattered within `SpawnAngleSpreadRad` of the pure-upwind bearing, so it
  drifts back through the area of the player, like a real system that approaches from a distance.
- The radius of the cell caps that distance (`SpawnDespawnSafetyMargin` inside the `DespawnMargin`
  threshold), so a cell never spawns close enough to despawn at once.
- If the scattered position is within `SpawnPlayerAvoidRadius` of any online player, not only the anchor
  player, the spawn pushes it farther upwind (`WindFieldSimulation.Spawn`/`NearestOnlinePlayerDistance`).

## Architecture

The mod splits into three ModSystem classes, modeled on `D:\satyrnidae\vs-balladeer-class`.

- `DynamicWindModCommon` (`ShouldLoad => false`):
  - Loads and validates the config.
  - Registers the `"dynamicwind"` network channel and its message types.
  - Owns the shared `WindField` and the `OnGetWindSpeed` hook, with a virtual orographic step.
- `DynamicWindModServer` (`ShouldLoad => Server`):
  - Owns `WindFieldSimulation` and is the authoritative source of the config and the field. It syncs both
    on `PlayerJoin` and on change.
  - Applies the windmill and sailboat Harmony patches and `WeatherCoupling`, connects orographic wind
    through the sampler, and registers the `/dwind` command.
  - Runs `WindFieldSimulation` on its own thread (`WindFieldSimulation.Start`/`Stop`, created through
    `TyronThreadPool.CreateDedicatedThread` when `SaveGameLoaded` fires). The per-cell math (advection, the
    O(n²) neighbor search of occlusion, weather feedback climate sampling) is the largest cost of the mod. It
    has no reason to compete with the main tick for CPU time.
  - The main-thread `RegisterGameTickListener` (2 s) does two things:
    - It refreshes a lock-free snapshot of player positions (`WindFieldSimulation.CapturePlayerSnapshot`, an
      immutable array swap). The sim thread reads it for spawn and despawn distance checks. A direct
      enumeration of `AllOnlinePlayers`/`NearestPlayer` from the sim thread would race with players who join
      or leave on the main thread.
    - It broadcasts the synced state.
  - All changes to the cell list happen under `field.CellsLock`, so `Save`, `Load` and `Snapshot` on the main
    thread are safe against the sim thread. `Snapshot` clones each cell inside the lock.
- `DynamicWindModClient` (`ShouldLoad => Client`):
  - Mirrors the config and the field, and runs the hook.
  - Patches the cloud renderer and registers the map layers.
  - Connects the optional ConfigLib GUI.

`WindField.WindAt(x, z, totalHours)` is a **deterministic** function of a small state: the base parameters
and the list of pressure cells. The server simulates and broadcasts only that state (`WindFieldState`). The
client evaluates the same function locally, so no wind streams for each block. Cell positions advect from
one anchor time, so one snapshot stays correct between updates. `DynamicWindRuntime` is a static bridge that
lets Harmony patches reach the field and config of their side.

## Conventions

- **Config files** (`Config/ConfigPaths.cs`). All files are in `ModConfig/dynamicwind/`, and each file holds one
  kind of setting:
  - `config.json`: the synced settings (`DynamicWindConfig`). The server copy is the one that counts.
  - `client.json`: the settings of each player (`DynamicWindClientConfig`). They never go over the network.
  - `magicnumbers.json`: the unsupported tuning values, synced and not synced (see "Magic numbers").
  - The mod reads and writes `config.json` and `client.json` itself, with or without ConfigLib.
  - At startup, `MagicNumbersLoader.MigrateLegacyFile` moves the files of older versions into the folder.
    The old `dynamicwind-configlib.json` becomes `client.json`. If it is absent, `client.json` starts as a
    copy of the old `dynamicwind.json`. The old `dynamicwind.json` then becomes `config.json`. Each class
    ignores the keys of the other class, and the next store removes them.
- **ConfigLib** (`Client/DynamicWindConfigLib.cs`):
  - ConfigLib keeps one object and one file for each domain. The synced config registers under
    `dynamicwind` with path `config.json`. The client config registers under `dynamicwind-client` with path
    `client.json`. The GUI therefore shows two entries.
  - ConfigLib and the mod both write each file. This is safe only because no file holds settings of the
    other class. Older versions kept one class with both kinds of setting. A server write then replaced
    the client values, so ConfigLib needed its own file. Do not put a client setting back into
    `DynamicWindConfig`.
  - ConfigLib reloads a file when it changes on disk. It raises a change event only for a value that
    differs, so a write by the mod does not start a save loop.
  - A multiplayer client saves only `"clientside"` settings, so it never writes server values into its
    own `config.json`.
  - The lang keys of the client domain carry an explicit prefix in `en.json`
    (`dynamicwind-client:setting-<Name>`). `game:dynamicwind-client` holds the display name of that entry.
- **Synced config** (`DynamicWindConfig`):
  - The config is server-authoritative and synced with protobuf.
  - The same class is the JSON config (`LoadModConfig`/`StoreModConfig`) and the network packet
    (`[ProtoContract(ImplicitFields=AllPublic)]`, public auto-properties).
  - `[Description]`, `[Range]` and `[Category]` attributes drive the optional ConfigLib GUI.
  - All settings are **flat top-level scalars**, for example `MaxActiveCells` and not `Cells.MaxActive`.
    ConfigLib managed-config reflection sees only top-level scalar properties. It does not recurse into
    nested objects.
  - Each synced setting needs a `setting-<PropertyName>` lang key in `assets/dynamicwind/lang/en.json`. Without it,
    the GUI shows the raw key.
  - `Validate()` clamps. Currently it clamps only `MaxActiveCells`, the one `[Range]` property.
  - Client edits never apply locally. The client sends `ConfigUpdateRequestPacket`. The server checks the
    `controlserver` privilege, applies, saves and broadcasts. The singleplayer host is privileged.
  - **The surface is deliberately small**: 11 synced flat properties and 5 client properties, almost all
    on/off toggles, plus `MaxActiveCells`. Every numeric strength, rate, angle or threshold that this file names
    (`FrontWindStrength`, `AdvectionSpeed`, `OcclusionLightThreshold`, `CellRadiusMin/Max` and others) is a
    magic number (see "Magic numbers"), not config. Check the property list in `DynamicWindConfig.cs`
    before you assume that a quantity is in the GUI.
  - `[Category]` is not free-form grouping. ConfigLib reflection special-cases only the literal strings
    `"logarithmic"` and `"clientside"`. `"clientside"` skips the controlserver privilege check. Every
    `DynamicWindClientConfig` property carries it. Any other string is only a label.
- **Magic numbers** (`Config/MagicNumbers.cs`, file `ModConfig/dynamicwind/magicnumbers.json`):
  - Unsupported tuning values. ConfigLib never sees them. Line 1 of the file is a warning comment.
  - The JSON is nested: `Shared`, `Server` and `Client` sections, each with one group per subsystem, for
    example `Server.Spawn.SpawnDistanceBlocks`. The property initializers are the defaults.
  - `MagicNumbersLoader.Load` writes the default file only if it is missing. It never writes a file that
    exists, so the comment survives. If the file does not parse, the loader logs one error and uses all
    defaults. A missing key keeps its default. An unknown key gets one warning.
  - Every numeric property needs a `[MagicRange]`. `MagicNumbers.Validate` resets a value outside its range
    to its default and does not clamp. A failed cross-field check (for example `CellRadiusMin <=
    CellRadiusMax`) resets every value in that check. `MagicNumbersTests` checks that every number has a
    range that holds its default.
  - `MagicNumbers.Current` is one immutable snapshot, swapped with one volatile write. Do not add a property that
    forwards one value. A class declares one accessor for each group that it reads, for example
    `private static MagicNumbers.CellsGroup CellsTuning => MagicNumbers.Current.Server.Cells;`, and reads
    `CellsTuning.MinStrength`. A single use can read the full path.
  - The documentation of a value goes on its property in `MagicNumbers.cs`, not at the place that reads it.
  - `Shared` holds every value that both sides must agree on: the deterministic `WindField`, thermal,
    humidity, climate shift, weather coupling and sailboat model. The server sends it first on join
    (`MagicNumbersPacket`, registered last on the channel). The client validates it and keeps its own
    `Client` section. `Server` never goes over the network.
  - `ApplyConfigToField` copies the jetstream values into the `WindField` instance fields. Tests set those
    fields per instance.
  - UI layout pixels, palette colors, persistence keys and structural constants (`ThermalCache.MaxEntries`,
    `TerrainHeightGrid.TileSize`, `WindReference.Speed`, `SimIntervalMs`) stay `const` in code.
  - To add a value, add a property with a default and a `[MagicRange]` to the right group, then read it
    through the group accessor. A value that a `const` expression or an attribute uses must stay `const`.
- **Graceful degrade:** every Harmony patch finds its target through `AccessTools`. If the target or a field
  is missing, the patch logs and does nothing. A game update therefore cannot crash the mod, and gameplay
  wind still works.
- **Patches that both sides apply** (sailboat, weather coupling, Immersive Body Temperature compat) claim a
  key in `Patches/PatchGuard` before they patch.
  - Singleplayer runs both sides in one process. Harmony deduplicates only per owner id, so a second
    attachment would run the postfix twice.
  - Each postfix picks its side from the object that it runs on, so one attachment serves both sides.
  - `Dispose` calls `PatchGuard.Release` before `UnpatchAll`.

## Dependencies

- **Hard: Algernons Terrain Sampler** (`algernonsterrainsampler`, declared in `modinfo.json`):
  - A server-only ModSystem (`TerrainSamplerMod.Instance`).
  - Orographic wind is therefore a server-side correction. Client visuals use the synced height window.
  - Vendored at `libs/AlgernonsTerrainSampler.dll`.
- **Optional: ConfigLib** (`configlib` and its `vsimgui` dependency):
  - The in-game settings GUI. `modinfo.json` does not list it.
  - All code that uses ConfigLib types is in `DynamicWindConfigLib`. The mod enters it only after
    `ModLoader.IsModEnabled("configlib")`, so a missing `configlib.dll` cannot cause a type-load failure.
  - Vendored at `libs/configlib.dll` (`<Private>False</Private>`) and never shipped.
  - VSImGui is a runtime-only transitive dependency. The build does not reference it.
- **Optional: Immersive Body Temperature** (`warmweathereffects`):
  - Humidity compat (see "Humidity"). `modinfo.json` does not list it.
  - Two gates apply: `ModLoader.IsModEnabled(...)` and config `HumidityBodyTempCompatEnabled`. This is the
    same double-gate pattern as ConfigLib.
  - The compat reaches the internal `Modifiers.HumidityModifier` (postfix) and `WetnessModifier`
    (prefix/postfix pair) classes only through `AccessTools` reflection. A missing or changed DLL therefore
    cannot break the build or crash at load.
  - Server only, because body-temperature modifiers tick on the server.
- **Compat: SailboatHotkeys by memzuuu** (`sailboathotkeys`): it uses no Harmony and only sets the vanilla
  `sailPosition` attribute. The sailboat patch reads that attribute, so the mods work together with no special
  code.

## Harmony patch targets (all guarded)

- `Vintagestory.GameContent.CloudRenderer.CloudTick` and `FluffyClouds.CloudRendererMap.CloudTick` (client):
  fields `cloudSpeedX/cloudSpeedZ`, and `targetCloudSpeedX/Z` where present. Each is patched separately, so
  both cloud-quality settings follow the wind.
- `Vintagestory.GameContent.Mechanics.BEBehaviorWindmillRotor.CheckWindSpeed` (server): field `windSpeed`, and
  `ownFacing` on the base `BEBehaviorMPRotor`. The postfix sets `windSpeed` to the |alignment| magnitude and
  records the alignment sign for each rotor.
- `Vintagestory.GameContent.Mechanics.BEBehaviorMPRotor.GetTorque` (server): a prefix flips the
  `propagationDir` of a wind-reversed rotor and a finalizer restores it.
  - The `num` sign therefore inverts. The rotor drives the network backwards, and the vanilla speed governor
    applies in reverse and caps the speed.
  - Negating the torque result would stall the rotor, or accelerate it without limit in the braking branch.
  - The finalizer restores `propagationDir` even if `GetTorque` throws.
  - The alignment is taken against the perpendicular of `ownFacing`, because the sail disc faces across the
    axle.
- `Vintagestory.GameContent.EntityBoat.SeatsToMotion` (both sides), and `EntityShipwrightBoat` if present.
  `EntityBoat` drives it from `OnRenderFrame` on the client for prediction and from `OnGameTick` on the
  server. Trim makes any divergence visibly rubber-band.
- `Vintagestory.GameContent.WeatherDataReaderBase.LoadLerp` (client): the far cloud rain postfix.
- `Vintagestory.GameContent.WeatherSystemBase.GetRainCloudness` (both sides): the weather coupling postfix
  and the drift prefix.
- **No patch for sail trim.** `EntityBoat.OnInteract` already walks `SidedProperties.Behaviors` and calls
  each one, so `EntityBehaviorSailTrim.OnInteract` receives the sheet handle clicks.
- **No patch for maple seeds and dropped items.** Vanilla `EntityItem.OnGameTick` already adds
  `GetWindSpeedAt` to motion (scaled by `1000/MaterialDensity`). The hook makes that directional with no
  extra code.

## Repo and workflow

The repo is at `github.com/satyrnidae/vs-dynamic-wind` (`origin`). Work happens on feature branches that
merge through pull requests.

- The vendored `libs/` DLLs are third-party binaries. They are **git-ignored, not committed**. They are
  compile-time only (`<Private>False</Private>`) and never shipped. In a fresh clone, put them back before
  you build:
  ```bash
  mkdir -p libs
  unzip -o -j .../configlib_1.13.1.zip configlib.dll -d libs
  unzip -o -j .../algernonsterrainsampler_1.3.0.zip AlgernonsTerrainSampler.dll -d libs
  ```
  The source zips are in `VintagestoryData/Mods/` of the player once installed.
- `bin/`, `obj/`, `Releases/` (Cake package output) and `libs/` are git-ignored. The `.gitignore` is the
  standard C#/VisualStudio/VSCode/Rider template plus the `Releases/` and `libs/` lines.
- CI:
  - `.github/workflows/ci.yml` runs only the stub-based unit tests.
  - `.github/workflows/build.yml` runs the full Cake build. `.github/scripts/fetch-deps.sh` downloads the
    pinned game server archive from `cdn.vintagestory.at` and the two `libs/` DLLs from the ModDB API
    (`mods.vintagestory.at/api/mod/<alias>`). It checks SHA-256 against `.github/deps.json` and then runs
    `./build.sh`.
  - A weekly or manual `latest` mode takes the newest ModDB release tagged for the pinned game version. It
    only logs the hashes.
  - Bump `deps.json` (game version and hashes) together with `modinfo.json`.
  - CI uploads only the mod zip. Never upload or commit game or third-party DLLs.
  - ConfigLib 1.12.0 is retracted and unsafe. Pin 1.13.1.
- Commits are SSH-signed. The global git config sets `commit.gpgsign`. Never bypass signing.

## Build and install

- Run `dotnet build`. The `VINTAGE_STORY` environment variable points at the game install. References resolve
  from there, `$(VINTAGE_STORY)/Mods/`, `$(VINTAGE_STORY)/Lib/` and the vendored `libs/`. The output is
  `bin/Debug/Mods/mod/`.
- To package a release, run `./build.sh` (Cake). It writes a zip under `Releases/`.
- To install, copy the zip into `../../VintagestoryData/Mods/`, next to `algernonsterrainsampler_*.zip`. You
  can also run the game through the launch profile in `Properties/launchSettings.json`.
- `tools/keyframegen/` is a standalone console tool with its own `.csproj`. It is not part of
  `DynamicWind.sln` or the mod build. It bakes the `rotatesail` clew rope keyframes of the sailboat (see
  "Clew ropes").
  - Run `dotnet run -- <fully-patched sailed.json> <output.json>` from that folder. It needs the same
    `VINTAGE_STORY` variable.
  - Splice the branch objects of the output into the `rotatesail` animation of
    `patches/boat-sailed-animations.json`.
  - Run it again whenever the boat shape or the clew rope shape patch changes.
- `DynamicWind.Tests/` is an xUnit project for the pure math. It needs no game DLLs and no `VINTAGE_STORY`.
  - It compiles chosen mod sources into the test assembly with `<Compile Include="..\DynamicWind\src\...">`.
    It does not reference the mod project.
  - The linked files are `AngleMath`, `EllipseGeometry`, `Vec2Math`, `WindReference`, `PressureCell`,
    `WindField`, `SailboatWindMath`, `MagicNumbers`, `MagicNumbersJson`, `ThermalCache`, `ClimateGrid`, `CloudMotion` and `PatchGuard`.
    The project references the Newtonsoft.Json package for `MagicNumbersJson`.
  - Small stubs in `DynamicWind.Tests/Stubs/` replace the game API that those files touch (`Vec2d`,
    `GameMath`, and an empty `Network` type). Stubs must keep the real signatures.
  - To test more code, link the file. If the file uses game types, move its pure part into its own file
    first, as `SailboatWindMath.cs` does for `SailboatWind` (a `partial` class).
  - Run `dotnet test DynamicWind.Tests`.
- CI (`.github/workflows/ci.yml`) runs those tests on every push to `main` and on every pull request. CI
  does not build the mod, because the game DLLs are not available there.

## Decompiling the game

Use this when the XML docs are not enough.

- The tool is `ilspycmd` (`~/.dotnet/tools/ilspycmd`).
- **The real game-content DLLs are in `$(VINTAGE_STORY)/Mods/`** (`VSEssentials.dll`, `VSSurvivalMod.dll`).
  The copies in the install root are stubs. The API and Lib DLLs are in the install root.
- Example: `ilspycmd "$VINTAGE_STORY/Mods/VSEssentials.dll" -t Vintagestory.GameContent.CloudRenderer`

## Known limitations and future work

- The client gets orographic height from a server-synced window (`TerrainGridPacket`, `TerrainHeightGrid`).
  - The window has 32-block tiles, ±94 tiles (about 3000 blocks) around the player, delta-coded shorts,
    deflated.
  - The server sends it on join and again when the player is 1000 blocks from the window center
    (`DynamicWindModServer.SyncTerrainGrids`, gated by `OrographicEnabled`). It drops the state of a player
    who disconnects.
  - The client `Field.TerrainHeightFunc` reads it with bilinear interpolation and falls back to the rain-map
    height outside the window.
  - Remaining divergence: bilinear 32-block nodes against the 8-block tiles of the server, and anything
    beyond about 3000 blocks from the player. Not yet verified in game.
- Sailboat tacking (upwind gain by zig-zag) is not implemented on purpose. Trim is the mechanic. Sailing dead
  upwind is meant to be slow. Furl and row instead.
- The boat shape patch (`patches/boat-sailed-shape.json`) uses **positional** JSON-pointer paths
  (`/elements/0/children/3/...`).
  - Another mod that restructures the same shape first would put the clew rig in the wrong place.
  - If the boat model changes, generate the patch again against the current vanilla `sailed.json`.
  - The furled clew geometry came from a donor model. Its model-space positions were rebased by `-(8,0,8)`
    into the `SailFurled` frame of vanilla.
  - The donor set `"shade": false` on every added element. Vanilla rope and block geometry never sets
    `shade` and uses normal AO shading, so the ported boxes looked flat. The import removed the flag.
