# Distant Horizons 远景协议（DH 3.4.1 / 17）

协议依据是 **DH 上游源码**：[主仓库 3.4.1](https://gitlab.com/distant-horizons-team/distant-horizons/-/tree/3.4.1)（`common/`、平台适配）及该版本固定的 [核心子模块 `5767db34`](https://gitlab.com/distant-horizons-team/distant-horizons-core/-/tree/5767db3484192d34fe9fb2424505d04ddc2b66ef)（`core/`、`api/`）。DH JAR 用于客户端兼容和离线解码验证，不是协议资料来源。升级时重新核对 [ModInfo](https://gitlab.com/distant-horizons-team/distant-horizons-core/-/blob/3.4.1/api/src/main/java/com/seibel/distanthorizons/coreapi/ModInfo.java) 与 [MessageRegistry](https://gitlab.com/distant-horizons-team/distant-horizons-core/-/blob/3.4.1/core/src/main/java/com/seibel/distanthorizons/core/network/messages/MessageRegistry.java)，先看协议号与注册顺序，不要猜包号。

桥接入口：[DhSession.cs](Code/Mc/Dh/DhSession.cs)（时序、请求、缓存）、[DhWire.cs](Code/Mc/Dh/DhWire.cs)（消息）、[DhLodSource.cs](Code/Mc/Dh/DhLodSource.cs)（地形采样）、[DhLodEncoder.cs](Code/Mc/Dh/DhLodEncoder.cs)（DTO）。Minecraft 外层见 [PROTOCOL.md](PROTOCOL.md)。

## 1. 通道与帧

通道是 **`distant_horizons:msg`**：命名空间来自 `ModInfo.RESOURCE_NAMESPACE`，不要用不带下划线的 mod id `distanthorizons`。

| MC 状态 | cb `custom_payload` | sb `custom_payload` |
|---|---:|---:|
| configuration | 1 | 2 |
| play | 25 | **18** |

Play 上行 `19` 是 `debug_sample_subscription`，不是 DH 包号。MC 包体先写 Identifier（MC 的 VarInt 字节长度 + UTF-8），剩下的字节是插件载荷，没有额外的外层长度前缀。DH 载荷如下，定长数值大端：

```text
u16 protocolVersion（3.4.1 = 17）
u16 messageId
message body
```

DH 消息里的字符串是 `u16 字节长度 + UTF-8`，不同于外层 MC 字符串。DH 解码要求与协议号、消息 id 和字段长度对齐；客户端解完还有剩余字节会报错。

## 2. 消息 id

| id | 消息 | 桥接用法 |
|---|---|---|
| 1 | `CloseReasonMessage` | 不处理 |
| 2 | `LevelInitMessage` | S→C，维度与 level key |
| 3 | `RequestLevelInitMessage` | C→S，收到会重发初始化 |
| 4 | `SessionConfigMessage` | 双向；桥接下发自己的固定配置，忽略客户端版本的配置值 |
| 5 | `CancelMessage` | 不处理 |
| 6 | `ExceptionMessage` | S→C，按请求回报错误 |
| 7 | `FullDataSourceRequestMessage` | C→S，按 section 请求 |
| 8 | `FullDataSourceResponseMessage` | S→C，通知使用哪个分片缓冲 |
| 9 | `FullDataPartialUpdateMessage` | 协议有，桥接未实现主动增量 |
| 10 | `FullDataSplitMessage` | S→C，分片传 DTO |
| 11 | `CodecCrashMessage` | 上游仅 dev 构建注册，不是发布版必有的消息 |

`AbstractTrackableMessage`（这里为 5–8）在 body 开头写 **`i32 futureId`**，应答回同一个 id。分片的 `bufferId` 是另一套编号，不等于 `futureId`。

## 3. 登记与握手顺序

1. 服务端 `wbmc.jar` 通过 [WbmcChannels.java](Server/WbmcChannels.java) 向 NeoForge 注册可选双向通道。在 **configuration** 阶段，`configure` 用 `MinecraftRegisterPayload` 告知客户端 `distant_horizons:msg`、`wbmc:view` 和 `wbmc:sound`。通道集合由 `McServer.ChannelRegistration()` 提供。服务端无需另装 DH。
2. 进入主世界后，[EmbeddedPlayers.cs](Code/Mc/EmbeddedPlayers.cs) 刷新地形来源并调用 [DhSession.SendHandshake](Code/Mc/Dh/DhSession.cs)。首次握手再次登记 DH 通道，主动发 `LevelInit` **紧接** `SessionConfig`。收到 `RequestLevelInit` 时可再答一次。只发 level key 会停在 `LEVELS_ONLY`，有 SessionConfig 才能到 `FULL` 并请求服务器 LOD。下界和末地目前不提供 DH 地形。
3. 收到数据请求，先发所有 `FullDataSplit`（同一 `bufferId`，只第一片 `isFirst=true`，每片最多 `1,048,000` 字节），再发 `FullDataSourceResponse` 告知用哪个 buffer。先发响应会让客户端拿不到完整数据。

如果客户端到 play 阶段才声明通道，`WbmcChannels.Peer` 在前 200 次轮询中为每条连接分别保留 `LevelInit` 和 `SessionConfig`，通道就绪后依次发出。只缓存这两种 DH 握手消息，不积压地形分片。[ChannelCheck.java](Server/ChannelCheck.java) 覆盖延迟登记、通道隔离、握手去重和发送顺序。

```text
RequestLevelInit(3)         string dimension
LevelInit(2)                string dimension, string serverKey, string levelKey, i64 serverTime
SessionConfig(4)            见下表
FullDataSourceRequest(7)    i32 futureId, string levelName, i64 sectionPos, bool hasTimestamp, [i64 clientTimestamp]
FullDataSplit(10)           i32 bufferId, i32 length, bytes[length], bool isFirst
FullDataSourceResponse(8)   i32 futureId, bool hasPayload, [i32 dtoBufferId, i32 beaconCount, beacons…]
```

方括号中的字段只在对应布尔量为真时出现。桥接只消费请求前 3 个字段，不使用客户端时间戳；成功响应的 `hasPayload=true`、`beaconCount=0`。没就绪或采样/编码失败时，发 `ExceptionMessage(6)`：`i32 futureId`、`i32 exceptionIndex`、`string message`；下标依次是 `0 RateLimitedException`、`1 RequestOutOfRangeException`、`2 RequestRejectedException`、`3 SectionRequiresSplittingException`，当前桥接用 `2`。

## 4. SessionConfig

上游 [SessionConfig](https://gitlab.com/distant-horizons-team/distant-horizons-core/-/blob/3.4.1/core/src/main/java/com/seibel/distanthorizons/core/multiplayer/config/SessionConfig.java) 按注册顺序写，12 个值**没有 key 或数量前缀**。

| # | 键 | 类型 | 桥接当前值 |
|---:|---|---|---|
| 1 | `generatorPlan` | `u8` 枚举序号 | `0`（`SURFACE_THEN_CHUNKS`） |
| 2 | `maxGenerationRequestDistance` | `i32` | `4096` 区块 |
| 3 | `generationCenterChunkX` | `i32` | `0` |
| 4 | `generationCenterChunkZ` | `i32` | `0` |
| 5 | `generationMaxChunkRadius` | `i32` | `0`（不限） |
| 6 | `generationRequestRateLimit` | `i32` | `2000` |
| 7 | `enableRealTimeUpdates` | `bool` | `false` |
| 8 | `realTimeUpdateDistanceRadiusInChunks` | `i32` | `256` |
| 9 | `synchronizeOnLoad` | `bool` | `false` |
| 10 | `maxSyncOnLoadRequestDistance` | `i32` | `0` |
| 11 | `syncOnLoadRateLimit` | `i32` | `0` |
| 12 | `playerBandwidthLimit` | `i32` | `0`（不限） |

生成计划序号：`0 SURFACE_THEN_CHUNKS`、`1 SURFACE_ONLY`、`2 CHUNKS_ONLY`、`3 DISABLED`。

## 5. Section 几何及桥接采样

上游 [DhSectionPos](https://gitlab.com/distant-horizons-team/distant-horizons-core/-/blob/3.4.1/core/src/main/java/com/seibel/distanthorizons/core/pos/DhSectionPos.java) 用一个 `i64`：低位 8 位槽存 detail（有效掩码 `0x7F`），第 8–35 位存 X，第 36–63 位存 Z。上游 X/Z 是有符号 28 位，解包需符号扩展；当前桥接的地图从 `(0,0)` 向正方向展开，采样实现使用非负坐标。

一个 section 固定 64×64 列，索引 `x*64 + z`。`detail=6` 时每列 1 方块，section 边长 64 方块（4×4 MC 区块）；`detail=6+k` 时列宽 `2^k`、边长 `64*2^k`。左上角是 `sectionX * 边长, sectionZ * 边长`，例如 `detail=6, x=2, z=3` 从 `(128,192)` 开始。

近景与 DH 共用 `YGrid` 和 `WaterTop`。精细模式的 `detail=6` 由 [DhDetailed.cs](Code/Mc/Dh/DhDetailed.cs) 逐排生成 4×4 个投影区块，按列从高到底合并连续的同状态方块，跳过空气。高度相对 Y=-64，单方块段高度为 1。包含建筑、植被、湖底和洞穴，光照为垂直采样估计。更粗级别取中心和四个象限的地表中值。快速模式保留单段地表。两种模式都不从 MC 存档读取玩家编辑。

每条连接最多排队 64 个请求，每次 Pump 处理一个，可取消。缓存上限为 256 份或 16 MiB，地形帧更新时失效。`levelKey` 包含尺寸、倍率、海拔、`_water4`、精度及每连接随机后缀。客户端启动时默认清理当前实例所有多人服务器的 DH 缓存，目录范围和链接处理见 [DhCache.java](NeoForge/DhCache.java)。

## 6. 数据点

按 [FullDataPointUtil](https://gitlab.com/distant-horizons-team/distant-horizons-core/-/blob/3.4.1/core/src/main/java/com/seibel/distanthorizons/core/util/FullDataPointUtil.java) 的实际移位，不按类头的示意图：

| 位 | 内容 |
|---|---|
| 0–31 | 方块＋群系映射 id（有效掩码 `0x7FFFFFFF`） |
| 32–43 | 厚度 `height`（方块数） |
| 44–55 | `relMinY`，段底相对于世界最低 y |
| 56–59 | 天空光 |
| 60–63 | 方块光 |

主世界 y 起于 `-64`，所以 `relMinY = 段底 + 64`，`relMinY + height` 是相对顶部。在 V3 blob 里并不直接写这些 longs，而是按第 8 节拆字段。两个高度字段各只有 12 位；不要把上游校验中作为总高度边界的 `6095` 误当成单字段可编码范围。

## 7. DTO 外层

以 [FullDataSourceV2DTO](https://gitlab.com/distant-horizons-team/distant-horizons-core/-/blob/3.4.1/core/src/main/java/com/seibel/distanthorizons/core/sql/dto/FullDataSourceV2DTO.java) 的 `encode/decode` 为准。

```text
i64 pos, i32 dataChecksum
每段先写 i32 字节数，再写字节：
  data, northAdj, southAdj, eastAdj, westAdj,
  columnGenStep, worldCompression, mapping
u8 dataFormatVersion, u8 compressionModeValue
bool applyToParent, bool applyToChildren, bool regenerate
i64 lastModifiedUnixDateTime, i64 createdUnixDateTime
```

桥接写版本 `3`、压缩值 `0`（原样），三个布尔量均为 false，两个时间戳是该帧的 Unix 毫秒。压缩模式看 [EDhApiDataCompressionMode](https://gitlab.com/distant-horizons-team/distant-horizons-core/-/blob/3.4.1/api/src/main/java/com/seibel/distanthorizons/api/enums/config/EDhApiDataCompressionMode.java) 的 **`value`** 而不是序号：`0 UNCOMPRESSED`、`1 LZ4`、`2 Z_STD_STREAM`（旧格式）、`3 LZMA2`、`4 Z_STD_BLOCK`。`Z_STD_BLOCK` 是每段独立做 `Zstd.compress(bytes, 3)`，不是先拼 DTO 再整体压缩。

## 8. V3 数据 blob

主体写内部 `x,z ∈ [1,63)`，即 62×62 列；四条边各写 64 列（北 `z=0`、南 `z=63`、东 `x=63`、西 `x=0`，四角出现在两条边中）。每段都是以下五趟，x 外、z 内；就算全空，每列也要写一个 `0`，不能不给边段。

1. 列长：`varint(数据点数)`，空列写 `0`。
2. id 和标志：`varint((id << 2) | (hasLight ? 2 : 0) | (discontinuity ? 1 : 0))`。`hasLight` 是两种光任一非零；`discontinuity` 表示当前 `bottomY` 不等于 `prevBottomY - height`。每段开头 `prevBottomY=0`，跨列延续。
3. 厚度：每点 `varint(height)`。
4. 段底修正：按同样规则重新从 `prevBottomY=0` 开始；有 `discontinuity` 才写 `varint(zigzag(bottomY - (prevBottomY - height)))`，每点更新 `prevBottomY`。
5. 光照：只给 `hasLight` 的点写一个字节 `(blockLight << 4) | skyLight`。

这里 `varint` 是无符号 LEB128，`zigzag(v) = (v << 1) ^ (v >> 31)`。

## 9. 生成步和列压缩

两段解压后都恰好 **4096 字节**、每列一字节。桥接把 `columnGenStep` 填 `LIGHT=9`（当成已生成），把 `worldCompression` 填 `MERGE_SAME_BLOCKS=0`；另一个列压缩值是 `VISUALLY_EQUAL=1`。列压缩不是外层 DTO 压缩，别混用。

## 10. 方块与群系映射

`i32 count` 后接 `count` 条 Java `writeUTF` 字符串。桥接用 ASCII 方块/群系名时等价于 `u16 字节长度 + 字节`。值为 `<群系>_DH-BSW_<方块状态>`，例如 `minecraft:plains_DH-BSW_minecraft:stone`；带属性的 block state 示例 `minecraft:oak_log_STATE_{axis:y}`。群系在前，方块在后；数据点存的是此表下标，不是 MC 全局方块 id。精细模式最细级别按区块实际状态动态生成映射表，映射名只保留方块名。地表采样用 19 个材质 × 14 个着色群系槽，有近似配色，不能据 DH 远景反推原版区块的完整方块或群系。

## 11. 离线验证

在临时 .NET 控制台中直接编译 [DhLodEncoder.cs](Code/Mc/Dh/DhLodEncoder.cs) 和 [DhWire.cs](Code/Mc/Dh/DhWire.cs)，调用 `DhLodEncoder.Encode` 写出 `section.bin`（裸 DTO，不加 MC 或 DH 消息头）。样本至少含一列内部、一列边缘、一列空列；下面存为 `DhDecode.java`，用 DH 3.4.1 的解码器读回，不用启动 Minecraft。

```java
import java.nio.file.Files;
import java.nio.file.Path;
import com.seibel.distanthorizons.core.sql.dto.FullDataSourceV2DTO;
import com.seibel.distanthorizons.core.util.FullDataPointUtil;
import io.netty.buffer.Unpooled;

class DhDecode {
    public static void main(String[] args) throws Exception {
        var buf = Unpooled.wrappedBuffer(Files.readAllBytes(Path.of(args[0])));
        try (var dto = FullDataSourceV2DTO.CreateEmptyDataSourceForDecoding()) {
            dto.decode(buf);
            if (buf.isReadable()) throw new AssertionError("trailing DTO bytes");
            try (var ds = dto.createUnitTestDataSource()) {
                for (int[] pos : new int[][] {{32, 32}, {0, 63}, {31, 32}}) {
                    var col = ds.getColumnAtRelPos(pos[0], pos[1]);
                    System.out.printf("(%d,%d): %d points%n", pos[0], pos[1], col.size());
                    for (int i = 0; i < col.size(); i++)
                        System.out.println(FullDataPointUtil.toString(col.getLong(i)));
                }
            }
        } finally {
            buf.release();
        }
    }
}
```

按写入时的位置和预期值比对各列的 id、段底、厚度与两种光照。

Windows 可用 JDK 21 的 `java -Dfile.encoding=UTF-8 --class-path "<DH.jar>;<netty-buffer.jar>;<netty-common.jar>;<fastutil.jar>;<log4j-api.jar>;<log4j-core.jar>;<guava.jar>" DhDecode.java section.bin`；若用 `javac`，带 `-encoding UTF-8`。`createUnitTestDataSource()` **会跳过映射字符串解析**，也不测握手。最终仍要进游戏，看 F3 的 `Server has full DH support` 和近远景接缝。
