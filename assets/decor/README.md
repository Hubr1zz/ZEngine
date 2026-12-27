# 装饰素材库

> 这个仓库只带目录约定和分类名，不带素材文件和生成它们的脚本。按下面的目录放进自己的模型，编辑器的"素材库"面板就会列出来。

位置：仓库顶层的 `assets/decor/`（2026-12-26 从 `testbed/assets/decor/` 搬来），各游戏共用，不属于哪一个游戏或测试场景。素材的约定（原点、每米像素、命名、三角形和分档）见 `docs/素材规范.md`，检查用 `ZTestbed assets check`。

碎石、建筑残件、小植被、墙面锈痕等可复用的装饰素材。在编辑器底部的"素材库"页签里看图挑选，模型可以直接拖进画面（没有这个页签时：菜单"窗口 > 素材库"）。

| 目录 | 内容 |
|---|---|
| `models/rubble/` | 碎石堆 `rubble_a`–`e`，贴墙碎屑带 `rubble_f`、`rubble_g` |
| `models/ruins/` | 建筑残件：水泥碎堆 `heap_*`、钢筋堆 `rebar_*`、带钢筋的断块 `chunk_*`、楼板断口 `slab_edge_*`、护栏 `railing`、阳台 `balcony`、三种立面 `facade_*`（3.2 × 3.1 m 一格）、窗框、钉窗木板；带 `_broken` 的是破损版 |
| `models/roof/` | 楼梯间、水箱、风道、管子堆、天线、灯杆（灯罩只会发亮，要照亮周围得另放灯） |
| `models/roots/` | 大树根：竖起、拱起、平躺各一 |
| `models/plants/` | 灌木、蕨、常春藤、藤蔓、垂苔、根、草、落叶；`rail_*` 是沿栏杆的植被，`fringe` 是沿边缘的垂草。废墟庭院用的见下表 |
| `models/wall/` | 墙面剥落 `flake_*`、锈痕 `stain_*`、水痕 `drip`，都是薄片模型 |
| `models/decor.materials` | 以上模型用到的材质：`dressing`、`plaster_light` 和 `ruin_*`。`dressing` 开了透光 `transmission = 0.5`，灯在植物背后时叶子透亮（`docs/薄片透光.md`）。描边分组写在 `outline`：植物是 `foliage`，其余是 `decor` |
| `textures/decals/` | 贴花单图：锈痕、水痕、苔斑、剥落、烟熏、水渍 |
| `textures/cards/` | 植被卡片单图，另有布条 `rag_a`、碎片 `shards_a` |
| `thumbs/` | 每个素材的缩略图，路径和素材对应，由脚本生成 |
| `decor.params` | 面板里的分类名和顺序：`folder.<文件夹> = <序号> <名字>` |

废墟庭院的植物（`models/plants/`，由 `gen_plants.py` 生成）：

| 模型 | 是什么 | 摆法 |
|---|---|---|
| `tree_layered` | 枝叶分层平展的树，冠宽约 6 m | 一处一两棵，作远景的主体 |
| `sapling_a`、`sapling_b` | 多干幼树，高 3 m 和 1.9 m | 墙角、台阶旁 |
| `blossom_white`、`blossom_red` | 白花、红花灌木 | 白的靠墙或水边，红的放前景 |
| `spider_lily_a`、`spider_lily_b` | 彼岸花，3 枝和 13 枝 | 成片重复摆，底下垫 `flower_carpet` 或草 |
| `umbel` | 伞形白花的高野花 | 单丛点缀 |
| `flower_carpet` | 低矮的白花地被，直径 1.3 m | 互相压边铺开 |
| `grass_long`、`grass_broad` | 细长叶和宽叶的草丛 | 水边、柱脚 |
| `waterlily_a`、`waterlily_b` | 睡莲，带花和只有叶 | 原点放在水面高度 |
| `ivy_curtain` | 从边缘垂下的大叶藤幕，宽 1.8 m、垂 2.2 m | 原点放在檐口，背面贴墙 |
| `ivy_cover` | 贴墙的常春藤，约 2.4 m 见方 | 互相压边铺满一面墙 |
| `moss_mound_a`、`moss_mound_b` | 苔藓丘 | 底边埋进地面 |
| `bush` | 小灌木，高 0.6 m，枝条朝各个方向长 | 墙角、地面，可以近看 |
| `fern_a`、`fern_b` | 蕨丛，宽约 0.9 m；`fern_a` 直立、带卷曲的嫩芽，`fern_b` 更密、外圈下垂 | 阴湿处的地面、墙脚 |
| `weed` | 宽叶杂草，带细叶和褐色穗子，高 0.45 m | 地面、石缝，成片撒 |
| `moss_hang` | 垂苔，长 0.8 m | 原点贴在檐口或横梁的底面 |
| `vine_a`、`vine_b` | 几股缠在一起的垂藤，长 1.9 m 和 1.6 m，四面都有叶子 | 原点贴在檐口、栏杆或天花板 |


