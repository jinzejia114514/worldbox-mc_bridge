using System;
using System.Net;
using System.Text;

namespace WbMcBridge.Be.RakNet
{
    /// <summary>
    /// RakNet 的离线握手包。这一层不带序号、不带可靠性，每个包都是独立的一次 UDP 往返。
    ///
    /// 顺序：ping(0x01) → pong(0x1c)、OCR1(0x05) → Reply1(0x06)、OCR2(0x07) → Reply2(0x08)、
    /// 然后客户端在已经协商好的 MTU 上发 ConnectionRequest(0x09) → 我们回 Accepted(0x10)，
    /// 客户端再发 NewIncomingConnection(0x13)，从此开始走带序号的已连接数据报。
    ///
    /// 所有整数都是**大端**，和 Bedrock 游戏包正好相反。
    /// 字段顺序出处：<see href="https://minecraft.wiki/w/RakNet"/>（逐表对照，不是凭印象）。
    /// </summary>
    public static class RakNetOffline
    {
        /// <summary>
        /// ConnectionRequestAccepted 里内部地址的个数。wiki 写的是"各实现不一，常见 10 或 20"，
        /// 我们跟 go-raknet / RakLib 取 10。
        /// </summary>
        private const int SystemAddressCount = 10;

        // ------------------------------------------------------------------
        // ping / pong
        // ------------------------------------------------------------------

        /// <summary>
        /// <c>0x01</c> / <c>0x02</c> 未连接 ping：
        /// <c>[id][time i64 BE][magic 16][clientGuid i64 BE]</c>
        /// </summary>
        public static bool TryParsePing(byte[] d, int len, out long time, out long clientGuid)
        {
            time = 0;
            clientGuid = 0;
            if (len < 1 + 8 + 16 + 8)
            {
                return false;
            }
            if (!RakNetWire.MagicAt(d, 9))
            {
                return false;
            }
            time = RakNetWire.ReadI64BE(d, 1);
            clientGuid = RakNetWire.ReadI64BE(d, 25);
            return true;
        }

        /// <summary>
        /// <c>0x1c</c> 未连接 pong：
        /// <c>[id][time i64 BE][serverGuid i64 BE][magic 16][motdLen u16 BE][motd]</c>。
        /// motd 原样回给客户端的是 ping 里的 time，客户端靠它算延迟。
        /// </summary>
        public static byte[] BuildPong(long time, long serverGuid, string motd)
        {
            byte[] body = Encoding.UTF8.GetBytes(motd ?? "");
            int len = 1 + 8 + 8 + 16 + 2 + body.Length;
            byte[] d = new byte[len];
            d[0] = RakNetIds.UnconnectedPong;
            RakNetWire.WriteI64BE(d, 1, time);
            RakNetWire.WriteI64BE(d, 9, serverGuid);
            Buffer.BlockCopy(RakNetWire.Magic, 0, d, 17, 16);
            RakNetWire.WriteU16BE(d, 33, (ushort)body.Length);
            Buffer.BlockCopy(body, 0, d, 35, body.Length);
            return d;
        }

        /// <summary>
        /// ping 的应答字符串，字段顺序被客户端写死：
        /// <c>MCPE;MOTD;协议号;版本名;在线人数;人数上限;服务器GUID;副标题;游戏模式;模式数字;端口4;端口6</c>
        /// </summary>
        public static string BuildMotd(int protocol, string versionName, int players, int maxPlayers,
            long serverGuid, string subMotd, int port, int port6)
        {
            return "MCPE;"
                + Sanitize(subMotd) + ";"
                + protocol + ";"
                + versionName + ";"
                + players + ";"
                + maxPlayers + ";"
                + serverGuid + ";"
                + Sanitize(subMotd) + ";"
                + "Survival;"
                + "1;"
                + port + ";"
                + port6;
        }

        private static string Sanitize(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return "WorldBox";
            }
            // 分号是字段分隔符，出现就把它换掉，否则客户端会把字段错位
            return s.Replace(';', ',');
        }

        // ------------------------------------------------------------------
        // MTU 协商
        // ------------------------------------------------------------------

        /// <summary>
        /// <c>0x05</c> OCR1：<c>[id][magic 16][protocol u8][补零到 MTU]</c>。
        /// MTU 是从**整包长度**反推出来的，不是字段 —— 客户端把包填到它想用的 MTU。
        /// </summary>
        public static bool TryParseOcr1(byte[] d, int len, out byte protocol, out int mtu)
        {
            protocol = 0;
            mtu = 0;
            if (len < 1 + 16 + 1)
            {
                return false;
            }
            if (!RakNetWire.MagicAt(d, 1))
            {
                return false;
            }
            protocol = d[17];
            mtu = Math.Min(len, RakNetWire.MaxMtu);
            return true;
        }

        /// <summary><c>0x06</c> Reply1：<c>[id][magic 16][serverGuid i64 BE][security u8][mtu u16 BE]</c></summary>
        public static byte[] BuildReply1(long serverGuid, int mtu)
        {
            byte[] d = new byte[1 + 16 + 8 + 1 + 2];
            d[0] = RakNetIds.OpenConnectionReply1;
            Buffer.BlockCopy(RakNetWire.Magic, 0, d, 1, 16);
            RakNetWire.WriteI64BE(d, 17, serverGuid);
            d[25] = 0;                                  // 不启用 RakNet 自带的加密
            RakNetWire.WriteU16BE(d, 26, (ushort)mtu);
            return d;
        }

