# Minecraft 协议（Java 1.21.1 / 767）

开发入口、坐标、地形和调试见 [AGENTS.md](AGENTS.md)；远景载荷另见 [PROTOCOL-DH.md](PROTOCOL-DH.md)。本页只记桥接实际使用的包和容易写错的字段。包号按 **状态 + 方向** 查；参照 1.21.1 的 `GameProtocols` / `ConfigurationProtocols` 注册顺序和各包的 `STREAM_CODEC`。`cb` 表示服务端发给客户端，`sb` 表示客户端发给服务端。编号为十进制。

## 轻量投影

[LightweightServer.cs](Code/Mc/LightweightServer.cs) 只监听回环地址。协议 767，不启用压缩。登录确认后回放 `Resources/registry_blob.bin`，在结束配置前登记可选通道。进入创造模式后发送边界、位置、视距和观察中心，区块从近到远每批最多 8 个。移动、调整视距或地形变化时更新每个玩家的区块账本。玩家位置、左键攻击、LiveView 和 DH 直接由 C# 处理。该模式不使用下文的 JNI 玩家事件和城镇交易。

## NeoForge 内嵌服

登录、配置、压缩和区块同步由 Minecraft 1.21.1 与 NeoForge 21.1.265 处理。[BridgeMod.java](Server/neo/BridgeMod.java) 是服务端 `wbmc.jar` 的入口。[WbmcChannels.java](Server/WbmcChannels.java) 注册三个可选双向通道，[WbmcPayload.java](Server/WbmcPayload.java) 保留原始载荷。[Mirrors.java](Server/Mirrors.java) 与 [EmbeddedPlayers.cs](Code/Mc/EmbeddedPlayers.cs) 在 JVM 和 C# 之间交换玩家事件与数据包。安装步骤见 [Server/README.md](Server/README.md)。

NeoForge 按字符串比较通道版本。原生 NeoForge 客户端将 `wbmc:view` 和 `wbmc:sound` 注册为 `1.0`，服务端也使用 `1.0`。`distant_horizons:msg` 仍使用 `1`。可选通道允许对端未安装插件，但双方都注册时必须匹配版本。

[McWire.cs](Code/Mc/McWire.cs) 在 C# 与内嵌服之间使用 `VarInt 长度` + `VarInt 包 id` + `包体`。长度含包 id，不含自身。MC 字符串是 `VarInt 字节数 + UTF-8`，定长数值用大端。LiveView、声音和 DH 的载荷格式由桥接定义。

### 内嵌服玩家事件

[Mirrors.java](Server/Mirrors.java) 与 [PlayerActions.cs](Code/Mc/PlayerActions.cs) 通过 JNI 交换小端数据，操作码独立于网络通道。更新时须同时构建 Java 和 C# 两端。

- 操作 7 返回玩家列表。每位玩家在名字之后追加 `i32 生命序号、f32 生命比例、f32 攻击力、i32 护甲、i32 击杀数、i32 模式、i64 当前商人单位 ID`。模式 0 为普通玩家，1 为创造，2 为旁观。事件记录为 `i32 目标、i64 值`。正负实体 ID 分别表示攻击和交互，值为生命序号。保留目标 0 和 2 分别表示普通成交和赔款成交，值为王国 ID。目标 3 为补给成交，值是本次报价的一次性票号。
- 操作 11 向 Java 发送 `i32 连接 ID、i32 生命序号、u8 指令` 和指令数据。指令 1 到 6 依次为通知、打开交易、续期、士兵攻击、击杀奖励、图鉴。复活或切换维度后丢弃旧序号的指令。指令 7、8 为带补给的开店和续期，在职业和价格档次后增加 `u8 货物、i64 票号`。击杀指令带非空 UTF-8 提示时附加悬赏奖励。交易和士兵攻击携带目标三维坐标，由 Java 再检查距离与视线。

## Play 包号速查

