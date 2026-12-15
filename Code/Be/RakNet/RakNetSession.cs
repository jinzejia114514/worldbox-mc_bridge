using System;
using System.Collections.Generic;
using System.Net;

namespace WbMcBridge.Be.RakNet
{
    /// <summary>
    /// 一条 RakNet 连接的可靠层。
    ///
    /// 分工：
    /// <list type="bullet">
    /// <item>数据报（datagram）带 24 位序号，收的方向要给 ACK，不收就重传；</item>
    /// <item>数据报里装若干"帧"（frame），帧自己带可靠性、顺序号、分片信息；</item>
    /// <item>应用层看到的是<b>按序、完整、去重</b>的消息 —— 我们只用可靠有序一种模式。</item>
    /// </list>
    ///
    /// **只在监听线程里用**，不做加锁。跨线程只经 <see cref="RakNetListener"/> 的收发队列。
    /// </summary>
    public sealed class RakNetSession
    {
        // 帧标志位：**可靠性在最高 3 位**（0xE0），分片位是 0x10。
        // 不是"可靠性放低 3 位、0x80 当分片"那套 —— 那是想当然，客户端会直接解析错位。
        // 出处：https://minecraft.wiki/w/RakNet#Frame_Set_Packet
        private const byte FlagSplit = 0x10;
        private const byte ShiftReliability = 5;

        /// <summary>上线的只有 0~4，5/6/7 是 RakNet API 层的东西，编码时会被折叠成 0/2/3</summary>
        private const int ReliableOrdered = 3;

        /// <summary>帧头固定开销：flags1 + bitlen2 + relIdx3 + ordIdx3 + channel1</summary>
        private const int FrameOverhead = 10;

        /// <summary>分片帧额外开销：compoundSize4 + compoundId2 + index4</summary>
        private const int SplitOverhead = 10;

        /// <summary>重传间隔（毫秒）</summary>
        public const int RtoMs = 400;

        /// <summary>同一条消息最多重传几次，超了就断定连接死了</summary>
        private const int MaxResend = 8;

        /// <summary>乱序缓冲上限，防止被恶意序号撑爆内存</summary>
        private const int MaxOrderedBuffer = 4096;

        private sealed class Pending
        {
            public byte[] Frame;        // 除分片外的完整帧（不含 flags/bitlen 之外的头部？见 EncodeFrame）
            public long SentAt;
            public int Attempts;
            public bool WantsSplit;
        }

        private sealed class SplitBuffer
        {
            public byte[][] Parts;
            public int Received;
            public uint OrderIndex;
            public long FirstSeenAt;
        }

        public readonly IPEndPoint Remote;

        /// <summary>最终协商出来的 MTU，由 OCR1/OCR2 决定</summary>
        public int Mtu = RakNetWire.DefaultMtu;

        /// <summary>客户端在 Bedrock 侧报的协议号，Login 之前是 0</summary>
        public int Protocol;
        /// <summary>登录包里的显示名 / XUID，只用于日志和 WorldBox 化身名；没有鉴权。</summary>
        public string PlayerName = "Bedrock";
        public string PlayerXuid = "";

        // Bedrock 开局状态：仅由监听线程访问。
        internal bool StartGameSent;
        internal bool PlayerSpawnSent;
        internal bool PlayerInitialized;
        internal BeWorld.Terrain Terrain;
        internal float PlayerX;
        internal float PlayerY;
        internal float PlayerZ;
        internal float Pitch;
        internal float Yaw;
        internal int ChunkRadius;
        internal int CenterChunkX;
        internal int CenterChunkZ;
        /// <summary>客户端当前是否处于飞行状态（由 PlayerAuthInput 的 StartFlying/StopFlying 位驱动）</summary>
        internal bool Flying;
        /// <summary>上一包 PlayerAuthInput 的起降位（bit0 = start_flying，bit1 = stop_flying），用来认边沿</summary>
        internal int LastInputFlags;
        /// <summary>早于这个时刻不重建地形快照，避免 WorldBox 频繁发布时把主线程拖死</summary>
        internal long NextTerrainRefreshMs;
        /// <summary>WorldBox 化身用的连接 id（负数，避开 Java 侧的正数 SelfId）</summary>
        internal int PlayerActorId;
        /// <summary>上一次接受攻击请求的时间（WbClock.Ms），和 Java 侧使用同一个冷却间隔。</summary>
        internal long LastAttackMs;
        /// <summary>每个已发区块发送时的内容指纹，WorldBox 改地形后据此决定重发</summary>
        internal readonly Dictionary<long, long> ChunkHashes = new Dictionary<long, long>();
        internal readonly HashSet<long> SentChunks = new HashSet<long>();

