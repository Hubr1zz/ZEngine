# ZEngine

[English](README.md)

一个小型的特化 3D 引擎，用 C#（.NET 10）写成，渲染基于 WebGPU（[wgpu-native](https://github.com/gfx-rs/wgpu-native)）。它围绕三件事设计：由光、雾、影和调色板构成的风格化画面，程序化动画的生物，以及内容全部是纯文本的确定性模拟。

| | |
|---|---|
| ![小雨中，阳光穿过百叶照进长满植物的竖井](docs/images/shaft.jpg) | ![小雨中，长桥穿过巨大的雾中竖井](docs/images/megashaft_mist.jpg) |
| ![雨后，高窗的柔光照进泵房](docs/images/pump_room_after_rain.jpg) | ![阴天，山间的小镇](docs/images/town_overcast.jpg) |

图片来自开发版，比这份快照新；其中有些场景没有包含在本仓库里。

**状态**：开发中引擎的一份快照，接口和文本格式随时会变。只支持 Windows x64。

## 渲染方案

延迟渲染，pass 组织在渲染图里，顺序固定；游戏可以在三个具名位置加入自己的 pass（`IRenderFeature`）。

- **调色板着色**：颜色由材质所在的行、受光量和距离查表得出，贴图只提供偏差，换一个 `.palette` 文件就换了场景的气氛。材质可以用 `shading = lit` 改回贴图原色。
- **间接光**：不存颜色的探针，默认烘焙，可局部加密；可以打开基于体素追踪的实时更新。
- **阴影**：级联阴影、局部灯阴影、光照遮片，可选的屏幕空间接触阴影。
- **环境光遮蔽**：小半径用 GTAO，大尺度用探针可见度，生物脚下用胶囊遮蔽。
- **大气**：froxel 体积雾和光柱，大气档案按天气和时刻混合。
- **GPU 驱动**：compute 剔除（视锥、距离、两段式深度金字塔遮挡）加间接绘制，网格分档，灯和贴花按 cluster 剔除。
- **植被和水**：植被卡片、会被生物压弯的草叶场、大片风格化草浪、浅水。
- **天气**：遮雨图、湿表面、积水、屋檐滴水、潮湿度场。
- **粒子**：在 GPU 上模拟，可以写自定义 WGSL 模块。
- **收尾**：TAA、SMAA、泛光、按区域的暗角；可选的排线和深度描边。

所有参数都在 `.params` 文本里，窗口开着时改了就生效。Debug 构建还能热重载 WGSL。

## 其他部分

- **模拟**：固定步长、可控随机种子、状态可导出、输入回放带状态哈希。
- **生物**：身体和肢体用文本描述，能爬墙和天花板，有表面导航图。
- **流式世界**：按区域和格子切分，后台加载。
- **音频**：miniaudio 后端，3D 衰减、多普勒、混响区和回声区。
- **工具**：关卡编辑器、调参面板、热重载、画面比对、代码索引和能力清单。

## 开始使用

需要 Windows x64、支持 Vulkan 或 DX12 的显卡、[.NET 10 SDK](https://dotnet.microsoft.com/download)（10.0.400 或更新）和 [PowerShell 7](https://github.com/PowerShell/PowerShell)。要有声音还需要 MSVC 的 C++ 生成工具，没有时一切照常运行，只是不出声。

```powershell
git clone https://github.com/Hubr1zz/ZEngine.git
cd ZEngine
pwsh tools/editor.ps1
```

这个脚本会下载 wgpu-native，能编译时编译音频库，然后构建并打开关卡编辑器。之后可以：

```powershell
# 两个示例游戏：一个小的流式世界；一只在不平地面上走的蜥蜴
dotnet run --project games/Empty.App
dotnet run --project games/Proto.App

# 在窗口里看渲染测试场景（WASD 飞行）
dotnet run --project testbed/ZTestbed -- --scene testbed/assets/a2_shaft.scene --params testbed/assets/a2_shaft.params

# 不开窗口渲染一张图
dotnet run --project testbed/ZTestbed -- --headless --scene testbed/assets/pond/pond.scene --params testbed/assets/pond/pond.params --frames 120 --out out/pond
```

## 做自己的游戏

游戏是一个类库，引用 `ZEngine.Core` 和 `ZEngine.Simulation` 并实现 `IGame`；它的 exe 只有一行 `GameHost.Run`。从 `games/Empty`（最小）或 `games/Proto`（会追逐的生物）开始：

1. 复制 `games/Empty` 和 `games/Empty.App`，改名，把两个项目加进 `ZEngine.slnx`。
2. 要在编辑器里打开它，在 `testbed/ZTestbed/ZTestbed.csproj` 里引用它，并在 `testbed/ZTestbed/Program.cs` 的 `GameCatalog` 里加一行，然后运行 `pwsh tools/editor.ps1 --game <名字>`。
3. `pwsh tools/publish-game.ps1 -Game <名字>` 用 Native AOT 发布 exe。

## 目录

| 目录 | 内容 |
|---|---|
| `src/` | 引擎，从不引用游戏 |
| `games/` | 两个示例游戏和它们的测试 |
| `testbed/` | 开发用的外壳和渲染测试场景 |
| `tests/` | 引擎测试 |
| `tools/` | 检查、生成器和脚本 |
| `docs/` | 设计和格式文档，从 [docs/README.md](docs/README.md) 开始 |

`pwsh tools/check.ps1` 构建并跑完全部测试、渲染和回放，需要显卡。

## 许可证

[Apache License 2.0](LICENSE)。第三方代码见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
