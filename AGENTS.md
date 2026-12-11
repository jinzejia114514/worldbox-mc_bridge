# WorldBox MC Bridge

WorldBox 里直接开一个 Minecraft 1.21.1 服务端，把世界铺成方块同步过去；MC 玩家反过来在 WorldBox 里有一个人类化身（原版 `human` 单位）和一个王国，下线就自动杀掉。

只有一个进程。不用额外程序，不用 Java，服务端线程就跑在 `worldbox.exe` 里面，监听 25565。

## 怎么跑起来的

Unity 主线程每 50ms 采一次世界，塞进 `WbFrame` 这坨纯数据；每个连接一个服务端线程，读最近的 `WbFrame` 往外发。

```
Unity 主线程                        服务端线程（每连接一个）
Main.Update()                       McServer 主循环
  → WbSnapshot.Build()  ──WbFrame──→  RefreshFrame()
       ↑ 脏格子增量                    → 区块推送 / 重发
  DirtyTiles（钩子挂在                  → 实体同步
  MapBox.setTileDirty 上）
```

硬规矩就一条：`WbSnapshot` 摸的是 Unity 对象，只能在主线程；`McServer` 只摸 `WbFrame` 里的 `byte[]`，随便哪个线程。两边不共享可变状态，所以不用加锁。

## 文件

- `Code/Main.cs`：入口，管帧节奏、装钩子、起服务端、每帧驱动玩家化身的 tick
- `Code/WbFrame.cs`：`WbFrame` + 采集器 `WbSnapshot`。素材分类、增量、发布用的轮转槽
- `Code/DirtyTiles.cs`：`MapBox.setTileDirty` 的 Harmony postfix，记下改过的格子
- `Code/WbAccess.cs`：需要反射才能拿到的游戏字段，集中缓存（含房子的等级/废墟、麦田成长等级）
- `Code/McPlayerActor.cs`：MC 玩家 → 原版 `human` 单位，给他建个真王国，下线自动杀掉
- `Code/Mc/McServer.cs`：握手、登录、configuration、play，区块推送与重发，主循环；掉地兜底
- `Code/Mc/McChunkBody.cs`：区块包体，地形、调色板、光照、heightmap
- `Code/Mc/WbBiome.cs`：群系 → 生物群系 / 地表方块
- `Code/Mc/McEntityBody.cs` / `McEntitySync.cs`：附近单位 → 兔子 + 头顶命名牌
- `Code/Mc/McWire.cs`：VarInt、String、UUID、帧封装
- `Code/Mc/Props/`：地物生成器
  - `TreeShapes.cs` / `TreeProfile.cs` / `TreePropBuilder.cs`：树（按原版生成算法）
  - `PlantTable.cs` / `PlantProp.cs`：小花小草
  - `VolcanoProp.cs`：火山
  - `HousePropBuilder.cs`：房子 / 帐篷 / 井 / 篝火 / 风车 / 码头 / 围栏 / 教堂 / 市场 / 矿洞 / 雕塑 / 耕地
  - `StructStamp.cs`：把一份结构贴到世界里（对齐、只写自己那几格、斜坡补地基、水面/陆地锚点）
  - `PropCatalog.cs` / `PropIds.cs`：地物编号总表（编号 → 生成器）
  - `PropRegistry.cs` / `PropWriter.cs`：按区块遍历地物、往区块里写方块
- `Code/Mc/Struct/`：Minecraft 结构（`.nbt`）的读取与登记
  - `StructNbt.cs`：gzip + NBT 解析（只认 size / palette / blocks）
  - `StructLibrary.cs`：按 id 从 `Resources/structures/*.nbt` 按需加载并缓存
  - `StructCatalog.cs`：编号 ↔ 种族 / 档位 / 废墟
  - `StructBlocks.cs` + `StructBlockTable.cs`：方块状态 → MC 全局 state id（**自动生成**）

## 结构文件（房子 / 道路 / 耕地 / 市政建筑）

`Resources/structures/*.nbt` 是原版 structure 格式（gzip NBT）。**结构和自己摆的方块都来自第三方现成作品**，
不手搓建筑：

