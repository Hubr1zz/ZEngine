# ZEngine

[中文说明](README.zh-CN.md)

## A game engine friendly to vibe coding

Vibe coding means you say what you want in plain words, an AI writes the code, and you look at the result and comment. In
games this tends to get stuck in two places: the AI cannot see how the problem you saw came about, and every change takes
a long wait before you can judge it. ZEngine is designed around solving both.

### Deterministic replay: the AI sees the bug you ran into

**Why it matters.** Bugs in games often depend on timing: "I got stuck just now when I jumped onto the wall." It is hard to
say exactly what you pressed, and playing again may not bring it back. An AI that cannot see it happen can only guess.

**How it works.** The engine does not record a video. It notes the starting point and what you pressed at every moment. The
game computes in fixed steps and draws its random numbers from a fixed seed, so the same input plays out the same way
again, like replaying a chess game from its written moves. When something goes wrong, press F9 to keep the last few seconds
with a short note. The AI can replay them, find the cause, and check its fix against the same input.

Replays are guaranteed to match on the same computer with the same build.

### Hot reload: see a change at once, without starting over

**Why it matters.** How high should a jump be, how thick should the fog be? There is no right answer, only trying again and
again. If every try means closing the game, compiling, and walking back to where you were, an afternoon holds only a few
tries, and the idea is gone by then.

**How it works.** The game stays open, and what the AI changed is swapped in.

| What changed | Until you see it (measured on the development machine) |
|---|---|
| Numbers, visual effects, most gameplay code | About 1 second; the game keeps running |
| The data the game has to remember (say, creatures get stamina) | From about 10 seconds, with the "restart and replay" button: the game is rebuilt and fast-forwards through what you just played, which takes longer the longer you played |

When the code has a mistake, the game keeps running the last version that worked, and the AI is told where the mistake is.
To use it: `pwsh tools/watch.ps1 --play`.

**Together:** you describe an idea, the AI changes the game, you see it right away; when something breaks, the AI can replay
it and check its own fix. Your time goes into judging whether the game is fun.

## About the engine

A small, specialized 3D engine in C# (.NET 10) on WebGPU ([wgpu-native](https://github.com/gfx-rs/wgpu-native)). It is
built around a stylized look made of light, fog, shadow and color palettes, procedurally animated creatures, and a
deterministic simulation whose content is all plain text.

| | |
|---|---|
| ![Sunlight through louvers into an overgrown shaft in light rain](docs/images/shaft.jpg) | ![A bridge through a huge misty shaft in light rain](docs/images/megashaft_mist.jpg) |
| ![Soft light from high windows in a pump room after the rain](docs/images/pump_room_after_rain.jpg) | ![A town between hills under an overcast sky](docs/images/town_overcast.jpg) |

The pictures come from the development version, which is ahead of this snapshot; not all of these scenes are included here.

**Status:** a snapshot of an engine in development. APIs and text formats change without notice. Only Windows x64 is
supported.

## Rendering

A deferred renderer on a render graph with a fixed pass order; games add passes at three named stages (`IRenderFeature`).

- **Palette shading.** A color is looked up from the material's row, the light it receives and its distance. Textures only
  add deviation, so swapping a `.palette` file changes the mood of a scene. Materials can opt out with `shading = lit`.
- **Indirect light.** Baked, colorless irradiance probes with brick refinement; optional real-time updates by voxel tracing.
- **Shadows.** Cascaded and local-light shadows, cookies, optional screen-space contact shadows.
- **AO.** Small-radius GTAO, probe visibility at large scale, capsule occlusion under creatures.
- **Atmosphere.** Froxel volumetric fog and light shafts, atmosphere profiles blended by weather and time of day.
- **GPU driven.** Compute culling (frustum, distance, two-phase Hi-Z) with indirect draws, mesh LOD, clustered lights and decals.
- **Vegetation and water.** Foliage cards, a blade field that reacts to creatures, a large stylized grass sheet, shallow water.
- **Weather.** Rain maps, wet surfaces, puddles, dripping eaves, a moisture field.
- **Particles.** Simulated on the GPU, with custom WGSL modules.
- **Finish.** TAA, SMAA, bloom, vignette zones; optional hatching and depth outlines.

Everything is tuned in `.params` files, which reload while the window is open. Debug builds also reload WGSL.

## The rest of the engine

- **Simulation:** fixed step, seeded, exportable state, input replays with a state hash.
- **Creatures:** body chunks and limbs described in text, climbing on walls and ceilings, surface navigation.
- **Streaming:** worlds split into regions and cells, loaded in the background.
- **Audio:** miniaudio backend, 3D attenuation, Doppler, reverb and echo zones.
- **Tools:** level editor, tuning panels, hot reload, picture comparison, code and capability indexes.

## Getting started

You need Windows x64, a GPU with Vulkan or DX12, the [.NET 10 SDK](https://dotnet.microsoft.com/download) (10.0.400 or
later) and [PowerShell 7](https://github.com/PowerShell/PowerShell). Sound also needs the MSVC C++ build tools; without
them everything runs silently.

```powershell
git clone https://github.com/Hubr1zz/ZEngine.git
cd ZEngine
pwsh tools/editor.ps1
```

The script downloads wgpu-native, compiles the audio library when it can, builds, and opens the level editor. After that:

```powershell
# The example games: a small streamed world, and a lizard on uneven ground
dotnet run --project games/Empty.App
dotnet run --project games/Proto.App

# Look at a rendering test scene in a window (WASD to fly)
dotnet run --project testbed/ZTestbed -- --scene testbed/assets/a2_shaft.scene --params testbed/assets/a2_shaft.params

# Render a picture without a window
dotnet run --project testbed/ZTestbed -- --headless --scene testbed/assets/pond/pond.scene --params testbed/assets/pond/pond.params --frames 120 --out out/pond
```

## Making a game

A game is a class library that references `ZEngine.Core` and `ZEngine.Simulation` and implements `IGame`; its exe is one
call to `GameHost.Run`. Start from `games/Empty` (minimal) or `games/Proto` (chasing creatures):

1. Copy `games/Empty` and `games/Empty.App`, rename them, and add both projects to `ZEngine.slnx`.
2. To open it in the editor, reference it in `testbed/ZTestbed/ZTestbed.csproj` and add it to `GameCatalog` in
   `testbed/ZTestbed/Program.cs`, then run `pwsh tools/editor.ps1 --game <name>`.
3. `pwsh tools/publish-game.ps1 -Game <Name>` publishes the exe with Native AOT.

## Layout

| Folder | Content |
|---|---|
| `src/` | The engine. It never references a game |
| `games/` | Two example games and their tests |
| `testbed/` | Development shell and the rendering test scenes |
| `tests/` | Engine tests |
| `tools/` | Checks, generators and scripts |
| `docs/` | Design and format documents, in Chinese; start with [docs/README.md](docs/README.md) |

`pwsh tools/check.ps1` builds and runs all tests, renders and replays; it needs a GPU.

## License

[Apache License 2.0](LICENSE). Third-party code is listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
