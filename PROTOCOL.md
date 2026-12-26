# Minecraft 协议（Java 1.21.1 / 767）

开发入口、坐标、地形和调试见 [AGENTS.md](AGENTS.md)；远景载荷另见 [PROTOCOL-DH.md](PROTOCOL-DH.md)。本页只记桥接实际使用的包和容易写错的字段。包号按 **状态 + 方向** 查；参照 1.21.1 的 `GameProtocols` / `ConfigurationProtocols` 注册顺序和各包的 `STREAM_CODEC`。`cb` 表示服务端发给客户端，`sb` 表示客户端发给服务端。编号为十进制。

## 当前 NeoForge 内嵌服

登录、配置、压缩和区块同步由 Minecraft 1.21.1 与 NeoForge 21.1.265 处理。[BridgeMod.java](Server/neo/BridgeMod.java) 是服务端 `wbmc.jar` 的入口。[WbmcChannels.java](Server/WbmcChannels.java) 注册三个可选双向通道，[WbmcPayload.java](Server/WbmcPayload.java) 保留原始载荷。[Mirrors.java](Server/Mirrors.java) 与 [EmbeddedPlayers.cs](Code/Mc/EmbeddedPlayers.cs) 在 JVM 和 C# 之间交换玩家事件与数据包。安装步骤见 [Server/README.md](Server/README.md)。

NeoForge 按字符串比较通道版本。通过 Connector 加载 Fabric 客户端插件时，Forgified Fabric API 将 `wbmc:view` 和 `wbmc:sound` 注册为 `1.0`，服务端也使用 `1.0`。`distant_horizons:msg` 仍使用 `1`。可选通道允许对端未安装插件，但双方都注册时必须匹配版本。

## 旧版帧与连接流程

帧由 [McWire.cs](Code/Mc/McWire.cs) 写成 `VarInt 长度` + `VarInt 包 id` + `包体`；长度含包 id，不含自身。本桥接为离线登录，不做 Mojang 会话认证、加密或压缩。MC 字符串是 `VarInt 字节数 + UTF-8`；定长数值用大端。

```text
handshake sb(0) → status(1) 或 login(2)
status: sb request(0) → cb response(0)，另有 ping/pong(1)
login:  sb hello(0) → cb game_profile(2) → sb login_acknowledged(3)
configuration:
  cb select_known_packs(14) → registry_data(7) × 9 → update_tags(13)
  → custom_payload(1)：minecraft:register，登记 DH + wbmc:view 通道
  → cb finish_configuration(3)；等 sb finish_configuration(3)
play:
  cb login(43) → abilities/commands（RPG）
  → game_event(34，事件 13：等待区块)
  → set_chunk_cache_center(84) → set_chunk_cache_radius(85)
  → initialize_border(37) → player_position(64)
  → chunk_batch_start(13) → level_chunk_with_light(39) × N → chunk_batch_finished(12)
  → 再发 player_position(64)，再补发出生点周围 3×3 区块（地图内）
  → custom_payload(25)：minecraft:register(wbmc:view) + wbmc:view 握手 [4,6]
```

- [registry_blob.bin](Resources/registry_blob.bin) 当前为 **73,384 字节、12 帧**，包号为 `14, 7×9, 13, 3`。运行时 [McServer.cs](Code/Mc/McServer.cs) 原样回放这些帧，只在最后一帧前插入 DH 登记。`update_tags` 缺失会让原版依赖标签的流体渲染或攀爬失效。刷新标签用 [add_vanilla_tags.py](tools/add_vanilla_tags.py)；它只保留内置注册表或条目顺序一致的动态注册表标签，运行会改写资源，检查 blob 时只读即可。
- Play `login` 的 `SpawnInfo` 由 [McLoginBody.cs](Code/Mc/McLoginBody.cs) 写入。这里 `gamemode=1`（创造模式），维度类型 id 为 `0`，1.21.1 的包没有 `seaLevel` 字段。该游戏模式不代表桥接接了完整的创造模式操作。
- 首次坐标要在区块前送达；移动跨区块时也必须先发新中心再发区块。客户端缓存半径为 `max(2, viewDistance) + 3`，其外的包会被丢弃并出现 `Ignoring chunk since it's not in the view range`。服务端若已记作发过，回头不会立即补发。
- 之后约每 2–3 秒发一次 `keep_alive`；地形变了按哈希重发已发送区块。`player_position` 的相对标志是 `u8`，当前全零（绝对坐标）；后面才是 `VarInt teleportId`。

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

只有客户端安装 [Fabric/BridgeView.java](Fabric/BridgeView.java)（Fabric 1.21.1，Fabric API，仅接受本机回环连接）时启用；通道名是 `wbmc:view`，载荷首字节就是操作码。未安装插件的会话不应答握手，服务端保持 `EntityMap` 原版映射。

| 方向 | 首字节 | 余下字段 |
|---|---|---|
| cb | 4 | byte 版本 6，服务端握手；客户端回 `[0]` 后才进入 LiveView |
| sb | 0 | 无，客户端确认；服务端置 `_liveViewActive` 并开始采集贴图 |
| cb | 3 | `i32 entityId`、`bool flip`、4096 字节（32×32 RGBA）WorldBox 主贴图 |
| sb | 2 | `u16 item=0`、4096 字节（32×32 RGBA）MC 玩家皮肤帧；每会话最多接收三帧 |
| cb | 1 | 仅保留给请求 MC 单位外观（当前版本没有 MC 独立物种，不发送） |
| cb | 5 | `i32 entityId`：该 interaction 单位受击，客户端公告板红色染色约 250ms |
| cb | 6 | `i32 entityId`：该 interaction 单位死亡，客户端公告板播放倒地旋转/淡出动画；服务端保留实体约 1.5 秒后删除 |

interaction 不是 LivingEntity，收到普通 `damage_event` 不会触发受击反应；`wbmc:view` op 5 负责闪红，op 6 负责死亡倒地/淡出动画，服务端另外向同一客户端发 `sound_entity_effect`(cb 103) 播放 `minecraft:entity.generic.hurt`。普通原版实体和 RPG 自己则直接发 `damage_event`(cb 26，`sourceTypeId=minecraft:generic`，当前配置注册表 id 17)。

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

## 受击反馈与成书

- 实体 HP 下降：普通实体发 `damage_event`(cb 26) 包体：`VarInt entityId`、`VarInt damageTypeId=17`、`VarInt sourceCauseId+1=0`、`VarInt sourceDirectId+1=0`、`bool sourcePositionPresent=0`。客户端 LivingEntity 路径会设置 `hurtTime=10` 并播放受伤音效；interaction 走 `wbmc:view` op 5 + `sound_entity_effect`(cb 103，direct sound holder、SoundSource=7/PLAYERS、entityId、volume=1、pitch=1、seed=0)。
- RPG 玩家自己受伤时由状态投影比较前后血量，下降时给 `sess.SelfId` 发同一 `damage_event`，客户端会显示本地受伤泛红/音效。
- 指南成书组件 `written_book_content`(id 34) 内容为 Filterable title、author、generation=0、pages(Component NBT + 可选过滤内容)、resolved=true。客户端不会自行打开 written book，服务端必须在主手 `use_item`(sb 57) 或 `use_item_on`(sb 56) 收到后发 `open_book`(cb 50)：仅一个 `VarInt hand`。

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
