# WorldBox MC Bridge

在 WorldBox 进程里跑一个 Minecraft 1.21.1 服务端，把 WorldBox 的世界以方块形式实时同步到 MC 客户端，
并把 MC 玩家反向显示成 WorldBox 里的人类单位。

- 协议：**767**（Minecraft 1.21.1），客户端用 NeoForge 21.1
- 进程：**只有一个**。服务端线程住在 `worldbox.exe` 里，不需要额外程序、不需要 Java
- 端口：`25565`

---

## 1. 两侧的分工

```
┌───────────────────── worldbox.exe ─────────────────────┐
│                                                        │
│  Unity 主线程                       服务端线程(每连接1个)│
│  ─────────────                      ──────────────────│
│  Main.Update()                      McServer.Handle()  │
│     ↓ 每 50ms                          ↓ 10ms 轮询     │
│  WbSnapshot.Build()  ── WbFrame ──→  RefreshFrame()    │
│     ↑ 脏格子增量                        ↓              │
│  DirtyTiles(Harmony)                ResendChanged()    │
│                                     实体同步 / 区块流式 │
└────────────────────────────────────────────────────────┘
```

**关键约束**：`WbSnapshot` 只能碰 Unity 对象，必须在主线程；`McServer` 只碰 `WbFrame` 里的
纯数据（`byte[]` / `List`），可以在任意线程。两侧靠 `WbFrame` 解耦，不共享可变状态。

---

## 2. 文件地图

| 文件 | 职责 |
|---|---|
| `Code/Main.cs` | 模组入口（`[ModEntry]`）。控帧节奏，装 Harmony 钩子，起服务端，每帧驱动 `McPlayerActor.Tick()` |
| `Code/WbFrame.cs` | 一帧快照 `WbFrame` + 采集器 `WbSnapshot`。地形分类（材质/地物）、增量更新、发布缓冲 |
| `Code/DirtyTiles.cs` | Harmony postfix 挂在 `MapBox.setTileDirty`，记录被改过的格子 |
| `Code/McPlayerActor.cs` | MC 玩家 → WorldBox 人类单位 + 给他建一个真实王国（君主旗标） |
| `Code/Mc/McWire.cs` | VarInt / String / UUID / 帧封装 / 发送 |
| `Code/Mc/McLoginBody.cs` | `login`（play 43）包体 |
| `Code/Mc/McChunkBody.cs` | `level_chunk_with_light`（39）包体：地形、调色板、光照、heightmap |
| `Code/Mc/McEntityBody.cs` | `add_entity` / `set_entity_data` / `teleport_entity` / `remove_entities` |
| `Code/Mc/McEntitySync.cs` | 把附近的 WorldBox 单位同步成兔子 + 头顶命名牌 |
| `Code/Mc/McServer.cs` | 握手 / 登录 / configuration / play，区块推送与重发，主循环 |
| `Code/Mc/Props/` | 地物（树、火山）生成模块，见第 5 节 |

**配套验证手段**（不在运行时链路上，未随本仓库发布）：

| 环节 | 用途 |
|---|---|
| 编译检查 | 用 `dotnet build` 编译整个 `Code/**/*.cs`，引用 publicized 的 `Assembly-CSharp` |
| 数值测试 | 高度映射、坡度限制、量化破碎度、区块包体严格自解析、地物方块统计 |
| 独立解析 | 用另一套实现解开区块包体，与 C# 侧交叉验证 |
| 原版对照 | 反编译原版 MC 的树形类（trunk / foliage placer），移植时逐行照抄 |

---

## 3. 地形高度管线（`McChunkBody.BuildYGrid`）

这是整个项目最容易出错的地方，顺序不能改：

```
① 原始 height(0..255)  ──┐
② 类型段位 bases         ─┴→ BandRelativeHeight()   保留原段内比例，搬到当前类型所在的段
                              ↓                      （WorldBox 的 Height 只在开图时算一次，
                                                      玩家改地形只换类型，不写 Height）
③ HeightToY()             单调三次 Hermite 分段插值（斜率连续，锚点来自 TileLibrary.height_min）
                              ↓
④ Blur3x3 × 3             平滑
⑤ LimitSlope × 8          坡度限制（talus，体积守恒）：断崖摊成斜坡
⑥ Blur3x3 × 2             尾平滑：把直线斜坡收成 S 形
                              ↓
⑦ SampleY()               Catmull–Rom 双三次采样（格子中心对齐）
⑧ Roughness()             多尺度微起伏 ±0.6 格（波长 26/9/4），打散平行梯田
⑨ QuantizeY()             平滑噪声抖动取整（值域 [0,1)，平地仍然严格平）
                              ↓
                        Section y 网格
```

对应的可调常量都在 `McChunkBody` 顶部：`SmoothPasses` / `MaxStepPerTile` / `SlopePasses` /
`TailSmoothPasses` / `RoughnessStrength` / `DitherCell` / `DitherStrength`。

**方块列表**：`Blocks` 里的 state id 全部对照 1.21.1 实际值核对过（`Grass=9`、`Stone=1`、
`OakLog=131`、`OakLeaves=264`、`Basalt=5853`、`Deepslate=24905` …）。

---

## 4. 增量更新与发布

**主线程侧**（`WbSnapshot.Build`）：