        /// <summary>
        /// 批次带不带压缩算法前缀字节。收到 RequestNetworkSettings 之后（协议 >= 649）才为 true；
        /// 在那之前 0xFE 后面直接就是一串长度前缀的包。见 Pumpkin 的 PREFIXED_COMPRESSION_MIN_PROTOCOL。
        /// </summary>
        public bool PrefixedCompression;

        /// <summary>收到 NewIncomingConnection 之后才算真正连上</summary>
        public bool Connected;

        public long LastRecvMs;
        public long LastSendMs;

        public long BytesIn;
        public long BytesOut;

        /// <summary>重传次数，日志用</summary>
        public long Resends;

        private uint _sendSeq;
        private uint _nextReliableIndex;
        private uint _nextOrderIndex;

        private readonly Queue<byte[]> _outbox = new Queue<byte[]>();
        private readonly Dictionary<uint, Pending> _unacked = new Dictionary<uint, Pending>();
        // ACK/NACK 确认的是数据报序号，数据报可能包含多帧或某个分片。
        private readonly Dictionary<uint, uint[]> _datagramFrames = new Dictionary<uint, uint[]>();
        private long _nextDatagramCleanup;

        private uint _highestRecvSeq;
        private bool _anyRecvSeq;
        private readonly List<uint> _ackQueue = new List<uint>();
        private readonly List<uint> _nackQueue = new List<uint>();

        private readonly Dictionary<uint, byte[]> _ordered = new Dictionary<uint, byte[]>();

        /// <summary>不可靠帧：**不能**参与有序序号，否则会顶掉真正的有序消息</summary>
        private readonly Queue<byte[]> _unreliable = new Queue<byte[]>();
        private uint _expectedOrder;

        private readonly Dictionary<ushort, SplitBuffer> _splits = new Dictionary<ushort, SplitBuffer>();
        private ushort _nextSplitId;

        public RakNetSession(IPEndPoint remote)
        {
            Remote = remote;
            LastRecvMs = RakNetClock.Ms;
            LastSendMs = LastRecvMs;
        }

        /// <summary>挂一条待发的应用层消息（会被切成可靠有序帧，必要时分片）</summary>
        public void Enqueue(byte[] message)
        {
            if (message == null || message.Length == 0)
            {
                return;
            }
            _outbox.Enqueue(message);
        }

        public int PendingOutbound
        {
            get { return _outbox.Count + _unacked.Count; }
        }

        // ------------------------------------------------------------------
        // 接收
        // ------------------------------------------------------------------

        /// <summary>
        /// 处理一个已连接数据报。返回 false 表示这个包根本没法解析（交给上层决定要不要踢）。
        /// </summary>
        public bool OnDatagram(byte[] d, int len, long now)
        {
            if (len < 4 || (d[0] & RakNetIds.DatagramValid) == 0)
            {
                return false;
            }
            LastRecvMs = now;
            BytesIn += len;

            // ACK / NACK：这两个方向是客户端告诉我们它收到没有
            if ((d[0] & RakNetIds.DatagramAck) != 0)
            {
                ReadAcknowledge(d, len, now, false);
                return true;
            }
            if ((d[0] & RakNetIds.DatagramNack) != 0)
            {
                ReadAcknowledge(d, len, now, true);
                return true;
            }

            uint seq = RakNetWire.ReadU24(d, 1);
            if (!_anyRecvSeq || seq > _highestRecvSeq)
            {
                _highestRecvSeq = seq;
                _anyRecvSeq = true;
            }
            AddAck(seq);

            int off = 4;
            while (off < len)
            {
                int used;
                if (!ReadFrame(d, len, ref off, now, out used))
                {
                    return false;
                }
                if (used <= 0)
                {
                    break;
                }
            }
            return true;
        }