## 用法

- **模型**：场景直接写这里的路径，不要复制文件。三件事（做法和理由见 `docs/素材复用与仓库体积.md`）：
  - 游戏在 `IGame.SharedContent` 里声明素材库所在的内容目录（Empty 已经声明）。没声明的游戏引用这里，`ZTestbed scenes check` 会报错，因为发布后找不到文件。测试场景不用声明。
  - 场景的 `.materials` 里写一行 `include.decor = <本目录>/models/decor.materials`，库模型的材质就用库里的行，不用抄。想改某个材质，在场景的 `.materials` 里写一整组同名的行，以场景的为准。编辑器保存时会自动补这一行。
  - 发布（`tools/publish-game.ps1`）只带场景引用到的文件，缩略图和没用到的模型不带。
  
  模型不带碰撞，能挡路的要自己加。
- **贴花和卡片**：引擎读的是图集 `testbed/assets/dressing/`，单图只供查找和再加工。单图文件名就是图集里的切片名，在 `.dressing` 里直接写这个名字。单图看起来是红、黄、绿色：通道里存的是明暗和分区，不是成品颜色，颜色由调色板给；缩略图是上了示意色的样子。

## 来源与更新

- `ruins`、`roof`、`roots` 由 `testbed/dressing/gen_decor.py` 生成，零件和尺寸取自排线测试的废墟城市 `testbed/research/ink_city/build_city.py`。碎堆重新摆过：原来的碎块悬空，要成片堆叠才好看。墙面贴图取自百叶井的灰墙，缩到 512。
- `rubble`、`wall` 和 `plants` 里没有列在上表的模型原先是泵房的（2026-12-24 复制过来），由 ArtPipeline 的 `trials/pump_room/assets/` 脚本生成。泵房从 2026-12-25 起直接引用这里，自己不再留副本，所以改这里的模型会改到泵房的画面。
- 上表的植物由 `testbed/dressing/gen_plants.py` 生成：叶子和花瓣是真实的薄片，不随风动，也没有对应的植被卡片。颜色在脚本开头的 `RAMPS`。重做：

  ```
  pwsh tools/regen-assets.ps1 plants -Write
  ```
- 700 个三角形以上的植物在同一个 `.glb` 里带两个低档（节点名 `_LOD0`、`_LOD1`、`_LOD2`，约 28% 和 6% 的三角形），引擎按屏幕大小自动选，见 `docs/植被分档与风.md`。上表植物的低档由 `gen_plants.py` 一起生成；`ivy`、`rail_*`、`roots` 用下面的命令补，换了原模型要重跑：

  ```
  pwsh tools/regen-assets.ps1 plant-lods -Write
  ```
- 单图由 `testbed/dressing/gen_atlas.py` 生成的图集按 `atlas.tiles` 切出；改贴花要改脚本，再重新切。
- 新素材按类放进 `models/<类>/` 或 `textures/<类>/`，然后重新生成缩略图，更新这份说明；新建的类在 `decor.params` 里起名字：

  ```
  pwsh tools/regen-assets.ps1 decor-thumbs -Write
  ```

  目标换成 `decor` 重做废墟组件并重新切贴图。`pwsh tools/regen-assets.ps1 -List` 列出全部目标；不带 `-Write` 时只写到 `out/regen-assets/` 并和入库文件逐字节比对，不动仓库里的文件。Blender 的位置只在 `tools/blender.ps1` 里（环境变量 `BLENDER_EXE` 优先）。
