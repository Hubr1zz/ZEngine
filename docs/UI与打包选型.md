# ZEngine UI 与打包选型（课题 S7）

- 日期：2026-12-16
- 状态：D12 和 D9 的建议作者已于 2026-12-16 接受，并确认游戏内界面很少、玩家不需要在游戏内打字；发行暂不考虑，打包中与发行有关的部分（签名、渠道、Linux 发布）推迟，其余仍是**建议**
- 回答：`预研规划.md` 的 D12（UI 方案）、D9（目标平台），并补齐打包结论
- 读者：项目作者，以及之后参与开发的 AI 会话

本文只做候选调研，没有写代码，也没有试用任何库。

**核实标记**：【核实】表示 2026-12-16 在官方页面、NuGet 页面，或本机 NuGet 缓存和现有构建产物里确认过；【记忆】表示凭 AI 的已有知识，没有逐条查证，落地前要再确认。没有标记的句子是 AI 的分析和建议。

## 0. 结论速览

| 问题 | 建议 | 依据要点 |
|---|---|---|
| 调参与编辑工具界面 | Dear ImGui，C# 绑定用 Hexa.NET.ImGui 加 Hexa.NET.ImGuizmo；wgpu 渲染后端和 SDL3 平台胶水都用 C# 自写，不用绑定附带的原生后端 | 现成绑定都不带 WebGPU 后端；自写约 500 行 C#，复用现有 `ZEngine.WebGPU` 和 `ppy.SDL3-CS`，避免进程里出现两份 SDL3 |
| 游戏内界面 | 先自建一层很薄的界面：文字用 SDL3_ttf（自带 HarfBuzz 塑形和字体回退），绘制走自己的 wgpu pass，布局用 C# 写的锚点加堆叠；RmlUi 作为界面变多后的升级路线 | 雨世界式的游戏内界面很少，P5 不鼓励先引入通用界面框架；RmlUi 没有 WebGPU 后端，C# 绑定不成熟 |
| 目标平台（D9） | Windows x64 为唯一正式平台；Linux x64 保持可构建，正式发布与否以后再定；macOS 和主机不纳入预研 | Native AOT 不能跨操作系统编译；Linux 发布要单独的构建环境和 glibc 基线 |
| 打包 | 维持现在的"exe 加同目录原生库"，不做静态链接和单文件；随包带 VC++ 运行库（wgpu_native.dll 依赖它）和第三方许可证声明；Windows 签名在需要官网直接下载时再做 | 现有 `tools/publish-aot.ps1` 的产物已经是这个结构 |

## 1. 需求拆解

先从游戏和工具实际要什么出发，再看候选。

### 1.1 两类界面的需求不同

| 需求 | 调参与编辑工具 | 游戏内界面 |
|---|---|---|
| 使用者 | 作者本人（D2），开发构建里 | 玩家，发布构建里 |
| 控件 | 按钮、面板、状态圆点、悬浮提示、滑块、色条、曲线编辑、操作手柄（`引擎内表现设计.md` 第 3–9 条） | 主菜单、设置、存档位、键位、少量 HUD；雨世界式游戏的 HUD 很少 |
| 中文显示 | 需要 | 需要 |
| 中文输入法 | 需要：试玩反馈的一句话备注（D18）、核对页退回备注、物件命名 | 不需要（作者 2026-12-16 确认玩家不在游戏内打字） |
| 外观 | 能用就行，信息密度优先 | 要贴合画面风格，有动画、过渡 |
| 迭代方式 | AI 改代码热重载 | 人看效果，AI 改布局文本或代码 |

推论：

- 输入法主要是工具层的需求。游戏内如果没有文字输入框，就只需要"中文显示加字体回退"。
- 中文本身不需要复杂塑形，字形和字符基本一一对应。中文真正要的是：字形覆盖和回退、几千个字形的动态图集、行首行尾禁则的断行。HarfBuzz 塑形对字距、拉丁连字、emoji、以后的阿拉伯文和泰文才是必需的。
- 两类界面可以用两套方案，这也是 `预研规划.md` 第 5 节分层表原本的写法。

### 1.2 P1 对界面的要求

P1 的约束是：人在界面上操作的结果必须落回可读文本。落到界面库上，要检查三件事：