| 类别 | 来源 | 许可证 |
|---|---|---|
| 房子（人类五档 + 帐篷） | Repurposed Structures `villages/oak/houses/*`、`outposts/*/tent1` | LGPL-3.0 |
| 教堂 | Repurposed Structures `villages/birch/houses/temple_4` | LGPL-3.0 |
| 市场 / 雕塑 / 矿洞 | Moog's Voyager Structures（`stall/red_stall`、`villager_statue`、`mine_with_campsite` 裁坑口） | MIT |
| 耕地 / 篝火 / 风车 / 码头 / 围栏畜栏 / 井 | 自己生成（`props_build.py`） | 本项目 |

**不允许**用 CC-BY-NC-ND / CC-BY-NC-SA 的件（CTOV、Towns and Towers 就是）：ND 禁止分发改编物，
SA 与本项目的 GPL-3 互斥。现在的组合是 LGPL-3 + MIT，都能随 GPL-3 一起发。

工具链在 `_projects/tools/`（不在仓库里）：

```
housenbt/                  # 结构生产线（Python：nbtlib + minecraft-data）
  import_rs.py             # 从 Repurposed Structures 导入房子/教堂，带旋转与废墟派生
  import_props.py          # 从 Moog's Voyager 导入市场/雕塑/矿洞
  props_build.py           # 手写生成器：篝火/风车/码头/耕地/空耕地/围栏/井
  recipes/roads.py         # 道路：单块纯色 dirt_path 4×4
  gen.py / emit_table.py   # 生成 .nbt / 生成 StructBlockTable.cs
  check.py                 # 硬校验：尺寸上限、门能走进、配色分层、state 可解析
  verify_stitch.py         # 路面拼接验证
housesrc/                  # 下载下来的结构包（RS / MVS / CTOV，只在本地）
structcheck/               # 离线验证器：确认每个 .nbt 都能被 mod 侧读出方块
worldfall/                 # WorldFall 模型解包与体素化（目前没接进房屋）
```

几条硬约定：

- 一个 WorldBox 建筑**只砌一栋**：地块（`BuildingFundament`，3×3 ~ 7×7 格）里只有 `current_tile` 出编号
- **坐标朝向**：世界盒子的 tile y 越**大**越靠屏幕上方（北，`WorldTile.posV` 用的是 Unity 朝上的 y），
  MC 的 +z 是南。帧里统一按 MC 方向存（`WbSnapshot.FrameRow` = `h-1-y`，行号 = MC 的 z），
  反向换算（出生点、`FocusTileZ`、单位方块位置）也要翻。少翻一次，整张地图就上下镜像 ——
  「往左走、世界盒子里看着像往右」
- 房子的正常版和废墟版**同占地同墙位**（废墟是 `edit.derive_ruin` 从同一份蓝图派生的）
- 导入的房屋按门朝向自动旋转；旋转**只改 `facing`**，`shape`/`hinge` 是相对朝向定义的，不能动
- 耕地是**地形叠加层**（`TileType.farm_field`），必须看 `t.Type`（`top_type ?? main_type`）
- 道路**不进地物编号空间**：它也是地形叠加层（`TileType.road`），地表直接铺 `dirt_path`
  （`Material` → `McChunkBody.BlockFor("road")`）。道路一旦占编号就跟房子抢同一层格子，
  房子会算不出空地、整栋不砌 —— 这就是「路把房子顶没」
- `StructBlockTable.cs` 是生成物，加了新结构一定要重跑 `python emit_table.py`，否则新方块在游戏里会变空气
- 尺寸上限在 `check.py` 的 `CLASS_LIMITS`：房子按 WorldBox 地块大小定（hut 9 / small 10 / mid 12 / large 14 / hall 18），
  附属建筑 `prop` 是 16×20

## 群系对照

WorldBox 的群系（`t.Type.biome_id`，形如 `biome_grass`）到 MC 的映射全在 **`Code/Mc/WbBiome.cs`**，
分四段：

