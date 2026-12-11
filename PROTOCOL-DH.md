# Distant Horizons LOD 协议（DH 3.4.1 / 协议 17）

服务端要自己当 DH 数据源时必须实现的全部线格式。**依据是 DH 源码**，不是猜的：

- DH 主仓库 `gitlab.com/distant-horizons-team/distant-horizons`（`common/`）
- 核心库子模块 `gitlab.com/jeseibel/distant-horizons-core`（`core/`、`api/`）
- 本机对照样本：`DistantHorizons-3.4.1-1.21.1-fabric-neoforge.jar`

涉及的源文件：`AbstractPluginPacketSender` / `CommonPacketPayload` / `MessageRegistry` /
`SessionConfig` / `FullDataSourceV2DTO` / `FullDataPointUtil` / `FullDataPointIdMap` /
`FullDataMinMaxPosUtil` / `VarintUtil` / `DhDataOutputStream` / `FullDataPayload` /
`FullDataPayloadSender` / `FullDataPayloadReceiver`。

> 只要 DH 版本变了，**协议号和消息 id 表必须重新核对**，对不上客户端直接当「不支持 DH」。

## 1. 通道与帧

- 通道：**`distant_horizons:msg`** = `ModInfo.RESOURCE_NAMESPACE`（`distant_horizons`，注意有下划线）+ `WRAPPER_PACKET_PATH`（`msg`）。<br>  写成 mod id 的 `distanthorizons:msg` 会被 NeoForge 拒：`Payload distant_horizons:msg may not be sent to the server!`
- MC 包：play 的 `custom_payload`（cb 25 / sb 19）、configuration 的 `custom_payload`（cb 1 / sb 2）
- 载荷（`AbstractPluginPacketSender.encodeMessage`）：

```
short protocolVersion   // ModInfo.PROTOCOL_VERSION，3.4.1 = 17
short messageId         // 见下表，unsigned
<message body>
```

`decodeMessage` 会校验 `protocolVersion`，不等直接回 `IncompatibleMessageInternalEvent`（等于这条连接 DH 全废）；
解完还会检查「buffer 是否读完」，**多一个字节就是协议错误**。

## 2. 消息 id

| id | 名称 | 方向 |
|---|---|---|
| 1 | `CloseReasonMessage` | 双向 |
| 2 | `LevelInitMessage` | S→C |
| 3 | `RequestLevelInitMessage` | C→S |
| 4 | `SessionConfigMessage` | S→C（客户端也会发，用于协商） |
| 5 | `CancelMessage` | 双向 |
| 6 | `ExceptionMessage` | 双向 |
| 7 | `FullDataSourceRequestMessage` | C→S |
| 8 | `FullDataSourceResponseMessage` | S→C |
| 9 | `FullDataPartialUpdateMessage` | S→C |
| 10 | `FullDataSplitMessage` | S→C |
| 11 | `CodecCrashMessage` | 双向 |

`AbstractTrackableMessage`（5~8）在 body 最前面多一个 `int futureId`；应答要回**同一个** `futureId`。

## 2.5 发 DH 报文之前必须先登记通道（NeoForge / 原版客户端）

NeoForge 客户端对自定义载荷有两道校验：

- 收到 S→C 的 `custom_payload` 时查注册，查不到就 `No registration for payload ...; refusing to decode.` —— 包被**直接丢掉**，DH 收不到我们的 LevelInit/SessionConfig；
- `ClientPlayNetworking.send` 发 C→S 时也查注册，查不到就抛异常 —— 客户端连它自己的 `SessionConfigMessage` 都发不出来。

它留了一个后门（`NetworkRegistry.onMinecraftRegister`）：**收到 `minecraft:register` 就把通道加进 ad-hoc 集合**，绕过静态注册。Bukkit 的 DH 插件端能跟 NeoForge 客户端通，靠的就是服务端注册 outgoing channel 后下发的这个包。

所以服务端要在发任何 DH 报文**之前**先发一条：