1. 界面本身的定义是不是文本（代码或布局文件），能 diff。
2. 人在界面上改的值，有没有一条路径写回数据文本（带 D19 标记），而不是只留在内存里。
3. 界面库有没有自己藏起来的持久状态（例如 ImGui 的 `imgui.ini`）。

第 2 条主要靠引擎自己的写回逻辑保证，与选哪个库关系不大；第 1、3 条与库有关。

## 2. 调参与编辑工具界面

### 2.1 候选

| 项 | Hexa.NET.ImGui | ImGui4NET | ImGui.NET | 自己用 ClangSharp 生成 cimgui 绑定 |
|---|---|---|---|---|
| 最新版本 | 稳定版 2.2.9（2025-10-10），包含 Dear ImGui 1.92.2b；3.1.0-experimental（2026-07-31）【核实】 | 1.93.1（2026-12-02），跟踪 Dear ImGui v1.93.1-docking【核实】 | 1.91.6.1（2025-01-06），之后没有新版【核实】 | 跟随上游，自己控制 |
| 维护状况 | 下载 13.8 万次，27 个未关闭 issue【核实】 | 很新：2026-11 首发，1 star、13 个提交【核实】 | 停更近两年 | 自己维护 |
| ImGuizmo | 有独立包 Hexa.NET.ImGuizmo，另有 ImPlot、ImNodes【核实】 | 没有【核实】 | 没有官方包 | 要另外生成 cimguizmo |
| 原生后端 | Backends 包含 D3D、OpenGL、Vulkan 等，另有 SDL2、GLFW 包，仓库里有 SDL3 目录；**没有 WebGPU**【核实】 | 有 Sdl3、SdlGpu3 等后端包；**没有 WebGPU**【核实】 | 不带后端 | 要自己编译 |
| Native AOT | README 没提；issue #14"新版不兼容 AOT、不能用静态库"已关闭，#43"AOT 静态链接改进"未关闭，标了待发布【核实】 | README 写明"所有包都兼容裁剪和 NativeAOT"，是作者自述，未经验证【核实】 | 用 `DllImport`，大概率可用【记忆】 | 和现有 `ZEngine.WebGPU` 一样可控 |
| 目标框架 | netstandard2.0 到 net9.0，net10 可用【核实】 | 只有 net10.0【核实】 | netstandard2.0、net6.0、net8.0【核实】 | net10.0 |
| 原生库 | 包里自带，具体平台清单 README 没写【核实】 | win-x64、linux-x64、osx-x64、osx-arm64、android-arm64【核实】 | win、linux、osx【记忆】 | 要为每个平台编译 cimgui（C++） |
| 许可证 | MIT【核实】 | MIT【核实】 | MIT【记忆】 | cimgui 和 Dear ImGui 都是 MIT【记忆】 |

ImGui.NET 直接排除：停在 1.91.6，没有 1.92 的动态字体（见 2.3），中文要预先烘焙字形范围。

### 2.2 渲染后端：自写 C#，不用原生后端

上游 Dear ImGui 有 `imgui_impl_wgpu.cpp`，原生构建时要定义 `IMGUI_IMPL_WEBGPU_BACKEND_WGPU`（或 DAWN、WGVK）来选择实现【核实】。但两个 C# 绑定都没有打包它，用它就要自己编 C++，还要让它和项目锁定的 wgpu-native 版本（v29.0.1.1）的 `webgpu.h` 对齐。

建议用 C# 自写 wgpu 渲染后端：

- 一条管线（带透明混合的纹理三角形），每帧把 ImGui 的顶点和索引数据写进动态缓冲，按裁剪矩形逐条绘制。
- 1.92 起的动态字体要求后端支持 `ImGuiBackendFlags_RendererHasTextures`【核实】：后端按 ImGui 给出的纹理状态创建、局部更新、销毁纹理。工作量比旧式"启动时上传一张字体图"大一些，但仍然是几百行内的事。
- 用现有的 `ZEngine.WebGPU` 绑定，不新增原生库；代码在 AI 的上下文内，符合 P1 的"源码能放进上下文"。

平台层同理，建议用 C# 把 SDL3 事件转给 ImGui（键盘、鼠标、文字输入、输入法位置），不用绑定附带的原生 SDL3 后端。原因是原生后端编译时链接的是绑定作者那一份 SDL3，项目里已经有 `ppy.SDL3-CS` 自带的 `SDL3.dll`，进程里出现两份 SDL3 或版本不一致会很难排查【记忆，属于一般的原生库经验】。

