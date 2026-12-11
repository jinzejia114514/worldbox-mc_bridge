using System;
using System.IO;
using System.Text;

namespace WbMcBridge
{
    /// <summary>
    /// Distant Horizons 3.4.1（协议 17）的报文层。
    /// 格式来源见仓库根目录 PROTOCOL-DH.md，全部照 DH 源码实现，不要凭记忆改。
    ///
    /// 通道载荷 = short 协议号 + short 消息 id + body（大端，不是 VarInt）。
    /// </summary>
    internal static class DhWire
    {
        /// <summary>
        /// 通道名 = `ModInfo.RESOURCE_NAMESPACE` + `WRAPPER_PACKET_PATH`。
        /// 注意命名空间是 **distant_horizons**（下划线），不是 mod id 的 `distanthorizons`——
        /// 写成后者的话 NeoForge 会直接拒绝：
        /// `Payload distant_horizons:msg may not be sent to the server!`
        /// </summary>
        public const string Channel = "distant_horizons:msg";

        /// <summary>ModInfo.PROTOCOL_VERSION（3.4.1 = 17）。DH 版本一变必须重新核对。</summary>
        public const int ProtocolVersion = 17;

        public const int MsgCloseReason = 1;
        public const int MsgLevelInit = 2;
        public const int MsgRequestLevelInit = 3;
        public const int MsgSessionConfig = 4;
        public const int MsgCancel = 5;
        public const int MsgException = 6;
        public const int MsgFullDataSourceRequest = 7;
        public const int MsgFullDataSourceResponse = 8;
        public const int MsgFullDataPartialUpdate = 9;
        public const int MsgFullDataSplit = 10;
        public const int MsgCodecCrash = 11;

        /// <summary>单条 MC 包上限 1 MiB，DH 自己按 1_048_000 切（FullDataPayloadSender）。</summary>
        public const int SplitSizeMax = 1_048_000;

        // ===== 基础写入（大端） =====

        public static void WriteUShort(Stream s, int v)
        {
            s.WriteByte((byte)(v >> 8));
            s.WriteByte((byte)v);
        }

        public static void WriteInt(Stream s, int v)
        {
            s.WriteByte((byte)(v >> 24));
            s.WriteByte((byte)(v >> 16));
            s.WriteByte((byte)(v >> 8));
            s.WriteByte((byte)v);
        }

        public static void WriteLong(Stream s, long v)
        {
            for (int i = 7; i >= 0; i--)
            {
                s.WriteByte((byte)(v >> (i * 8)));
            }
        }

        public static void WriteBool(Stream s, bool v)
        {
            s.WriteByte(v ? (byte)1 : (byte)0);
        }

        /// <summary>DH 的字符串：ushort 字节长度 + UTF-8（INetworkObject.writeString），不是 VarInt 字符串。</summary>
        public static void WriteString(Stream s, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            if (bytes.Length > ushort.MaxValue)
            {
                throw new ArgumentException("DH 字符串超过 65535 字节: " + value);
            }

            WriteUShort(s, bytes.Length);
            s.Write(bytes, 0, bytes.Length);
        }

        // ===== 基础读取 =====

        public static int ReadUShort(Stream s)
        {
            int hi = s.ReadByte();
            int lo = s.ReadByte();
            if (hi < 0 || lo < 0)
            {
                throw new EndOfStreamException();
            }

            return (hi << 8) | lo;
        }

        public static int ReadInt(Stream s)
        {
            int a = ReadByteOrThrow(s);
            int b = ReadByteOrThrow(s);
            int c = ReadByteOrThrow(s);
            int d = ReadByteOrThrow(s);
            return (a << 24) | (b << 16) | (c << 8) | d;
        }

        public static long ReadLong(Stream s)
        {
            long v = 0;
            for (int i = 0; i < 8; i++)
            {
                v = (v << 8) | (uint)ReadByteOrThrow(s);
            }

            return v;
        }

        public static string ReadString(Stream s)
        {
            int len = ReadUShort(s);
            byte[] buf = new byte[len];
            int read = 0;
            while (read < len)
            {
                int n = s.Read(buf, read, len - read);
                if (n <= 0)
                {
                    throw new EndOfStreamException();
                }

                read += n;
            }

            return Encoding.UTF8.GetString(buf);
        }

        private static int ReadByteOrThrow(Stream s)
        {
            int b = s.ReadByte();
            if (b < 0)
            {
                throw new EndOfStreamException();
            }

            return b;
        }

        /// <summary>
        /// `minecraft:register` 的载荷：Dinnerbone 通道表 —— **裸字节**，通道名用 \0 分隔，末尾也要有。
        /// 不能带 VarInt 长度前缀：NeoForge 的 `DinnerboneProtocolUtils.readChannels` 是逐字节读到
        /// 结尾，多写一个长度字节会变成通道名的一部分（客户端日志：
        /// `Invalid channel: \u0014distant_horizons:msg`）。
        /// </summary>
        public static byte[] RegisterPayload(string channel)
        {
            byte[] name = Encoding.ASCII.GetBytes(channel);
            var payload = new byte[name.Length + 1];
            Array.Copy(name, payload, name.Length);
            payload[name.Length] = 0;
            return payload;
        }

        // ===== 帧 =====

        /// <summary>拼一条 DH 载荷：short 协议号 + short 消息 id + body。</summary>
        public static byte[] Frame(int messageId, Action<MemoryStream> body)
        {
            var ms = new MemoryStream();
            WriteUShort(ms, ProtocolVersion);
            WriteUShort(ms, messageId);
            body?.Invoke(ms);
            return ms.ToArray();
        }