```
cb custom_payload            // play 25 / configuration 1
  Identifier "minecraft:register"
  裸字节 "distant_horizons:msg\0"   // Dinnerbone 通道表：**不要长度前缀**，通道名用 \0 分隔，末尾也要有
```

（`MinecraftRegisterPayload` 用 `DinnerboneProtocolUtils.CHANNELS_CODEC`：逐字节读到 payload 末尾、按 \0 切分。多写一个 VarInt 长度前缀会变成通道名的一部分，客户端日志是 `Invalid channel: \u0014distant_horizons:msg`。）

## 3. 握手时序

```
C→S  RequestLevelInitMessage   { string dimensionResourceLocation }
S→C  LevelInitMessage          { string dimension, string serverKey, string levelKey, long serverTime }
C→S  SessionConfigMessage      { 客户端自己的 12 个值 }        // 服务端可忽略
S→C  SessionConfigMessage      { 服务端定下的 12 个值 }        // 发了这个客户端才进 FULL
C→S  FullDataSourceRequestMessage { string levelName, long sectionPos, optional long clientTimestamp }
S→C  FullDataSplitMessage × N   { int bufferId, int len, bytes slice(≤1_048_000), bool isFirst }
S→C  FullDataSourceResponseMessage { int futureId, optional payload{ int dtoBufferId, int beaconCount=0 } }
```

- 只回 `LevelInitMessage`、不回 `SessionConfigMessage` → 客户端状态 `LEVELS_ONLY`（F3：`Server supports shared level keys`），**不会请求 LOD**，远景仍靠原版区块。
- 回了 `SessionConfigMessage` → `FULL`（F3：`Server has full DH support`），开始按 section 要数据。
- 数据体**不在** response 里，走 `FullDataSplitMessage` 分片；客户端按 `bufferId` 拼，
  收到 response 时才解码。所以顺序必须是「先所有分片（第一片 `isFirst=true`），再 response」。
- 单条 MC 包 ≤ 1 MiB，DH 自己按 `FULL_DATA_SPLIT_SIZE_IN_BYTES = 1_048_000` 切。
- **分片前面有一个 `int` 长度**，不是裸字节数组：`FullDataSplitMessage.encode` 是
  `writeInt(bufferId)`、`writeInt(buffer.writerIndex())`、`writeBytes(buffer)`、`writeBoolean(isFirst)`，
  decode 先 `readInt()` 再 `readSlice(len)`。少了这 4 字节，客户端会把分片头当成长度，
  整条消息错位（`Buffer has not been fully read` → 协议错误）。
- 头部固定 `short 协议号 + short 消息 id`；`AbstractTrackableMessage`（5~8）的 `futureId`
  在线上是 **int**（`encode` 里 `writeInt((int) futureId)`），不是 long。

字符串一律 `ushort 长度 + UTF-8`（`INetworkObject.writeString`），**不是** MC 的 VarInt 字符串。

## 4. SessionConfig 的 12 个值（顺序固定、无 key、无数量前缀）

`SessionConfig.encode` = `writeFixedLengthCollection(values)`，顺序就是注册顺序：

| # | 键 | 类型 | 服务端当数据源时建议 |
|---|---|---|---|
| 1 | `generatorPlan` | byte（枚举**序号**） | `0` = `SURFACE_THEN_CHUNKS` |
| 2 | `maxGenerationRequestDistance` | int | 覆盖全图的区块数（如 4096） |
| 3 | `generationCenterChunkX` | int | 0 |
| 4 | `generationCenterChunkZ` | int | 0 |
| 5 | `generationMaxChunkRadius` | int | **0**（0 = 不限制） |
| 6 | `generationRequestRateLimit` | int | 大（如 2000） |
| 7 | `enableRealTimeUpdates` | bool | false（我们不做增量推送） |
| 8 | `realTimeUpdateDistanceRadiusInChunks` | int | 256 |
| 9 | `synchronizeOnLoad` | bool | false |
| 10 | `maxSyncOnLoadRequestDistance` | int | 0 |
| 11 | `syncOnLoadRateLimit` | int | 0 |
| 12 | `playerBandwidthLimit` | int | **0 = 不限速** |

