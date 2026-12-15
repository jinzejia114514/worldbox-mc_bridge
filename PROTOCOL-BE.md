# Minecraft 基岩版协议（Bedrock / RakNet）

目标客户端：Minecraft UWP **1.21.113.01**，协议 **844**。

这里的每条结论都来自在 1.21.113.01 客户端上的实测：能跑通就保留，跑不通就按 844 的公开协议定义重新核对。

当前服务端已实现：网络设置、登录（解析显示名与 XUID，不做签名校验）、资源包应答、开局包、
区块推送与地形增量、玩家移动与飞行、单位同步（AddActor 0x0D / MoveActorAbsolute 0x12 / RemoveActor 0x0E /
ActorEvent 0x1B）以及攻击（InventoryTransaction 0x1E 的 item_use_on_entity / attack）。
入站 Snappy 批次未实现，收到会报错断开，目前客户端实际发的是 DEFLATE 或不压缩。

单位同步布局取自 1.21.111 protocol.json：AddActor 的 unique_id 是 zigzag64、runtime_id 是 varuint64，
朝向为 pitch/yaw/head_yaw/body_yaw 四个 float，attributes/metadata/properties/links 可以留空；
MoveActorAbsolute 的 Rotation 是 yaw/pitch/head_yaw 各 1 字节（角度 × 256 / 360）。
InventoryTransaction 里 item_use_on_entity 的 action_type 1 表示攻击，entity_runtime_id 对应
MoveActorAbsolute 里的 runtime_id。绘制的实体必须在 AvailableActorIdentifiers 白名单里。

## 登录顺序（844）

```
RequestNetworkSettings(0xC1)        客户端 → 服务端
NetworkSettings(0x8F)               服务端 → 客户端，裸批（0xFE + 包体，无压缩前缀）
Login(0x01)                         客户端 → 服务端
PlayStatus(0x02)=LOGIN_SUCCESS + ResourcePacksInfo(0x06)
ResourcePackClientResponse(0x08) status=3   HAVE_ALL_PACKS
ResourcePackStack(0x07)
ResourcePackClientResponse(0x08) status=4   COMPLETED
StartGame(0x0B) + 初始化包 + 区块
RequestChunkRadius(0x45)           客户端 → 服务端
ChunkRadiusUpdated(0x46) + NetworkChunkPublisherUpdate(0x79) + 初始区块
PlayStatus(0x02)=PLAYER_SPAWN       服务端 → 客户端
SetLocalPlayerAsInitialized(0x71)   客户端 → 服务端，确认本地玩家初始化
```

压缩只在 `NetworkSettings` 之后成立；在那之前的包一个字节都不能多。

## 844 的四个坑（都是客户端写死的，别再犯）

### 1. AvailableActorIdentifiers(0x77) 必须有 `idlist`

客户端 `AvailableActorIdentifiersPacket.cpp:84` 是：

```c
assert(tag.contains("idlist"));      // 失败消息 "Tag missing idlist"
// 失败后 mov dword ptr [0], 0xdeadc0de
```

所以根 TAG_Compound 里必须有 `idlist`：

```
TAG_Compound ""
  TAG_List "idlist"  元素 TAG_Compound（列表长度是 ZigZag VarInt）
    TAG_String "id"                    "minecraft:villager_v2"
    TAG_Byte   "is_spawnable"          1
    TAG_Byte   "is_summonable"         1
    TAG_String "runtime_identifier"    "minecraft:villager_v2"
  TAG_End
TAG_End
```

实现：[BePackets.AvailableActorIdentifiersPacket](Code/Be/BePackets.cs)。这里用 Bedrock 网络 NBT：字符串长度是 VarUInt，列表长度和 TAG_Int 是 ZigZag VarInt。根空 Compound 是 `0a 00 00`。

### 2. GameRulesChanged(0x48) 不能手写

客户端原文：

> `GameRulesChangedPacketData had its binary format reworked and should NOT use legacy read/write anymore`

它改成了 cereal 二进制格式。我们不发这个包（同步游戏规则不是进服必需）。

### 3. 0xA2 是 ItemRegistry