| cb 包 | id | sb 包 | id |
|---|---:|---|---:|
| `add_entity` | 1 | `accept_teleportation` | 0 |
| `chunk_batch_finished` | 12 | `chunk_batch_received` | 8 |
| `chunk_batch_start` | 13 | `custom_payload` | 18 |
| `custom_payload` | 25 | `debug_sample_subscription`（不是插件载荷） | 19 |
| `damage_event` | 26 | `interact`（`use_entity`） | 22 |
| `entity_event`（`entity_status`） | 31 | `keep_alive` | 24 |
| `explode` | 32 | `move_player_pos` | 26 |
| `game_event` | 34 | `move_player_pos_rot` | 27 |
| `hurt_animation` | 36 | `move_player_rot` | 28 |
| `initialize_border`（`initialize_world_border`） | 37 | `swing` | 54 |
| `keep_alive` | 38 | | |
| `level_chunk_with_light` | 39 | | |
| `level_particles` | 41 | | |
| `login` | 43 | | |
| `move_entity_pos`（`rel_entity_move`） | 46 | | |
| `move_entity_pos_rot`（`entity_move_look`） | 47 | | |
| `move_entity_rot`（`entity_look`） | 48 | | |
| `open_book` | 50 | | |
| `player_position` | 64 | | |
| `remove_entities` | 66 | | |
| `rotate_head` | 72 | | |
| `set_chunk_cache_center` | 84 | | |
| `set_chunk_cache_radius`（`update_view_distance`） | 85 | | |
| `set_entity_data` | 88 | | |
| `sound_entity_effect` | 103 | | |
| `teleport_entity` | 112 | | |

## 实体包体

实现分在 [McEntityBody.cs](Code/Mc/McEntityBody.cs)（组包）和 [McEntitySync.cs](Code/Mc/McEntitySync.cs)（同步）。`entity_type` 是客户端内置 id，不在同步注册表里；外观映射见 [EntityMap.cs](Code/Mc/EntityMap.cs)。

| 包 | 字段（顺序固定） |
|---|---|
| `add_entity` | `VarInt id`、`UUID(16B)`、`VarInt type`、`double x,y,z`、`u8 pitch,yaw,headYaw`、`VarInt data`、`i16 vx,vy,vz` |
| `teleport_entity` | `VarInt id`、`double x,y,z`、`u8 yaw,pitch`、`bool onGround` |
| `move_entity_pos` / `move_entity_pos_rot` / `move_entity_rot` | `VarInt id` ＋ 位置包才有 `i16 dx,dy,dz` ＋ 朝向包才有 `u8 yaw,pitch` ＋ `bool onGround` |
| `rotate_head` | `VarInt id`、`u8 headYaw` |
| `hurt_animation` | `VarInt id`、**`float yaw`** |
| `entity_event` | **`i32 id`**（不是 VarInt）、`u8 eventId`，`3` 是死亡 |
| `remove_entities` | `VarInt count`、`VarInt id` × count |
| `interact`（sb） | `VarInt targetId`、`VarInt action`、依动作带参数、最后 `bool usingSecondaryAction`。桥接只处理 `action=1`（攻击，无动作参数）。 |

相对位移单位 `1/4096` 方块，角度字节单位 `1/256` 圈。出生先发 `add_entity` 和元数据，再用 `teleport_entity` 对齐客户端 `VecDeltaCodec` 的基准；超出位移范围也用传送重置基准。死亡先发事件，留时间给客户端播动画，再发移除。

`set_entity_data`：`VarInt entityId` ＋ `[u8 index, VarInt serializerId, value]` 重复 ＋ `u8 0xFF`。**索引在前，序列化器在后**。

| 元数据 | 索引 | 序列化器 | 值 |
|---|---:|---:|---|
| 自定义名 | 2 | 6 `OPTIONAL_COMPONENT` | `bool present` 后接网络 NBT 文本组件（存在时） |
| 名字始终可见 | 3 | 8 `BOOLEAN` | `bool` |
| 幼年体 | 16 | 8 `BOOLEAN` | `bool` |
| 村民外观 | 18 | **19** `VILLAGER_DATA` | 三个 `VarInt`：村民变体、职业、等级 |

村民变体 id 是 `desert=0, jungle=1, plains=2, savanna=3, snow=4, swamp=5, taiga=6`，**不是**区块群系注册表 id。序列化器写成 `20` 会按其他类型解码并导致断线。样例（实体 7）：沼泽村民、职业 0、等级 1 为 `07 12 13 05 00 01 FF`；幼年为 `07 10 08 01 FF`。

LiveView 客户端确认后，[McEntitySync.cs](Code/Mc/McEntitySync.cs) 会把对应单位改成 `interaction`（实体类型 56）。这些实体使用 Interaction 自己的元数据索引，不用村民表：