### 2.3 中文与输入法

- **字体**：Dear ImGui 1.92（2025-06）加入动态字体，后端支持 `RendererHasTextures` 时，中日韩字体"不再需要指定字形范围"，字形按需加载【核实】。多个字体用 `MergeMode` 合并，按顺序查找，第一个有该字形的字体负责加载【核实】；这就是字体回退。可选 FreeType 光栅化（`IMGUI_ENABLE_FREETYPE`），但要在原生侧编译【核实】，绑定包是否已经开启要试用时看。
- **工具用的中文字体**：开发构建只在作者机器上跑，可以直接读系统字体（微软雅黑等），不用随包分发。
- **输入法**：SDL3 后端的做法是把输入框光标位置和行高传给 `SDL_SetTextInputArea`，再 `SDL_StartTextInput`【核实】；ImGui 侧通过 `platform_io.Platform_SetImeDataFn` 给出这些数据【核实】。SDL3 的 `SDL_HINT_IME_IMPLEMENTED_UI` 默认让操作系统画输入法界面；设成 `composition` 或 `candidates` 时，改由程序自己画组字串或候选列表【核实】。
- **建议**：工具里保持默认，由系统画组字窗口和候选窗口，ImGui 只负责把位置报给 SDL。Dear ImGui 的输入框不在框内画组字串【记忆】，对工具够用。
- Linux 下 SDL3 自己对接 IBus 和 Fcitx【记忆】，与 Windows 走同一套接口。

### 2.4 ImGuizmo

- 上游 CedricGuillemet/ImGuizmo：MIT，4.1k star，README 没写与 Dear ImGui 1.92 的兼容说明【核实】。
- Hexa.NET.ImGuizmo 的包描述写着"for ImGui 1.92.9b"【核实】，说明它跟着 Hexa 的 3.x 实验线走；稳定版 2.2.9 对应的 ImGuizmo 版本要试用时确认。
- 用途：编辑模式的移动、旋转、缩放手柄（`预研规划.md` 6.2），氛围物件的端点手柄（`引擎内表现设计.md` 第 6 条）可能要自己画，ImGuizmo 只管标准三轴手柄。

### 2.5 P1 检查

| 检查项 | 结论 |
|---|---|
| 界面定义是文本 | 是，ImGui 界面就是 C# 代码 |
| 人改的值写回文本 | ImGui 是即时模式，控件直接改内存里的值，本身不保存任何东西。P1 由引擎保证：面板只绑定参数文件里的条目，值一变就（去抖后）写回文本并加 D19 标记；ImGuizmo 拖完一次就把变换写回场景文本 |
| 库自带的持久状态 | ImGui 默认把窗口布局写进 `imgui.ini`。建议把它放到不进仓库的用户目录，或直接关掉（`IniFilename` 设为空）；它是工具布局，不是项目内容 |
| 风险 | 即时模式最容易出现"调了没存"。建议在面板上给"未写回"的值一个显眼标记，并在检查入口里校验运行时值与文本一致（这一条是 AI 的建议） |

### 2.6 建议

1. 用 **Hexa.NET.ImGui 稳定版 2.2.9 加 Hexa.NET.ImGuizmo**，只用核心库和 ImGuizmo，不用它的原生后端包。理由：有 ImGuizmo、用户最多，2.2.9 已经包含 1.92 的动态字体。
2. wgpu 渲染后端和 SDL3 平台胶水用 C# 自写，放在引擎的工具层。
3. 第一次接入时做三项验证：Native AOT 发布能跑（包括 ILC 警告清单）、中文字体按需加载、微软拼音输入中文能把候选窗口定位到输入框旁。
4. 备选：Hexa 在 AOT 上出问题时换 ImGui4NET（版本最新、声明支持 AOT，但没有 ImGuizmo，项目太新）；两者都不行时，用项目已有的 ClangSharp 流程从 cimgui 和 cimguizmo 生成绑定，代价是要自己为每个平台编 C++ 原生库。

## 3. 游戏内界面

### 3.1 候选

