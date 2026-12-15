using System;
using System.Collections.Generic;
using System.IO;
using WbMcBridge.Be.RakNet;

namespace WbMcBridge.Be
{
    /// <summary>
    /// 基岩版服务端的外壳：一个 RakNet 监听器 + 每条连接一个会话。
    ///
    /// 和 Java 那套 <c>McServer</c> **完全独立**：独立端口、独立线程、独立状态机，
    /// 两边只在"读 <c>WbFrame</c> 世界快照"这一点上共用数据源。
    ///
    /// 当前进度（阶段 1）：只听 RakNet、只做离线握手。
    /// 客户端能发现服务器、能完成三次握手，然后会发 RequestNetworkSettings / Login，
    /// 这两个包现在只记日志不回话 —— 阶段 2 才处理。
    /// </summary>
    public static class BeServer
    {
        /// <summary>基岩版默认端口</summary>
        public const int DefaultPort = 19132;

        /// <summary>
        /// 对外宣告的协议号。客户端拿它决定服务器列表里那一条能不能点 —— 对不上就显示"版本不兼容"，
        /// ping 通了也白搭，所以这个数不匹配时整个发现流程都验证不了。
        ///
        /// 现在填 844 = 1.21.111 ~ 1.21.114（开发机上装的客户端是 1.21.113.01）。
        /// 登录阶段做完之后应该改成按客户端上报的协议回话。
        /// </summary>
        public static int AdvertisedProtocol = 844;

        private static RakNetListener _listener;
        private static byte[] _itemRegistry844;
        /// <summary>WorldBox 化身连接 id 分配器（负数，和 Java 侧的 SelfId 错开）</summary>
        private static int _nextPlayerActorId = -1;

        public static bool Running
        {
            get { return _listener != null && _listener.Running; }
        }

        public static int Port
        {
            get { return _listener != null ? _listener.Port : 0; }
        }

        public static int SessionCount
        {
            get { return _listener != null ? _listener.SessionCount : 0; }
        }

        public static RakNetListener Listener
        {
            get { return _listener; }
        }

        /// <summary>
        /// 一行状态，写进 <c>[perf]</c> 日志。
        /// <c>in</c> 是收到的 UDP 数据报总数，<c>ping</c> 是未连接 ping 的次数 ——
        /// 客户端能不能发现服务器只看 ping；客户端连不上时先看这两个数是不是 0。
        /// </summary>
        public static string Describe()
        {
            RakNetListener l = _listener;
            if (l == null)
            {
                return "off";
            }
            return "in=" + l.DatagramsIn
                + " ping=" + l.Pings
                + " out=" + l.DatagramsOut
                + " sess=" + l.SessionCount;
        }

        /// <summary>
        /// 启动。默认监听到协议表里最高的正式版；客户端协议号不匹配时会走 RakNet 的 0x19 拒绝，
        /// 而不是静默超时 —— 至少日志里能看出"版本不对"。
        /// </summary>
        public static bool Start(int port, string bindAddress)
        {
            if (Running)
            {
                return true;
            }
            if (AdvertisedProtocol == 844)
            {
                try
                {
                    string path = Path.Combine(WbMcBridge.Main.ModFolder, "Resources", "bedrock", "item_registry_844.bin");
                    byte[] registry = File.ReadAllBytes(path);
                    var r = new BeReader(registry);
                    if (r.VarUInt() != BePackets.ItemRegistry || r.VarUInt() != 1888 || !r.Ok || registry.Length != 91852)
                    {
                        throw new InvalidDataException("unexpected ItemRegistry 844 header or length");
                    }
                    BeTerrainMap.Load(WbMcBridge.Main.ModFolder);
                    _itemRegistry844 = registry;
                    BeLog.Info("[be] ItemRegistry 844 loaded: 1888 entries, " + registry.Length + " bytes");
                }
                catch (Exception e)
                {
                    BeLog.Info("[be] ItemRegistry 844 load failed: " + e.Message);
                    return false;
                }
            }
            var l = new RakNetListener();
            l.Protocol = AdvertisedProtocol;
            l.VersionName = BeVersions.NameOf(AdvertisedProtocol);
            l.Motd = "WorldBox";
            l.SubMotd = "WorldBox MC Bridge (Bedrock)";
            l.MaxPlayers = 20;
            l.OnJoin = OnJoin;
            l.OnLeave = OnLeave;
            l.OnMessage = OnMessage;
            l.Tick = PumpPush;      // 区块推送节流挂在监听线程上

            if (!l.Start(port, bindAddress))
            {
                return false;
            }
            _listener = l;
            // 开局前把关键包体的真实长度打出来：以前靠"日志里的 body=..B"反推源码版本，
            // 被旧 DLL 骗过一次，这里直接把运行中的长度写出来。
            BeLog.Info("[be] 包体长度 rpi=" + BePackets.ResourcePacksInfoPacket().Length
                + " stack=" + BePackets.ResourcePackStackPacket(AdvertisedProtocol).Length
                + " actors=" + BePackets.AvailableActorIdentifiersPacket().Length
                + " biome=" + BePackets.BiomeDefinitionListPacket().Length);
            return true;
        }

        public static void Stop()
        {
            RakNetListener l = _listener;
            _listener = null;
            if (l != null)
            {
                l.Stop();
                BeLog.Info("[be] stopped");
            }
        }