| Interaction 元数据 | 索引 | 序列化器 | 值 |
|---|---:|---:|---|
| width | 8 | 3 `FLOAT` | 公告板碰撞箱宽度（贴图比例换算后 ×0.68，最小 0.4） |
| height | 9 | 3 `FLOAT` | 碰撞箱高度（来自 WorldBox `actor_size`/幼年状态） |
| response | 10 | 8 `BOOLEAN` | 固定 `true`，让客户端响应攻击/交互 |

宽度/高度未同步时客户端仍按 Interaction 默认的 1×1 计算，公告板会缩成错误尺寸，射线也可能点不到；所以 `add_entity` 后必须在同一轮先发元数据再发贴图与传送。

## 可选客户端视图通道（`wbmc:view`）

只有客户端安装 [NeoForge/BridgeView.java](NeoForge/BridgeView.java)（NeoForge 1.21.1，仅接受本机回环连接）时启用；通道名是 `wbmc:view`，载荷首字节就是操作码。未安装插件的会话不应答握手，服务端保持 `EntityMap` 原版映射。

| 方向 | 首字节 | 余下字段 |
|---|---|---|
| cb | 4 | byte 版本 6，服务端握手；客户端回 `[0]` 后才进入 LiveView |
| sb | 0 | 无，客户端确认；服务端置 `_liveViewActive` 并开始采集贴图 |
| cb | 3 | `i32 entityId`、`bool flip`、4096 字节（32×32 RGBA）WorldBox 主贴图 |
| sb | 2 | `u16 item=0`、4096 字节（32×32 RGBA）MC 玩家皮肤帧；每会话最多接收三帧 |
| cb | 1 | 仅保留给请求 MC 单位外观（当前版本没有 MC 独立物种，不发送） |
| cb | 5 | `i32 entityId`：该 interaction 单位受击，客户端公告板红色染色约 250ms |
| cb | 6 | `i32 entityId`：该 interaction 单位死亡，客户端公告板播放倒地旋转/淡出动画；服务端保留实体约 1.5 秒后删除 |
| cb | 7 | 王国图鉴，含 `u8 王国数`、37×37 字节领地图和对应的王国记录，最多 12 国 |
| cb | 8 | 城镇告示，含 `u8 可参与、u8 货物、u16 现存量、u16 储备目标、i8 东向偏移、i8 南向偏移`，接城名、悬赏目标、发布国三个字符串 |
| cb | 9 | 大端 `i32`，0 平面、1 经典立体、2 精细拼装。未确认操作 12 的客户端最多收到 1 |
| cb | 10 | 小端 `i32 版本、u16 宽、u16 高、u8 倍率、i32 起始偏移`，随后最多 674 对 `u16 长度、i32 颜色` |
| sb | 11 | 单字节能力确认，仅在回包 `[0]` 后发送，表示支持客户端绘制蘑菇云 |
| cb | 11 | 大端 `u8 类型、f64 X、f64 Y、f64 Z、f32 动画尺寸`，含操作码共 30 字节。类型 1 为原子弹，2 为沙皇炸弹，0 清空本地动画 |
| sb | 12 | 单字节能力确认，表示支持精细拼装、角色资料和手持物 |
| cb | 12 | 大端 `i32 entityId、hp、maxHp、age`，再接 12 个 VarInt 字节长度前缀的 UTF-8 字符串，每个最多 64 个 UTF-16 码元 |
| cb | 13 | 大端 `i32 entityId`，后接 4096 字节手持物贴图（32×32 RGBA），省略贴图表示清空 |
| cb | 14 | 大端 `i32 entityId`，随后为 6 个大端 `f32 x、y、width、height、gripX、gripY`，位置、大小和握点相对身体贴图归一化 |

[ActorDetails.cs](Code/Mc/ActorDetails.cs) 只向已确认操作 12 的客户端发送操作 12 至 14。操作 12 的字段顺序为姓名、种族、职业、氏族、国家、城市、武器、头盔、护甲、靴子、戒指、护符。空字符串表示缺失。资料、物品贴图和握点分别去重。贴图采集预算用完时保留上一帧的手持物。