        private void AddAck(uint seq)
        {
            if (_ackQueue.Count < 4096)
            {
                _ackQueue.Add(seq);
            }
        }

        private void ReadAcknowledge(byte[] d, int len, long now, bool nack)
        {
            if (len < 3)
            {
                return;
            }
            int count = RakNetWire.ReadU16BE(d, 1);
            int off = 3;
            for (int i = 0; i < count && off < len; i++)
            {
                byte single = d[off++];
                if (off + 3 > len)
                {
                    return;
                }
                uint min = RakNetWire.ReadU24(d, off);
                off += 3;
                uint max = min;
                if (single == 0)
                {
                    if (off + 3 > len)
                    {
                        return;
                    }
                    max = RakNetWire.ReadU24(d, off);
                    off += 3;
                }
                for (uint s = min; s <= max; s++)
                {
                    ApplyAck(s, now, nack);
                    if (s == uint.MaxValue)
                    {
                        break;
                    }
                }
            }
        }

        private void ApplyAck(uint datagramIndex, long now, bool nack)
        {
            if (!_datagramFrames.TryGetValue(datagramIndex, out uint[] frames)) return;
            _datagramFrames.Remove(datagramIndex);
            for (int i = 0; i < frames.Length; i++)
            {
                if (!_unacked.TryGetValue(frames[i], out Pending pending)) continue;
                if (nack) pending.SentAt = 0;
                else _unacked.Remove(frames[i]);
            }
        }

        /// <summary>读一帧。返回 false 表示帧结构坏了。</summary>
        private bool ReadFrame(byte[] d, int len, ref int off, long now, out int used)
        {
            used = 0;
            if (off >= len)
            {
                return true;
            }
            int start = off;
            byte flags = d[off++];
            if (off + 2 > len)
            {
                return false;
            }
            int bitLen = RakNetWire.ReadU16BE(d, off);
            off += 2;
            int byteLen = (bitLen + 7) >> 3;

            // 可靠性在最高 3 位，分片位是 0x10
            int reliability = (flags >> ShiftReliability) & 0x07;
            bool split = (flags & FlagSplit) != 0;

            // 有可靠序号：2 可靠 / 3 可靠有序 / 4 可靠有序带序号
            if (reliability == 2 || reliability == 3 || reliability == 4)
            {
                if (off + 3 > len) return false;
                off += 3;                                   // reliable frame index
            }
            // 有序号索引：1 不可靠有序 / 4 可靠有序
            if (reliability == 1 || reliability == 4)
            {
                if (off + 3 > len) return false;
                off += 3;                                   // sequenced frame index
            }
            // 有 order 段：1 / 3 / 4
            uint orderIndex = 0;
            bool ordered = reliability == 1 || reliability == 3 || reliability == 4;
            if (ordered)
            {
                if (off + 4 > len) return false;
                orderIndex = RakNetWire.ReadU24(d, off);
                off += 3;
                off += 1;                                   // order channel
            }

            int splitCount = 0;
            ushort splitId = 0;
            int splitIndex = 0;
            if (split)
            {
                if (off + 10 > len) return false;
                splitCount = (int)(((uint)d[off] << 24) | ((uint)d[off + 1] << 16) | ((uint)d[off + 2] << 8) | d[off + 3]);
                off += 4;
                splitId = (ushort)((d[off] << 8) | d[off + 1]);
                off += 2;
                splitIndex = (int)(((uint)d[off] << 24) | ((uint)d[off + 1] << 16) | ((uint)d[off + 2] << 8) | d[off + 3]);
                off += 4;
            }

            if (byteLen < 0 || off + byteLen > len)
            {
                BeLog.Info("[be] frame 越界: flags=0x" + flags.ToString("x2") + " rel=" + reliability
                    + " bitLen=" + bitLen + " off=" + off + " len=" + len);
                return false;
            }

            byte[] payload = new byte[byteLen];
            Buffer.BlockCopy(d, off, payload, 0, byteLen);
            off += byteLen;
            used = off - start;

            if (split)
            {
                AcceptSplit(payload, splitCount, splitId, splitIndex, orderIndex, now);
            }
            else if (ordered)
            {
                AcceptOrdered(orderIndex, payload);
            }
            else
            {
                // 不可靠帧直接进独立队列，绝不碰 _expectedOrder
                if (_unreliable.Count < MaxOrderedBuffer)
                {
                    _unreliable.Enqueue(payload);
                }
            }
            return true;
        }