| 项 | RmlUi | 自建：SDL3_ttf 加 C# 布局 | 自建：HarfBuzzSharp 加 C# 光栅化与布局 | NoesisGUI | Dear ImGui 改皮肤 |
|---|---|---|---|---|---|
| 是什么 | C++ 的 HTML/CSS 式界面库（RML/RCSS），带数据绑定和动画【核实】 | SDL 官方的字体库，自带 HarfBuzz 塑形、字体回退（`TTF_AddFallbackFont`），并公开了文字引擎接口，可以接自己的渲染器【核实】；布局和控件用 C# 写 | HarfBuzzSharp（SkiaSharp 出的绑定）只负责塑形；光栅化用纯 C# 的 StbTrueTypeSharp 或 FontStashSharp【记忆】 | 商业 XAML 界面中间件，有 C# SDK【核实】 | 工具界面那一套换样式 |
| 中文显示与回退 | 加载字体时第二个参数标记为回退字体，IME 示例加载系统字体或 Noto 作为回退【核实】 | `TTF_AddFallbackFont`【核实】 | 自己实现回退链 | 支持【记忆】 | `MergeMode`【核实】 |
| 输入法 | 有：Win32（IMM32）和 SDL 后端支持，GLFW、X11、Wayland、SFML 不支持；通过 `ActivateKeyboard` 把候选窗口定位到光标处【核实】 | 用 SDL3 的文字输入接口自己接，与工具层同一套 | 同左 | 3.1 版修过输入法相关的 bug，说明有支持【核实】 | 同工具层 |
| 与 SDL3 集成 | 自带 SDL 平台后端，支持 SDL2 和 SDL3【核实】 | 同一家族，天然一致 | 只用到 SDL3 的输入 | 要自己写 | 同工具层 |
| 与 wgpu-native 集成 | 自带渲染器有 GL2、GL3、Vulkan、SDL GPU、DX11、DX12，**没有 WebGPU**【核实】；要自己实现 `RenderInterface` | 公开的文字引擎接口（`SDL_textengine.h`）可接自己的 wgpu 图集【核实】；工作量未验证 | 自己写图集和绘制 | 要自己实现渲染设备【记忆】 | 同工具层 |
| C# 绑定 | 只有社区绑定：RmlUi.Net（MIT，78 个提交、8 star，README 几乎为空，包装的 RmlUi 版本和平台都没写）【核实】；KumaEngine.RmlUi.Net 是预览版【核实】 | ppy.SDL3_ttf-CS，与项目已用的 ppy.SDL3-CS 同一家【核实】 | HarfBuzzSharp 有 Windows、Linux 原生包【核实】 | 官方 C# SDK，.NET Standard 2.0【核实】 | 同工具层 |
| Native AOT | 未知；RmlUi 是 C++，要么用社区绑定，要么自己写一层 C 接口再生成绑定 | 绑定是 P/Invoke，大概率可用；需验证 | HarfBuzzSharp 8.3.1.1 程序集带 IsTrimmable 标记（本机缓存检查）【核实】，AOT 未验证 | 未知 | 同工具层 |
| 许可证 | MIT【核实】；依赖 FreeType（FTL 或 GPLv2，选 FTL 要在文档里致谢）【记忆】 | SDL3_ttf 为 zlib，内含 FreeType 和 HarfBuzz【记忆】 | HarfBuzz 为 MIT 式【记忆】 | 商业：独立开发者每项目 €195，年收入低于 10 万欧元【核实】 | MIT |
| AI 读得懂 | RML/RCSS 接近网页，AI 很熟；但库本身是 C++ 黑盒 | 全部 C#，在上下文内 | 全部 C#，在上下文内 | XAML 熟悉，库是闭源黑盒 | 熟悉 |
| 外观上限 | 高：CSS 式样式、过渡、动画 | 取决于自己写多少 | 同左 | 很高 | 低，像工具 |

没有列入：Ultralight（HTML 渲染，体量大，商业许可有收入门槛）【记忆】；Clay（C 写的布局库，zlib）【核实】，它只解决布局，C# 只有一个 0.1.0 的移植包 CSClay【核实】，雨世界式的少量菜单用不到通用弹性布局。

### 3.2 P1 检查