开局下发 844 的原版物品注册表。包使用 gophertunnel v1.50.0 的布局：VarUInt 数量，每项为名称、i16 LE 运行时 ID、组件标志、ZigZag 版本和网络 NBT。数据取自 [Dragonfly 1872684e 的物品快照](https://github.com/df-mc/dragonfly/blob/1872684e6f38a5b80f09b341c77f9e63b8c9d11e/server/world/vanilla_items.nbt)，包含 1888 条及其组件数据；[运行时文件](Resources/bedrock/item_registry_844.bin)与[上游许可](Resources/bedrock/Dragonfly-LICENSE.txt)一并打包。

### 4. 每连接包量限制

`NetworkSystem::_sortAndPacketizeEvents`（`NetworkSystem.cpp:436`）里有：

> `Packet Limit Violation on packet id %d for connection %s`

一次把 `(2r+1)^2` 个 `LevelChunk` 全推出去会撞上这条路径。现在区块走队列限速：
[BeServer.ChunkPacketsPerSecond](Code/Be/BeServer.cs)（默认 80/s，挂在 RakNet 监听线程的
`Tick` 上）。半径 8 的窗口是 17×17 共 289 个区块，80/s 下约 3.6 秒铺满首屏；调低到 40/s 时
铺屏要七秒多，看起来就像"只加载了中心那几块"。

区块包体在发送线程上现算（`BeWorld.Terrain.ChunkPacket`），不跨线程读 `WbFrame`：`Terrain`
在开局时把材质/高度/段位/地物/群系数组复制一份，之后所有区块都从这份稳定快照生成，
跨区块的接缝才对得上。

### 5. 不要主动推 ChunkRadiusUpdated(0x46)，且授予值必须 ≥ 实际推的窗口

0x46 只能在客户端发 `RequestChunkRadius(0x45)` 之后回。

实测现象：发早了客户端会崩在空指针上——它拿半径去取 Level，而 Level 还没建好，
于是无条件往 Level 的字段里写，直接 `0xc0000005`。半径值本身没问题，错的是时机。

所以：开局包发完后什么都不推，等 `0x45` 上来再回 `0x46` + `NetworkChunkPublisherUpdate` + 区块队列。

**授予值就是我们推的半径。** 曾经把上限夹在 4、同时按 `4+1` 圈推（多那一圈是给光照用的邻块），
结果客户端渲染距离只有 4 个区块（64 方块），多推的区块"加载了但不在渲染距离内"——
**能碰撞、看不见**。现在 `MaxGrantedRadius = 8`，推送窗口就是授予半径 `r`（`(2r+1)^2` 个区块，不再多推隔壁一圈），
玩家走动时按中心区块变化重排队列并回发一次 `NetworkChunkPublisherUpdate` 把剔除中心挪过去。
改动 `MaxGrantedRadius` 时窗口自动跟着变。

### 6. 0x81 是 ClientCacheStatus

`ClientCacheStatusPacket`（recipient SERVER，Cloudburst `codec_Bedrock_v361` 注册在 129），
客户端用它说自己支不支持区块缓存。我们不做 blob 缓存、全量推区块，读到就记日志即可。

### 7. BiomeDefinitionList(0x7A) 的定义 id 是固定 2 字节

v844 继承 v827 的 `writeDefinitionId` 覆写：直接写 short LE，`-1` 表示无 ID。v800 的 present bool 在 844 不适用。

完整布局（v800 外层 + v844 定义体）：

```
varuint 数量
  每条：u16LE 字符串下标 + i16LE id + 5×f32LE
        + i32LE 颜色 + bool rain + bool tags? + bool chunkGen?
varuint 字符串表数量 + 各字符串
```

### 8. ResourcePacksInfo(0x06) 在 844 有 4 个 bool

`v818` 加了 `vibrantVisualsForceDisabled`，所以是
`forcedToAccept / hasAddonPacks / scriptingEnabled / vibrantVisualsForceDisabled`
+ uuid + 版本串 + `shortLE` 资源包计数。少写这个 bool 时，因为后面全是 0，
客户端也能"撞对"解析成功，所以这个错很隐蔽——按上面顺序写死，别省。

### 9. 实体标识表必须与客户端一致

`AvailableActorIdentifiers` 的 `idlist` 内容必须与客户端认的 identifier 完全一致（125 条 `minecraft:`）。
手挑过一次，混进了 `minecraft:evoker`（真实 id 是 `evocation_illager`）和
`minecraft:item`，客户端碰到不认识的 id 会整包解析失败——表现是**不崩但报错断开**。
表跟着原版资源包里的实体定义走。

### 10. LevelChunk(0x3A) 的 844 布局

```
zigzag(chunkX) zigzag(chunkZ) zigzag(dimension)
varuint subChunkCount      // 请求模式才是 0xFFFFFFFF(-1)=不限 / 0xFFFFFFFE(-2)+u16 上限
bool   cacheEnabled        // 我们恒 false
  // 只在 cacheEnabled 时才有：varuint 哈希数 + 每个 i64 LE
varuint 长度 + data        // 各子区块 + 24 个群系 storage + varuint 0（边框方块）
```

依据是 Cloudburst 的 `LevelChunkSerializer_v361 → v486 → v649`（v649 只加了 dimension）。

**注意版本差异**：网上常见的区块定义有不少是按比 844 更新的协议写的——`subChunkCount` 后面多一个
`Optional[int32] SubChunkLimit`（bool + zigzag 值）、`BlobHashes` 无条件写数量、尾部还多一个
`ClientBiomeUpdate` bool。照那份写，客户端会把 payload 长度当成缓存开关，整列区块全废。
844 的 `start_game` 里也没有新版的那两个字段。

### 11. 创造模式必须发 UpdateAbilities(0xBB)

不发这个包，客户端会停在"飞行中但没有飞行许可"的状态：**前后左右能走，空格/潜行完全没反应（升降锁死）**。

线格式（`SerializedAbilitiesData`）：

```
i64 LE 目标 actor unique id   // 必须等于 StartGame 里的 unique id（这里是 1）
u8     PlayerPermission       // 1 = Member
u8     CommandPermission      // 0 = Normal
varuint 层数
  每层固定小端：u16 层类型(1=base) u32 能力集 u32 值集
                f32 flySpeed  f32 verticalFlySpeed  f32 walkSpeed
```

能力位：1 build / 2 mine / 4 doors / 8 containers / 16 attackPlayers / 32 attackMobs /
512 flying / 1024 mayFlight / 2048 instantBuild / 8192 flySpeed / 16384 walkSpeed / 524288 verticalFlySpeed。

`values` 位集与 `abilities` 位集同构：位置 1 表示该项为真，速度位为 1 表示对应速度字段生效。
**`verticalFlySpeed` 一定要写**，少这四个字节客户端会整条能力表作废。

创造模式双击空格起飞由客户端驱动：`PlayerAuthInput` 的 `input_data` 是 bitflags over **varint128（LEB128）**，
`InputFlagStartFlying = 42`、`InputFlagStopFlying = 43`（位编号就是 flag 数组下标），服务端收到后要回一次
改过 flying 位的新能力表。

**这两个位是一次性脉冲：只在触发那一包置位，下一包就清掉，所以要按 0→1 的边沿处理，不能按"当前值"判断。**
按当前值判或在服务端记住 "flying" 后忽略脉冲，都会表现成"能起飞、怎么都停不下来"。

## 字节层不变量

| 类型 | 格式 |
|---|---|
| `BlockPos` | `zigzag(x)` / **`unsigned varint(y)`** / `zigzag(z)` |
| `Vector3i` | 三轴全 zigzag（`NetworkChunkPublisherUpdate` 的坐标是 Vector3i，不是 BlockPos） |
| 批次 | `0xFE` + 可选算法字节（`0x00` deflate / `0x01` snappy / `0xFF` 不压），**没有**解压前长度 varint |
| `NetworkSettings` 本身 | 裸批：`0xFE` + 包体，无算法字节、无压缩 |
| `ResourcePacksInfo` | 包数量是 **u16 LE**，不是 VarUInt |
| `experiments` 计数 | **int32 LE**（ResourcePackStack 与 StartGame 都是） |
| 子区块 v9 | `[9][storageCount][y i8]` + storage；索引 `(x<<8)|(z<<4)|y` |
| `LevelChunk` 外层 | `zigzag x, zigzag z, zigzag dim, varuint 子区块数, bool cache, [cache 才有哈希表], varuint 长度+data` |

`BeWire.BlockPos` 的读端曾经把 Y 也按 zigzag 读（写端是对的），负 Y 会解成 `0x80000000` 附近，
`becheck` 的 BlockPos 往返断言就是抓这个的。

## 查包的顺序

先看 Cloudburst 同版本 serializer 链（`LevelChunk` 是 v361 → v486 → v649 这条），
和 1.21.111 的协议定义对照；两边对不上就以能跑通的那个为准，并把结论记到本文件。