        private void AcceptSplit(byte[] payload, int splitCount, ushort splitId, int splitIndex, uint orderIndex, long now)
        {
            if (splitCount <= 0 || splitCount > 8192 || splitIndex < 0 || splitIndex >= splitCount)
            {
                return;
            }
            SplitBuffer buf;
            if (!_splits.TryGetValue(splitId, out buf))
            {
                if (_splits.Count > 64)
                {
                    return;                                 // 上限保护
                }
                buf = new SplitBuffer
                {
                    Parts = new byte[splitCount][],
                    OrderIndex = orderIndex,
                    FirstSeenAt = now,
                };
                _splits[splitId] = buf;
            }
            if (buf.Parts.Length != splitCount)
            {
                return;
            }
            if (buf.Parts[splitIndex] == null)
            {
                buf.Parts[splitIndex] = payload;
                buf.Received++;
            }
            if (buf.Received < buf.Parts.Length)
            {
                return;
            }

            int total = 0;
            for (int i = 0; i < buf.Parts.Length; i++)
            {
                total += buf.Parts[i].Length;
            }
            byte[] joined = new byte[total];
            int at = 0;
            for (int i = 0; i < buf.Parts.Length; i++)
            {
                Buffer.BlockCopy(buf.Parts[i], 0, joined, at, buf.Parts[i].Length);
                at += buf.Parts[i].Length;
            }
            _splits.Remove(splitId);
            AcceptOrdered(buf.OrderIndex, joined);
        }

        private void AcceptOrdered(uint orderIndex, byte[] message)
        {
            if (orderIndex < _expectedOrder)
            {
                return;                                     // 已经交付过，丢掉重复
            }
            if (_ordered.Count >= MaxOrderedBuffer)
            {
                return;
            }
            _ordered[orderIndex] = message;
        }

        /// <summary>取出一条可以交付给上层的消息（按序），没有就返回 null</summary>
        public byte[] DequeueOrdered()
        {
            byte[] msg;
            if (_ordered.TryGetValue(_expectedOrder, out msg))
            {
                _ordered.Remove(_expectedOrder);
                _expectedOrder++;
                return msg;
            }
            if (_unreliable.Count > 0)
            {
                return _unreliable.Dequeue();
            }
            return null;
        }

        // ------------------------------------------------------------------
        // 发送
        // ------------------------------------------------------------------