| 候选 | 界面定义 | 人改的值 | 库自带状态 |
|---|---|---|---|
| RmlUi | RML/RCSS 文本，能 diff | 设置项通过数据绑定写回引擎的设置文本 | 无 |
| 自建 | C# 代码或简单的布局文本 | 同上 | 无 |
| NoesisGUI | XAML 文本；但配套的可视化设计工具可能引导人在工具里改，要约定只认文本 | 同上 | 无 |
| ImGui 改皮肤 | C# 代码 | 同上 | `imgui.ini`，处理同 2.5 |

几个候选都能满足 P1，区别在"AI 能不能看到库的源码"：自建最好，RmlUi 和 NoesisGUI 是黑盒。

### 3.3 建议

> 第 1 条已实现（2026-12-20），作者把目标提高到商业游戏水准、保留模式控件树（D12），见 `界面格式.md`。开发期用系统字体，正式字体待作者定。

1. **先自建一层很薄的游戏内界面**：
   - 文字：SDL3_ttf 负责字体加载、回退、塑形和换行，通过它的文字引擎接口把字形画进自己的 wgpu 图集；界面绘制作为帧流程第 9 步的一个 pass。
   - 布局：C# 写的锚点加纵横堆叠，够做菜单和设置页；不做通用弹性布局。
   - 输入：手柄和键盘导航；玩家不需要在游戏内打字（作者 2026-12-16 确认），游戏内界面不接输入法。
   - 分发字体：用 OFL 许可的开源中文字体（思源黑体或 Noto Sans SC），可以随包分发，按需要做子集【记忆】。
2. **RmlUi 作为升级路线**：菜单变多、需要复杂样式和动画时再引入。到那时要做的事：选绑定（RmlUi.Net 或自己写 C 接口加 ClangSharp 生成），用 C# 实现 `RenderInterface` 接到 wgpu，验证 AOT。
3. **不建议 NoesisGUI**：闭源、收费、要自己写渲染设备，与"整个引擎在 AI 上下文里"冲突。
4. 原型期可以临时用 ImGui 改皮肤顶替游戏菜单，等界面需求清楚后再换。

理由：P5 要求有游戏需求牵引才引入系统，而雨世界式游戏的界面很少；自建方案全部是 C#，AOT 没有额外风险；文字栈和 SDL3 是同一家族，不新增绑定作者。这条建议成立的前提是"游戏内界面很少"，需要作者确认（见第 6 节问题 2）。

## 4. 目标平台（D9）

| 平台 | wgpu-native | SDL3 | Native AOT 构建 | 签名与发布 | 建议 |
|---|---|---|---|---|---|
| Windows x64 | D3D12 和 Vulkan【记忆】 | 有 | 现在就能构建，`tools/publish-aot.ps1` 已跑通 | 见 5.4 | 唯一正式平台 |
| Linux x64 | Vulkan【记忆】；官方发布有 Linux 包【记忆】 | ppy.SDL3-CS 包里有 `linux-x64/native/libSDL3.so`（本机缓存检查）【核实】 | 不支持跨操作系统编译，必须在 Linux 上构建【核实】；产物的 glibc 下限等于构建环境的 glibc【核实】 | 不需要签名【记忆】 | 保持可构建，偶尔在 WSL2 或容器里构建一次；正式发布与否以后定 |
| Steam Deck | 同 Linux | 同 Linux | 原生 Linux 版或 Proton 运行 Windows 版 | Steam 处理 | 先靠 Proton 跑 Windows 版，需要时再出原生版【记忆：Proton 下 wgpu 走 Vulkan】 |
| macOS | Metal【记忆】 | 有 | 要在 Mac 上构建 | 要 Apple 开发者账号和公证【记忆】 | 不纳入预研 |
| 主机 | 官方不支持 | 部分支持 | 封闭套件 | 封闭 | 不纳入（已在第 8 节非目标里） |

建议把 D9 从"桌面优先"细化为：**预研和首个可玩版本只做 Windows x64；代码不写死 Windows（路径、换行、原生库名都走 .NET 和 SDL3 的跨平台接口），Linux x64 保持能编译能跑，发布时再决定是否正式支持。**

## 5. 打包

### 5.1 现状

`tools/publish-aot.ps1` 用 `dotnet publish -r win-x64 -p:PublishAot=true` 发布到 `artifacts/aot`。现有产物【核实，本机 `artifacts/aot` 目录】：

