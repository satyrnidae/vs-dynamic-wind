# Dynamic Wind

A [Vintage Story](https://www.vintagestory.at/) mod that replaces the game's constant
due-east wind with a real, slowly-evolving wind field driven by a west-to-east jetstream
and moving low/high pressure systems, plus everything downstream of wind that comes
along for the ride: clouds, weather, windmills, and sailboats.

Built for Vintage Story **1.22.3**.

## AI Usage Disclosures
- **This mod was developed with the use of an LLM.**
  - Alternatives are available, including [Wind Vanes & Randomized Winds](https://mods.vintagestory.at/windvanes) and [Pelagus Winds](https://mods.vintagestory.at/pelaguswinds) ([or its fork for 1.22.3](https://mods.vintagestory.at/show/mod/52907))
- **Visual Assets** (map icons, models, animations) were not created using artificial intelligence
  - Clew line stretch animation is dynamically generated using code written with the use of an LLM
- Mod is CC0/Public Domain as a result of AI involvement

## What it does

Vanilla wind is a scalar. It always blows due east. This mod gives wind a real direction
and links the rest of the world to it.

### Wind field

- **Jetstream.** A west-to-east base flow sets the main wind direction. The flow tilts
  toward the pole in summer and toward the equator in winter.
- **Pressure cells.** Moving low and high pressure systems bend and strengthen the wind.
  Lows turn counter-clockwise. Highs turn clockwise. Cells are large (15,000 to 30,000
  blocks). They drift with the wind, spread out, and fade.
- **Additive speed.** Vanilla wind speed stays as the baseline. Pressure systems add
  speed to it. Calm weather cannot set wind to zero everywhere.
- **Sea breeze.** Land and water have different temperatures. Wind blows toward the
  warmer air. The effect reverses at night. The wind direction changes, but the average
  wind speed does not.
- **Terrain.** Wind slows when it climbs a slope. It bends around obstacles. It slows in
  the lee of high ground. The server applies this effect. (It needs Algernon's Terrain
  Sampler.)
- **Latitude and seasons.** The mod uses the game's real climate latitude.
- **Indoor and underground shelter.** Wind is reduced or removed in enclosed places.

### Things that follow the wind

- Particles, foliage, blowing snow, rain, dropped items (including maple seeds), and
  ground-movement wind use the true wind direction.
- Clouds and precipitation patterns drift with the wind.
- Windmills produce power by the angle between the wind and the rotor axle. Head-on gives
  full power. Crosswind gives minimum power. Wind from behind turns the rotor backward.
- Weathervane and rotorvane blocks show wind direction. The rotorvane also spins with
  the wind.

### Weather

- Storms and rain form in low-pressure systems. Highs bring fair weather.
- Moving lows have warm fronts and cold fronts. A cold front can catch another system.
  This makes an occluded front, and the low then fades faster.
- Air masses have a temperature. Fronts change the local temperature.
- Humidity follows terrain, water, and pressure. It does not change rain.
  An optional line shows humidity in the HUD Clock mod. An optional link to Immersive
  Body Temperature uses humidity.

### Map layers

All layers show on the full world map only. Each layer has a toggle in the map legend.

- **Wind arrows.** Arrow direction is wind direction. Arrow length is wind speed.
  Color shows pressure: red is low, blue is high.
- **Fronts and isobars.** Fronts show as lines with symbols. Blue triangles are cold
  fronts. Red half-circles are warm fronts. Purple lines are occluded fronts. Isobars
  show pressure rings around every system.
- **Doppler radar.** Green to red shows rain intensity. Blue to purple shows snow.

### Sailboats

- **Sail trim.** The sail turns up to 90 degrees to each side. You can trim in three ways:
  - Hold `[` or `]` to turn the sail.
  - Hold `Ctrl` and press `A` or `D`. `Ctrl` changes `A` and `D` from steering to trim.
  - Right-click one of the two sheet handles (the rope ends at the deck) to turn the
    sail one step.
- **Angle-based thrust.** Thrust depends on wind speed and on the angle between the wind
  and the sail. A tailwind gives a bonus. A headwind gives a penalty. A well-set sail on a
  crosswind gives a small bonus. A fully feathered sail gives almost no thrust.
  Sailing straight into the wind is slow. The mod does not model tacking.
- **Visuals.** The mast, the yard, and the clew ropes move with the trim. The sail
  fills with wind. The weathervane flag on the mast shows wind direction.

### Commands

- `/dwind debug` shows wind bearing, speed, pressure, and seasonal bias at your position.
- `/dwind cells` lists the active pressure cells.
- `/dwind sail` checks the trim chain of the boat you sit in.
- `.dwind sail` is the client version of the same check. `.dwind sailgraph` shows or
  hides a live graph of the wind and trim terms.

The server runs the simulation and syncs a small state to clients. Clients calculate the
same wind function locally. No per-block wind data is sent.

## Installation

1. Install the required dependency: [Algernon's Terrain Sampler](https://mods.vintagestory.at/algernonsterrainsampler).
2. Grab the latest Dynamic Wind release and drop the zip into your `Mods` folder
   (alongside the Terrain Sampler mod), or use the in-game mod manager.
3. (Optional) Install [ConfigLib](https://mods.vintagestory.at/configlib) for an
   in-game settings GUI. Dynamic Wind works fine without it - settings can still be
   edited directly in its JSON config file.

## Configuration

All settings files are in `ModConfig/dynamicwind/`. With ConfigLib, the settings also show in
an in-game GUI.

`config.json` holds 11 server settings. The server syncs them to clients. Changes need the
`controlserver` privilege on a multiplayer server. The singleplayer host has it.

- Wind: `SeasonalBias`, `AdvectWithWind`, `OrographicEnabled`
- Pressure cells: `MaxActiveCells` (default 2)
- Humidity: `HumidityEnabled`, `HumidityBodyTempCompatEnabled`
- Shelter: `OcclusionEnabled`, `OcclusionRoomsZeroWind`
- Windmills and boats: `WindmillDirectionality`, `SailboatEnabled`,
  `SailboatSailAngleEnabled`

`client.json` holds 5 settings of each player:

- Display: `CloudsFollowWind`, `HumidityHudClockLineEnabled`
- Map layers (start state only): `WindDirectionMapLayerVisibleByDefault`,
  `FrontMapLayerVisibleByDefault`, `DopplerRadarMapLayerVisibleByDefault`

`magicnumbers.json` holds the strengths, rates, sizes, and angles. These values are
unsupported tuning values, and ConfigLib does not show them.

## Compatibility

- **Requires** Algernon's Terrain Sampler.
- **Works well with** ConfigLib (optional, for the settings GUI) and memzuuu's
  SailboatHotkeys.
- Every patch that changes the world checks its target first. If the target is
  missing, the patch logs a message and does nothing. A game update therefore should not
  crash the mod. The wind direction and weather coupling features may stop working
  without an error until the mod is updated.

## Building from source

Requires the .NET SDK matching the game's target framework and a `VINTAGE_STORY`
environment variable pointing at your Vintage Story install (used to resolve game
references).

```bash
mkdir -p libs
# Vendored, compile-time-only dependencies (not shipped, not committed):
unzip -o -j path/to/configlib_*.zip configlib.dll -d libs
unzip -o -j path/to/algernonsterrainsampler_*.zip AlgernonsTerrainSampler.dll -d libs

dotnet build
```

The build writes its output to `bin/Debug/Mods/mod/`. To produce a distributable zip, run
`./build.sh` (or `build.ps1` on Windows), which uses Cake to package a release under
`Releases/`.

To run the unit tests (no game install needed):

```bash
dotnet test DynamicWind.Tests
```

## License

Released under [CC0 1.0](LICENSE), public domain. See [THIRD_PARTY](THIRD_PARTY) for
attribution of third-party assets (sound effects) bundled with the mod.
