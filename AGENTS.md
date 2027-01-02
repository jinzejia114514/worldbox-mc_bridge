# WorldBox MC Bridge 开发指南

WorldBox 进程里直接运行 Minecraft Java 1.21.1 服务端（协议 767，TCP `25565`）。不用额外的 Java 服务端。近处发原版区块和生物；客户端装了 Distant Horizons 3.4.1，还能请求远处地形。WorldBox 是地形与单位的权威：MC 的挖放方块不会写回，玩家位置和对已同步生物的攻击会传回 WorldBox。

## 怎么跑起来的

- Java 版有两种互斥模式。[BridgeSettings.cs](Code/BridgeSettings.cs) 读取 `bridge.json` 的 `JavaMode`，完整服需要 `Prepared` 和已确认的 EULA。主世界无 Java 玩家时可在设置中切换模式。完整服用操作 3 暂存，再用操作 4 关闭游戏层。暂存期间另存由 `DimensionMaps.SaveParked` 复制进度。
- 轻量投影（`Lightweight`）只启动 [LightweightServer.cs](Code/Mc/LightweightServer.cs)，本机创造投影，换图断线，过滤临时化身，不操作三维度存档。两种模式共用 [TerrainSource.cs](Code/Mc/TerrainSource.cs) 的地形、出生点和单位投影，轻量服用 `PlayChunk`，生存服用 `Chunk`。
- 生存服（`NeoForge`）使用 NeoForge 21.1.265。安装页的 [ServerInstaller.cs](Code/ServerInstaller.cs) 通过 [JdkBootstrap.cs](Code/JdkBootstrap.cs) 选择或准备 JDK 21 并直接启动 [Install.java](Server/Install.java)，也可关闭 WorldBox 后在 Server 目录执行 `java Install.java`，默认先用官方源，失败自动轮换镜像。`Server/neo/BridgeMod.java` 注册可选通道，`Host.java` 通过独立的游戏类加载层切档。详见 [Server/README.md](Server/README.md)。不要提交 `Server/runtime/`、`Server/run/`，也不要将服务端文件打入发布包。

- **Unity 主线程**：[Main.cs](Code/Main.cs) 约每 50 ms 驱动一次玩家化身与采集。[WbFrame.cs](Code/WbFrame.cs) 的 `WbSnapshot` 里是两条互不影响的采集线。地形线由脏格子增量更新；首载、地图尺寸变化或全脏时全扫，无脏格时约每 5 秒全图核对，发布时把材质、高度、段位、地物、群系数组拷进三槽轮转缓冲。单位线是 `TickActors()`，固定 20 Hz，**不看脏格子**：单位走路不写 tile、不会把格子标脏，两条必须分开跑。单位事件是最近 4 轮的滚动窗口，每条连接按 `WbEvent.gen` 去重，漏读一轮不会丢、读到重复轮不会重播。
- **轻量服连接线程**：每条连接读 `WbFrame` 的纯数据，自己维护区块发送账本、实体和 DH 会话。地形 `seq` 变化时每 250 ms 最多复制一次，多个连接共享延迟计算的 `YGrid` / `WaterTop`，按区块哈希决定哪些近景区块要重发。轮转数组由主线程复用，不当作永久不变的快照；连接线程只读，不把 Unity 对象传过去。玩家操作经加锁的状态/队列回主线程结算。可选 `wbmc:view` 握手成功后，实体同步用 interaction 公告板；握手失败或没有贴图帧时保持现有原版实体映射。
- **坐标**：一格 WorldBox = `4×4` 个 MC 方块。WorldBox 格子 `y` 向北，MC 的 `+z` 向南，帧行号是 `mapH - 1 - tileY`。帧、近景区块、DH 采样都已用这个行号，别再翻一次；MC 位置写回 WorldBox 时才反算。单位的 `current_position` 是已含格心偏移的小数坐标，`blockX = x * 4`，`blockZ = (mapH - y) * 4`。

## 改什么去哪里找