        /// <summary>
        /// 把待发内容切成数据报。包含：积压的 ACK、ACK 队列、超时重传、新消息。
        /// 上层每轮调用一次，拿到若干个"发往 <see cref="Remote"/> 的字节数组"。
        /// </summary>
        public List<byte[]> BuildDatagrams(long now)
        {
            var result = new List<byte[]>(4);

            if (_ackQueue.Count > 0 || _nackQueue.Count > 0)
            {
                byte[] ack = BuildAcknowledge(_ackQueue, _nackQueue);
                _ackQueue.Clear();
                _nackQueue.Clear();
                if (ack != null)
                {
                    result.Add(ack);
                }
            }

            // 超时重传
            if (_unacked.Count > 0)
            {
                var due = new List<uint>();
                foreach (var kv in _unacked)
                {
                    if (now - kv.Value.SentAt >= RtoMs)
                    {
                        if (kv.Value.Attempts >= MaxResend)
                        {
                            continue;                       // 上层靠 LastRecvMs 判死，这里不主动踢
                        }
                        due.Add(kv.Key);
                    }
                }
                for (int i = 0; i < due.Count; i++)
                {
                    _unacked[due[i]].SentAt = now;
                    _unacked[due[i]].Attempts++;
                    Resends++;
                }
            }

            // 新消息 → 帧
            while (_outbox.Count > 0)
            {
                byte[] msg = _outbox.Dequeue();
                PushMessage(msg, now);
            }

            FlushFrames(now, result);
            if (now >= _nextDatagramCleanup)
            {
                var stale = new List<uint>();
                foreach (var datagram in _datagramFrames)
                {
                    bool pending = false;
                    for (int i = 0; i < datagram.Value.Length; i++)
                    {
                        if (_unacked.ContainsKey(datagram.Value[i])) { pending = true; break; }
                    }
                    if (!pending) stale.Add(datagram.Key);
                }
                for (int i = 0; i < stale.Count; i++) _datagramFrames.Remove(stale[i]);
                _nextDatagramCleanup = now + 1000;
            }
            return result;
        }

        private void PushMessage(byte[] msg, long now)
        {
            int maxPayload = Mtu - FrameOverhead - 3 - 1;   // 留出数据报头和 flags
            uint order = _nextOrderIndex++;
            if (msg.Length <= maxPayload)
            {
                uint reliable = _nextReliableIndex++ & 0xFFFFFF;
                byte[] frame = EncodeFrame(msg, 0, msg.Length, reliable, order, false, 0, 0, 0);
                _unacked[reliable] = new Pending { Frame = frame, SentAt = now, Attempts = 0 };
                return;
            }

            int splitMax = maxPayload - SplitOverhead;
            if (splitMax < 64)
            {
                splitMax = 64;
            }
            int count = (msg.Length + splitMax - 1) / splitMax;
            ushort splitId = _nextSplitId++;
            for (int i = 0; i < count; i++)
            {
                int at = i * splitMax;
                int n = Math.Min(splitMax, msg.Length - at);
                uint rel = _nextReliableIndex++ & 0xFFFFFF;
                byte[] frame = EncodeFrame(msg, at, n, rel, order, true, count, splitId, i);
                _unacked[rel] = new Pending { Frame = frame, SentAt = now, Attempts = 0 };
            }
        }

        /// <summary>
        /// 组一帧（可靠有序）。<paramref name="split"/> 为真时带分片字段。
        /// 帧头就是"数据报里紧跟序号之后"的那一段，所以不带 0x84 / datagram seq。
        /// </summary>
        private static byte[] EncodeFrame(byte[] payload, int offset, int count,
            uint reliableIndex, uint orderIndex, bool split, int splitCount, ushort splitId, int splitIndex)
        {
            int head = 1 + 2 + 3 + 3 + 1 + (split ? SplitOverhead : 0);
            byte[] f = new byte[head + count];
            int off = 0;
            f[off++] = (byte)((ReliableOrdered << ShiftReliability) | (split ? FlagSplit : 0));
            int bitLen = count * 8;
            RakNetWire.WriteU16BE(f, off, (ushort)bitLen);
            off += 2;
            RakNetWire.WriteU24(f, off, reliableIndex);
            off += 3;
            RakNetWire.WriteU24(f, off, orderIndex);
            off += 3;
            f[off++] = 0;                                   // order channel
            if (split)
            {
                f[off] = (byte)(splitCount >> 24);
                f[off + 1] = (byte)(splitCount >> 16);
                f[off + 2] = (byte)(splitCount >> 8);
                f[off + 3] = (byte)splitCount;
                off += 4;
                f[off] = (byte)(splitId >> 8);
                f[off + 1] = (byte)splitId;
                off += 2;
                f[off] = (byte)(splitIndex >> 24);
                f[off + 1] = (byte)(splitIndex >> 16);
                f[off + 2] = (byte)(splitIndex >> 8);
                f[off + 3] = (byte)splitIndex;
                off += 4;
            }
            Buffer.BlockCopy(payload, offset, f, off, count);
            return f;
        }