[国界图层](Code/BorderAtlas.cs) 在主线程分批生成，同一修订的分片在各连接间共享。偏移按 WorldBox 格计算，从西北角开始逐行排列。颜色 0 表示透明，其他值为 `0x01RRGGBB`。客户端仅在完整收到同一版本后替换地图纹理，偏移为零时重置接收进度。两种 Java 模式都发送操作 10，图鉴与告示由完整服提供。

[城镇告示](Code/TownBoard.cs) 与图鉴分包发送，沿用图鉴的小端编码和字符串格式。货物 0 到 3 分别表示无需求、面包、橡木原木和圆石。悬赏目标为空时忽略偏移。旧客户端可忽略操作 8。

图鉴由 [KingdomRelations.cs](Code/KingdomRelations.cs) 在主世界 LiveView 确认后约每 500 ms 发送一次。[KingdomAtlas.java](NeoForge/KingdomAtlas.java) 按小端读取。地图以玩家为中心，北朝上，按行从左到右排列。0 表示无主，1 到 12 对应王国记录序号，253 表示其他王国，254 表示界外，255 表示水域。

每条记录依次为 `i64 王国 ID、i32 RGB、i8 声望、u8 状态、i32 人口、i32 城市数`，再接国名、君主、首都三个字符串，各用 `u8 字节数 + UTF-8`。状态低两位 0 到 3 分别表示中立、友好、敌对、交战，掩码 `0x04` 表示该国有敌国。

interaction 不是 LivingEntity，收到普通 `damage_event` 不会触发受击反应；`wbmc:view` op 5 负责闪红，op 6 负责死亡倒地/淡出动画，服务端另外向同一客户端发 `sound_entity_effect`(cb 103) 播放 `minecraft:entity.generic.hurt`。普通原版实体则直接发 `damage_event`(cb 26，`sourceTypeId=minecraft:generic`，当前配置注册表 id 17)。

## 生物声音通道（`wbmc:sound`）

[WbCreatureSounds.cs](Code/WbCreatureSounds.cs) 直接在 `MusicBox.playSound(string,WorldTile,...)` 和 `MusicBox.playSound(string,float,float,...)` 两个前缀中接管生物事件（`event:/SFX/UNITS/...`、带有效坐标），不依赖内部 `PlayOneShot` 二次 Harmony 钩子，也不受 WorldBox 镜头可见性/低画质过滤影响。有 LiveView 客户端在线时，[WbAudioStreams.cs](Code/WbAudioStreams.cs) 用事件路径取得同一 GUID，自己创建并启动 FMOD `EventInstance`，在 `ChannelGroup` 的 `FADER` 位置挂自定义 DSP；DSP 的 read 回调读取当前播放的浮点样本、下混为单声道 s16le 写入环形缓冲，主线程 `Pump()` 再切成包。FMOD 事件结束后流停止并释放实例。这是运行时音频样本抓取，不是事件名映射。

每个开启了 LiveView 的会话按本连接玩家位置筛选新流，收到 `custom_payload` 的 `wbmc:sound` 载荷（通道名之后直接是字节，无额外长度字段）：

```text
u8 kind=1  Start: i32 streamId, i32 sampleRate
u8 kind=2  Chunk: i32 streamId, i32 length, bytes[] s16le mono PCM
u8 kind=3  End:   i32 streamId
```

服务端每个 Chunk 约 1920 字节（48 kHz 下 20 ms），单个 `custom_payload` 远低于 1.21.1 的上限。流内保持 TCP 顺序；客户端每个 streamId 建一个后台守护线程和一条 `SourceDataLine`（`PCM_SIGNED`、16-bit、mono、little-endian、按 Start 的采样率），收到 Chunk 就写声卡，收到 End 后 drain 并关闭；断线时全部关闭。服务端同一会话最多转发 24 条并发流，[WbAudioStreams.cs](Code/WbAudioStreams.cs) 全局最多同时采集 24 条；没有 LiveView 插件握手时，仍由 [WbCreatureSounds.cs](Code/WbCreatureSounds.cs) 的旧映射把 `event:/SFX/UNITS/...` 映射成 Minecraft 声音 id，并走原版 `sound_effect`(cb 104)。模组不保存或打包任何 WorldBox 音频文件。<br>