| 想改哪里 | 入口 |
|---|---|
| 采集、脏格子、WorldBox 兼容 | [Main.cs](Code/Main.cs)、[WbFrame.cs](Code/WbFrame.cs)、[DirtyTiles.cs](Code/DirtyTiles.cs)、[WbAccess.cs](Code/WbAccess.cs)；运行时非公开 API 集中用反射缓存 |
| 内嵌 Java 服、区块与玩家同步 | [EmbeddedMinecraftServer.cs](Code/Mc/EmbeddedMinecraftServer.cs)、[TerrainSource.cs](Code/Mc/TerrainSource.cs)、[EmbeddedPlayers.cs](Code/Mc/EmbeddedPlayers.cs) 和 [Server](Server/README.md)。登录与区块发送由原版服务端处理 |
| 基岩版（RakNet 19132，协议 844） | [BeServer.cs](Code/Be/BeServer.cs) 生命周期与包路由、[BeLogin.cs](Code/Be/BeLogin.cs) 登录解析、[BeChunkPush.cs](Code/Be/BeChunkPush.cs) 开局包与区块推送、[BePlayerInput.cs](Code/Be/BePlayerInput.cs) 玩家输入与能力、[BeEntities.cs](Code/Be/BeEntities.cs) 单位同步与攻击、[BeOutbound.cs](Code/Be/BeOutbound.cs) 出站发送、[BePackets.cs](Code/Be/BePackets.cs)（partial：Player / StartGame / Entities）组包、[BeWire.cs](Code/Be/BeWire.cs) 读写与批次、[BeWorld.cs](Code/Be/BeWorld.cs) 区块、[RakNet](Code/Be/RakNet) 传输层；见 [基岩版协议](PROTOCOL-BE.md) |
| 地表、水面、光照和区块包体 | [McChunkBody.cs](Code/Mc/McChunkBody.cs)；群系和材质见 [WbBiome.cs](Code/Mc/WbBiome.cs) |
| 单位外观、位置、动作 | [EntityMap.cs](Code/Mc/EntityMap.cs) 管原版实体映射，[McEntitySync.cs](Code/Mc/McEntitySync.cs) 管每条连接的状态/LiveView 切换/投射物表现，[McEntityBody.cs](Code/Mc/McEntityBody.cs) 只组包 |
| LiveView 精确外观 | [LiveView.cs](Code/LiveView.cs) 管 32×32 采集、玩家皮肤回填和 Actor 贴图覆盖；[McServer.cs](Code/Mc/McServer.cs) 登记 `wbmc:view` 通道并握手；客户端源码在 [NeoForge](NeoForge)，构建脚本 [build-neoforge.py](tools/build-neoforge.py) |
| 投射物、爆炸、龙卷风、烟花与限速 | [WbFrame.cs](Code/WbFrame.cs) 的 `shots`/`blasts`/`tornadoes`/`fireworks`，[WbProjectileEvents.cs](Code/WbProjectileEvents.cs) 观察投射物命中、`MapAction.damageWorld` 爆炸、`ExplosionsEffects.explodeBomb` 立即爆炸和 `Fireworks.spawnOnTile`，[McEntitySync.cs](Code/Mc/McEntitySync.cs) 发粒子/爆炸/烟花包和龙卷风 interaction 实体，[WbSpeedCap.cs](Code/WbSpeedCap.cs) 限单位移动 |
| 生物声音同步 | [WbCreatureSounds.cs](Code/WbCreatureSounds.cs) 在 `MusicBox.playSound` 的 `WorldTile` 和坐标重载入口直接接管（不受 WorldBox 镜头可见性过滤）；[WbAudioStreams.cs](Code/WbAudioStreams.cs) 从运行时 FMOD 事件挂 DSP 抓 PCM，经 `McEntitySync` 发 `wbmc:sound` Start/Chunk/End；无插件时仍走 [WbFrame.sounds](Code/WbFrame.cs) 映射后发原版 `sound_effect` 包 |
| MC 玩家在 WorldBox 的化身和攻击 | [McPlayerActor.cs](Code/McPlayerActor.cs)；临时的单位限速在 [WbSpeedCap.cs](Code/WbSpeedCap.cs) |
| 树、小花小草、火山、特殊地物 | [PropCatalog.cs](Code/Mc/Props/PropCatalog.cs) / [PropIds.cs](Code/Mc/Props/PropIds.cs) 登记；[TreeProfile.cs](Code/Mc/Props/TreeProfile.cs)、[TreeShapes.cs](Code/Mc/Props/TreeShapes.cs)、[TreePropBuilder.cs](Code/Mc/Props/TreePropBuilder.cs) 管树形；[PlantTable.cs](Code/Mc/Props/PlantTable.cs) / [PlantProp.cs](Code/Mc/Props/PlantProp.cs) 管小植物，[VolcanoProp.cs](Code/Mc/Props/VolcanoProp.cs) 管火山，[SpecialProp.cs](Code/Mc/Props/SpecialProp.cs) 管零碎特殊建筑 |
| 房子、帐篷、耕地、市政建筑 | [StructCatalog.cs](Code/Mc/Struct/StructCatalog.cs) 管编号，[HousePropBuilder.cs](Code/Mc/Props/HousePropBuilder.cs) 选结构，[StructStamp.cs](Code/Mc/Props/StructStamp.cs) 贴地和补地基；[PropRegistry.cs](Code/Mc/Props/PropRegistry.cs) / [PropWriter.cs](Code/Mc/Props/PropWriter.cs) 遍历和裁到当前区块 |
| 结构资源与方块状态 | [Resources/structures](Resources/structures)、[StructLibrary.cs](Code/Mc/Struct/StructLibrary.cs)、[StructNbt.cs](Code/Mc/Struct/StructNbt.cs)、[StructBlocks.cs](Code/Mc/Struct/StructBlocks.cs)；[StructBlockTable.cs](Code/Mc/Struct/StructBlockTable.cs) 是生成物 |
| Distant Horizons 远景 | [DhSession.cs](Code/Mc/Dh/DhSession.cs) 握手和缓存、[DhLodSource.cs](Code/Mc/Dh/DhLodSource.cs) 采地表、[DhWire.cs](Code/Mc/Dh/DhWire.cs) 和 [DhLodEncoder.cs](Code/Mc/Dh/DhLodEncoder.cs) 编码；见 [DH 协议与上游源码](PROTOCOL-DH.md) |