        private void FlushFrames(long now, List<byte[]> result)
        {
            if (_unacked.Count == 0)
            {
                return;
            }
            // 只把"这一轮该发"的帧装进数据报：SentAt == now 的（新帧或刚标记重传的）
            var batch = new List<byte[]>(8);
            int bytes = 0;
            var keys = new List<uint>(_unacked.Keys);
            keys.Sort();
            for (int i = 0; i < keys.Count; i++)
            {
                Pending p = _unacked[keys[i]];
                if (p.SentAt != now)
                {
                    continue;
                }
                if (bytes + p.Frame.Length > Mtu - 4 && batch.Count > 0)
                {
                    result.Add(WrapDataDatagram(batch));
                    batch.Clear();
                    bytes = 0;
                }
                batch.Add(p.Frame);
                bytes += p.Frame.Length;
            }
            if (batch.Count > 0)
            {
                result.Add(WrapDataDatagram(batch));
            }
            LastSendMs = now;
        }

        private byte[] WrapDataDatagram(List<byte[]> frames)
        {
            int total = 4;
            for (int i = 0; i < frames.Count; i++)
            {
                total += frames[i].Length;
            }
            byte[] d = new byte[total];
            d[0] = RakNetIds.DatagramValid;
            uint sequence = _sendSeq++ & 0xFFFFFF;
            RakNetWire.WriteU24(d, 1, sequence);
            var reliableIndices = new uint[frames.Count];
            int off = 4;
            for (int i = 0; i < frames.Count; i++)
            {
                reliableIndices[i] = RakNetWire.ReadU24(frames[i], 3);
                Buffer.BlockCopy(frames[i], 0, d, off, frames[i].Length);
                off += frames[i].Length;
            }
            _datagramFrames[sequence] = reliableIndices;
            BytesOut += d.Length;
            return d;
        }

        private byte[] BuildAcknowledge(List<uint> acks, List<uint> nacks)
        {
            if (acks.Count == 0 && nacks.Count == 0)
            {
                return null;
            }
            acks.Sort();
            // 连续序号合成一段，省带宽
            var records = new List<int[]>(acks.Count);       // [min, max]
            for (int i = 0; i < acks.Count; i++)
            {
                if (records.Count > 0 && acks[i] == records[records.Count - 1][1] + 1)
                {
                    records[records.Count - 1][1] = (int)acks[i];
                }
                else
                {
                    records.Add(new[] { (int)acks[i], (int)acks[i] });
                }
            }
            int bodyLen = 0;
            for (int i = 0; i < records.Count; i++)
            {
                bodyLen += records[i][0] == records[i][1] ? 4 : 7;
            }
            byte[] d = new byte[1 + 2 + bodyLen + (nacks.Count > 0 ? 1 + 2 + nacks.Count * 4 : 0)];
            int off = 0;
            d[off++] = (byte)(RakNetIds.DatagramValid | RakNetIds.DatagramAck);
            RakNetWire.WriteU16BE(d, off, (ushort)records.Count);
            off += 2;
            for (int i = 0; i < records.Count; i++)
            {
                if (records[i][0] == records[i][1])
                {
                    d[off++] = 1;
                    RakNetWire.WriteU24(d, off, (uint)records[i][0]);
                    off += 3;
                }
                else
                {
                    d[off++] = 0;
                    RakNetWire.WriteU24(d, off, (uint)records[i][0]);
                    off += 3;
                    RakNetWire.WriteU24(d, off, (uint)records[i][1]);
                    off += 3;
                }
            }
            if (nacks.Count > 0)
            {
                d[off++] = (byte)(RakNetIds.DatagramValid | RakNetIds.DatagramNack);
                RakNetWire.WriteU16BE(d, off, (ushort)nacks.Count);
                off += 2;
                for (int i = 0; i < nacks.Count; i++)
                {
                    d[off++] = 1;
                    RakNetWire.WriteU24(d, off, nacks[i]);
                    off += 3;
                }
            }
            BytesOut += d.Length;
            return d;
        }
    }
}