旧的原版 `sound_effect` 包体保持不变：`Holder.direct(0 + 声音id + fixedRange缺席)`、`source=7`、三个坐标 `i32(x*8)`、volume、pitch、seed。整条实时路径不改变 WorldBox 自己的音频播放，只旁路复制 FMOD 正在输出的样本。

- 内嵌服在 configuration 阶段登记 `distant_horizons:msg`、`wbmc:view` 和 `wbmc:sound`，在 play 中再次登记视图和声音通道，并发送 `wbmc:view` 的 `[4,6]` 握手。
- 客户端只有收到 `[4,6]` 后才回 `[0]`；播放器皮肤帧的 `item=0` 由客户端渲染本地玩家得到，服务器将其绑定到该连接的 WorldBox 化身。
- 过渡期、首帧贴图未到或任何一方不回应时，实体仍按原版实体类型同步；已经切成 Interaction 的单位在偶发抖动采集返回空帧时保持 Interaction，不来回重建。

## 投射物与爆炸表现

- [WbFrame.cs](Code/WbFrame.cs) 的 `WbSnapshot.TickActors` 在单位采样轮次读取 `MapBox.projectiles.list`，最多发布 512 个 `WbShot { x, y, h, particle }`；[WbProjectileEvents.cs](Code/WbProjectileEvents.cs) 只在火球、等离子球、炮弹等投射物 `targetReached` 后排队记录 `WbBlast`，不修改伤害/地形。
- [McEntitySync.cs](Code/Mc/McEntitySync.cs) 按连接玩家位置过滤，投射物发 `level_particles`（cb 41，最多 64 个/快照），爆炸发 `explode`（cb 32，最多 16 个/快照，power 上限 8，不附带方块破坏列表）。每个连接只比较列表引用，不重复发送同一采样。

## 受击反馈

- 实体 HP 下降：普通实体发 `damage_event`(cb 26) 包体：`VarInt entityId`、`VarInt damageTypeId=17`、`VarInt sourceCauseId+1=0`、`VarInt sourceDirectId+1=0`、`bool sourcePositionPresent=0`。客户端 LivingEntity 路径会设置 `hurtTime=10` 并播放受伤音效；interaction 走 `wbmc:view` op 5 + `sound_entity_effect`(cb 103，direct sound holder、SoundSource=7/PLAYERS、entityId、volume=1、pitch=1、seed=0)。

## 区块包体

```text
level_chunk_with_light:
  i32 cx, i32 cz, NBT heightmaps, VarInt chunkDataLength, bytes chunkData
  VarInt blockEntityCount（桥接写 0）
  BitSet skyLightMask / blockLightMask / emptySkyLightMask / emptyBlockLightMask
  array<byte[]> skyLight, array<byte[]> blockLight

section（每个区块有 24 个，自 y=-64 起）：
  i16 nonAirCount → 方块调色板容器（4096 项）→ 群系调色板容器（64 项）
```

容器开头是 `u8 bits`，末尾是 `VarInt longCount` + 大端 `i64` 数组。每个 long 填 `floor(64 / bits)` 个值，值不跨 long 边界。群系是 `4×4×4`，索引 `((y*4 + z)*4 + x)`。

| 模式 | 群系位宽 | 方块位宽（原版） | `bits` 之后、`longCount` 之前 |
|---|---|---|---|
| 单值 | `0` | `0` | **只写一个 `VarInt id`，没有调色板 count**；随后写 `longCount=0` |
| 局部表 | `1/2/3` | `4..8` | `VarInt count` + `count` 个 `VarInt id`，数组存局部下标 |
| 全局表 | `6`（本项目注册表 64 项） | `15` | **不写调色板**，数组直接存全局 id；群系为 7 个 longs |

群系的 `4/5` 会被客户端按全局位宽处理，不是更多的局部档。当前 [McChunkBody.cs](Code/Mc/McChunkBody.cs#L1549-L1689) 里，方块超过 256 种时的全局表分支仍会写局部表；别把它当成已支持的格式。改容器时除了跑本地解析，还要按原版 `PalettedContainer` / `SingleValuePalette` 核对。

高度图是无根名的网络 NBT，没有长度前缀；NBT 数组长度是定长 `i32`，不是 VarInt。桥接的 `MOTION_BLOCKING` 和 `WORLD_SURFACE` 共用一份按地形和水面算出的列高表，没有扫描摆完的建筑。主世界每列 9 位，256 列装入 37 个 longs。