## 地形和水面

1. `WorldTile.Height` 是开图时的原始高度；玩家升降地形主要改 `main_type`。`BuildYGrid` 把原段内的相对高度搬到当前类型的 `height_min` 段，再经单调 Hermite 映射、3 遍平滑、8 遍限坡、2 遍收圆角。表项 `255` 表示不做段位换算。
2. 近景和 DH 共用 `SurfaceFSample` / `QuantizeY`（DH 通过 `SurfaceAt` 调用）：对 `YGrid` 做跨格采样，加微起伏并量化成方块高度。调地形时一起核对近景、远景、出生点和跨区块重发。
3. 生产路径用 `BuildTerrainGrid` 在 `BuildYGrid` 之后恢复单格山塘和一、两格宽的河谷。修正从格心向两岸衰减，再对整张高度图限坡。不要在逐列取整后把水格整块切到水面以下。
4. `BuildWaterTop` 从外海和最低岸口按水位递增遍历四邻。湖盆水平蓄水，露出水面的高脊能隔开水体。海平面 Y=63 的水最多向岸边低坑铺 `floor(16 / scale)` 格，孤立干坑和岩浆不灌水。最后 `AddStreams` 根据局部河床和两岸高程计算窄溪水位，过陡处允许露地。
5. `WaterTop` 存格心水位。`ColumnWaterTop` 在连通水格间按方块插值，搭配 `SurfaceAt` 判断实际水陆。近景、DH、实体和出生点共用。测试时核对湖面同高、溪流连续性、岸边高差和 DH 逐列材质高度。水位计入区块哈希，DH 缓存键带 `_water4`，旧全图存档缺少尾标或水位版本早于 4 时按区块延后刷新。

## 群系对照