`EDhApiGeneratorPlan` 序号：`SURFACE_THEN_CHUNKS=0, SURFACE_ONLY=1, CHUNKS_ONLY=2, DISABLED=3`。

## 5. section 几何

- `DhSectionPos`：`detailLevel` bit 0~7、`posX` bit 8~35、`posZ` bit 36~63 → `pos = detail | (x<<8) | (z<<36)`
- 一个 section 固定 **64×64 列**（`FullDataSourceV2.WIDTH = 64`）
- `detail = 6` 时一列 = 1 方块，section = 4×4 区块；`detail = 6+k` 时一列 = `2^k` 方块
- 列坐标 → 索引：`index = x * 64 + z`（x 外层、z 内层）
- section 覆盖的方块范围：`x0 = posX << (4 + (detail - 6))`，边长 `64 << (detail - 6)`

## 6. 数据点（64 位）

```
bit  0~31  id            方块+群系映射表下标
bit 32~43  height        这一段的**厚度**（方块数），不是顶部 y
bit 44~55  relMinY       段底部 y，**相对世界最低 y**
bit 56~59  skyLight      0~15
bit 60~63  blockLight    0~15
```

校验（`FullDataPointUtil.validateData`，dev 构建会真跑）：
`id >= 0`、`0 <= relMinY < 6095`、`0 < height < 6095`、`relMinY + height <= 6095`、两个光照都在 `0~15`。

所以 MC 1.21 世界里（最低 y = -64）：`relMinY = y_world + 64`，`height` 是厚度。

## 7. DTO 外层（`FullDataSourceV2DTO.encode`）

```
long  pos
int   dataChecksum
int   len; bytes  data            // 主体数据
int   len; bytes  northAdj        // 北边 z=0 一条 (x 0..63)
int   len; bytes  southAdj        // 南边 z=63
int   len; bytes  eastAdj         // 东边 x=63
int   len; bytes  westAdj         // 西边 x=0
int   len; bytes  columnGenStep   // 解压后正好 4096 字节
int   len; bytes  worldCompression// 解压后正好 4096 字节
int   len; bytes  mapping
byte  dataFormatVersion           // 3
byte  compressionModeValue        // 0=UNCOMPRESSED 1=LZ4 2=Z_STD_BLOCK 3=Z_STD_STREAM 4=LZMA2
bool  applyToParent, applyToChildren, regenerate
long  lastModifiedUnixDateTime
long  createdUnixDateTime
```

### 压缩层

每段 blob 外面套一层 `DhDataOutputStream`：

- `UNCOMPRESSED`：**原样**，没有头尾（推荐先用它，省掉压缩实现）
- `Z_STD_BLOCK`：对整段原始字节做一次 `Zstd.compress(bytes, level=3)`（单帧，无额外头）
- 其余（LZ4 frame / LZMA2 / 已废弃的 stream）不建议用

`compressionModeValue` 必须和实际压缩方式一致，否则客户端解不开。

## 8. 数据 blob（`writeDataSourceDataArrayToBlobV2`）

对某个方向（主体 = 内部 `x,z ∈ [1,63)`，即 62×62 列）依次写 **5 趟**，全部串在同一个流里：

1. **列长度**：按 (x 外, z 内) 每列 `varint(数据点个数)`，空列写 0
2. **id + 两个标志**：`varint((id << 2) | (hasLight?2:0) | (discontinuity?1:0))`
   - `hasLight = (blockLight | skyLight) != 0`
   - `expectedBottomY = prevBottomY - height`；`discontinuity = bottomY != expectedBottomY`；然后 `prevBottomY = bottomY`
   - `prevBottomY` **跨列连续**，只在整个 blob 开头清零一次
3. **高度**：每点 `varint(height)`
4. **bottomY 修正**：只在 `discontinuity` 为真时写 `varint(zigzag(bottomY - expectedBottomY))`（`prevBottomY` 规则同上）
5. **光照**：只在 `hasLight` 为真时写 1 字节 `(blockLight << 4) | skyLight`