        private static void OnJoin(RakNetSession s)
        {
            BeLog.Info("[be] join " + s.Remote + " mtu=" + s.Mtu);
        }

        private static void OnLeave(RakNetSession s)
        {
            _pushes.Remove(s);
            if (s.PlayerActorId != 0)
            {
                // 主线程会把化身单位销毁；这里只摘条目。
                WbMcBridge.McPlayerActor.Remove(s.PlayerActorId);
                s.PlayerActorId = 0;
            }
            BeLog.Info("[be] leave " + s.Remote + (s.Connected ? "" : " (未完成握手)"));
        }

        /// <summary>
        /// 解析登录包：协议号（大端 i32）→ 令牌缓冲区（varint 长度）→ 链 / 客户端令牌（各自 li32 长度 + UTF-8）。
        /// 只取显示名和 XUID 用于日志与化身名，不做签名校验。
        /// </summary>
        private static void TryReadLogin(RakNetSession s, BeReader body)
        {
            try
            {
                if (body.Remaining < 4)
                {
                    BeLog.Info("[be] Login from " + s.Remote + " (truncated)");
                    return;
                }
                int protocolVersion = (body.U8() << 24) | (body.U8() << 16) | (body.U8() << 8) | body.U8();
                uint tokenLen = body.VarUInt();
                if (!body.Ok || tokenLen == 0 || tokenLen > (uint)body.Remaining || tokenLen > 1 << 20)
                {
                    BeLog.Info("[be] Login from " + s.Remote + " (bad token length)");
                    return;
                }
                var tokens = new BeReader(body.Raw((int)tokenLen));
                string authJwt = ReadLittleString(tokens);
                string clientJwt = ReadLittleString(tokens);

                string name = null;
                string xuid = null;
                ExtractIdentity(authJwt, clientJwt, out name, out xuid);
                name = SanitizeName(name);
                s.PlayerName = name;
                s.PlayerXuid = xuid ?? "";
                BeLog.Info("[be] Login protocol=" + protocolVersion + " name=" + s.PlayerName
                    + " xuid=" + (s.PlayerXuid.Length > 0 ? s.PlayerXuid : "?") + " from " + s.Remote);
            }
            catch (Exception e)
            {
                BeLog.Info("[be] Login parse failed: " + e.Message);
            }
        }

        /// <summary>显示名会直接写进 WorldBox 单位名：只留 24 个可打印字符，空名回退。</summary>
        private static string SanitizeName(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return "Bedrock";
            }
            var sb = new System.Text.StringBuilder(24);
            for (int i = 0; i < raw.Length && sb.Length < 24; i++)
            {
                char c = raw[i];
                if (c >= 0x20 && c != 0x7F)
                {
                    sb.Append(c);
                }
            }
            return sb.Length == 0 ? "Bedrock" : sb.ToString();
        }

        private static string ReadLittleString(BeReader r)
        {
            if (r.Remaining < 4)
            {
                return null;
            }
            uint len = r.U32();
            if (len == 0 || len > (uint)r.Remaining || len > 1 << 20)
            {
                return null;
            }
            return System.Text.Encoding.UTF8.GetString(r.Raw((int)len));
        }