1. 从 `DirtyTiles` 取出被改动的格子 → 只重算这些 `_tiles/_heights/_bases/_props`
2. 没有脏格子时直接返回 `null`（这一帧零开销）；每 5 s 做一次全图核对，漏掉的改动会补上并打日志
3. 有新内容才 `BlockCopy` 到 **3 个轮转槽**之一并发布，服务端线程读到的永远是稳定快照

**服务端侧**：`seq` 变了才干活。`ChunkHash` 覆盖**本区块外扩 2 格 tile + 平滑后的 yGrid** ——
因为渲染一列要用邻格的采样数据，只哈希自己的 4×4 会漏掉跨区块接缝（曾经的真 bug）。

区块按视距流式推送（`ViewChunks = 12`），走远自动从账本里清掉，走回来重新下发。

---

## 5. 地物模块（`Code/Mc/Props/`）

地物 = WorldBox 的建筑（`WorldTile.building`），编号由 `WbSnapshot.PropCode` 按
`building.asset.id` 打标，与 `PropIds` 对齐。

```csharp
internal interface IPropBuilder { void Build(PropWriter w, PropContext c); }
```

- `PropWriter.Add(worldX, y, worldZ, block)` 按**世界坐标**投放，越界自动丢弃
  → 一格地物在一个区块里只生成一次，跨区块部分由邻块自己裁剪
- `PropRegistry.StampChunk(...)` 在 `BuildSections` 末尾统一调用一次

**新增一种地物**：`PropIds` 加常量 → 写一个 `IPropBuilder` → `PropRegistry._map` 加一行。

树的形状是**逐行照搬原版**（对照原版 `StraightTrunkPlacer` / `FancyTrunkPlacer` / `BlobFoliagePlacer` / `FancyFoliagePlacer`）：

| 变体 | 原版配置 |
|---|---|
| 普通橡树 | `StraightTrunkPlacer(4,2,0)` + `BlobFoliagePlacer(2,0,3)` |
| 大橡树 | `FancyTrunkPlacer(3,11,0)` + `FancyFoliagePlacer(2,4,4)` |

两者树干都是 **1 格宽**；大橡树的区别是更高、上方按随机方位角伸枝、每个枝头一个冠心。

---

## 6. 关键常量速查

| 常量 | 值 | 位置 |
|---|---|---|
| `ProtocolVersion` | 767 | `McServer` |
| `BlocksPerTile` | 4（一格 = 4×4 方块） | `McServer` |
| `ViewChunks` | 12 | `McServer` |
| `EntityRadiusBlocks` / `EntityMaxCount` | 96 / 64 | `McServer` |
| `EntityTypeRabbit` | 84 | `McEntityBody` |
| 自定义名字元数据 | 索引 2，序列化器 6（OPTIONAL_COMPONENT） | `McEntityBody` |
| 名字可见元数据 | 索引 3，序列化器 8（BOOLEAN） | `McEntityBody` |
| `SeaLevel`（MC 水面 y） | 62 | `McChunkBody` |
| `WbShoreHeight`（WorldBox 海平面） | 98 | `McChunkBody` |
| `FrameInterval` | 0.05 s | `Main` |

**注册表**：configuration 阶段原样回放 `Resources/registry_blob.bin`（49164 B，11 帧：
`select_known_packs` + 9 个同步注册表 + `finish_configuration`）。
注意 `entity_type` **不在**同步注册表里，实体类型 id 是客户端内置的。

---

## 7. 调试

| 输出 | 内容 |
|---|---|
| `chunk_debug.txt` | 世界尺寸、材质表、高度直方图（按 `TileLibrary.height_min` 分段）、y 范围、最大坡度 |
| `chunk_0_0.bin` | 区块 (0,0) 的原始包体，可丢给 `decode_chunk.py` |
| `[perf]` 日志（每 10 s） | 采集耗时 / 最大值 / GC / 帧数，用来看主线程开销 |
| `[mc]` 日志 | 握手、登录、区块推送数量、重发数量、世界尺寸变化 |
| `[player]` 日志 | 玩家单位生成、王国创建（`建立王国 id=… king=…`） |
| `[dirty]` 日志 | 钩子安装结果；`full verify fixed N cells` 表示脏标记漏了改动 |

---

## 8. 开发注意事项

1. **每次改完 `.cs` 必须删掉** `NML/CompiledMods/<UID>.dll` 与同名 `.pdb`，
   否则 NML 会用旧 DLL，测到的是上一版行为
2. 改协议字段前先查原版反编译源码或客户端 jar 字节码，**不要猜**；
   高度、NBT 前缀、元数据字段顺序都踩过猜错的坑
3. 包体改动后跑一遍严格自解析校验：多一个或少一个字节都必须失败
4. 主线程开销控制在 1 ms 以内；`WbSnapshot` 里任何按格全图的循环都要走脏格子路径

---

## 9. 已知偏差

- 树只区分「普通橡树 / 大橡树」两档形态，针叶与棕榈暂用同一骨架（`PropRegistry` 里可以替换）
- 木材材质统一橡木，云杉/丛林等 log 的 state id 尚未核对，不敢乱填
- 火山的体量只有 4×4 方块，原版视觉上占好几格；要做大需要跨格搜索
- 玩家断开后，他在 WorldBox 里的单位与王国会留在地图上（`Actor.die` 是 private，没有干净的公开移除接口）
- 单位移动用 5 Hz `teleport_entity`，会有轻微顿挫；后续可换 `move_entity_pos`
