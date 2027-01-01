# ZEngine

[中文说明](README.zh-CN.md)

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
