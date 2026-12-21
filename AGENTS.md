# AGENTS.md: Dynamic Wind for Vintage Story

This file gives automated coding agents an overview of the build, the layout and the mod. It is not for
human contributors. [`CLAUDE.md`](./CLAUDE.md) holds the reasons behind each decision, the math of each
feature and the tradeoffs. Read it when you need depth.

The mod is a Vintage Story **1.22.3** code mod.

## Build toolchain

- Set the `VINTAGE_STORY` environment variable to a Vintage Story install. References resolve from there
  and from the vendored `libs/` folder.
- `./build.sh` (or `.\build.ps1`) runs Cake. It is equal to
  `dotnet run --project ./ZZCakeBuild/CakeBuild.csproj "$@"`. Pass the same arguments that Cake takes.
- The DLLs in `libs/` are git-ignored. In a fresh clone, put them back before you build:

  ```bash
  mkdir -p libs
  unzip -o -j .../configlib_1.13.1.zip configlib.dll     -d libs
  unzip -o -j .../algernonsterrainsampler_1.3.0.zip      AlgernonsTerrainSampler.dll -d libs
  ```

- The build writes to `DynamicWind/bin/Debug/Mods/mod/`. The Cake build packages a release into
  `Releases/`.
- `tools/keyframegen/` is a standalone console tool with its own `.csproj`. The mod build does not include
  it. It bakes the clew rope keyframes of the sailboat animation.
  - Run `dotnet run -- <input.json> <output.json>` from that folder.
  - Splice its branch objects into `patches/boat-sailed-animations.json`.
  - It needs the same `VINTAGE_STORY` variable.
- `dotnet test DynamicWind.Tests` runs the xUnit tests for the pure math. The tests need no game DLLs and
  no `VINTAGE_STORY`. CI runs the tests but does not build the mod. See "Build / install" in `CLAUDE.md`.

## Structure

- `DynamicWind.sln`: the mod solution. It builds `DynamicWind/DynamicWind.csproj`.
- `DynamicWind/`: the mod. It holds `src/` (code), `assets/`, `Properties/` and `modinfo.json`.
- `DynamicWind.Tests/`: the unit tests.
- `ZZCakeBuild/`: the Cake build project.
- `tools/keyframegen/`: the standalone tool that bakes the sailboat keyframes.

## Architecture

The mod splits into three ModSystem classes:

- `DynamicWindModCommon` (`ShouldLoad => false`):
  - Loads and validates the config.
  - Registers the `"dynamicwind"` network channel and its message types.
  - Owns the shared `WindField` and the `OnGetWindSpeed` hook.
- `DynamicWindModServer` (`ShouldLoad => side == EnumAppSide.Server`):
  - Is the authoritative source of the config and the field, and syncs both to clients.
  - Applies the windmill patch, the sailboat patch and the weather coupling.
  - Runs the `/dwind` command.
  - Runs `WindFieldSimulation` on its own thread, apart from the main tick.
- `DynamicWindModClient` (`ShouldLoad => side == EnumAppSide.Client`):
  - Mirrors the config and the field, and runs the hook.
  - Patches the cloud renderer and registers the map layers.
  - Connects the optional ConfigLib GUI.

`WindField.WindAt(x, z, totalHours)` is a **deterministic** function of a small state: the base parameters
and the list of pressure cells. The server simulates and broadcasts only that state (`WindFieldState`).
The client evaluates the same function locally, so the server does not stream wind for each block.
`DynamicWindRuntime` is a static bridge that lets Harmony patches reach the field and config of their side.

## Conventions and dependencies

- **Config** (`DynamicWindConfig`, `src/Config/DynamicWindConfig.cs`):
  - The config is server-authoritative and synced with protobuf.
  - The same class is the JSON config and the network packet, with public auto-properties.
  - `[Description]`, `[Range]` and `[Category]` attributes drive the optional ConfigLib GUI.
  - All settings are flat top-level scalars. ConfigLib reflection does not recurse into nested objects,
    so only top-level scalars appear in the GUI.
  - Each setting needs a `setting-<PropertyName>` lang key. Without it, the GUI shows the raw key.
  - The config has 16 feature toggles and `MaxActiveCells`, its one `[Range]`. All other strengths,
    rates, angles and thresholds are constants in the code. Check the property list before you assume
    that a quantity is editable.
  - A client edit never applies locally. The client sends a request, and the server checks the
    `controlserver` privilege before it applies, saves and broadcasts the change.