- `ZTestbed.exe`，`SDL3.dll`（来自 ppy.SDL3-CS 的 `runtimes/win-x64/native`），`wgpu_native.dll`（`ZEngine.WebGPU.csproj` 里 `CopyToPublishDirectory`），以及各程序集的 `.pdb`。
- `ZTestbed.exe` 只导入 `api-ms-win-crt-*`（通用 C 运行库，Windows 10 起是系统组件）【核实；"系统组件"一句为记忆】。
- `wgpu_native.dll` 导入 `VCRUNTIME140.dll`【核实】，干净的 Windows 上如果没装 VC++ 运行库会启动失败【记忆】。`SDL3.dll` 和 `libHarfBuzzSharp.dll` 不依赖它【核实】。

### 5.2 原生库怎么一起分发

| 做法 | 说明 | 建议 |
|---|---|---|
| exe 加同目录原生库（现状） | Native AOT 程序默认在程序目录找原生库【记忆】；NuGet 包的 `runtimes/<rid>/native` 会被自动复制到发布目录【记忆，SDL3 已实际如此】 | **采用** |
| 静态链接进 exe | 用 `DirectPInvoke` 加指向 `.lib`/`.a` 的 `NativeLibrary` 项【核实】。wgpu-native 的 Windows 发布包里确实带 54 MB 的静态库 `wgpu_native.lib`【核实】。但每个库都要有匹配工具链的静态版本，CRT 设置要一致，社区经验也建议仍然动态链接【核实，FNA 文档】 | 不做；单文件不是需求 |
| 单文件打包 | Native AOT 本身就是单个 exe，原生库仍在旁边 | 不需要额外处理 |

以后的原生库清单：

| 库 | 来源 | Windows | Linux | 许可证【记忆】 |
|---|---|---|---|---|
| wgpu-native | `tools/gen-webgpu.ps1` 下载官方发布 | `wgpu_native.dll`，依赖 VC++ 运行库【核实】 | `libwgpu_native.so`，要在脚本里加 Linux 包的下载 | MIT 或 Apache-2.0 |
| SDL3 | ppy.SDL3-CS | 包内自带【核实】 | 包内自带【核实】 | zlib |
| SDL3_ttf（已采用） | ppy.SDL3_ttf-CS，和 ppy.SDL3-CS 用同一个版本号（2026.1002.1，一起升级）；已确认进程里只有一个 `SDL3.dll`，Native AOT 可用【核实，2026-12-20】 | `SDL3_ttf.dll`，约 2 MB，包内自带【核实】 | 包内未确认 | zlib；内含 FreeType（FTL）和 HarfBuzz，发布时都要附声明（5.5） |
| HarfBuzz（若单独用） | HarfBuzzSharp.NativeAssets.Win32 / .Linux | 有【核实】 | 有，Linux 要在应用项目里直接引用原生包【核实】 | MIT 式 |
| cimgui（工具） | Hexa.NET.ImGui 包内 | 有 | 待确认 | MIT |
| miniaudio（`zaudio.dll`） | `tools/build-audio.ps1` 从官方源码编译，静态链接 C 运行库 | 有【核实】，缺了程序照常运行但没有声音 | 源码支持，脚本还没做 | 公有领域或 MIT-0【核实】；文本已随包放在 `licenses/miniaudio.txt` |
| Jolt | JoltPhysicsSharp，依赖 JoltPhysics.Native（joltc）【核实】 | 待确认 | 待确认 | MIT |

工具层的库（cimgui、ImGuizmo）只在开发构建里需要。建议发布构建不引用工具层程序集，原生库也就不会进发布目录；这要求工具层是单独的项目（与 `引擎内表现设计.md` 第 9 条"只在开发构建出现"一致）。

### 5.3 Windows 和 Linux 要注意的事

Windows：

- **VC++ 运行库**：二选一。①把 `vcruntime140.dll` 放到 exe 旁边（微软允许应用本地部署这些可再发行文件【记忆】）；②安装器或 Steam 的通用运行库组件装 VC++ 可再发行包【记忆】。建议①，打包脚本里自动复制，并在干净环境（Windows 沙盒）里跑一次 AOT 冒烟测试。
- **pdb**：发布包里去掉，留在构建机上做崩溃符号化。现有脚本统计大小时已经排除了 pdb。
- **ILC 警告**：现有脚本只放行 SharpGLTF 的警告；新增绑定库要同样列白名单，不要整体关掉。