| 位置 | 作用 |
|---|---|
| `WbBiome.Mc`（`:23`） | MC 群系注册表 id 常量（Plains / Meadow / CherryGrove / DeepDark …） |
| `LookupMc()`（`:56`~`:96`） | `biome_xxx` → MC 群系，按温带 / 干旱 / 湿热 / 寒冷 / 特殊 / 生物污染分组 |
| `McId()`（`:109`） | 查上表；查不到按地表方块 `ByBlock()` 兜底；再不行给 Plains |
| `ByBlock()`（`:124`） | 没有群系标记时按方块材质给群系：水→ocean、冰→frozen_ocean、雪→snowy_plains、岩浆→basalt_deltas、沙/黏土→beach、岩石→stony_peaks、其余→plains |
| `Surface()`（`:148`） | **群系 → 地表方块**：permafrost→雪、celestial→紫水晶、desert→沙、rocklands→石、wasteland/tumor/pumpkin→粗土、infernal→下界岩、corrupted/paradox→深板岩、singularity→黑石、crystal→钻石块、candy→粉色羊毛、cybertile→平滑玄武岩、mushroom/enchanted/biomass→苔藓 |

上下游：

- 采集端：`WbSnapshot.BiomeOf()`（`WbFrame.cs:384`）读 `t.Type.biome_id`（先 top 再 main），
  `BiomeIndex()` 压成 1 字节下标，`frame.biomes` 是名字表
- 服务端：`McChunkBody.BuildSections`（`McChunkBody.cs:862-869`）每列算 `McId()` 写群系容器，
  再用 `Surface()` 改地表方块
- 花草品种：`Code/Mc/Props/PlantTable.cs` 也按群系挑
- 离线自检：`_projects/tools/biomecheck/`

两条硬约定：

- **地表方块的主来源不是群系**，是 `WbSnapshot.Material()` → `McChunkBody.BlockFor()`
  （草 / 沙 / 石 / 土径 / 耕地…）。群系只负责「特殊群系把草换成别的」
- `Surface()` 只允许改**本来是草**的格子（函数第一行就把非草的材质原样返回），
  所以沙地、岩石、雪、冰、水、岩浆、道路永远不会被群系写成泥土；
  **没有群系标记的裸地方块铺泥土**

加一个新群系：`Mc` 加 id → `LookupMc` 加 case →（可选）`Surface` 加地表覆盖 → 跑 `biomecheck`

## 改代码时

1. 改完 `.cs` 先删 `NML/CompiledMods/<UID>.dll` 和同名 `.pdb`，不然 NML 用旧 DLL，测到的是上一版
2. 区块 / 实体包体动过之后，跑一遍 `_projects/tools` 下的离线自检（`biomecheck`、`heightcheck`、`treecheck`、`structcheck`），少一个字节都要报错
3. 动了结构（房子/道路/耕地/市政建筑）就跑对应的 `import_*.py` / `props_build.py` + `python emit_table.py`，让产物和 `StructBlockTable.cs` 一起更新
4. 主线程别超 1ms；`WbSnapshot` 里任何全图循环都必须走脏格子
5. 不留调试开关、一次性日志、临时文件
6. 改动按主题**本地提交**（一个主题一个 commit，信息写「做了什么 + 为什么」）；
   **不要主动 push、不要主动发 release**，等明确要求再推
7. 发版打包（只有明确要求发版时才做）：
   1. `mod.json` 版本号 +1
   2. `wbmod-check`、`wbmc-dist -c Release` 都要 0 错误
   3. 包结构和大包路径照旧：`_projects/dist-package/WorldBoxMcBridge/` 里放
      `mod.json` / `icon.png` / `LICENSE` / `KANAZAWA_WORLDBOX_MCBRIDGE.dll`+`.pdb` /
      `GameResources/` / `Resources/`（含 `structures/*.nbt`），压缩成
      **`WorldBoxMcBridge/dist/KANAZAWA_WorldBoxMcBridge_<版本>.zip`**
      （仓库里那个 `dist/`，`.gitignore` 里忽略掉的；别放到 `mods/dist/` 去），
      zip 内根目录是 `WorldBoxMcBridge/`
   4. **打包目录那份 `mod.json` 必须补 `"modType": 1`**（编译版标记）。
      开发目录是源码模式，没有这一项；直接照抄会让 NML 认不出编译包，0.4.1 首次发版就漏了这个
   5. release 用仓库里存的 GitHub token（`git credential fill` 能取到）走 REST API 建，
      资源名 `KANAZAWA_WorldBoxMcBridge_<版本>.zip`，发完把包下回来验一遍 zip 内容和 `modType`

## 再细一层

线格式在 **[PROTOCOL.md](PROTOCOL.md)**；其它实现细节按代码里的注释走，代码本身就是文档。
