using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace WbMcBridge.Be
{
    /// <summary>
    /// Bedrock 的字节读写。**小端、无符号 VarInt、ZigZag 另外算**，和 Java 那套不是一回事。
    ///
    /// 规则出处：<see href="https://minecraft.wiki/w/Bedrock_Edition_protocol"/>。要点：
    /// <list type="bullet">
    /// <item>VarInt 是**无符号**的 varuint32，7 位一组、低位先出，续位 0x80；有符号数要自己 ZigZag。</item>
    /// <item>String 的前缀是**字节数**不是字符数。</item>
    /// <item>UUID 是两个小端 uint64，先高位半再低位半 —— 和我们平时看到的 UUID 字节序正好相反。</item>
    /// </list>
    /// </summary>
    public sealed class BeWriter
    {
        private byte[] _buf;
        private int _len;

        public BeWriter(int capacity)
        {
            if (capacity < 16)
            {
                capacity = 16;
            }
            _buf = new byte[capacity];
        }

        public BeWriter() : this(256)
        {
        }

        public int Length { get { return _len; } }

        private void Need(int n)
        {
            if (_len + n <= _buf.Length)
            {
                return;
            }
            int cap = _buf.Length * 2;
            while (cap < _len + n)
            {
                cap *= 2;
            }
            byte[] grown = new byte[cap];
            Buffer.BlockCopy(_buf, 0, grown, 0, _len);
            _buf = grown;
        }

        public void U8(byte v)
        {
            Need(1);
            _buf[_len++] = v;
        }

        public void I8(sbyte v)
        {
            U8((byte)v);
        }

        public void Bool(bool v)
        {
            U8(v ? (byte)1 : (byte)0);
        }

        public void U16(ushort v)
        {
            Need(2);
            _buf[_len++] = (byte)v;
            _buf[_len++] = (byte)(v >> 8);
        }

        public void I16(short v)
        {
            U16((ushort)v);
        }

        public void U32(uint v)
        {
            Need(4);
            _buf[_len++] = (byte)v;
            _buf[_len++] = (byte)(v >> 8);
            _buf[_len++] = (byte)(v >> 16);
            _buf[_len++] = (byte)(v >> 24);
        }

        public void I32(int v)
        {
            U32((uint)v);
        }

        public void U64(ulong v)
        {
            Need(8);
            for (int i = 0; i < 8; i++)
            {
                _buf[_len++] = (byte)(v >> (i * 8));
            }
        }

        public void I64(long v)
        {
            U64((ulong)v);
        }

        public void F32(float v)
        {
            Need(4);
            byte[] tmp = BitConverter.GetBytes(v);
            // 固定按小端写，不依赖宿主字节序
            _buf[_len++] = tmp[0];
            _buf[_len++] = tmp[1];
            _buf[_len++] = tmp[2];
            _buf[_len++] = tmp[3];
        }

        public void F64(double v)
        {
            long bits = BitConverter.DoubleToInt64Bits(v);
            I64(bits);
        }

        /// <summary>无符号 varuint32</summary>
        public void VarUInt(uint v)
        {
            Need(5);
            while (v >= 0x80)
            {
                _buf[_len++] = (byte)(v | 0x80);
                v >>= 7;
            }
            _buf[_len++] = (byte)v;
        }

        /// <summary>无符号 varuint64</summary>
        public void VarULong(ulong v)
        {
            Need(10);
            while (v >= 0x80)
            {
                _buf[_len++] = (byte)(v | 0x80);
                v >>= 7;
            }
            _buf[_len++] = (byte)v;
        }

        /// <summary>有符号 varint32（ZigZag）</summary>
        public void ZigZag32(int v)
        {
            VarUInt((uint)((v << 1) ^ (v >> 31)));
        }

        /// <summary>有符号 varint64（ZigZag）</summary>
        public void ZigZag64(long v)
        {
            VarULong((ulong)((v << 1) ^ (v >> 63)));
        }

        /// <summary>UTF-8 字符串，前缀是字节数</summary>
        public void Str(string s)
        {
            byte[] b = s == null ? Empty : Encoding.UTF8.GetBytes(s);
            VarUInt((uint)b.Length);
            Raw(b, 0, b.Length);
        }

        /// <summary>原始字节块，前缀是字节数</summary>
        public void Bytes(byte[] data, int offset, int count)
        {
            VarUInt((uint)count);
            Raw(data, offset, count);
        }

        public void Bytes(byte[] data)
        {
            if (data == null)
            {
                Bytes(Empty, 0, 0);
                return;
            }
            Bytes(data, 0, data.Length);
        }

        /// <summary>不加长度前缀</summary>
        public void Raw(byte[] data, int offset, int count)
        {
            if (count <= 0)
            {
                return;
            }
            Need(count);
            Buffer.BlockCopy(data, offset, _buf, _len, count);
            _len += count;
        }

        /// <summary>
        /// UUID：两个小端 uint64，先高位半（UUID 字符串的前 16 个十六进制字符），再低位半。
        /// 也就是对标准 16 字节表示做<b>每半各自倒序</b>。
        /// </summary>
        public void Uuid(Guid g)
        {
            byte[] be = HexToBytes(g.ToString("N"));
            Need(16);
            for (int i = 7; i >= 0; i--)
            {
                _buf[_len++] = be[i];
            }
            for (int i = 15; i >= 8; i--)
            {
                _buf[_len++] = be[i];
            }
        }

        /// <summary>方块坐标：三个有符号 varint（Bedrock 的 BlockPos）</summary>
        public void BlockPos(int x, int y, int z)
        {
            ZigZag32(x);
            VarUInt((uint)y);   // BlockPos 的 Y 是**无符号** varint，不是 zigzag
            ZigZag32(z);
        }

        /// <summary>三个 float，顺序 X、Y、Z</summary>
        public void Vec3(float x, float y, float z)
        {
            F32(x);
            F32(y);
            F32(z);
        }

        public byte[] ToArray()
        {
            byte[] outBuf = new byte[_len];
            Buffer.BlockCopy(_buf, 0, outBuf, 0, _len);
            return outBuf;
        }

        private static readonly byte[] Empty = new byte[0];

        private static byte[] HexToBytes(string hex)
        {
            byte[] b = new byte[hex.Length / 2];
            for (int i = 0; i < b.Length; i++)
            {
                b[i] = (byte)((HexVal(hex[i * 2]) << 4) | HexVal(hex[i * 2 + 1]));
            }
            return b;
        }

        private static int HexVal(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return 0;
        }
    }

    /// <summary>
    /// <see cref="BeWriter"/> 的对称读端。越界不抛异常，置 <see cref="Error"/> 后返回默认值 ——
    /// 网络数据是外部输入，一条畸形包不该把服务端线程打掉。
    /// </summary>
    public sealed class BeReader
    {
        private readonly byte[] _buf;
        private readonly int _end;
        private int _pos;

        public BeReader(byte[] data) : this(data, 0, data != null ? data.Length : 0)
        {
        }

        public BeReader(byte[] data, int offset, int count)
        {
            _buf = data;
            _pos = offset;
            _end = offset + count;
        }

        /// <summary>读失败的原因；null 表示一切正常</summary>
        public string Error { get; private set; }

        public bool Ok { get { return Error == null; } }

        public int Position { get { return _pos; } }

        public int Remaining { get { return _end - _pos; } }

        private bool Fail(string why)
        {
            if (Error == null)
            {
                Error = why;
            }
            return false;
        }

        public byte U8()
        {
            if (_pos + 1 > _end) { Fail("U8 越界"); return 0; }
            return _buf[_pos++];
        }

        public sbyte I8()
        {
            return (sbyte)U8();
        }

        public bool Bool()
        {
            return U8() != 0;
        }

        public ushort U16()
        {
            if (_pos + 2 > _end) { Fail("U16 越界"); return 0; }
            ushort v = (ushort)(_buf[_pos] | (_buf[_pos + 1] << 8));
            _pos += 2;
            return v;
        }

        public short I16()
        {
            return (short)U16();
        }

        public uint U32()
        {
            if (_pos + 4 > _end) { Fail("U32 越界"); return 0; }
            uint v = (uint)(_buf[_pos] | (_buf[_pos + 1] << 8) | (_buf[_pos + 2] << 16) | (_buf[_pos + 3] << 24));
            _pos += 4;
            return v;
        }

        public int I32()
        {
            return (int)U32();
        }

        public ulong U64()
        {
            if (_pos + 8 > _end) { Fail("U64 越界"); return 0; }
            ulong v = 0;
            for (int i = 0; i < 8; i++)
            {
                v |= ((ulong)_buf[_pos + i]) << (i * 8);
            }
            _pos += 8;
            return v;
        }

        public long I64()
        {
            return (long)U64();
        }

        public float F32()
        {
            if (_pos + 4 > _end) { Fail("F32 越界"); return 0f; }
            float v = BitConverter.ToSingle(_buf, _pos);
            _pos += 4;
            return v;
        }

        public double F64()
        {
            return BitConverter.Int64BitsToDouble(I64());
        }

        public uint VarUInt()
        {
            uint result = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                if (_pos >= _end) { Fail("VarUInt 截断"); return 0; }
                byte b = _buf[_pos++];
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return result;
                }
            }
            Fail("VarUInt 超过 5 字节");
            return 0;
        }

        public ulong VarULong()
        {
            ulong result = 0;
            for (int shift = 0; shift < 70; shift += 7)
            {
                if (_pos >= _end) { Fail("VarULong 截断"); return 0; }
                byte b = _buf[_pos++];
                result |= ((ulong)(b & 0x7F)) << shift;
                if ((b & 0x80) == 0)
                {
                    return result;
                }
            }
            Fail("VarULong 超过 10 字节");
            return 0;
        }

        public int ZigZag32()
        {
            uint v = VarUInt();
            return (int)(v >> 1) ^ -(int)(v & 1);
        }

        public long ZigZag64()
        {
            ulong v = VarULong();
            return (long)(v >> 1) ^ -(long)(v & 1);
        }

        public string Str()
        {
            int n = (int)VarUInt();
            if (n < 0 || _pos + n > _end) { Fail("Str 越界"); return ""; }
            string s = Encoding.UTF8.GetString(_buf, _pos, n);
            _pos += n;
            return s;
        }

        public byte[] Bytes()
        {
            int n = (int)VarUInt();
            if (n < 0 || _pos + n > _end) { Fail("Bytes 越界"); return new byte[0]; }
            byte[] outBuf = new byte[n];
            Buffer.BlockCopy(_buf, _pos, outBuf, 0, n);
            _pos += n;
            return outBuf;
        }

        public byte[] Raw(int count)
        {
            if (count < 0 || _pos + count > _end) { Fail("Raw 越界"); return new byte[0]; }
            byte[] outBuf = new byte[count];
            Buffer.BlockCopy(_buf, _pos, outBuf, 0, count);
            _pos += count;
            return outBuf;
        }

        public Guid Uuid()
        {
            if (_pos + 16 > _end) { Fail("Uuid 越界"); return Guid.Empty; }
            byte[] be = new byte[16];
            for (int i = 0; i < 8; i++)
            {
                be[i] = _buf[_pos + 7 - i];
            }
            for (int i = 0; i < 8; i++)
            {
                be[8 + i] = _buf[_pos + 15 - i];
            }
            _pos += 16;
            char[] hex = new char[32];
            const string digits = "0123456789abcdef";
            for (int i = 0; i < 16; i++)
            {
                hex[i * 2] = digits[be[i] >> 4];
                hex[i * 2 + 1] = digits[be[i] & 0xF];
            }
            return Guid.Parse(new string(hex));
        }

        /// <summary>
        /// 读方块坐标。必须和写端一致：X/Z 是 zigzag，**Y 是无符号 varint**。
        /// 依据：Cloudburst <c>BaseBedrockCodecHelper.readBlockPosition</c> 是
        /// <c>readInt / readUnsignedInt / readInt</c>，写端 <c>writeBlockPosition</c>
        /// 是 <c>writeInt / writeUnsignedInt / writeInt</c>。
        /// 以前这里把 Y 也当 zigzag 读，负 Y 会解成 0x80000000 附近的值。
        /// </summary>
        public void BlockPos(out int x, out int y, out int z)
        {
            x = ZigZag32();
            y = (int)VarUInt();
            z = ZigZag32();
        }
    }

    /// <summary>
    /// 批次（batch）组帧与包头。
    ///
    /// 一个批次是一串"长度前缀 + 包头 + 包体"。RakNet 上批次以 <c>0xFE</c> 开头。
    /// 压缩开启后先一个算法字节：<c>0x00</c> 原始 DEFLATE、<c>0x01</c> Snappy、<c>0xFF</c> 不压缩；
    /// 除了 <c>0xFF</c>，压缩数据前面还要一个 VarUInt 写解压后长度。
    /// 开通压缩的时机由 NetworkSettings 决定，**在那之前的包一个字节都不能多**。
    /// </summary>
    public static class BeBatch
    {
        /// <summary>RakNet 上每个批次的第一个字节</summary>
        public const byte RakNetPrefix = 0xFE;

        public const byte AlgoDeflate = 0x00;
        public const byte AlgoSnappy = 0x01;
        public const byte AlgoNone = 0xFF;

        /// <summary>单个批次解压后的字节上限，超过就按坏包处理。</summary>
        public const int MaxInflatedBytes = 4 * 1024 * 1024;

        /// <summary>包头：bit 0-9 包 id，bit 10-11 发送方子客户端，bit 12-13 目标子客户端。**是 VarInt，不是普通字节**</summary>
        public static uint PackHeader(int packetId, int senderSubClient, int targetSubClient)
        {
            if (packetId < 0 || packetId > 0x3FF)
            {
                throw new ArgumentOutOfRangeException("packetId", "包 id 只有 10 位");
            }
            return (uint)packetId
                | ((uint)(senderSubClient & 0x3) << 10)
                | ((uint)(targetSubClient & 0x3) << 12);
        }

        public static int UnpackId(uint header)
        {
            return (int)(header & 0x3FF);
        }

        public static int UnpackSender(uint header)
        {
            return (int)((header >> 10) & 0x3);
        }

        public static int UnpackTarget(uint header)
        {
            return (int)((header >> 12) & 0x3);
        }

        /// <summary>把一个包（包头 + 包体）拼成"长度前缀 + 内容"</summary>
        public static void AppendPacket(BeWriter w, byte[] packet, int offset, int count)
        {
            w.VarUInt((uint)count);
            w.Raw(packet, offset, count);
        }

        /// <summary>
        /// 组一个批次。<paramref name="compression"/> 传 <see cref="AlgoNone"/> 表示压缩框架已开启但不压这一批。
        /// </summary>
        public static byte[] Encode(IList<byte[]> packets, byte compression, bool rakNet, bool prefixed)
        {
            var body = new BeWriter(1024);
            for (int i = 0; i < packets.Count; i++)
            {
                byte[] p = packets[i];
                if (p == null || p.Length == 0)
                {
                    continue;
                }
                AppendPacket(body, p, 0, p.Length);
            }
            byte[] raw = body.ToArray();

            var outw = new BeWriter(raw.Length + 32);
            if (rakNet)
            {
                outw.U8(RakNetPrefix);
            }

            // 压缩前缀字节只有在 NetworkSettings 谈完之后才存在（协议 649 起才有这个概念）。
            // 谈之前一个字节都不能多，否则客户端会把包长度当成算法号。
            if (!prefixed)
            {
                outw.Raw(raw, 0, raw.Length);
                return outw.ToArray();
            }

            if (compression == AlgoDeflate)
            {
                byte[] packed = Deflate(raw);
                if (packed.Length < raw.Length)
                {
                    // Pumpkin: 0xFE + 0x00 + 整批 deflate，**没有**解压长度前缀
                    outw.U8(AlgoDeflate);
                    outw.Raw(packed, 0, packed.Length);
                    return outw.ToArray();
                }
                // 压不动就别装压缩：客户端认 0xFF
                outw.U8(AlgoNone);
                outw.Raw(raw, 0, raw.Length);
                return outw.ToArray();
            }

            outw.U8(AlgoNone);
            outw.Raw(raw, 0, raw.Length);
            return outw.ToArray();
        }

        /// <summary>
        /// 解一个批次，返回里面的各个包（包头 + 包体，未拆分）。
        /// 失败返回 null 并把原因写进 <paramref name="error"/>。
        /// </summary>
        public static List<byte[]> Decode(byte[] data, bool rakNet, bool prefixed, out string error)
        {
            error = null;
            if (data == null || data.Length == 0)
            {
                error = "空批次";
                return null;
            }
            int offset = 0;
            int count = data.Length;
            if (rakNet)
            {
                if (data[0] != RakNetPrefix)
                {
                    error = "缺少 0xFE 批次前缀";
                    return null;
                }
                offset = 1;
                count--;
            }
            if (count <= 0)
            {
                error = "批次为空";
                return null;
            }

            if (!prefixed)
            {
                // NetworkSettings 之前：0xFE 后面直接就是一串长度前缀的包，没有算法字节
                return SplitPackets(data, offset, count, out error);
            }

            byte algo = data[offset];
            offset++;
            count--;
            if (algo == AlgoNone)
            {
                return SplitPackets(data, offset, count, out error);
            }
            if (algo == AlgoSnappy)
            {
                error = "Snappy 未实现（我们只下发 DEFLATE）";
                return null;
            }
            if (algo != AlgoDeflate)
            {
                error = "未知压缩算法 0x" + algo.ToString("x2");
                return null;
            }

            // Pumpkin 的格式里没有解压后长度：算法字节之后直接就是 deflate 流
            byte[] packed = new byte[count];
            Buffer.BlockCopy(data, offset, packed, 0, count);
            byte[] raw = Inflate(packed, 0, packed.Length, 0);
            if (raw == null)
            {
                error = "DEFLATE 解压失败或超过 " + MaxInflatedBytes + " 字节上限";
                return null;
            }
            return SplitPackets(raw, 0, raw.Length, out error);
        }

        private static List<byte[]> SplitPackets(byte[] data, int offset, int count, out string error)
        {
            error = null;
            var list = new List<byte[]>(4);
            var r = new BeReader(data, offset, count);
            while (r.Remaining > 0)
            {
                int n = (int)r.VarUInt();
                if (!r.Ok)
                {
                    error = "包长度读失败：" + r.Error;
                    return null;
                }
                if (n <= 0 || n > r.Remaining)
                {
                    error = "包长度 " + n + " 超过剩余 " + r.Remaining;
                    return null;
                }
                list.Add(r.Raw(n));
            }
            return list;
        }

        private static byte[] Deflate(byte[] data)
        {
            using (var ms = new MemoryStream(data.Length))
            {
                using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, true))
                {
                    ds.Write(data, 0, data.Length);
                }
                return ms.ToArray();
            }
        }

        private static byte[] Inflate(byte[] data, int offset, int count, int expected)
        {
            try
            {
                using (var input = new MemoryStream(data, offset, count))
                using (var ds = new DeflateStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream(expected > 0 ? expected : 4096))
                {
                    byte[] buf = new byte[8192];
                    long total = 0;
                    int n;
                    while ((n = ds.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += n;
                        if (total > MaxInflatedBytes)
                        {
                            return null;
                        }
                        output.Write(buf, 0, n);
                    }
                    return output.ToArray();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// FNV-1a 32 位。Bedrock 的区块调色板里存的是方块状态
        /// <c>{name, states}</c> 网络 NBT 的这个哈希，不是运行时 id。
        /// 这里只给算法本身；<c>{name,states}</c> 怎么拼成字节属于区块那一层的活。
        /// </summary>
        public static uint Fnv1a32(byte[] data, int offset, int count)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < count; i++)
            {
                hash ^= data[offset + i];
                hash *= 16777619u;
            }
            return hash;
        }

        public static uint Fnv1a32(byte[] data)
        {
            return data == null ? 2166136261u : Fnv1a32(data, 0, data.Length);
        }
    }
}