        private static void ExtractIdentity(string authJwt, string clientJwt, out string name, out string xuid)
        {
            name = null;
            xuid = null;
            try
            {
                // 旧格式是 {"chain":[...]}；新格式把链包在 Certificate 字符串里
                var auth = Newtonsoft.Json.Linq.JObject.Parse(authJwt);
                var chain = auth["chain"] as Newtonsoft.Json.Linq.JArray;
                if (chain == null && auth["Certificate"] is Newtonsoft.Json.Linq.JValue cert && cert.Type == Newtonsoft.Json.Linq.JTokenType.String)
                {
                    auth = Newtonsoft.Json.Linq.JObject.Parse((string)cert);
                    chain = auth["chain"] as Newtonsoft.Json.Linq.JArray;
                }

                // 客户端令牌的 extraData 里有 displayName / XUID；链令牌里也有一份
                var clientPayload = Newtonsoft.Json.Linq.JObject.Parse(JwtPayload(clientJwt));
                ReadExtraData(clientPayload, ref name, ref xuid);
                if (chain != null)
                {
                    for (int i = 0; i < chain.Count && (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(xuid)); i++)
                    {
                        try
                        {
                            var payload = Newtonsoft.Json.Linq.JObject.Parse(JwtPayload((string)chain[i]));
                            ReadExtraData(payload, ref name, ref xuid);
                        }
                        catch (Exception e)
                        {
                            BeLog.Info("[be] login chain token skipped: " + e.Message);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                // 令牌不是标准 JWT 就保持默认名
                BeLog.Info("[be] login token parse failed: " + e.Message);
            }
        }

        private static void ReadExtraData(Newtonsoft.Json.Linq.JObject payload, ref string name, ref string xuid)
        {
            var extra = payload["extraData"] as Newtonsoft.Json.Linq.JObject
                ?? payload["ExtraData"] as Newtonsoft.Json.Linq.JObject;
            if (extra == null)
            {
                return;
            }
            if (string.IsNullOrEmpty(name))
            {
                name = (string)extra["displayName"] ?? (string)extra["DisplayName"];
            }
            if (string.IsNullOrEmpty(xuid))
            {
                xuid = (string)extra["XUID"] ?? (string)extra["xuid"] ?? (string)extra["Xuid"];
            }
        }

        private static string JwtPayload(string jwt)
        {
            if (string.IsNullOrEmpty(jwt))
            {
                return "{}";
            }
            string[] parts = jwt.Split('.');
            if (parts.Length < 2)
            {
                return "{}";
            }
            string p = parts[1].Replace('-', '+').Replace('_', '/');
            switch (p.Length % 4)
            {
                case 2: p += "=="; break;
                case 3: p += "="; break;
                case 1: return "{}";
            }
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(p));
        }

        /// <summary>
        /// 应用层批次到了：拆包 → 按包 id 分派。
        /// 登录顺序照 wiki 的 Login Sequence，字段布局照 Cloudburst 的 v844 链。
        /// </summary>
        private static void OnMessage(RakNetSession s, byte[] message)
        {
            string error;
            var packets = BeBatch.Decode(message, true, s.PrefixedCompression, out error);
            if (packets == null)
            {
                BeLog.Info("[be] bad batch from " + s.Remote + ": " + error);
                return;
            }
            for (int i = 0; i < packets.Count; i++)
            {
                var r = new BeReader(packets[i]);
                uint header = r.VarUInt();
                if (!r.Ok)
                {
                    BeLog.Info("[be] bad packet header from " + s.Remote);
                    continue;
                }
                int id = BeBatch.UnpackId(header);
                try
                {
                    Dispatch(s, id, packets[i], r);
                }
                catch (Exception e)
                {
                    BeLog.Info("[be] dispatch 0x" + id.ToString("x2") + " failed: " + e.Message);
                }
            }
        }

        private static void Dispatch(RakNetSession s, int id, byte[] packet, BeReader body)
        {
            switch (id)
            {
                case BePackets.RequestNetworkSettings:
                    {
                        // int32 BE 协议号
                        int protocol = (body.U8() << 24) | (body.U8() << 16) | (body.U8() << 8) | body.U8();
                        s.Protocol = protocol;
                        // 649（1.20.60）起，谈完网络设置之后批次才带算法字节；844 在这之后
                        SendPlain(s, BePackets.NetworkSettingsPacket(1));
                        // 0x8F 自己是裸批次；发完之后才启用"前缀 + 压缩"
                        s.PrefixedCompression = protocol >= 649;
                        break;
                    }

                case BePackets.Login:
                    {
                        TryReadLogin(s, body);
                        Send(s, BePackets.PlayStatusPacket(BePackets.StatusLoginSuccess));
                        Send(s, BePackets.ResourcePacksInfoPacket());
                        break;
                    }

                case BePackets.ResourcePackClientResponse:
                    {
                        byte status = body.U8();
                        BeLog.Info("[be] resource pack response=" + status + " from " + s.Remote);
                        // NONE=0 REFUSED=1 SEND_PACKS=2 HAVE_ALL_PACKS=3 COMPLETED=4
                        if (status == 3)
                        {
                            // 客户端说"包都拿到了" → 回 Stack
                            Send(s, BePackets.ResourcePackStackPacket(s.Protocol > 0 ? s.Protocol : BeServer.AdvertisedProtocol));
                        }
                        else if (status == 4)
                        {
                            // Stack 应用完 → 开局
                            if (!s.StartGameSent)
                            {
                                SendStartGame(s);
                                s.StartGameSent = true;
                            }
                        }
                        break;
                    }

                case BePackets.ClientCacheStatus:
                    {
                        // 0x81 = ClientCacheStatusPacket（recipient SERVER，Cloudburst
                        // codec_Bedrock_v361 里注册在 129）。客户端在说自己支不支持区块缓存。
                        // 我们不做 blob 缓存，全量推区块，所以只记一笔。
                        bool supported = body.Remaining > 0 && body.Bool();
                        BeLog.Info("[be] client cache status support=" + supported + " from " + s.Remote);
                        break;
                    }

                case BePackets.RequestChunkRadius:
                    {
                        // 客户端请求的视距。请求值不可信也不要紧，授予值一定夹在
                        // [MinGrantedRadius, MaxGrantedRadius] 里，和我们实际推的区块数对齐。
                        int want = body.ZigZag32();
                        if (!body.Ok || want < 1 || !s.StartGameSent)
                        {
                            break;
                        }
                        int granted = want < MaxGrantedRadius ? want : MaxGrantedRadius;
                        if (granted < MinGrantedRadius)
                        {
                            granted = MinGrantedRadius;
                        }
                        BeLog.Info("[be] chunk radius request " + want + " → 授予 " + granted);
                        Send(s, BePackets.ChunkRadiusUpdatedPacket(granted));
                        StartChunkPush(s, granted);
                        break;
                    }

                case BePackets.PlayerAuthInput:
                    {
                        // v844 固定头（minecraft-data 1.21.111 的 protocol.json + protodef 源码）：
                        //   pitch f32, yaw f32, position vec3f, move_vector vec2f, head_yaw f32,
                        //   input_data = bitflags over **varint128（LEB128 变长整数）**,
                        //   input_mode varint, play_mode varint, interaction_model zigzag32,
                        //   interact_rotation vec2f, tick varint64, delta vec3f, …
                        //
                        // 位编号就是 flag 在数组里的下标：start_flying = 42、stop_flying = 43。
                        // 以前按"9 字节定长"读，读到的是 LEB128 的分组字节，等于全是垃圾，
                        // 后面所有字段也跟着错位——这就是"永远收不到起降位"的原因。
                        float pitch = body.F32();
                        float yaw = body.F32();
                        float x = body.F32();
                        float y = body.F32();
                        float z = body.F32();
                        bool headerOk = body.Ok;
                        if (headerOk && body.Remaining >= 12)
                        {
                            body.F32();     // moveVector.x
                            body.F32();     // moveVector.y
                            body.F32();     // headYaw
                        }
                        else
                        {
                            headerOk = false;
                        }
                        ulong input = 0UL;
                        if (headerOk)
                        {
                            input = body.VarULong();    // LEB128，bits 0..63 够用
                            headerOk = body.Ok;
                        }
                        if (headerOk && s.StartGameSent)
                        {
                            bool startBit = (input & (1UL << 42)) != 0;
                            bool stopBit = (input & (1UL << 43)) != 0;
                            int bits = (startBit ? 1 : 0) | (stopBit ? 2 : 0);
                            // 客户端发的是一次性脉冲：只有触发那一包置位，下一包就清掉，
                            // 所以只能按 0→1 的边沿判（要求"连续 N 包"永远等不到）。
                            bool startEdge = startBit && (s.LastInputFlags & 1) == 0;
                            bool stopEdge = stopBit && (s.LastInputFlags & 2) == 0;
                            s.LastInputFlags = bits;
                            if (!BePackets.AllowFlight)
                            {
                                // 飞行被禁用：客户端要是自己切进去了，立刻用能力表按回去。
                                if (s.Flying)
                                {
                                    s.Flying = false;
                                    SendAbilities(s, false);
                                }
                            }
                            else if (s.Flying && stopEdge)
                            {
                                s.Flying = false;
                                SendAbilities(s, false);
                                BeLog.Info("[be] flight OFF at y=" + s.PlayerY.ToString("0.00"));
                            }
                            else if (!s.Flying && startEdge)
                            {
                                s.Flying = true;
                                SendAbilities(s, true);
                                BeLog.Info("[be] flight ON at y=" + s.PlayerY.ToString("0.00"));
                            }
                        }
                        if (headerOk) UpdatePlayerView(s, x, y, z, pitch, yaw);
                        break;
                    }

                case BePackets.MovePlayer:
                    {
                        ulong runtime = body.VarULong();
                        float x = body.F32();
                        float y = body.F32();
                        float z = body.F32();
                        float pitch = body.F32();
                        float yaw = body.F32();
                        if (body.Ok && runtime == 1) UpdatePlayerView(s, x, y, z, pitch, yaw);
                        break;
                    }

                case BePackets.ServerboundLoadingScreen:
                    {
                        int phase = body.ZigZag32();
                        bool hasScreenId = body.Bool();
                        uint screenId = hasScreenId ? body.U32() : 0;
                        if (body.Ok && body.Remaining == 0)
                        {
                            BeLog.Info("[be] loading screen phase=" + phase
                                + (hasScreenId ? " id=" + screenId : "") + " from " + s.Remote);
                        }
                        break;
                    }

                // gophertunnel v1.50.0 (844): type, severity, packet ID, context string.
                case BePackets.PacketViolationWarning:
                    {
                        int type = body.ZigZag32();
                        int severity = body.ZigZag32();
                        int rejectedId = body.ZigZag32();
                        uint contextLength = body.VarUInt();
                        if (body.Ok && contextLength == (uint)body.Remaining)
                        {
                            string context = System.Text.Encoding.UTF8.GetString(body.Raw((int)Math.Min(contextLength, 256u)));
                            BeLog.Info("[be] client packet violation: type=" + type + " severity=" + severity
                                + " packet=0x" + rejectedId.ToString("x") + " context="
                                + context.Replace('\r', ' ').Replace('\n', ' ') + " from " + s.Remote);
                        }
                        else
                        {
                            BeLog.Info("[be] malformed client packet violation report from " + s.Remote);
                        }
                        break;
                    }

                case BePackets.RequestAbility:
                    {
                        // 客户端请求改某项能力。字段（1.21.111 protocol.json 的 packet_request_ability）：
                        //   ability zigzag32（9 = flying）、value_type u8（1 = bool、2 = float）、
                        //   bool_value、float_val。
                        // 双击切换飞行有两种上报方式：PlayerAuthInput 的 start/stop_flying 位，
                        // 或者这个包。两条都收着，哪条客户端用都能跟上。
                        int ability = body.ZigZag32();
                        uint valueType = body.U8();
                        bool boolValue = body.Bool();
                        if (body.Remaining >= 4)
                        {
                            body.F32();     // float_val，bool 请求时无意义
                        }
                        if (body.Ok && s.StartGameSent && BePackets.AllowFlight
                            && ability == 9 && valueType == 1 && boolValue != s.Flying)
                        {
                            s.Flying = boolValue;
                            SendAbilities(s, s.Flying);
                            BeLog.Info("[be] flight " + (boolValue ? "ON" : "OFF")
                                + " (request_ability) y=" + s.PlayerY.ToString("0.00"));
                        }
                        break;
                    }

                case BePackets.SetLocalPlayerAsInitialized:
                    {
                        ulong runtimeId = body.VarULong();
                        if (body.Ok && body.Remaining == 0 && runtimeId == 1 && s.PlayerSpawnSent && !s.PlayerInitialized)
                        {
                            s.PlayerInitialized = true;
                            BeLog.Info("[be] local player initialized, " + s.Remote);
                        }
                        else if (!s.PlayerInitialized)
                        {
                            BeLog.Info("[be] 0x71 not accepted: runtimeId=" + runtimeId + " decoded=" + body.Ok
                                + " remaining=" + body.Remaining + " spawnSent=" + s.PlayerSpawnSent + " from " + s.Remote);
                        }
                        break;
                    }

                default:
                    if (id != BePackets.ResourcePackClientResponse)
                    {
                        BeLog.Info("[be] unhandled 0x" + id.ToString("x2") + " len=" + packet.Length + " from " + s.Remote);
                    }
                    break;
            }
        }

        /// <summary>
        /// 授予的视距下限/上限。上限就是我们推的区块半径。
        ///
        /// **这里必须和实际推的窗口一致。** 之前上限被夹在 4，但窗口仍按 4+1 圈推，
        /// 结果客户端渲染距离只有 4 个区块（64 方块），我们多推的那一圈以及更远的区块
        /// 在客户端是"加载了但不在渲染距离内"：能碰撞、看不见 —— 就是"周围都看不见"的来源。
        /// 基岩版一格 WorldBox = 4 方块，8 个区块 = 128 方块已经能看很远，再大只是拖慢首屏。
        /// </summary>
        public const int MinGrantedRadius = 2;
        public const int MaxGrantedRadius = 8;

        private static void SendStartGame(RakNetSession s)
        {
            try
            {
                s.Terrain = new BeWorld.Terrain(WbMcBridge.Main.LatestFrame);
            }
            catch (Exception e)
            {
                // 世界还没采到第一帧时不要发半成品开局包：StartGame 一发，
                // 客户端就会按我们给的高度建 Level，之后改不回来。
                BeLog.Info("[be] 地形快照不可用，本次开局放弃: " + e.Message);
                return;
            }
            s.Terrain.FindSpawn(out int spawnX, out int spawnY, out int spawnZ);
            s.PlayerX = spawnX + 0.5f;
            s.PlayerY = spawnY + BeWorld.EyeHeight;
            s.PlayerZ = spawnZ + 0.5f;
            // WorldBox 化身用负数连接 id，避开 Java 侧的正数 SelfId。
            if (s.PlayerActorId == 0)
            {
                s.PlayerActorId = _nextPlayerActorId--;
            }

            Send(s, BePackets.StartGamePacket(
                1L, 1L, s.PlayerX, s.PlayerY, s.PlayerZ,
                s.Protocol > 0 ? s.Protocol : BeServer.AdvertisedProtocol,
                "WorldBox", spawnX, spawnY, spawnZ));
            // 能力表要在开局包之后立刻发：创造模式没有它，客户端拿不到 may_fly 和纵向飞行速度，
            // 前后左右能走、上下完全不动。
            // 但**先发玩家实体元数据**：flags 里没有 affected_by_gravity 的话客户端根本没有重力，
            // 人停在空中一直悬浮/上飘，能力表再怎么改都没用。
            Send(s, BePackets.SetDefaultGameTypePacket(1));   // 1 = creative
            Send(s, BePackets.PlayerEntityDataPacket(1UL));
            // Geyser 的 resetAttributes 会单独发 movement speed（0.1），不发的话地面速度偏快。
            Send(s, BePackets.MovementAttributePacket(1UL, 0.1f));
            SendAbilities(s, s.Flying);
            Send(s, BePackets.SetTimePacket(6000L));
            Send(s, BePackets.SetSpawnPositionPacket(spawnX, spawnY, spawnZ));
            Send(s, BePackets.SetDifficultyPacket(1));
            Send(s, BePackets.SetCommandsEnabledPacket(false));
            // 844 里 GameRulesChanged 的二进制格式被重做了（客户端源码里写着
            // "should NOT use legacy read/write anymore"），我们手写的 varuint 计数会被拒，
            // 直接不发。它只是同步游戏规则，缺了不影响进服和铺地形。
            //
            // AvailableActorIdentifiers 现在是真表：根 compound 里带 idlist，
            // 每个元素有 id / is_spawnable / is_summonable / runtime_identifier。
            // 以前发空 compound 会踩客户端的 assert（"Tag missing idlist"）。
            Send(s, BePackets.AvailableActorIdentifiersPacket());
            // 结构已按 Cloudburst v844 逐字段核对：数量 → [字符串下标 + 定义(short LE id)
            // + 5 float + 颜色 + rain + tags? + chunkGen?] → 字符串表
            Send(s, BePackets.BiomeDefinitionListPacket());
            if (s.Protocol == 844 && _itemRegistry844 != null)
            {
                Send(s, _itemRegistry844);
            }
            // CreativeContent（104）暂不发送，创造物品栏保持原样；
            // 这个包的内容和顺序还没有对着客户端核对过。

            // 这里**不**发 ChunkRadiusUpdated，也不推区块。
            //
            // 客户端会自己发 RequestChunkRadius(0x45)，我们在那条分支里才回 0x46 + NCU + 区块。
            // 提前推 0x46 会在客户端 Level 还没建好时去改半径，直接崩在空指针上
            // （它拿半径去取 Level，取到 null 还无条件往下写）。
            BeLog.Info("[be] 开局包发完，等客户端 RequestChunkRadius");
        }

        /// <summary>客户端请求视距之后才开始推区块。</summary>
        private static void StartChunkPush(RakNetSession s, int radius)
        {
            if (s.Terrain == null)
            {
                return;
            }

            s.ChunkRadius = radius;
            s.CenterChunkX = (int)Math.Floor(s.PlayerX / 16);
            s.CenterChunkZ = (int)Math.Floor(s.PlayerZ / 16);
            PublishView(s);
            RebuildQueue(s, RakNetClock.Ms);
            BeLog.Info("[be] view center=" + s.CenterChunkX + "," + s.CenterChunkZ
                + " radius=" + radius + " queued=" + QueueLength(s) + " including lighting neighbours");
        }

        /// <summary>
        /// 重排当前视野窗口的推送队列：没发过的、以及 WorldBox 改过地形导致指纹变化的区块都要发。
        ///
        /// **窗口就是授予半径，不多推一圈。** 那一圈是 Java 那边为了光照传播才需要的；
        /// 基岩这版客户端自己算光照，而它只渲染自己的渲染距离内的区块。
        /// 多推的那一圈会变成"已加载但不在渲染距离内"——能碰撞、看不见、改方块也不显示。
        /// </summary>
        private static void RebuildQueue(RakNetSession s, long now)
        {
            int loadedRadius = s.ChunkRadius;
            s.SentChunks.RemoveWhere(key => Math.Abs((int)(key >> 32) - s.CenterChunkX) > loadedRadius
                || Math.Abs((int)key - s.CenterChunkZ) > loadedRadius);
            if (s.ChunkHashes.Count > 0)
            {
                var stale = new List<long>();
                foreach (KeyValuePair<long, long> kv in s.ChunkHashes)
                {
                    if (Math.Abs((int)(kv.Key >> 32) - s.CenterChunkX) > loadedRadius
                        || Math.Abs((int)kv.Key - s.CenterChunkZ) > loadedRadius)
                    {
                        stale.Add(kv.Key);
                    }
                }
                for (int i = 0; i < stale.Count; i++)
                {
                    s.ChunkHashes.Remove(stale[i]);
                }
            }
            var order = new List<int[]>();
            for (int dz = -loadedRadius; dz <= loadedRadius; dz++)
            {
                for (int dx = -loadedRadius; dx <= loadedRadius; dx++)
                {
                    int x = s.CenterChunkX + dx;
                    int z = s.CenterChunkZ + dz;
                    long key = ChunkKey(x, z);
                    long have = 0;
                    bool sent = s.SentChunks.Contains(key) && s.ChunkHashes.TryGetValue(key, out have);
                    if (!sent || have != s.Terrain.ContentHash(x, z))
                    {
                        order.Add(new int[] { x, z, dx * dx + dz * dz });
                    }
                }
            }
            order.Sort((a, b) => a[2].CompareTo(b[2]));
            _pushes[s] = new ChunkPush { Chunks = order, NextMs = now };
        }

        private static int QueueLength(RakNetSession s)
        {
            ChunkPush p;
            return _pushes.TryGetValue(s, out p) ? p.Chunks.Count : 0;
        }

        /// <summary>
        /// WorldBox 那边地形/地物变了（帧序号变化）时重建快照，并只重发指纹变了的区块。
        /// 节流到 500ms：WorldBox 在编辑时可能每帧都发布新帧，而重建 YGrid 要扫全图。
        /// </summary>
        private static void RefreshTerrain(RakNetSession s)
        {
            long now = RakNetClock.Ms;
            if (now < s.NextTerrainRefreshMs)
            {
                return;
            }
            s.NextTerrainRefreshMs = now + 500L;
            WbFrame frame = WbMcBridge.Main.LatestFrame;
            if (frame == null || s.Terrain == null || frame.seq == s.Terrain.Sequence)
            {
                return;
            }
            BeWorld.Terrain fresh;
            try
            {
                fresh = new BeWorld.Terrain(frame);
            }
            catch (Exception e)
            {
                BeLog.Info("[be] 地形刷新失败: " + e.Message);
                return;
            }
            if (fresh.Width != s.Terrain.Width || fresh.Depth != s.Terrain.Depth)
            {
                s.SentChunks.Clear();
                s.ChunkHashes.Clear();
            }
            BeWorld.Terrain previous = s.Terrain;
            s.Terrain = fresh;
            if (s.ChunkRadius <= 0)
            {
                return;
            }
            // 先尽量用"方块补丁"更新：客户端只重建受影响的子区块，不会整列拆掉重来。
            SendTerrainDelta(s, previous);
            // 剩下没被补丁覆盖的（新块、改动过大）走整列重发。
            RebuildQueue(s, now);
        }

        /// <summary>一次地形刷新里最多推多少条方块更新；超过就让整列重发兜底。</summary>
        private const int MaxBlockUpdatesPerRefresh = 4096;

        /// <summary>
        /// 把 WorldBox 的地形改动以"方块补丁"的形式推下去。
        ///
        /// 之前每次改动都发整列 LevelChunk，客户端会把整列 24 个子区块的网格全部丢掉重建，
        /// 看起来就是一改地形就闪。这里只发变化的方块（UpdateBlock），
        /// 客户端只重建真正变化的子区块，视觉上就没有整列闪一下的现象。
        ///
        /// 区块没发过、改动数量超过预算、地图尺寸变化时都直接跳过，
        /// 把哈希留旧，交给 RebuildQueue 走整列重发——行为和现在一致，不会漏内容。
        /// </summary>
        private static void SendTerrainDelta(RakNetSession s, BeWorld.Terrain previous)
        {
            if (previous == null || s.Terrain == null || s.ChunkRadius <= 0)
            {
                return;
            }
            if (previous.Width != s.Terrain.Width || previous.Depth != s.Terrain.Depth)
            {
                return;
            }
            int loadedRadius = s.ChunkRadius;
            var packets = new List<byte[]>();
            int budget = MaxBlockUpdatesPerRefresh;
            int chunks = 0;
            int total = 0;
            for (int dz = -loadedRadius; dz <= loadedRadius && budget > 0; dz++)
            {
                for (int dx = -loadedRadius; dx <= loadedRadius && budget > 0; dx++)
                {
                    int x = s.CenterChunkX + dx;
                    int z = s.CenterChunkZ + dz;
                    long key = ChunkKey(x, z);
                    long have;
                    if (!s.SentChunks.Contains(key) || !s.ChunkHashes.TryGetValue(key, out have))
                    {
                        continue;       // 没发过，交给整列首发
                    }
                    long want = s.Terrain.ContentHash(x, z);
                    if (have == want)
                    {
                        continue;
                    }
                    // 补丁是"上次快照 → 本次快照"的差分，只有当客户端手里正好是上次快照那一版时才成立。
                    // 队列限速 80/s，两次刷新之间可能有区块还没发出去：这时客户端手里是更旧的一版，
                    // 按上次快照算差异会把中间那段改动整个漏掉（而且哈希会被更新，之后就再也不会重发，
                    // 表现就是"有的方块不更新、残留"）。落在这种情况一律交给整列重发。
                    if (have != previous.ContentHash(x, z))
                    {
                        continue;
                    }
                    packets.Clear();
                    int changed = BeWorld.CollectBlockUpdates(
                        previous.Sections(x, z), s.Terrain.Sections(x, z), x, z, packets, budget);
                    if (changed == 0)
                    {
                        s.ChunkHashes[key] = want;
                        continue;
                    }
                    if (changed > budget)
                    {
                        continue;       // 改动太大，留给整列重发
                    }
                    SendMany(s, packets);
                    budget -= changed;
                    chunks++;
                    total += changed;
                    s.ChunkHashes[key] = want;
                }
            }
            if (total > 0)
            {
                BeLog.Info("[be] terrain delta: " + total + " blocks / " + chunks + " chunks");
            }
        }

        /// <summary>
        /// 多个包合成一个批次发。方块更新一次几百条，逐包压缩光是 deflate 的包头开销就比数据大，
        /// 合成批次后带宽和 CPU 都省，客户端也会在同一帧里应用，不会看到逐格刷出来的过程。
        /// </summary>
        private static void SendMany(RakNetSession s, List<byte[]> packets)
        {
            RakNetListener l = _listener;
            if (l == null || packets.Count == 0)
            {
                return;
            }
            const int perBatch = 64;
            for (int i = 0; i < packets.Count; i += perBatch)
            {
                int n = packets.Count - i;
                if (n > perBatch)
                {
                    n = perBatch;
                }
                var group = new byte[n][];
                for (int k = 0; k < n; k++)
                {
                    group[k] = packets[i + k];
                }
                l.Send(s, BePackets.Batch(s.PrefixedCompression, group));
            }
        }

        private static void UpdatePlayerView(RakNetSession session, float x, float y, float z, float pitch, float yaw)
        {
            if (!session.StartGameSent || session.Terrain == null
                || !Finite(x) || !Finite(y) || !Finite(z) || !Finite(pitch) || !Finite(yaw)
                || Math.Abs(x) > 30000000 || Math.Abs(z) > 30000000 || y < -1024 || y > 4096) return;
            session.PlayerX = x;
            session.PlayerY = y;
            session.PlayerZ = z;
            session.Pitch = pitch;
            session.Yaw = yaw;
            // 同一套坐标换算：一 WorldBox 格 = 4 方块，帧行号就是 MC 的 +z，
            // WorldBox 的 tile y 与它反向，所以 z 要翻回去（和 Java 侧一致）。
            int tileX = (int)Math.Floor(x / BeWorld.Scale);
            int tileZ = session.Terrain.Depth - 1 - (int)Math.Floor(z / BeWorld.Scale);
            if (tileX < 0) tileX = 0;
            if (tileZ < 0) tileZ = 0;
            if (tileX >= session.Terrain.Width) tileX = session.Terrain.Width - 1;
            if (tileZ >= session.Terrain.Depth) tileZ = session.Terrain.Depth - 1;
            if (session.PlayerActorId != 0)
            {
                WbMcBridge.McPlayerActor.Set(session.PlayerActorId, session.PlayerName, tileX, tileZ, true);
            }
            RefreshTerrain(session);
            int cx = (int)Math.Floor(x / 16);
            int cz = (int)Math.Floor(z / 16);
            if (session.ChunkRadius > 0 && (cx != session.CenterChunkX || cz != session.CenterChunkZ))
            {
                StartChunkPush(session, session.ChunkRadius);
            }
        }

        private static bool Finite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static long ChunkKey(int x, int z)
        {
            return ((long)x << 32) | (uint)z;
        }

        private static void PublishView(RakNetSession session)
        {
            // 保留正方形窗口及其光照邻圈的最远角，视距由 ChunkRadiusUpdated 控制。
            int radius = (int)Math.Ceiling(Math.Sqrt(2) * (session.ChunkRadius + 2) * 16);
            Send(session, BePackets.NetworkChunkPublisherUpdatePacket((int)Math.Floor(session.PlayerX),
                (int)Math.Floor(session.PlayerY - BeWorld.EyeHeight), (int)Math.Floor(session.PlayerZ), radius));
        }

        // ---------------------------------------------------------------- 区块推送节流

        /// <summary>
        /// 每连接每秒推送的区块上限。半径 8 的窗口是 17×17 = 289 个区块，
        /// 80/s 下约 3.6 秒铺满首屏；再低就要等十几秒，看起来像"只加载了中心"。
        /// </summary>
        public const int ChunkPacketsPerSecond = 80;

        private sealed class ChunkPush
        {
            public List<int[]> Chunks;
            public int Index;
            public long NextMs;
        }

        private static readonly Dictionary<RakNetSession, ChunkPush> _pushes =
            new Dictionary<RakNetSession, ChunkPush>();

        /// <summary>由 RakNet 监听线程每个循环调用一次，按速率吐区块包。</summary>
        internal static void PumpPush(long now)
        {
            if (_pushes.Count == 0)
            {
                return;
            }
            List<RakNetSession> finished = null;
            foreach (KeyValuePair<RakNetSession, ChunkPush> kv in _pushes)
            {
                ChunkPush p = kv.Value;
                int budget = 2;
                // 一个 50KB 的区块压完还要拆成几十个 RakNet 分片，窗口按"帧数"算就不能卡 64，
                // 否则每个 RTT 只推进一两个区块。
                while (p.Index < p.Chunks.Count && budget > 0 && now >= p.NextMs && kv.Key.PendingOutbound < 256)
                {
                    int[] chunk = p.Chunks[p.Index];
                    long key = ChunkKey(chunk[0], chunk[1]);
                    try
                    {
                        // 指纹要在发送前算：它对应的是"这一版内容"，用来判断以后要不要重发。
                        long hash = kv.Key.Terrain.ContentHash(chunk[0], chunk[1]);
                        Send(kv.Key, kv.Key.Terrain.ChunkPacket(chunk[0], chunk[1]));
                        kv.Key.ChunkHashes[key] = hash;
                    }
                    catch (Exception e)
                    {
                        // 一个区块生成失败不能拖垮整条推送队列，也不能每轮重试刷日志。
                        BeLog.Info("[be] chunk " + chunk[0] + "," + chunk[1] + " 生成失败: " + e.Message);
                    }
                    kv.Key.SentChunks.Add(key);
                    p.Index++;
                    budget--;
                    p.NextMs = now + (1000L / ChunkPacketsPerSecond);
                }
                if (p.Index >= p.Chunks.Count)
                {
                    if (finished == null)
                    {
                        finished = new List<RakNetSession>();
                    }
                    finished.Add(kv.Key);
                }
            }
            if (finished != null)
            {
                for (int i = 0; i < finished.Count; i++)
                {
                    _pushes.Remove(finished[i]);
                    RakNetSession session = finished[i];
                    BeLog.Info("[be] view chunks queued " + session.Remote);
                    if (!session.PlayerSpawnSent)
                    {
                        Send(session, BePackets.PlayStatusPacket(BePackets.StatusPlayerSpawn));
                        session.PlayerSpawnSent = true;
                        BeLog.Info("[be] PLAYER_SPAWN sent; waiting for 0x71 from " + session.Remote);
                    }
                }
            }
        }
        /// <summary>不压缩、不带前缀地发一个包（只用于 NetworkSettings 本身）</summary>
        private static void SendPlain(RakNetSession s, byte[] packet)
        {
            RakNetListener l = _listener;
            if (l == null)
            {
                return;
            }
            l.Send(s, BeBatch.Encode(new List<byte[]> { packet }, BeBatch.AlgoNone, true, false));
        }

        /// <summary>
        /// 切飞行时按 Dragonfly 的 `SendGameMode` 顺序发：
        /// 先 SetPlayerGameType（让客户端重新应用移动模式），再发能力表。
        ///
        /// 只发这两条。`ClientCheatAbility`(197) 是之前按名字猜着加的，
        /// Dragonfly 和 PocketMine 都不发它——它字面是"作弊能力"，
        /// 很可能让客户端进入增强移动的路径（地面速度飞快、FOV 跟着变宽）。
        /// </summary>
        private static void SendAbilities(RakNetSession s, bool flying)
        {
            Send(s, BePackets.SetPlayerGameTypePacket(1));      // 1 = creative
            Send(s, BePackets.UpdateAbilitiesPacket(flying));
        }

        private static void Send(RakNetSession s, byte[] packet)
        {
            RakNetListener l = _listener;
            if (l == null)
            {
                return;
            }
            byte[] batch = BePackets.Batch(s.PrefixedCompression, packet);
            int id = (int)BeBatch.UnpackId(new BeReader(packet).VarUInt());
            // 区块包每秒几十个，逐包写日志会把网络线程拖慢到推不满窗口。
            if (id != BePackets.LevelChunk)
            {
                BeLog.Info("[be] >> 0x" + id.ToString("x2")
                    + " body=" + packet.Length + "B batch=" + batch.Length + "B");
            }
            l.Send(s, batch);
        }
    }
}
