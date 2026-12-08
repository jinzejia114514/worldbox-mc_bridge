# WorldBox MC Bridge

WorldBox 进程里直接开一个 Minecraft 1.21.1（协议 767）服务端，把 WorldBox 的世界铺成方块实时同步过去，MC 玩家反过来在 WorldBox 里有一个人类化身和一个王国。

只有一个进程。不需要额外程序，不需要 Java，服务端线程就跑在 `worldbox.exe` 里面，监听 25565。

## 怎么跑起来的

Unity 主线程每 50ms 采一次世界，塞进 `WbFrame` 这坨纯数据；每个连接一个服务端线程，读最近的 `WbFrame` 往外发。

```
Unity 主线程                        服务端线程（每连接一个）
Main.Update()                       McServer 主循环
  → WbSnapshot.Build()  ──WbFrame──→  RefreshFrame()
       ↑ 脏格子增量                    → 区块推送 / 重发
  DirtyTiles（Harmony 挂在              → 实体同步
  MapBox.setTileDirty 上）
```

硬规矩就一条：`WbSnapshot` 摸的是 Unity 对象，只能在主线程；`McServer` 摸的是 `WbFrame` 里的 `byte[]`，随便哪个线程。两边不共享可变状态，所以不用加锁。

## 文件

- `Code/Main.cs`：入口，`[ModEntry]`，管帧节奏、装钩子、起服务端、每帧驱动玩家化身的 tick
- `Code/WbFrame.cs`：`WbFrame` + 采集器 `WbSnapshot`。地形分类、增量、发布用的轮转槽都在这里
- `Code/DirtyTiles.cs`：`MapBox.setTileDirty` 的 Harmony postfix，记下改过的格子
- `Code/McPlayerActor.cs`：MC 玩家 → WorldBox 人类单位，顺便给他建个真王国，君王旗标能看见
- `Code/Mc/McServer.cs`：握手、登录、configuration、play，区块推送与重发，主循环
- `Code/Mc/McChunkBody.cs`：`level_chunk_with_light` 包体，地形、调色板、光照、heightmap
- `Code/Mc/McEntityBody.cs` / `McEntitySync.cs`：附近单位 → 兔子 + 头顶命名牌
- `Code/Mc/McWire.cs`：VarInt、String、UUID、帧封装
- `Code/Mc/Props/`：地物（树、火山），见下面

## 地形高度这条线

最容易出错的地方，顺序不能动：

```
worldbox Height(0..255) + 类型段位(height_min)
  → BandRelativeHeight   类型变了但 Height 不变，得把原段内比例搬到新段
  → HeightToY            单调三次 Hermite，锚点来自 TileLibrary.height_min
  → Blur 3 遍
  → LimitSlope 8 遍      按 talus 摊坡，断崖变成斜坡
  → Blur 2 遍            把直线斜坡收成 S 形
  → SampleY              Catmull–Rom，按格子中心
  → Roughness            26/9/4 三个波长，±0.6 格，破平行梯田
  → QuantizeY            平滑噪声抖动，平地仍然严格平
```

WorldBox 的 `Height` 只在开图时算一次，玩家改地形只换 `TileType`、不写 `Height`，所以高度只能靠类型带 `height_min` 推，这也是 `BandRelativeHeight` 存在的原因。

可调的就是 `McChunkBody` 顶上那几个常量：`SmoothPasses` / `MaxStepPerTile` / `SlopePasses` / `TailSmoothPasses` / `RoughnessStrength` / `DitherCell`。

方块 state id 都是对着 1.21.1 实际注册表核过的，不是估的：`Stone=1`、`Grass=9`、`Water=80`、`Lava=96`、`Sand=112`、`OakLog=131`、`OakLeaves=264`、`Basalt=5853`、`Magma=12543`、`Blackstone=19460`、`Calcite=22316`、`Deepslate=24905`、`SmoothBasalt=26557`。

## 同步

主线程：从 `DirtyTiles` 拿改过的格子，只重算那几个字节；没脏格子直接返回 `null`，这一帧几乎零开销。每 5 秒全图核对一次兜底，补上漏掉的改动并打日志。有新内容才 `BlockCopy` 进 3 个轮转槽之一，服务端读到的永远是稳定快照。

服务端：`seq` 变了才动。区块的哈希范围是**本区块外扩 2 格 tile 加上平滑后的 yGrid**——渲染一列要读邻格的采样数据，只哈希自己那 16 个格子会留下跨区块的陈旧接缝，这个坑踩过。

视距 12 区块流式推，走远从账本里清掉，走回来重新发。

## 地物

地物就是 WorldBox 的建筑，`PropCode` 按 `building.asset.id` 打编号，跟 `PropIds` 对齐。

