using System;
using System.Diagnostics;
using System.Net;
using System.Text;

namespace WbMcBridge.Be.RakNet
{
    /// <summary>单调毫秒时钟。Be 这棵树不引用 UnityEngine，所以不能用 <c>Time.realtimeSinceStartup</c>。</summary>
    public static class RakNetClock
    {
        private static readonly Stopwatch _watch = Stopwatch.StartNew();

        public static long Ms
        {
            get { return _watch.ElapsedMilliseconds; }
        }
    }

    /// <summary>RakNet 的常量和字节小工具。</summary>
    public static class RakNetWire
    {
        /// <summary>离线消息魔数，所有离线包都带它</summary>
        public static readonly byte[] Magic =
        {
            0x00, 0xFF, 0xFF, 0x00, 0xFE, 0xFE, 0xFE, 0xFE,
            0xFD, 0xFD, 0xFD, 0xFD, 0x12, 0x34, 0x56, 0x78,
        };

        /// <summary>RakNet 版本号。Bedrock 客户端只认 11，其他值会收到 0x19 不兼容提示。</summary>
        public const byte ProtocolVersion = 11;

        public const int MaxMtu = 1492;
        public const int MinMtu = 576;

        /// <summary>默认 MTU。1276 是 Pillow/Go 实现里常见的折中值，避开部分家用路由的 PPPoE 分片</summary>
        public const int DefaultMtu = 1276;

        /// <summary>三次握手里客户端和小服务端都认的最小值，低于它直接拒</summary>
        public const int LowerMtu = 576;

        public static bool MagicAt(byte[] data, int offset)
        {
            if (data == null || offset < 0 || offset + Magic.Length > data.Length)
            {
                return false;
            }
            for (int i = 0; i < Magic.Length; i++)
            {
                if (data[offset + i] != Magic[i])
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>24 位小端序号（RakNet 的序号一律是 u24 LE）</summary>
        public static uint ReadU24(byte[] d, int off)
        {
            return (uint)(d[off] | (d[off + 1] << 8) | (d[off + 2] << 16));
        }

        public static void WriteU24(byte[] d, int off, uint v)
        {
            d[off] = (byte)v;
            d[off + 1] = (byte)(v >> 8);
            d[off + 2] = (byte)(v >> 16);
        }

        public static long ReadI64BE(byte[] d, int off)
        {
            long v = 0;
            for (int i = 0; i < 8; i++)
            {
                v = (v << 8) | d[off + i];
            }
            return v;
        }

        public static void WriteI64BE(byte[] d, int off, long v)
        {
            for (int i = 0; i < 8; i++)
            {
                d[off + i] = (byte)(v >> ((7 - i) * 8));
            }
        }

        public static ushort ReadU16BE(byte[] d, int off)
        {
            return (ushort)((d[off] << 8) | d[off + 1]);
        }

        public static void WriteU16BE(byte[] d, int off, ushort v)
        {
            d[off] = (byte)(v >> 8);
            d[off + 1] = (byte)v;
        }

        /// <summary>
        /// RakNet 地址编码。IPv4 是 <c>4 || 4 字节(每字节按位取反) || 端口 u16 BE</c>；
        /// IPv6 是 <c>6 || AF_INET6 u16 LE || 端口 u16 BE || flow u32 BE || 16 字节 || scope u32 BE</c>。
        /// 注意 IPv4 那四个字节是**取反**存的，这是 RakNet 的历史包袱。
        /// </summary>
        public static int WriteAddress(byte[] buf, int off, IPEndPoint ep)
        {
            IPAddress ip = ep.Address;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                buf[off] = 4;
                byte[] b = ip.GetAddressBytes();
                buf[off + 1] = (byte)~b[0];
                buf[off + 2] = (byte)~b[1];
                buf[off + 3] = (byte)~b[2];
                buf[off + 4] = (byte)~b[3];
                WriteU16BE(buf, off + 5, (ushort)ep.Port);
                return 7;
            }

            buf[off] = 6;
            buf[off + 1] = 0x17;        // AF_INET6 低字节（LE 存的 23）
            buf[off + 2] = 0x00;
            WriteU16BE(buf, off + 3, (ushort)ep.Port);
            // flow info 4 字节留 0
            off += 5;
            buf[off] = 0; buf[off + 1] = 0; buf[off + 2] = 0; buf[off + 3] = 0;
            off += 4;
            byte[] v6 = ip.GetAddressBytes();
            Buffer.BlockCopy(v6, 0, buf, off, 16);
            off += 16;
            buf[off] = 0; buf[off + 1] = 0; buf[off + 2] = 0; buf[off + 3] = 0;
            return 5 + 4 + 16 + 4;
        }

        /// <summary>地址编码后的长度</summary>
        public static int AddressLength(byte family)
        {
            return family == 4 ? 7 : 29;
        }

        public static IPEndPoint ReadAddress(byte[] buf, int off, out int consumed)
        {
            byte family = buf[off];
            if (family == 4)
            {
                byte a = (byte)~buf[off + 1];
                byte b = (byte)~buf[off + 2];
                byte c = (byte)~buf[off + 3];
                byte d = (byte)~buf[off + 4];
                int port = ReadU16BE(buf, off + 5);
                consumed = 7;
                return new IPEndPoint(new IPAddress(new[] { a, b, c, d }), port);
            }

            int p6 = ReadU16BE(buf, off + 3);
            byte[] v6 = new byte[16];
            Buffer.BlockCopy(buf, off + 9, v6, 0, 16);
            consumed = 29;
            return new IPEndPoint(new IPAddress(v6), p6);
        }

        public static string Hex(byte[] d, int off, int len)
        {
            var sb = new StringBuilder(len * 3);
            for (int i = 0; i < len; i++)
            {
                if (i > 0)
                {
                    sb.Append(' ');
                }
                sb.Append(d[off + i].ToString("x2"));
            }
            return sb.ToString();
        }
    }

    /// <summary>RakNet 的包 id</summary>
    public static class RakNetIds
    {
        public const byte ConnectedPing = 0x00;
        public const byte UnconnectedPing = 0x01;
        public const byte UnconnectedPingOpenConnections = 0x02;
        public const byte ConnectedPong = 0x03;
        public const byte OpenConnectionRequest1 = 0x05;
        public const byte OpenConnectionReply1 = 0x06;
        public const byte OpenConnectionRequest2 = 0x07;
        public const byte OpenConnectionReply2 = 0x08;
        public const byte ConnectionRequest = 0x09;
        public const byte ConnectionRequestAccepted = 0x10;
        public const byte NewIncomingConnection = 0x13;
        public const byte DisconnectionNotification = 0x15;
        public const byte IncompatibleProtocolVersion = 0x19;
        public const byte UnconnectedPong = 0x1C;
        public const byte IncompatibleProtocol = 0x19;

        /// <summary>已连接数据报的标志位：ACK / NACK / 普通数据</summary>
        public const byte DatagramValid = 0x80;
        public const byte DatagramAck = 0x40;
        public const byte DatagramNack = 0x20;
    }
}