左列是 WorldBox 的 `biome_` 后缀，MC 群系用 `minecraft:` 命名空间。完整逻辑在 [WbBiome.cs](Code/Mc/WbBiome.cs#L59-L194)。

| WorldBox | MC 群系 | 原本是草时的地表 |
|---|---|---|
| `grass`、`garlic` | `plains` | 草方块 |
| `birch` | `birch_forest` | 草方块 |
| `maple`、`savanna` | `savanna` | 草方块 |
| `flower` | `flower_forest` | 草方块 |
| `clover`、`lemon` | `meadow` | 草方块 |
| `desert` | `desert` | 沙 |
| `wasteland` | `badlands` | 粗土 |
| `rocklands` | `stony_shore` | 石头 |
| `jungle` | `jungle` | 草方块 |
| `swamp` | `swamp` | 草方块 |
| `mushroom`、`biomass` | `mushroom_fields` | 苔藓块 |
| `permafrost` | `snowy_plains` | 雪块 |
| `crystal` | `ice_spikes` | 钻石块 |
| `enchanted` | `lush_caves` | 苔藓块 |
| `corrupted` | `dark_forest` | 深板岩 |
| `infernal` | `nether_wastes` | 下界岩 |
| `candy` | `cherry_grove` | 粉色羊毛 |
| `celestial` | `grove` | 紫水晶块 |
| `singularity` | `the_void` | 黑石 |
| `paradox` | `dripstone_caves` | 深板岩 |
| `pumpkin` | `sunflower_plains` | 粗土 |
| `cybertile` | `deep_dark` | 平滑玄武岩 |
| `tumor` | `soul_sand_valley` | 粗土 |

采集读可见层的 `biome_id`，为空再看底层；`biomesBytes` 存名字表下标。`McId` 查不到群系时按地表材质选默认群系（如水 `ocean`、冰 `frozen_ocean`、沙/黏土 `beach`、岩石 `stony_peaks`）。`Surface` 只替换原本的草方块，空群系名时把草变成泥土；不会把沙、石、道路、水变成草。近景把同一水平群系填满垂直各层，DH 另合并成 14 个着色槽位。新增群系时核对 [注册表资源](Resources/registry_blob.bin) 的实际顺序，改地表时也检查 DH 的材质映射和 `biomecheck`。

## 树种对照

主世界跳过原版的 `NOISE` 和 `SURFACE` 方块生成，保留 `BIOMES` 供矿脉选取群系。地表和洞穴由 C# 生成。[Terrain.project](Server/Terrain.java) 在 `CARVERS` 阶段写入区块，Y<0 的普通石头转成深板岩。[Hooks.java](Server/Hooks.java) 在主世界的 `applyBiomeDecoration` 中只允许投影区及其一圈缓冲区生成矿脉，仅放行 `ORE` 和 `SCATTERED_ORE`，沿用原版群系、种子和矿脉分布，避免树木和巨型蘑菇跨区块写回。保留高度图初始化、边界更新和光照。不要在光照阶段重新整块覆盖，否则会抹掉矿脉。主世界边界外更远的区块复用当前地图的深海模板，不走原版陆地生成，也不逐块记录到桥接存档。

先按 `BuildingAsset.building_type` 区分树、果丛和小植物，再读资产 id；否则名字里有 `flower` 的小花会变成整株巨型花。精确表、别名和形状参数以 [PropCatalog.cs](Code/Mc/Props/PropCatalog.cs) 为准。

| WorldBox 树/群系 | MC 表现 |
|---|---|
| 绿树 `tree_green_*`、三叶草 | 橡木直干、圆冠 |
| 桦树、柠檬树 | 桦木直干、圆冠 |
| 大蒜树 | 橡木直干、小桦叶圆冠 |
| 枫树 `maple_tree` / `mapple_tree` | 大橡树，树叶受群系着色 |
| 松树 | 云杉直干、分层针叶冠 |
| 丛林树 | 粗干巨型丛林树 |
| 棕榈、沼泽树 | 向上分枝、散冠，分别用丛林木和红树 |
| 稀树草原、沙漠/仙人掌 | 金合欢分叉、扁冠 |
| 岩地 | 橡木材料、金合欢形状 |
| 蘑菇、炼狱 | 巨型红蘑菇 / 绯红菌 |
| 腐化、荒地 | 深色橡树形；荒地换诡异菌柄和苔藓 |
| 糖果 | 樱花形、樱花木和树叶 |
| 魔法 | 樱花形、樱花原木、樱花树叶 |
| 花朵 `flower_tree_1..3` | 巨型花：橡木细茎、粉羊毛花瓣、蜂蜜块花心 |
| 天堂、水晶 | 石英粗干圆冠，分别用方解石和紫水晶 |
| 奇点、悖论 | 黑石 / 深板岩粗干，紫水晶圆冠 |

## 生物、化身与战斗

- `WbActor.race` 存的是 `actor.asset.id`；判断一个单位真的能建文明要看 WorldBox `ActorAsset.civ`（可能从模板继承），别靠名字猜。当前渲染按 id 映射：人类→平原村民，精灵→沼泽村民，矮人→雪地幼年村民，兽人→猪灵蛮兵；其余 `civ_*` 和未知 id 回到平原村民，`acid_gentleman`（也含 `civ_` 形式）是史莱姆。老鼠和蛇用蠹虫，兔子只是一种映射。
- 自己的 WorldBox 化身按 `AvatarIdOf` 排除，不往自己的客户端发第二个实体；其他玩家可把它看到成普通人类映射。化身用原版 `human`、创建王国并续 `invincible`；断线由主线程销毁化身，清理空王国。
- 连续位置用相对移动包更新，行进方向平滑转身，必要时用传送重置基准。限速钩子改的是 **WorldBox 本体**的单位移动：基准是 Minecraft 1 倍速的 4.317 方块/秒，按当前 `BlocksPerTile` 换算成格/秒；`Actor.getMovementDelta` 的 postfix 会扣除本步已走的 `pWalkedDistance`，`MapBox.Update` 前缀按实际帧耗时折算模拟步长，较慢的天然速度原样保留。只有 Java 或基岩版有玩家在线时启用；`Main` 的入口负责安装/回滚。
- 主世界王国联动由 [KingdomRelations.cs](Code/KingdomRelations.cs) 在 Unity 主线程处理。声望存入王国自定义字段 `wbmc.rep.<玩家名>`。交易只在 [Diplomacy.java](Server/Diplomacy.java) 发回成交事件后加声望。生命、攻击、护甲和击杀数由 Java 采样，士兵攻击交回 Java 做距离、视线和伤害结算。玩家事件经过 [PlayerActions.cs](Code/Mc/PlayerActions.cs)，按连接和生命序号过滤。图鉴协议见 [PROTOCOL.md](PROTOCOL.md)。
- MC 左键攻击通过会话实体 id 找到 WorldBox 单位，排队到主线程调用 `getHit`。受击/死亡动画来自 WorldBox 采样，不只响应玩家攻击。普通实体死亡先发 `entity_status(3)`，保留约 1.5 秒再移除，否则客户端来不及播倒地；LiveView 的 interaction 实体没有 LivingEntity 动画，改为发 `wbmc:view` op 6 让插件播放公告板倒地旋转/淡出动画并加粒子，同样保留约 1.5 秒后移除。
- **LiveView 回退**：内嵌 Java 服在配置阶段结束前发送 `minecraft:register`，通道列表取自 `McServer.ChannelRegistration`。进入 play 后 `EmbeddedPlayers` 发送 `wbmc:view` 的 `[4,6]` 握手。客户端插件只回 1 字节 `[0]` 才把该会话切到 `_liveViewActive`；未装插件/不回应时保持 [EntityMap.cs](Code/Mc/EntityMap.cs) 的村民、猪灵蛮兵等原版映射。切到 interaction(56) 前还要有该单位真实采集到的 `WbActor.view`，所以采集失败也回退原版实体，不会出现空公告板。
- **LiveView 碰撞箱**：interaction 实体的碰撞箱来自元数据索引 8/9 的 `FLOAT` 宽度/高度和索引 10 的响应布尔值；[McEntityBody.SetInteractionDimensions](Code/Mc/McEntityBody.cs) 必须与客户端插件的 `width / 0.68` 绘制公式配合。身高由 `actor.asset.actor_size`、幼年状态换算，脚底 y 由 `McEntitySync.GroundY` 处理水面游泳/漂浮和 `position_height`，不要只按地表给 0 尺寸 interaction 或其他默认尺寸。
- **LiveView 贴图**：主线程 `LiveView.Tick` 每轮更新至多 3 张 32×32 帧，缓存按 Sprite/头部组合失效；采集只读 `Actor.getSpriteToRender` 并在 `LiveView.Active` 的 3 秒窗口内运行。MC 玩家皮肤通过 `LiveView.BindPlayerActor` 绑定会话，`calculateMainSprite/calculateColoredSprite/getSpriteToRender/hasColoredSprite` 的 Harmony postfix 只在有皮肤图标时替换该 Actor 的贴图；`ActorManager` 会在 `Parallel.For` 中调用这些方法，`ActorViews/PlayerIcons` 的读写都在同一把锁下，不能在渲染线程无锁访问字典。
- **投射物、爆炸、龙卷风与烟花表现**：`WbSnapshot.TickActors` 采 `world.projectiles`（最多 512 项）到 `WbFrame.shots`，并抽出 `WbProjectileEvents` 队列中的爆炸到 `WbFrame.blasts`。`WbProjectileEvents` 观察 `MapAction.damageWorld`（带 `explosion_pixel_effect` 的炸弹/核弹/投射物落地）、`ExplosionsEffects.explodeBomb`（立即 TNT/地雷/水雷）和 `Fireworks.spawnOnTile`；爆炸半径保留 WorldBox 格半径并在连接线程乘 `blocksPerTile` 转成方块半径，按同心环发多组 `level_particles`（不再封顶 8）。`WbSnapshot` 通过反射读取 `stack_effects` 中 `fx_tornado` 实例的 `transform.localPosition`、`localScale.x`，并由 [LiveView.cs](Code/LiveView.cs) 的 `CaptureTornado` 按与生物相同的 32×32 贴图通道发布到 `WbFrame.tornadoes`。`McEntitySync` 对 LiveView 插件客户端把龙卷风建成 interaction 实体（type 56），发 `AddEntity`/`SetInteractionDimensions`/`wbmc:view` op 3 贴图，并按生物同样的 `SmoothFactor`/`SnapDistance`/`PosSteps` 发相对移动包，位置沿 `WbSpeedCap.MaxBlocksPerSecond` 限速，只有异常大跳才 Teleport；无插件时退回 `white_smoke` 粒子。烟花用 `firework` 等粒子回放。`WbFrame.OverlayMaterial` 将 `tnt`/`tnt_timed`/`water_bomb`/`landmine` 映射成 `wb_tnt` 并由 `McChunkBody.BlockFor` 输出 TNT；`fireworks` 单独映射为 `wb_fireworks`。这些只影响画面，不改 WorldBox 投射物、伤害和地形。
- **受击反馈**：普通实体 HP 下降时 `McEntitySync.UpdateHurtFeedback` 发 `damage_event`(cb 26，damage_type `minecraft:generic` 注册表 id 17)，客户端 LivingEntity 路径会闪红并播放受伤音效；LiveView interaction 不是 LivingEntity，改为发 `wbmc:view` op 5 闪红、`sound_entity_effect`(cb 103) 受伤音效和粒子。
- **创造模式玩家保护**：[CreativePlayerProtection.cs](Code/CreativePlayerProtection.cs) 在 `BaseSimObject.canAttackTarget` 的 postfix 中过滤 `McPlayerActor` 登记的单位，Java 和基岩版化身不会被 WorldBox AI 选作敌人。`[player] creative avatar target filter installed` 表示钩子安装成功。
- **生物声音**：`Actor.playDeathSound/playIdleSound/makeSpawnSound/makeSoundAttack` 和受击音效最终进入 `MusicBox.playSound(string,float,float,bool,bool)`。有 LiveView 插件客户端时，[WbCreatureSounds.cs](Code/WbCreatureSounds.cs) 在 `playSound(string,WorldTile,...)` 和 `playSound(string,float,float,...)` 两个前缀里接管 `event:/SFX/UNITS/...` 事件（WorldTile 路径绕过 WorldBox 镜头可见性/低画质过滤，MC 附近单位同步不依赖 WorldBox 相机位置），由 [WbAudioStreams.cs](Code/WbAudioStreams.cs) 用同一事件 GUID 创建并启动 FMOD `EventInstance`，在 `ChannelGroup` 的 FADER 位置挂自定义 DSP，从 FMOD read 回调（通过 `DSP_STATE.functions.getuserdata` 取回 GCHandle）读取真实浮点 PCM、下混为 mono s16le 写入环形缓冲。Unity 主线程 `Main.Update` 调 `WbAudioStreams.Pump()` 切成约 20 ms 的包；`McEntitySync` 按连接位置筛选新流后，经 `wbmc:sound` 发 Start/Chunk/End，[BridgeView.java](NeoForge/BridgeView.java) 用 Java Sound `SourceDataLine` 后台线程直接播放。没有插件时，`WbCreatureSounds` 仍把 `event:/SFX/UNITS/...` 映射成 Minecraft 原版声音 id，经 `WbFrame.sounds` 发 `sound_effect`(cb 104) 回退。音频只在运行时抓取和传输，不打包 WorldBox 音频文件。
- 基岩版的单位同步在 [BeEntities.cs](Code/Be/BeEntities.cs)：每个已初始化会话在 96 格内最多跟踪 64 个单位，用 AddActor / MoveActorAbsolute / RemoveActor / ActorEvent 下发，种族到实体 identifier 的映射也在这份文件里；攻击来自 InventoryTransaction 的 item_use_on_entity，经 `McPlayerActor.RequestHit` 在主线程结算。发包统一走 [BeOutbound.cs](Code/Be/BeOutbound.cs)。

## 文明建筑

[CivDesign.cs](Code/Mc/Struct/CivDesign.cs) 解析 53 个原版建筑风格和城市共享设施。[CivBlueprint.cs](Code/Mc/Struct/CivBlueprint.cs) 按风格、建筑、等级、废墟状态生成并缓存结构。[CivDetails.cs](Code/Mc/Struct/CivDetails.cs) 按 1.21.1 状态表计算台阶、楼梯及玻璃板、栅栏、围墙方向。先处理废墟，再按整个模型判断相邻方块，最后分区块写入。`WbFrame.architecture` 是额外的 ushort 格网，须在复制帧、重算哈希、生成区块和 DH 精细采样时一起传递。旧 `propsBytes` 保留供其他地物和经典模式使用。

执行 `dotnet run --project tools/CivCheck.csproj -c Release` 检查各风格和等级、废墟、跨区块接缝、入户通道、梯子以及暂存副图的失败回滚。生成的模型清单和 DH 样本在 `bin/`。方块表由 `tools/emit_materials.py` 使用 1.21.1 的 `blocks.json` 生成，可通过 `WB_BLOCKS_JSON` 指定。

## 经典结构文件（房子 / 道路 / 耕地 / 市政建筑）

[结构目录](Resources/structures) 有 72 份 gzip NBT：四族各五档房子和一顶帐篷，各有正常/废墟两版（48 份）；另有 24 份地物资源（含金脑子、冰塔、篝火、火塔、8 种矿物堆、市场、矿洞和雕塑）。下表是仓库正常版的占地 `X×Z`，不是 WorldBox 的建筑地块大小。

| 档位（WorldBox 等级） | 人类 | 兽人 | 精灵 | 矮人 |
|---|---:|---:|---:|---:|
| 帐篷（`tent`） | 4×5 | 7×6 | 7×7 | 5×7 |
| 茅屋（0 / `hut`） | 7×7 | 7×7 | 7×7 | 7×7 |
| 小屋（1–2 / `small`） | 9×9 | 9×7 | 7×9 | 7×9 |
| 中屋（3 / `mid`） | 11×9 | 10×11 | 11×9 | 9×9 |
| 大屋（4–5 / `large`） | 11×13 | 8×15 | 11×8 | 7×13 |
| 市政厅（`hall`） | 17×11 | 9×13 | 13×11 | 7×10 |

- 一个 WorldBox 建筑只由 `building.current_tile` 出编号。普通房放不下会往小档退，厅最多退到大屋。正常版和废墟版保持同一占地、同一锚点；正门朝 MC `+z`，导入时旋转 `facing`，楼梯 `shape` 和门 `hinge` 的相对语义不变。
- 道路由 `TileType.road` 作为地表铺 `dirt_path`，不占建筑编号。空耕地看 `t.Type.farm_field`，麦田建筑按成长等级选有麦或空田，两种 NBT 都逐列贴地。四种 `watch_tower_*` 共用 [哨塔](Resources/structures/prop_tower_norm.nbt)（占地 7×7，实际高 17 方块）。
- 建筑分类里的自然/怪物/矿物也按资产 id 登记：`golden_brain` → [prop_golden_brain_norm.nbt](Resources/structures/prop_golden_brain_norm.nbt)，`ice_tower` → [prop_ice_tower_norm.nbt](Resources/structures/prop_ice_tower_norm.nbt)，`flame_tower` → [prop_flame_tower_norm.nbt](Resources/structures/prop_flame_tower_norm.nbt)，村庄中心的 `bonfire` → [prop_bonfire_norm.nbt](Resources/structures/prop_bonfire_norm.nbt)；8 种 `mineral_*`（bones / adamantine / mythril / gems / stone / metals / gold / silver）对应 `prop_mineral_*_norm.nbt`，由 `tools/build_minerals.py` 生成。你给的四个 Sponge schematic 文件（`gold_brain` / `ice_tower` / `centerfire` / `fire_tower`）由 `tools/import_schematic.py` 转成原版 structure nbt。
- 市场、矿洞、雕塑分别映射 [prop_market_norm.nbt](Resources/structures/prop_market_norm.nbt)、[prop_mine_norm.nbt](Resources/structures/prop_mine_norm.nbt)、[prop_statue_norm.nbt](Resources/structures/prop_statue_norm.nbt)；`PropIds` 的 100–102 专给它们。图书馆/兵营（含 `library_*`、`barracks_*`）、纪念碑、间歇泉、航点、储物堆、训练假人、超级南瓜、赛博核心、火焰花等零碎资产由 [SpecialProp.cs](Code/Mc/Props/SpecialProp.cs) 程序化生成，编号从 115 起，避免占用已有 104–114 的 NBT 地物。新增特殊地物若已有独立 NBT 版本，仍优先使用 NBT。
- 房子按锚点落地，用圆石裙边补坡；码头按 `max(地面, McChunkBody.SeaLevel)` 落位，并朝岸偏移两个方块。房子换源或加结构后，用 `python tools/emit_table.py` 从最终 NBT 重生方块状态表，别手改生成表；未知状态会按空气处理。

### 结构来源

| 资源 | 上游 / 生成方式 |
|---|---|
| 人类房子和帐篷、教堂、畜栏 | [Repurposed Structures](https://github.com/TelepathicGrunt/RepurposedStructures)，本地来源包 `7.5.22+1.21.1-fabric` 标注 LGPL-3.0。取 `villages/oak/houses`、`outposts/birch/tent1`、`villages/birch/houses/temple_4` 与橡木村 `animal_pen_1`。 |
| 矮人、精灵、兽人房子和帐篷 | 分别从 Minecraft 1.21.1 的 `village/snowy`、`village/taiga`、`village/savanna` 结构裁切、换材质、转门、派生废墟；三族对应 `recipes/_legacy_house_<race>.py`。 |
| 广场、井 | 原版沙漠广场 `square_01` / 平原村 `plains_meeting_point_1` 裁改。 |
| 耕地、风车、码头、哨塔、矿物堆 | 本地生成（矿物堆由 `tools/build_minerals.py`）。 |
| 金脑子、冰塔、篝火、火塔 | 本地来源的 Sponge schematic（`gold_brain` / `ice_tower` / `centerfire` / `fire_tower`），由 `tools/import_schematic.py` 转换。 |
| 市场、矿洞、雕塑 | 从 0.6.1 参考源码包合入的 1.21.1 structure NBT；该包说明来自 Moog's Voyager Structures（MIT），使用前保留对应来源/许可记录。 |

项目本身见 [LICENSE](LICENSE)。引入新资源时记录版本、原路径、改动来源和许可；现有约定是不从带 NC / ND 等限制的结构包引入改编件。

## 开发与验证

下面命令从 **`WorldBoxMcBridge/` 仓库根目录**执行。本机的 `../_projects/tools/`、`../_projects/mc_src/`、`../.decompiled_sources/` 都在仓库以外，新克隆不自带；有些工程含本机绝对路径，换机器先改引用。WorldBox 目标 build 为 719，见 [mod.json](mod.json)。

```powershell
dotnet build ../_projects/tools/wbmod-check/wbmod-check.csproj --no-incremental
dotnet run --project ../_projects/tools/watercheck/watercheck.csproj
dotnet run --project ../_projects/tools/heightcheck/heightcheck.csproj
dotnet run --project ../_projects/tools/biomecheck/biomecheck.csproj
dotnet run --project ../_projects/tools/entitycheck/entitycheck.csproj "-p:CustomAfterMicrosoftCommonTargets=$((Resolve-Path tools/UnityUI.targets).Path)"
dotnet run --project ../_projects/tools/treecheck/treecheck.csproj
dotnet run --project ../_projects/tools/structcheck/structcheck.csproj -- (Resolve-Path ./Resources/structures).Path
python ../_projects/tools/housenbt/check_all.py
```

- 按改动选检查：水位和岩岸用 `watercheck`；高度/区块字节看 `heightcheck`；群系、实体映射/元数据分别用 `biomecheck` / `entitycheck`；`treecheck` 看方块和 ASCII 预览；结构同时跑 `check_all.py`（清单、尺寸、门与废墟配对）和 `structcheck`（运行时读 NBT 和 state）。旧脚本 `check_all.py` 仍要求 `prop_road_norm`，道路已经由地表直接生成 `dirt_path`。这些检查不替代客户端实测。DH 的上游解码验证见 [DH 离线验证](PROTOCOL-DH.md#11-离线验证)。
- 生成结构前进入 `../_projects/tools/housenbt/`。依赖 Python `nbtlib` / Pillow 和本地 `minecraft-data` 1.21.1。`python import_rs.py` 导人类件；其余三族分别跑 `python gen.py recipes._legacy_house_dwarf`（模块后缀换 `elf` 或 `orc`）；`python props_build.py` 生成耕地、篝火、风车、码头、畜栏和哨塔，哨塔也可单跑 `python _build_tower.py`。`import_props.py` 只用于复现教堂的导入来源。生成物先留在 `out/`，只挑本次确认的 NBT 装入资源目录；再回到仓库根目录运行 `python tools/emit_table.py` 和两项结构检查。`tools/` 里带的是查表生成器及其依赖（`emit_table.py` + `wbstruct/states.py`、`vanilla.py`），需要 Python `nbtlib` 和 1.21.1 的 `blocks.json`（默认找 `../_projects/tools/chunkcheck/node_modules`，可用环境变量 `WB_BLOCKS_JSON` 指定）。结构生成的其余脚本仍在本机 `../_projects/tools/housenbt/`；上限在 `wbstruct/check.py`；三族帐篷与兽人大屋是尺寸例外。
- 改运行时代码后准备进游戏测源码版时，退出 WorldBox，清掉游戏目录 `worldbox_Data/StreamingAssets/mods/NML/CompiledMods/YG_WORLDBOX_MCBRIDGE.dll` 及同名 `.pdb`，再让 NML 编译。文档和离线工具修改不清缓存。看模组目录的 `mod.log`：`[dirty]` / `[perf]` 查采集，`[mc]` 查区块，`[player]` 查化身，`[dh]` 查远景；别留下临时日志和产物。
- 查协议以 1.21.1 的 `GameProtocols` / 包的 `STREAM_CODEC` 为准，查 WorldBox 以当前 build API 为准；DH 以 [3.4.1 上游源码](https://gitlab.com/distant-horizons-team/distant-horizons/-/tree/3.4.1) 及其固定的核心子模块为准。开发机的 `INTERNALS.md` 是 [.gitignore](.gitignore) 忽略的本地实现笔记，不是仓库阅读前置。
- 当前修改涉及的构建/离线检查：上文 `wbmc-dist` 编译；`dotnet run --project ../_projects/tools/structcheck/structcheck.csproj -- (Resolve-Path ./Resources/structures).Path`；对应修改的检查按上文选取。新增 `wb_*` 覆盖材质核对 `WbFrame.MaterialFrom → McChunkBody.BlockFor`；特殊地物核对 `PropCatalog.CodeOf(assetId, WbBuildingKind.Civ/...)` 与 `SpecialProp` 编号不重复。LiveView 的客户端源码 [NeoForge/BridgeView.java](NeoForge/BridgeView.java) 可用 `python tools/build-neoforge.py "NeoForge版本.json" --jdk "JDK21目录"` 编译，产物 `bin/wbmc-view-neoforge-*.jar`；无该插件时服务端自动回退原版实体映射。模组日志新增 `[view]`、`[speed]`、`[fx]`、`[sound]` 标签。

## 发版打包

提交按主题拆分，写清做了什么、为什么；推送和发版只在明确要求时做。发版前先按[结构来源](#结构来源)核对第三方资源的分发许可和署名。

1. 按指定版本更新 [mod.json](mod.json)。关闭 WorldBox，在 Server 目录运行 `java Install.java` 准备编译依赖并自检。使用游戏自己的 Mono 引用构建发布 DLL，`wbmod-check` 的 DLL 仅供校验。在仓库根目录依次执行以下命令，前一步成功后再继续。

   ```powershell
   $targets = (Resolve-Path tools/UnityUI.targets).Path
   dotnet build ../_projects/tools/wbmod-check/wbmod-check.csproj --no-incremental "-p:CustomAfterMicrosoftCommonTargets=$targets"
   dotnet build ../_projects/tools/wbmc-dist/wbmc-dist.csproj -c Release --no-incremental "-p:CustomAfterMicrosoftCommonTargets=$targets"
   python -B tools/package.py --preview
   ```

2. [package.py](tools/package.py) 从 `wbmc-dist/bin/Release/` 取 DLL 和 PDB，可用 `--dll-dir` 指定目录。脚本只在 ZIP 内给 `mod.json` 设置 `"modType": 1`，并带上图标、许可证、资源、内嵌服说明与安装脚本。新增资源时更新文件清单。GitHub Release 单独提供 `wbmc-view-neoforge-<版本>.jar`。Steam 发版前先用 `tools/build-neoforge.py` 配合 Jade 15 编译同版客户端，再运行 `python -B tools/package.py --workshop`。将生成的 `-workshop.zip` 解压到空的上传目录，确认根目录有 `mod.json`、`WORKSHOP.md`，且 `Minecraft/` 内带同一份客户端 JAR。SteamCMD 使用解压后的目录更新现有物品 3861573977。
3. `java neo/Deploy.java --export` 将本项目新编译的类和 `wbmc.jar` 输出到独立临时目录，校验后装入 `Server/prebuilt/`。修改过的游戏类只在玩家本机生成。禁止复制 `Server/run/`、`Server/runtime/`、安装器、游戏服务端、第三方模组、存档或 EULA 记录到包中。
4. 将预览包解压到空目录，按 [Server/README.md](Server/README.md) 运行安装自检。核对根目录、版本、DLL、注册表、结构数量和 `run/mods/wbmc.jar`。正式打包去掉 `--preview`，输出 `dist/KANAZAWA_WorldBoxMcBridge_<版本>.zip`，顶层为 `WorldBoxMcBridge/`。明确要求上传时再上传，并下载一次复核发布资产。发布说明用 UTF-8，不加 emoji。