```csharp
internal interface IPropBuilder { void Build(PropWriter w, PropContext c); }
```

`PropWriter.Add` 按世界坐标写方块，越界自动丢，所以一格地物只由它所在区块生成一次，跨块部分由邻块自己裁。

加一种新地物：`PropIds` 加常量 → 写个 `IPropBuilder` → `PropRegistry._map` 加一行。

树形是照着原版类逐行抄的，不是自己捏的：

- 普通橡树 = `StraightTrunkPlacer(4,2,0)` + `BlobFoliagePlacer(2,0,3)`
- 大橡树 = `FancyTrunkPlacer(3,11,0)` + `FancyFoliagePlacer(2,4,4)`

两种树干都只有 1 格粗；大橡树的区别是更高、往上随机方位角伸枝、每个枝头一个冠心。

两个细节必须守住，都是踩过的：

- 树叶只能写空气（`PropWriter.AddIfAir`，对应原版 `tryPlaceLeaf`）。无条件覆盖会把树干吃掉，也会在坡上凭空长出树叶
- 树冠挂点在**树顶上一格**。`StraightTrunkPlacer.placeTrunk` 返回的是 `FoliageAttachment(pos.above(height))`，按树顶对齐会让最上面那格原木露在树冠外面

火山按方块半径生成（半径 9，直径 19），黑石山脚、玄武岩主体、平滑玄武岩口沿、口部岩浆湖、侧面一道溢流。形状由格子坐标派生的种子决定，所以跨四五个区块也能拼成同一座山。

## 几个常量

`ProtocolVersion=767`、`BlocksPerTile=4`（一格 = 4×4 方块）、`ViewChunks=12`、`EntityRadiusBlocks=96`、`EntityMaxCount=64`、`SeaLevel=62`、`WbShoreHeight=98`、`FrameInterval=0.05`。

兔子是 `entity_type` 84。命名牌走元数据索引 2（序列化器 6，OPTIONAL_COMPONENT），可见性走索引 3（序列化器 8，BOOLEAN）。

configuration 阶段原样回放 `Resources/registry_blob.bin`（49164 字节，11 帧：`select_known_packs` + 9 个同步注册表 + `finish_configuration`）。注意 `entity_type` 不在同步注册表里，实体类型 id 是客户端内置的。

## 日志和调试

模组目录下的 `mod.log` 是唯一稳定的落盘出口——有些环境 `Player.log` 根本不刷新。

- `[main]`：加载、服务端起没起来
- `[mc]`：握手、登录、推了多少区块、重发多少、世界尺寸变化
- `[player]`：玩家单位生成与建国（`建立王国 id=… king=…`）
- `[dirty]`：钩子装没装上；`full verify fixed N cells` 表示脏标记漏了改动
- `[perf]`：每 10 秒一行，采集耗时/峰值/GC/帧数
- `chunk_debug.txt` / `chunk_0_0.bin`：连上客户端时写一次，世界尺寸、材质表、高度直方图，以及区块 (0,0) 的原始包体

## 改代码时

1. 改完 `.cs` 先删 `NML/CompiledMods/<UID>.dll` 和同名 `.pdb`，不然 NML 用旧 DLL，测到的是上一版
2. 协议字段别猜。高度、NBT 前缀、元数据字段顺序，全是反编译原版类或读客户端 jar 字节码确认的
3. 包体改动后跑一遍严格自解析，多一个或少一个字节都得报错
4. 主线程别超 1ms，`WbSnapshot` 里任何全图循环都必须走脏格子

## 已知问题

- 树只分「普通橡树 / 大橡树」两档形态，针叶和棕榈暂时共用同一套骨架
- 木材统一橡木。云杉、丛林的 log state id 没核过，不敢填
- 玩家断开后，他在 WorldBox 里的单位和王国会留在地图上（`Actor.die` 是 private，没有干净的公开接口）
- 单位移动用 5Hz `teleport_entity`，轻微顿挫
- 岩浆材质判定要看三层（`main_type` / `top_type` / `Type`）：`lava0..3` 在世界盒子里是叠加层，底层 ground 可能还是 `sand`，只看 ground 会整片渲染成沙子
- **某些原版 1.21.1 客户端上，我们发 `minecraft:lava`（96）会被画成水**。旁证全是岩浆：桶舀出来是熔岩桶、F3 显示 `Targeted Fluid: minecraft:lava`、有岩浆粒子与音效、解包区块体 `lava=83 water=0`。把海洋也改写成 96 之后画面依然是水。区块包里没有流体字段，贴图按流体类型从写死的 `lavaIcons` / `waterIcons` 取，协议层面做不到让 lava 拿水贴图；换客户端后现象消失。遇到同样情况先换客户端或驱动验证，别怀疑服务端