Linux：

- 必须在 Linux 上构建（WSL2 或容器）【核实】。
- glibc 下限由构建环境决定：在 Ubuntu 20.04 上构建的产物不能在 18.04 上跑【核实】。.NET 10 本身的下限是 glibc 2.27（Ubuntu 18.04）【核实，来自 dotnet/runtime issue】。
- 如果走 Steam：Steam Linux Runtime 3.0（sniper）基于 Debian 11、glibc 2.31，4.0 基于 Debian 13；Steam 客户端自 2025-08 起不再支持 glibc 低于 2.31 的系统【核实，均为二手来源，不是 Valve 官方文档】。建议直接在 sniper 的 SDK 容器里构建【记忆：Valve 提供这个 SDK 镜像】。
- ppy.SDL3-CS 的 Linux 原生库最低要求未在包页写明；另一家 SDL3-CS 写的是 glibc 2.28【核实】。
- Linux 上 SDL3 同时支持 X11 和 Wayland【记忆】；RmlUi 的 Wayland 后端不支持输入法【核实】，如果以后选 RmlUi，要走它的 SDL 后端。

### 5.4 签名

| 场景 | 需要什么 |
|---|---|
| 开发和内部测试 | 不需要 |
| Steam 发行 | Steam 不要求 Authenticode 签名【记忆】 |
| 官网或 itch.io 直接下载 | 不签名会触发 SmartScreen"未知发布者"警告【记忆】。可选：①Azure Artifact Signing（原 Trusted Signing），基础版每月 9.99 美元、5000 次签名【核实】；个人开发者只限美国和加拿大，身份验证要几个工作日，开户即开始计费【核实】；签名后 SmartScreen 信誉仍按文件逐步积累，不会立即消除警告【核实，微软 Learn 文档】。②其他地区用 OV 证书，私钥要放在硬件令牌或云 HSM 里【记忆】 |
| Linux | 不需要签名；Steam 之外可以发 tar 包，或 AppImage、Flatpak【记忆】 |

建议：只签自己的 exe，第三方 DLL 保持原样；签名放在打包脚本的最后一步，用时间戳服务器。签名是账号和法律责任（`预研规划.md` 6.1"发布、许可证、商店、签名"由人负责），开通由作者决定。

### 5.5 许可证声明

miniaudio 的许可证已经随构建和发布放进 `licenses/`；其余的清单还没做。wgpu-native、SDL3、SDL3_ttf、HarfBuzz、FreeType、Jolt、Dear ImGui、.NET 运行时都要求随包附带版权和许可证文本，FreeType 的 FTL 还要求在文档里致谢【记忆】。建议打包脚本从各包和 `tools/gen-webgpu.ps1` 的下载缓存里收集许可证，生成 `THIRD-PARTY-NOTICES.txt` 放进发布目录；它是派生产物，不进仓库。这样也符合 P1：清单由脚本从依赖推出，可以 diff。

### 5.6 打包脚本的改动方向（不在本次范围）

按"单一入口"的规范，以后的发布脚本建议在一条命令里完成：AOT 发布、复制 VC++ 运行库、去掉 pdb、生成许可证声明、在干净目录里冒烟运行、（可选）签名、打 zip。Linux 版用同一脚本的 `-Rid linux-x64` 参数，在容器里执行。

## 6. 等作者决定的问题

已答（2026-12-16）：

- D12 接受：工具用 Dear ImGui，游戏内自建薄层；游戏内界面很少。
- D9 接受：只做 Windows x64，Linux 保持可构建。
- 玩家不需要在游戏内打字：游戏内界面不接输入法，只做中文显示和字体回退。输入法只在工具层。
- 暂时不考虑发行：以下问题都推迟到决定发行时再答，在此之前打包只保证开发和自测用的 Windows x64 发布目录能在干净机器上运行（VC++ 运行库、冒烟测试）。

补充（作者 2026-12-17）：有可能上 Steam；暂不支持 mod（`预研规划.md` D30）。下面几问仍推迟到真要发行时再答。

推迟到发行时：