- **Graceful degrade:** every Harmony patch finds its target through `AccessTools`. If the target or a
  field is missing, the patch logs and does nothing. A game update therefore cannot crash the mod, and
  vanilla wind still works.
- **Patches on both sides:** the sailboat patch, the weather coupling and the Immersive Body Temperature
  compat claim a key in `Patches/PatchGuard` before they patch. Singleplayer runs both sides in one
  process, so this prevents a second attachment.
- **Hard dependency: Algernons Terrain Sampler** (`algernonsterrainsampler`, in `modinfo.json`):
  - It runs on the server only, so orographic wind is a server-side correction.
  - Client visuals use the base field and a synced terrain height window.
  - It is vendored at `libs/AlgernonsTerrainSampler.dll`.
- **Optional: ConfigLib** (`configlib` and its `vsimgui` dependency):
  - It gives the in-game settings GUI. `modinfo.json` does not list it.
  - All code that uses ConfigLib types is in `DynamicWindConfigLib`. The mod enters it only after
    `ModLoader.IsModEnabled("configlib")`, so a missing `configlib.dll` cannot cause a type-load failure.
  - It is vendored at `libs/configlib.dll` (`<Private>False</Private>`) and never shipped.
- **Optional: Immersive Body Temperature** (`warmweathereffects`):
  - The mod uses it for humidity compat only.
  - Two gates apply: `ModLoader.IsModEnabled(...)` and the config `HumidityBodyTempCompatEnabled`.
  - The mod reaches it only through reflection, so a missing or changed DLL cannot break the build.
  - It runs on the server only.
- **Compat: SailboatHotkeys by memzuuu** (`sailboathotkeys`): it uses no Harmony and only sets the vanilla
  `sailPosition` attribute. The sailboat patch of this mod reads that attribute, so the two mods work
  together with no special code.

## What this mod does

Vanilla wind is a scalar that always blows due East (+X). This mod gives wind a real **direction** that
changes slowly. A west-to-east jetstream and moving low and high pressure systems drive it. The rest of the
world follows that direction:

- **Particles, foliage sway, blowing snow, dropped items, ground-movement wind:** an `OnGetWindSpeed` hook
  rewrites the X/Z of the wind, so these follow the true wind vector with no extra code. **Rain** is the
  one exception. Vanilla does not keep rain aligned with the wind in flight, so the client sets a field on
  the rain particle template (see `CLAUDE.md`).
- **Additive wind speed:** the vanilla calm-baseline speed stays as the floor. Active pressure cells add
  front wind to it. `CLAUDE.md` explains why the sea-breeze gradient does not count toward that excess.
- **Clouds:** a Harmony postfix on the cloud renderers turns the drift vector to the wind bearing.
- **Windmills:** power scales with `cos(angle between wind and rotor axle)`. A reversal eases through zero
  and does not snap. A perpendicular dead band prevents chatter. See `CLAUDE.md`.
- **Weathervanes and rotorvanes:** decorative floor blocks that read the same directional field. The two
  variants share base classes. See `CLAUDE.md`.
- **Sailboats:** a trimmable sail. Thrust depends on how the wind meets the sail. `tools/keyframegen`
  bakes the animated clew rope rig offline. `CLAUDE.md` has the full thrust model. The mod does not
  implement tacking.
- **Pressure cells and jetstream:** synoptic-scale lows and highs that advect and interact. They are the
  basis for fronts, highs and lows.
- **Weather coupling, humidity, map layers, Doppler radar:** these link wind to weather, add a humidity
  model and show direction, speed, fronts and precipitation on the world map.

`CLAUDE.md` has the math of each feature, for example the clew rope solve, the sail trim curve and the
sea-breeze exclusion.

## Axis convention

- `+X = East` and `+Z = South`, so North = -Z and West = -X. The jetstream base flow is +X.
- The bearing in `/dwind debug` is `atan2(Z, X)` in degrees: 0 = E, 90 = S, ±180 = W, -90 = N.
- The map is north-up, and +Z points down (south). A screen counter-clockwise tangent is therefore
  `(rz, -rx)`. Lows circulate **counter-clockwise** and highs **clockwise**, as in the Northern
  Hemisphere.