`varint` = **无符号 LEB128**（每字节低 7 位，最高位续位）；`zigzag` = `(v << 1) ^ (v >> 31)`。

主体只写内部 62×62，四条边的 1 格宽条带分别写在 north/south/east/west 四段里（各自也按上面 5 趟写），
这样相邻 section 的接缝数据不重复。**四段都必须非空**（哪怕全 0 长度列，每列 1 字节 varint 0），空段会 EOF → 客户端判数据损坏。

## 9. gen step / worldCompression

- `columnGenStep`：解压后**恰好 4096 字节**，每列一字节。`EDhApiWorldGenerationStep`：
  `DOWN_SAMPLED=-1, EMPTY=0, STRUCTURE_START=1, STRUCTURE_REFERENCE=2, BIOMES=3, NOISE=4, SURFACE=5, CARVERS=6, LIQUID_CARVERS/TERRAIN=7, FEATURES=8, LIGHT=9`。
  静态数据源填 `9`（当成已完全生成）。
- `worldCompression`：同样 4096 字节，`EDhApiWorldCompressionMode`：`MERGE_SAME_BLOCKS=0, VISUALLY_EQUAL=1`。填 0。

## 10. mapping blob

```
int count
count × { ushort len; bytes `"<群系>_DH-BSW_<方块状态>"` }   // Java writeUTF，ASCII 下就是长度+字节
```

- 分隔符常量 `_DH-BSW_`，**群系在前、方块在后**，客户端按这个分隔符切开
- 方块状态字符串形如 `minecraft:stone`，带属性时是 `minecraft:oak_log_STATE_{axis:y}`
- 客户端解析不出来就回退成 AIR（那一片会看不见），所以**只用原版方块名**
- id 就是表里的下标，数据点里的 `id` 必须落在这个表内

## 11. 出错怎么优雅地拒绝

对某个请求不能给数据时，回 `ExceptionMessage`（id 6，`int futureId` + **`int` 异常下标** + string 消息），
白名单异常只有 `RateLimitedException` / `RequestOutOfRangeException` / `RequestRejectedException` /
`SectionRequiresSplittingException`（`EXCEPTION_LIST` 的下标 0~3 就是上面这个顺序；
`encodeInternal` 用 `writeInt` 写下标，不是字节）。**不要**回垃圾字节：解码异常会让客户端关掉整条 DH 会话，
之后这条连接所有 DH 报文都被忽略，直到重连。

## 12. 客户端侧的两个额外事实

- 远景数据**只**来自 DH 通道内的 section；原版区块仍然会被转成 LOD，但有上限：
  `ClientChunkCache.Storage` 半径 = `max(2, 客户端视距) + 3`，窗口外的 `level_chunk_with_light` 直接丢弃。
- `shouldProcessChunkUpdate`：服务端进了 FULL 且 `realTimeUpdates` 开着时，每个区块每会话只转一次 LOD。

## 13. 改了编码器怎么验证（不进游戏）

`FullDataSourceV2DTO.createUnitTestDataSource()` 就是给这个用的：不需要 MC、不需要 level wrapper，
直接用 DH 自己的类把 dtoBuffer 解出来，逐项比对 id / relMinY / height / 光照。

1. 写一个临时控制台程序引用 `Code/Mc/Dh/DhWire.cs` + `DhLodEncoder.cs`，构造一个 section 写出 `section.bin`；
2. 用 DH jar 解码（`javac` 要带 `-encoding UTF-8`）：

```
java -cp "<DH.jar>;<netty-buffer>;<netty-common>;<fastutil>;<log4j-api>;." DhDecode section.bin
```

`DhDecode` 的核心三行：

```java
FullDataSourceV2DTO dto = FullDataSourceV2DTO.CreateEmptyDataSourceForDecoding();
dto.decode(Unpooled.wrappedBuffer(Files.readAllBytes(Paths.get(args[0]))));
FullDataSourceV2 ds = dto.createUnitTestDataSource();
```

依赖 jar 都能在 `.minecraft/libraries` 里找到；DH jar 用你本地装的那份即可。
验证过再上线，比在游戏里看“有没有远景”快得多。