        /// <summary>
        /// <c>0x07</c> OCR2：<c>[id][magic 16][serverAddress][mtu u16 BE][clientGuid i64 BE]</c>。
        /// 这里的 mtu 是**字段**，和 OCR1 的"靠长度反推"不一样。
        /// </summary>
        public static bool TryParseOcr2(byte[] d, int len, out int mtu, out long clientGuid)
        {
            mtu = 0;
            clientGuid = 0;
            if (len < 1 + 16 + 7 + 2 + 8)
            {
                return false;
            }
            if (!RakNetWire.MagicAt(d, 1))
            {
                return false;
            }
            int addrLen = RakNetWire.AddressLength(d[17]);
            int off = 17 + addrLen;
            if (off + 10 > len)
            {
                return false;
            }
            mtu = RakNetWire.ReadU16BE(d, off);
            clientGuid = RakNetWire.ReadI64BE(d, off + 2);
            return true;
        }

        /// <summary>
        /// <c>0x08</c> Reply2：<c>[id][magic 16][serverGuid i64 BE][clientAddress][mtu u16 BE][encryption u8]</c>
        /// </summary>
        public static byte[] BuildReply2(long serverGuid, IPEndPoint client, int mtu)
        {
            int addrLen = client.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 7 : 29;
            byte[] d = new byte[1 + 16 + 8 + addrLen + 2 + 1];
            d[0] = RakNetIds.OpenConnectionReply2;
            Buffer.BlockCopy(RakNetWire.Magic, 0, d, 1, 16);
            RakNetWire.WriteI64BE(d, 17, serverGuid);
            RakNetWire.WriteAddress(d, 25, client);
            int off = 25 + addrLen;
            RakNetWire.WriteU16BE(d, off, (ushort)mtu);
            d[off + 2] = 0;                             // 不做 RakNet 层加密
            return d;
        }

        /// <summary><c>0x19</c> 协议版本不匹配：<c>[id][protocol u8][magic 16][serverGuid i64 BE]</c></summary>
        public static byte[] BuildIncompatible(byte protocol, long serverGuid)
        {
            byte[] d = new byte[1 + 1 + 16 + 8];
            d[0] = RakNetIds.IncompatibleProtocolVersion;
            d[1] = protocol;
            Buffer.BlockCopy(RakNetWire.Magic, 0, d, 2, 16);
            RakNetWire.WriteI64BE(d, 18, serverGuid);
            return d;
        }

        // ------------------------------------------------------------------
        // 连接建立
        // ------------------------------------------------------------------

        /// <summary>
        /// <c>0x09</c> ConnectionRequest：<c>[id][clientGuid i64 BE][time i64 BE][security u8]</c>。
        /// 从这一步开始包体不再带魔数。
        /// </summary>
        public static bool TryParseConnectionRequest(byte[] d, int len, out long clientGuid, out long time)
        {
            clientGuid = 0;
            time = 0;
            if (len < 1 + 8 + 8 + 1)
            {
                return false;
            }
            clientGuid = RakNetWire.ReadI64BE(d, 1);
            time = RakNetWire.ReadI64BE(d, 9);
            return true;
        }

        /// <summary>
        /// <c>0x10</c> ConnectionRequestAccepted：
        /// <c>[id][clientAddress][systemIndex u16 BE][10 个地址][requestTime i64 BE][time i64 BE]</c>。
        /// 那 10 个"系统地址"在单人/直连场景没有任何意义，但字段必须占位，否则客户端解析会错位。
        /// </summary>
        public static byte[] BuildConnectionRequestAccepted(IPEndPoint client, long requestTime, long now)
        {
            int addrLen = client.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 7 : 29;
            byte[] d = new byte[1 + addrLen + 2 + addrLen * SystemAddressCount + 8 + 8];
            int off = 0;
            d[off++] = RakNetIds.ConnectionRequestAccepted;
            off += RakNetWire.WriteAddress(d, off, client);
            RakNetWire.WriteU16BE(d, off, 0);           // system index
            off += 2;
            for (int i = 0; i < SystemAddressCount; i++)
            {
                off += RakNetWire.WriteAddress(d, off, client);
            }
            RakNetWire.WriteI64BE(d, off, requestTime);
            off += 8;
            RakNetWire.WriteI64BE(d, off, now);
            return d;
        }

        /// <summary>
        /// <c>0x13</c> NewIncomingConnection（客户端发来，确认连接建立）：
        /// <c>[id][serverAddress][内部地址数组][ping time i64 BE][pong time i64 BE]</c>
        ///
        /// 内部地址数组的个数"各实现不一，常见 10 或 20"（见 wiki），**没有定死了能对齐的字段**，
        /// 而这两个时间戳我们也不用。所以这里只做最低限度校验，不假装能算出准确的消费长度。
        /// </summary>
        public static bool TryParseNewIncomingConnection(byte[] d, int len, out int consumed)
        {
            consumed = len;
            if (len < 1 + 7 + 16)
            {
                return false;
            }
            int addrLen = RakNetWire.AddressLength(d[1]);
            return len >= 1 + addrLen + 16;
        }

        /// <summary><c>0x15</c> 断线通知（离线阶段也能收到）</summary>
        public static bool IsDisconnect(byte[] d, int len)
        {
            return len >= 1 && d[0] == RakNetIds.DisconnectionNotification;
        }

        /// <summary>
        /// 判断一个数据报是不是离线包。已连接数据报的最高位是 1（0x80 起），离线包都低于 0x80。
        /// </summary>
        public static bool IsOffline(byte[] d, int len)
        {
            return len > 0 && (d[0] & RakNetIds.DatagramValid) == 0;
        }
    }
}
