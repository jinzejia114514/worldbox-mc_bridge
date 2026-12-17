using System;
using System.Collections.Generic;
using System.IO;
using WbMcBridge.Be.RakNet;

namespace WbMcBridge.Be
{
    /// <summary>
    /// 基岩版服务端的外壳：一个 RakNet 监听器 + 每条连接一个会话。
    ///
    /// 自己和 Java 那套 <c>McServer</c> 完全独立：独立端口、独立线程、独立状态机，
    /// 两边只在"读 <c>WbFrame</c> 世界快照"这一点上共用数据源。
    ///
    /// 处理网络设置、登录、资源包、开局包和区块推送，也接收玩家移动与飞行请求。
    /// 地形按 <see cref="BeWorld.Terrain"/> 的快照编码成 844 协议包；单位同步与战斗目前只在 Java 侧实现。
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
        /// <summary>已完成初始化（0x71）的基岩玩家数，主线程据此决定要不要采集单位。</summary>
        public static volatile int PlayersInGame;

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
                    BeChunkPush.ItemRegistry844 = registry;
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
            l.Tick = BeChunkPush.PumpPush;      // 区块推送节流挂在监听线程上

            if (!l.Start(port, bindAddress))
            {
                return false;
            }
            _listener = l;
            BeOutbound.Attach(l);
            // 开局前把关键包体的实际长度写进日志，方便核对运行中的包体版本。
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
            BeOutbound.Detach(l);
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
            BeChunkPush.OnLeave(s);
            BeEntities.Remove(s);
            if (s.PlayerInitialized)
            {
                s.PlayerInitialized = false;
                PlayersInGame--;
            }
            s.LastAttackMs = 0L;
            if (s.PlayerActorId != 0)
            {
                // 主线程会把化身单位销毁；这里只摘条目。
                WbMcBridge.McPlayerActor.Remove(s.PlayerActorId);
                s.PlayerActorId = 0;
            }
            BeLog.Info("[be] leave " + s.Remote + (s.Connected ? "" : " (未完成握手)"));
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
                        BeOutbound.SendPlain(s, BePackets.NetworkSettingsPacket(1));
                        // 0x8F 自己是裸批次；发完之后才启用"前缀 + 压缩"
                        s.PrefixedCompression = protocol >= 649;
                        break;
                    }

                case BePackets.Login:
                    {
                        BeLogin.Read(s, body);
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
                                lock (BridgeSettings.SessionGate) BeChunkPush.SendStartGame(s);
                                s.StartGameSent = true;
                            }
                        }
                        break;
                    }

                case BePackets.ClientCacheStatus:
                    BePlayerInput.ClientCacheStatus(s, body);
                    break;

                case BePackets.RequestChunkRadius:
                    {
                        // 客户端请求的视距。请求值不可信也不要紧，授予值一定夹在
                        // [BeChunkPush.MinGrantedRadius, BeChunkPush.MaxGrantedRadius] 里，和我们实际推的区块数对齐。
                        int want = body.ZigZag32();
                        if (!body.Ok || want < 1 || !s.StartGameSent)
                        {
                            break;
                        }
                        int granted = want < BeChunkPush.MaxGrantedRadius ? want : BeChunkPush.MaxGrantedRadius;
                        if (granted < BeChunkPush.MinGrantedRadius)
                        {
                            granted = BeChunkPush.MinGrantedRadius;
                        }
                        BeLog.Info("[be] chunk radius request " + want + " → 授予 " + granted);
                        Send(s, BePackets.ChunkRadiusUpdatedPacket(granted));
                        BeChunkPush.StartChunkPush(s, granted);
                        break;
                    }

                case BePackets.PlayerAuthInput:
                    BePlayerInput.PlayerAuthInput(s, body);
                    break;

                case BePackets.InventoryTransaction:
                    BePlayerInput.InventoryTransaction(s, body);
                    break;

                case BePackets.MovePlayer:
                    BePlayerInput.MovePlayer(s, body);
                    break;

                case BePackets.ServerboundLoadingScreen:
                    BePlayerInput.LoadingScreen(s, body);
                    break;

                case BePackets.PacketViolationWarning:
                    BePlayerInput.PacketViolation(s, body);
                    break;

                case BePackets.RequestAbility:
                    BePlayerInput.RequestAbility(s, body);
                    break;

                case BePackets.SetLocalPlayerAsInitialized:
                    BePlayerInput.LocalPlayerInitialized(s, body);
                    break;

                default:
                    if (id != BePackets.ResourcePackClientResponse)
                    {
                        BeLog.Info("[be] unhandled 0x" + id.ToString("x2") + " len=" + packet.Length + " from " + s.Remote);
                    }
                    break;
            }
        }


        private static void Send(RakNetSession s, byte[] packet)
        {
            BeOutbound.Send(s, packet);
        }
    }
}