        /// <summary>校验并剥掉协议号/消息 id；成功返回 body 流（已定位到 body 开头）。</summary>
        public static bool TryOpen(byte[] payload, out int messageId, out MemoryStream body)
        {
            messageId = 0;
            body = null;
            if (payload == null || payload.Length < 4)
            {
                return false;
            }

            var ms = new MemoryStream(payload, false);
            int protocol = ReadUShort(ms);
            if (protocol != ProtocolVersion)
            {
                return false;
            }

            messageId = ReadUShort(ms);
            body = ms;
            return true;
        }

        // ===== 消息 body =====

        /// <summary>LevelInitMessage：维度 / serverKey / levelKey / serverTime。</summary>
        public static byte[] LevelInit(string dimensionResourceLocation, string serverKey, string levelKey, long serverTime)
        {
            return Frame(MsgLevelInit, s =>
            {
                WriteString(s, dimensionResourceLocation);
                WriteString(s, serverKey);
                WriteString(s, levelKey);
                WriteLong(s, serverTime);
            });
        }

        /// <summary>
        /// SessionConfigMessage。12 个值顺序固定、无 key、无数量前缀（SessionConfig.encode）。
        /// 默认值：不限速、不限距、不做实时推送、不等登录同步。
        /// </summary>
        public static byte[] SessionConfig(
            int maxGenerationRequestDistanceChunks = 4096,
            int generationRequestRateLimit = 2000,
            int playerBandwidthLimit = 0)
        {
            return Frame(MsgSessionConfig, s =>
            {
                s.WriteByte(0);                                  // generatorPlan = SURFACE_THEN_CHUNKS
                WriteInt(s, maxGenerationRequestDistanceChunks);  // maxGenerationRequestDistance
                WriteInt(s, 0);                                   // generationCenterChunkX
                WriteInt(s, 0);                                   // generationCenterChunkZ
                WriteInt(s, 0);                                   // generationMaxChunkRadius：0 = 不限制
                WriteInt(s, generationRequestRateLimit);          // generationRequestRateLimit
                WriteBool(s, false);                              // enableRealTimeUpdates
                WriteInt(s, 256);                                 // realTimeUpdateDistanceRadiusInChunks
                WriteBool(s, false);                              // synchronizeOnLoad
                WriteInt(s, 0);                                   // maxSyncOnLoadRequestDistance
                WriteInt(s, 0);                                   // syncOnLoadRateLimit
                WriteInt(s, playerBandwidthLimit);                // playerBandwidthLimit：0 = 不限速
            });
        }

        /// <summary>
        /// FullDataSplitMessage：bufferId + **int 载荷长度** + 分片 + 是否首片。
        ///
        /// 长度前缀不能省：`FullDataSplitMessage.encode` 是
        /// `writeInt(bufferId); writeInt(buffer.writerIndex()); writeBytes(buffer); writeBoolean(isFirst)`，
        /// 对应的 decode 先 readInt 再 readSlice(len)。少了这 4 个字节，客户端会把分片头当成
        /// 长度，整条消息错位（Buffer has not been fully read → 协议错误）。
        /// </summary>
        public static byte[] Split(int bufferId, byte[] slice, int offset, int length, bool isFirst)
        {
            return Frame(MsgFullDataSplit, s =>
            {
                WriteInt(s, bufferId);
                WriteInt(s, length);          // 载荷长度（FullDataSplitMessage.encode 第二个 int）
                s.Write(slice, offset, length);
                WriteBool(s, isFirst);
            });
        }

        /// <summary>
        /// FullDataSourceResponseMessage：futureId + optional payload{dtoBufferId, beaconCount=0}。
        /// 数据体已经用 Split 发完了，这里只报 id。
        /// </summary>
        public static byte[] DataSourceResponse(int futureId, int dtoBufferId)
        {
            return Frame(MsgFullDataSourceResponse, s =>
            {
                WriteInt(s, futureId);
                WriteBool(s, true);        // writeOptional(payload)
                WriteInt(s, dtoBufferId);  // FullDataPayload.dtoBufferId
                WriteInt(s, 0);            // beaconBeams 数量
            });
        }

        /// <summary>
        /// ExceptionMessage：futureId + 异常下标 + 消息。
        /// 下标是 **int**（`ExceptionMessage.encodeInternal` 先 `writeInt(EXCEPTION_LIST.indexOf(...))`
        /// 再 `writeString(getMessage())`），不是字节。
        /// EXCEPTION_LIST 的顺序（静态初始化 Arrays.asList）：
        /// 0 = RateLimitedException, 1 = RequestOutOfRangeException,
        /// 2 = RequestRejectedException, 3 = SectionRequiresSplittingException。
        /// </summary>
        public static byte[] Exception(int futureId, int exceptionIndex, string message)
        {
            return Frame(MsgException, s =>
            {
                WriteInt(s, futureId);
                WriteInt(s, exceptionIndex);
                WriteString(s, message ?? string.Empty);
            });
        }

        /// <summary>解析 FullDataSourceRequestMessage 的 body。</summary>
        public static bool TryReadDataSourceRequest(Stream body, out int futureId, out string levelName, out long sectionPos)
        {
            futureId = 0;
            levelName = null;
            sectionPos = 0;
            try
            {
                futureId = ReadInt(body);          // AbstractTrackableMessage 的 futureId 在最前
                levelName = ReadString(body);
                sectionPos = ReadLong(body);
                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }
    }
}