1. Steam Deck 是否是明确目标？这决定 Linux 原生版的优先级。
2. 发行渠道是 Steam、itch.io，还是自己的网站？这决定要不要签名、要不要 Steam Linux Runtime。
3. 代码签名：如果要官网直接下载，作者是否在美国或加拿大（决定能否用 Azure Artifact Signing），是否愿意每月付费？
4. 游戏内的中文字体：用思源黑体或 Noto Sans SC 这类开源字体，还是另购有风格的商业字体（影响子集化和许可证）？

## 7. 落地时的验证清单（接入时做，不是本课题）

- Hexa.NET.ImGui 在 Native AOT 下发布运行，ILC 警告列入白名单。
- 中文字体按需加载；微软拼音输入时候选窗口位置正确；Linux（Fcitx5）下同样能输入。
- C# wgpu 后端支持 `RendererHasTextures`，在 `ZTestbed` 的窗口和无头模式下都能出图，加入截图测试。
- 干净 Windows 沙盒里运行发布目录，确认 VC++ 运行库问题已处理。
- 调参面板改值后，参数文本出现新值和 D19 标记；重启后值保持。

## 8. 参考

- [RmlUi 仓库（后端、许可证、数据绑定）](https://github.com/mikke89/RmlUi)
- [RmlUi 文档：IME](https://mikke89.github.io/RmlUiDoc/pages/cpp_manual/ime.html)
- [RmlUi.Net](https://github.com/Chorizite/RmlUi.Net)
- [Hexa.NET.ImGui](https://github.com/HexaEngine/Hexa.NET.ImGui)、[NuGet](https://www.nuget.org/packages/Hexa.NET.ImGui)、[AOT 相关 issue](https://github.com/HexaEngine/Hexa.NET.ImGui/issues?q=AOT)
- [ImGui4NET](https://github.com/StArraySharp/ImGui4NET)
- [ImGui.NET（NuGet）](https://www.nuget.org/packages/ImGui.NET)
- [Dear ImGui：FONTS.md（1.92 动态字体、MergeMode）](https://github.com/ocornut/imgui/blob/master/docs/FONTS.md)
- [Dear ImGui：releases](https://github.com/ocornut/imgui/releases)
- [Dear ImGui：imgui_impl_wgpu.cpp](https://github.com/ocornut/imgui/blob/master/backends/imgui_impl_wgpu.cpp)
- [ImGuizmo](https://github.com/CedricGuillemet/ImGuizmo)
- [SDL3：SDL_HINT_IME_IMPLEMENTED_UI](https://wiki.libsdl.org/SDL3/SDL_HINT_IME_IMPLEMENTED_UI)、[文字输入教程](https://wiki.libsdl.org/SDL3/Tutorials/TextInput)
- [SDL3_ttf：TTF_AddFallbackFont](https://wiki.libsdl.org/SDL3_ttf/TTF_AddFallbackFont)、[自定义文字引擎公告](https://discourse.libsdl.org/t/sdl-ttf-added-support-for-custom-font-atlas-and-text-drawing-implementations/54600)
- [ppy.SDL3_ttf-CS](https://www.nuget.org/packages/ppy.SDL3_ttf-CS)
- [HarfBuzzSharp](https://www.nuget.org/packages/HarfBuzzSharp)
- [NoesisGUI 许可](https://www.noesisengine.com/licensing.php)
- [CSClay](https://www.nuget.org/packages/CSClay)
- [Native AOT 互操作（DirectPInvoke、静态链接）](https://learn.microsoft.com/dotnet/core/deploying/native-aot/interop)
- [Native AOT 交叉编译限制](https://learn.microsoft.com/dotnet/core/deploying/native-aot/cross-compile)
- [FNA：NativeAOT on PC](https://fna-xna.github.io/docs/appendix/Appendix-A:-NativeAOT-on-PC)
- [dotnet/runtime #109939（.NET 10 的 Linux 基线）](https://github.com/dotnet/runtime/issues/109939)
- [Azure Artifact Signing 定价](https://azure.microsoft.com/en-us/pricing/details/artifact-signing/)、[微软代码签名选项](https://learn.microsoft.com/windows/apps/package-and-deploy/code-signing-options)
- [Steam Runtime issue #613](https://github.com/ValveSoftware/steam-runtime/issues/613)、[glibc 与 Steam 运行时（二手）](https://bugnet.io/blog/how-to-fix-version-glibc-not-found-for-your-linux-game)
- [JoltPhysicsSharp](https://www.nuget.org/packages/JoltPhysicsSharp/)
