using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

/// <summary>
/// 跑在 WorldBox 进程里的 Minecraft 1.21.1（协议 767）服务端。
///
/// 没有额外进程、没有 Java：监听 25565，走
/// handshake → status/login → configuration（回放预生成的注册表字节流）→ play。
/// 世界数据由 <see cref="Main"/> 在 Unity 主线程采集成 <see cref="WbFrame"/>。
/// </summary>
public sealed class McServer
{
    public const int Port = 25565;
    public const int ProtocolVersion = 767;

    /// <summary>1 个 WorldBox 格子 = N×N 个 MC 方块（像素不是 1:1）</summary>
    public static int BlocksPerTile { get { return McProjection.Current.Scale; } }

    /// <summary>按视距推区块的半径（区块数）</summary>
    public const int ViewChunks = 12;

    /// <summary>只同步玩家这个范围内的单位（方块）</summary>
    public const double EntityRadiusBlocks = 96.0;

    /// <summary>同一时刻最多同步多少个单位</summary>
    public const int EntityMaxCount = 64;

    /// <summary>
    /// 生物位置同步的间隔（毫秒）。20 Hz = 50 ms，比 50 小一点是因为主循环
    /// `Thread.Sleep(10)` 在 Windows 上实际约 15.6 ms 一轮，取 45 才能稳定卡到 3 轮一发的 ~21 Hz。
    /// </summary>
    public const int EntityTickMs = 45;

    /// <summary>玩家左键一次的伤害。WorldBox 里普通人类血量约 100，这里一下 15，六七下打死。</summary>
    public const float PlayerAttackDamage = 15f;

    /// <summary>两次攻击请求的最短间隔（毫秒），客户端刷攻击包也不会超过这个频率。</summary>
    public const long PlayerAttackIntervalMs = 200;
    // RPG 的攻击冷却由主线程 RpgRuntime 统一裁定；连接线程这里只做收包去抖。
    private const long RpgAttackPacketGateMs = 50;
    private const long RpgCombatFeedbackMinGapMs = 250;
    private const long RpgNpcInteractPairWindowMs = 150;
    internal const float RpgMeleeReachBlocks = 3.5f;
    private const float RpgBlockReachBlocks = 4.75f;

    /// <summary>登录后等第一帧的最长时间（100 ms 一轮，最多 15 秒）。</summary>
    private const int WorldWaitAttempts = 150;

    /// <summary>configuration 阶段最多收多少个包。</summary>
    private const int MaxConfigPackets = 32;

    /// <summary>keep-alive 的主循环轮数（每轮约 10 ms）。</summary>
    private const int KeepAliveTicks = 150;

    /// <summary>掉地拎回的最短间隔（毫秒）。</summary>
    private const long LiftCooldownMs = 600;

    /// <summary>非阻塞 RPG 重生请求等待候选保存、死亡收尾与后续保存排定的上限（毫秒）。</summary>
    private const int RpgRespawnWaitMs = 30000;

    /// <summary>空群系名表：老帧 / 反序列化出 null 时用它兜底，别让采集端少给字段把服务端线程炸了</summary>
    private static readonly string[] BiomeNamesEmpty = new string[0];

    // ---- clientbound play 包 id（取自 ferrumc assets/data/packets.json）----
    const int PlayBlockChangedAck = 5;
    const int PlayBlockChange = 9;
    const int PlayCommands = 17;
    const int PlayOpenBook = 50;                // open_book（hand VarInt）
    const int PlayKeepAlive = 38;
    const int PlaySystemChat = 108;
    const int PlayTabList = 109;               // RPG TAB 头/脚状态（正常模式不发送）
    const int PlayChunkData = 39;               // level_chunk_with_light
    const int PlayChunkBatchStart = 13;         // 无字段
    const int PlayChunkBatchFinished = 12;      // VarInt 数量
    const int PlayGameEvent = 34;
    const int PlayLogin = 43;
    const int PlayPlayerPosition = 64;
    const int PlayChunkCacheCenter = 84;        // update_view_position
    const int PlayViewDistance = 85;            // update_view_distance
    const int PlayWorldBorderInit = 37;         // initialize_world_border
    const int PlayDisconnect = 29;              // play kick_disconnect（Component 网络 NBT）
    const int PlayAbilities = 56;               // player_abilities
    const int PlayCombatKill = 60;              // player_combat_kill
    const int PlayRespawn = 71;                 // respawn（同维度）
    const int PlaySetExperience = 92;           // set_experience
    const int PlaySetHealth = 93;               // set_health

    // ---- serverbound login/configuration ----
    const int LoginSuccessOut = 2;              // login clientbound game_profile
    const int SbLoginAck = 3;
    const int SbFinishConfiguration = 3;

    // ---- custom_payload（Distant Horizons 的插件通道 distanthorizons:msg 走这个）----
    //
    // 1.21.1（协议 767）的 id，按包顺序核对过（sb 的锚点：accept_teleportation=0、
    // chunk_batch_received=8、keep_alive=24、move_player_pos=26 全都对得上）：
    //   play sb：… cookie_response=17、**custom_payload=18**、debug_sample_subscription=19、
    //            … keep_alive=24、move_player_pos=26、move_player_pos_rot=27、swing=54
    //            —— 19 是 debug_sample_subscription，18 才是 custom_payload；
    //            发错 id 客户端按「Bad packet id」直接掉线。
    //   play cb：chunk_batch_finished=12、chunk_batch_start=13、**custom_payload=25**、
    //            keep_alive=38、level_chunk_with_light=39（和 PROTOCOL.md 那张表一致）
    //   configuration：sb custom_payload=2、cb custom_payload=1
    internal const int PlayCustomPayload = 25;           // clientbound play
    const int SbPlayCustomPayload = 18;         // serverbound play
    /// <summary>serverbound play `use_entity`：玩家左键/右键实体（攻击就是 action=1）</summary>
    const int SbPlayUseEntity = 22;
    // 紧挨着 custom_payload 的下一个包（debug_sample_subscription）。它的载荷是 long，
    // 单独接一下是为了别让它在分发里落到 default 分支而看不出「客户端到底发了什么」。
    const int SbDebugSampleSubscription = 19;
    const int ConfigCustomPayload = 1;          // clientbound configuration
    const int ConfigFinishConfiguration = 3;    // clientbound configuration，blob 的最后一帧
    const int SbConfigCustomPayload = 2;        // serverbound configuration

    // ---- serverbound play 包 id（同一张表）----
    const int SbAcceptTeleportation = 0;
    const int SbChatCommand = 4;
    const int SbClientCommand = 9;
    const int SbContainerClick = 14;
    const int SbContainerClose = 15;
    const int SbChunkBatchReceived = 8;
    const int SbSetCarriedItem = 47;
    const int SbSetCreativeModeSlot = 50;
    const int SbPlayerAction = 36;              // block_dig
    const int SbUseItemOn = 56;
    const int SbUseItem = 57;
    const int SbKeepAlive = 24;
    const int SbMovePos = 26;                   // double x,y,z + byte flags
    const int SbMovePosRot = 27;                // double x,y,z + float yaw,pitch + byte flags
    const int SbMoveRot = 28;                   // float yaw,pitch + byte flags
    const int SbSwing = 54;

    const int DimensionTypeOverworld = 0;

    private readonly byte[] _configBlob;
    private TcpListener _listener;
    private Thread _acceptThread;
    private volatile bool _running;
    private long _connections;
    private long _active;

    public long Connections { get { return Interlocked.Read(ref _connections); } }

    /// <summary>当前是否有客户端在玩（决定要不要采单位数据）</summary>
    public bool HasClients { get { return Interlocked.Read(ref _active) > 0; } }
    public string LastError { get; private set; }

    public McServer(string modFolder)
    {
        string blobPath = Path.Combine(modFolder, "Resources", "registry_blob.bin");
        _configBlob = File.ReadAllBytes(blobPath);
        WbMcBridge.Main.Log("[mc] loaded registry blob: " + _configBlob.Length + " bytes");
        StructLibrary.Init(modFolder);
    }

    public bool Start()
    {
        if (_running)
        {
            return true;
        }
        try
        {
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start();
        }
        catch (Exception e)
        {
            LastError = e.Message;
            WbMcBridge.Main.Log("[mc] cannot listen on :" + Port + " -> " + e.Message);
            return false;
        }

        _running = true;
        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "McAccept" };
        _acceptThread.Start();
        WbMcBridge.Main.Log("[mc] listening on :" + Port + " (protocol " + ProtocolVersion
            + ", " + BlocksPerTile + " blocks/tile, view " + ViewChunks + " chunks)");
        return true;
    }

    public void Stop()
    {
        _running = false;
        try
        {
            if (_listener != null)
            {
                _listener.Stop();
            }
        }
        catch (Exception e)
        {
            WbMcBridge.Main.Log("[mc] stop listener failed: " + e.Message);
        }
        _listener = null;
        WbMcBridge.Main.Log("[mc] stopped");
    }

    private void AcceptLoop()
    {
        while (_running)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch
            {
                if (!_running)
                {
                    return;
                }
                Thread.Sleep(200);
                continue;
            }

            long connId = Interlocked.Increment(ref _connections);
            var t = new Thread(() => Handle(client, connId)) { IsBackground = true, Name = "McConn" };
            t.Start();
        }
    }

    private void Handle(TcpClient client, long connId)
    {
        string who = "?";
        try
        {
            who = client.Client.RemoteEndPoint.ToString();
            client.NoDelay = true;
            client.ReceiveTimeout = 30000;
            NetworkStream s = client.GetStream();

            int id;
            MemoryStream body;
            if (!ReadPacket(s, MaxHandshakePacketBytes, out id, out body) || id != 0)
            {
                WbMcBridge.Main.Log("[mc] " + who + ": bad handshake");
                return;
            }
            int protocol = McWire.ReadVarInt(body);
            string host = McWire.ReadString(body, 256);
            body.ReadByte();
            body.ReadByte();
            int nextState = McWire.ReadVarInt(body);
            WbMcBridge.Main.Log(string.Format("[mc] {0}: handshake protocol={1} host={2} next={3}", who, protocol, host, nextState));

            if (nextState == 1)
            {
                HandleStatus(s);
                return;
            }
            if (protocol != ProtocolVersion)
            {
                SendDisconnect(s, "This server speaks Minecraft 1.21.1 (protocol " + ProtocolVersion + ").");
                return;
            }

            bool loopback = false;
            try
            {
                var remote = client.Client.RemoteEndPoint as IPEndPoint;
                loopback = remote != null && IPAddress.IsLoopback(remote.Address);
            }
            catch { }
            // 从登录开始计数，包含首批区块正在发送、还没进入 Play 循环的连接。状态查询不占用。
            lock (WbMcBridge.BridgeSettings.SessionGate) WbMcBridge.BridgeSettings.JavaSessions++;
            try { HandleLoginAndPlay(s, who, connId, loopback); }
            finally { lock (WbMcBridge.BridgeSettings.SessionGate) WbMcBridge.BridgeSettings.JavaSessions--; }
        }
        catch (Exception e)
        {
            LastError = e.Message;
            WbMcBridge.Main.Log("[mc] " + who + " failed: " + e.Message);
        }
        finally
        {
            try
            {
                client.Close();
            }
            catch (Exception e)
            {
                WbMcBridge.Main.Log("[mc] " + who + " close failed: " + e.Message);
            }
        }
    }

    private void HandleStatus(NetworkStream s)
    {
        int id;
        MemoryStream body;
        if (!ReadPacket(s, MaxHandshakePacketBytes, out id, out body) || id != 0)
        {
            return;
        }

        string json = "{\"version\":{\"name\":\"1.21.1\",\"protocol\":" + ProtocolVersion + "},"
                    + "\"players\":{\"max\":20,\"online\":0},"
                    + "\"description\":{\"text\":\"WorldBox (live)\"}}";
        McWire.Send(s, McWire.Frame(0, b => McWire.WriteString(b, json)));

        if (ReadPacket(s, MaxHandshakePacketBytes, out id, out body) && id == 1)
        {
            long payload = 0;
            for (int i = 0; i < 8; i++)
            {
                payload = (payload << 8) | (byte)body.ReadByte();
            }
            McWire.Send(s, McWire.Frame(1, b => McWire.WriteLong(b, payload)));
        }
    }

    // ------------------------------------------------------------------
    // 会话状态
    // ------------------------------------------------------------------
    private sealed class Session
    {
        public NetworkStream S;
        public string Who;
        public byte[] Tiles;
        public byte[] Heights;
        public byte[] Bases;           // 每格当前 TileType.height_min（255 = 不参与分段）
        public byte[] Props;           // 每格地物编号（0 无 / 1 树 / 2 火山）
        public byte[] Biomes;          // 每格群系下标（指向 BiomeNames）
        public string[] BiomeNames;    // 群系名表（WorldBox 的 BiomeAsset.id）
        public float[] YGrid;          // 已做高度分段 + 平滑的 MC 地表 y 网格
        public short[] WaterTop;       // 每格水面 y（0 = 没水），见 McChunkBody.BuildWaterTop
        public string[] Kinds;
        public int MapW;
        public int MapH;
        public McWorldBounds Bounds;
        public long FrameSeq = long.MinValue;
        public int CenterCx;
        public int CenterCz;
        public readonly HashSet<long> Sent = new HashSet<long>();
        public readonly McEntitySync Entities = new McEntitySync();
        /// <summary>这条连接的 Distant Horizons 会话（DH 客户端自己发起，所以无状态也能跑）</summary>
        public WbMcBridge.DhSession Dh;
        public double PX;
        /// <summary>上一次「拎回地表」的时间（WbClock.Ms，毫秒），防止连续刷传</summary>
        public long LastLiftMs;
        public double PY;
        public double PZ;
        public bool HasPos;
        public int SelfId;
        public WbMcBridge.Rpg.RpgLease Lease;
        public long RpgWorldEpoch;
        public long RpgSessionEpoch;
        public long TeleportSeq;
        public int AwaitingTeleportId;
        public bool TeleportAccepted = true;
        public int RpgSpawnTileX = -1;
        public int RpgSpawnTileY = -1;
        public bool RpgDeathSent;
        public int RpgLastSentHp = -1;
        public int RpgLastSentFood = -1;
        public int RpgLastSentXp = -1;
        public long RpgLastSentLifeId = -1L;
        public long RpgTabNextMs;
        public string RpgTabSignature;
        public long RpgInventoryRevision = -1L;
        public int RpgInventoryStateId = -1;
        public WbMcBridge.Rpg.RpgRuntime.PlayRequest PendingRespawn;
        public long LastRpgNpcInteractMs;
        public long LastRpgNpcInteractUnit;
        public int LastRpgNpcInteractAction;
        public long LastRpgAttackPacketMs;
        public long LastRpgCombatFeedbackMs;
        public long LastWorldActionMs;
        public long LastWorldActionPos;
        public int OpenMerchantActorId;
        public int OpenWindowId;
        public int SelectedTrade = -1;
        public long LastNpcActorId;
        public long NextNpcPauseMs;
        public bool RpgWelcomeHintSent;
        public string Name = "player";
        public long EntMs;             // 上一次生物同步的时间（WbClock.Ms 毫秒）
        public long LastAttackMs;      // 上一次接受攻击请求的时间（WbClock.Ms 毫秒）
        public readonly Dictionary<long, long> Hashes = new Dictionary<long, long>();
    }

    private void HandleLoginAndPlay(NetworkStream s, string who, long connId, bool loopback)
    {
        int id;
        MemoryStream body;
        if (!ReadPacket(s, MaxHandshakePacketBytes, out id, out body) || id != 0)
        {
            WbMcBridge.Main.Log("[mc] " + who + ": expected login start");
            return;
        }
        string rawUsername = McWire.ReadString(body, 64);
        string username = SanitizeUsername(rawUsername);
        WbMcBridge.Rpg.RpgJoinResult rpg = WbMcBridge.Rpg.RpgRuntime.RequestJoin(rawUsername, connId, loopback, 5000);
        if (rpg != null && rpg.Enabled)
        {
            if (!rpg.Allowed)
            {
                WbMcBridge.Main.Log("[mc] " + who + ": RPG login rejected: " + rpg.Message);
                SendDisconnect(s, rpg.Message ?? "RPG login rejected");
                return;
            }
            username = rpg.Username;
        }
        WbMcBridge.Rpg.RpgLease lease = rpg != null && rpg.Enabled ? rpg.Lease : null;
        try
        {
        WbMcBridge.Main.Log("[mc] " + who + ": login start for " + username
            + (lease != null ? " [rpg world=" + lease.WorldEpoch + " session=" + lease.SessionEpoch + "]" : ""));

        Guid uuid = Guid.NewGuid();
        McWire.Send(s, McWire.Frame(LoginSuccessOut, b =>
        {
            McWire.WriteUuid(b, uuid);
            McWire.WriteString(b, username);
            McWire.WriteVarInt(b, 0);   // properties
            b.WriteByte(0);             // strict error handling = false
        }));

        if (ReadPacket(s, MaxHandshakePacketBytes, out id, out body) && id == SbLoginAck)
        {
            WbMcBridge.Main.Log("[mc] " + who + ": login acknowledged");
        }

        // ---- Distant Horizons 会话 ----
        // 客户端在 configuration 阶段就可能来握手，所以先建会话；
        // `inPlay` 决定 DH 载荷封成 configuration 还是 play 的 custom_payload。
        bool inPlay = false;
        var dh = new WbMcBridge.DhSession(
            (channel, payload) => SendCustomPayload(s, inPlay ? PlayCustomPayload : ConfigCustomPayload, channel, payload), who);

        // ---- configuration：原样回放预生成的注册表字节流 ----
        // 帧顺序：select_known_packs → registry_data ×9 → update_tags → finish_configuration。
        // DH 的通道登记必须插在 finish_configuration **之前**：客户端一进 play 就会在
        // DhClientWorld 构造函数里发 SessionConfig，那时通道还没登记就会被 NeoForge 拒掉
        // （日志：Failed to send a message / NeoforgePluginPacketSender.sendToServer）。
        SendConfigBlobWithChannelRegister(s);
        WbMcBridge.Main.Log("[mc] " + who + ": sent " + _configBlob.Length + " bytes of configuration");

        bool finished = false;
        for (int i = 0; i < MaxConfigPackets && !finished; i++)
        {
            if (!ReadPacket(s, MaxHandshakePacketBytes, out id, out body))
            {
                return;
            }
            if (id == SbFinishConfiguration)
            {
                finished = true;
            }
            else if (id == SbConfigCustomPayload || id == SbPlayCustomPayload)
            {
                HandleCustomPayload(dh, body);
            }
        }
        if (!finished)
        {
            WbMcBridge.Main.Log("[mc] " + who + ": client never finished configuration");
            return;
        }
        WbMcBridge.Main.Log("[mc] " + who + ": configuration done, entering play");

        // ---- play ----
        inPlay = true;
        // 连接号在 accept 时分配，不能用「当前连接总数」：并发登录或 ping 都会让它抖动
        int entityId = (int)(connId & 0x7FFFFFFF);
        McWire.Send(s, McWire.Frame(PlayLogin, b =>
        {
            byte[] lb = McLoginBody.Build(entityId, lease != null ? (byte)0 : (byte)1);
            b.Write(lb, 0, lb.Length);
        }));
        if (lease != null)
        {
            McWire.Send(s, McWire.Frame(PlayAbilities,
                b => WbMcBridge.Rpg.McRpgStateWire.WriteAbilities(b)));
            McWire.Send(s, McWire.Frame(PlayCommands,
                b => WbMcBridge.Rpg.McRpgTextWire.WriteCommands(b)));
        }

        var sess = new Session
        {
            S = s, Who = who, SelfId = entityId, Name = username, Dh = dh, Lease = lease,
            RpgWorldEpoch = lease != null ? lease.WorldEpoch : 0L,
            RpgSessionEpoch = lease != null ? lease.SessionEpoch : 0L
        };
        // 世界还没加载完就先等一会儿（最多 15 秒），别直接把人踢掉。
        // RPG 会话只接受与租约同一 worldEpoch 的帧，旧帧/旧单位 id 不得进入新会话。
        WbFrame first = null;
        for (int i = 0; i < WorldWaitAttempts && first == null; i++)
        {
            if (lease != null && !WbMcBridge.Rpg.RpgRuntime.IsLeaseValid(lease))
            {
                WbMcBridge.Main.Log("[mc] " + who + ": RPG lease closed while waiting for world frame");
                return;
            }
            WbFrame candidate = WbMcBridge.Main.LatestFrame;
            if (candidate != null && (lease == null ||
                WbMcBridge.Rpg.RpgRuntime.IsFrameValidForLease(lease, candidate.worldEpoch)))
            {
                first = candidate;
            }
            if (first == null)
            {
                Thread.Sleep(100);
            }
        }
        if (!ReloadFrame(sess, first))
        {
            WbMcBridge.Main.Log("[mc] " + who + ": no world frame after 15s");
            return;
        }

        // 出生点：RPG 优先配置的营火/城镇锚点并用投影方块、水位和头顶空间验证；
        // 旧模式保持地图中心附近最近的一块陆地。
        int spawnTileX, spawnTileZ;
        if (lease != null)
        {
            if (!PickRpgSpawn(sess, rpg != null ? rpg.SpawnHintX : -1,
                rpg != null ? rpg.SpawnHintY : -1, out spawnTileX, out spawnTileZ))
            {
                WbMcBridge.Main.Log("[mc] " + who + ": no safe RPG spawn");
                SendPlayDisconnect(s,"附近没有可站立的安全格，请调整营地或城镇锚点后重连");
                return;
            }
        }
        else
        {
            FindSpawn(sess, out spawnTileX, out spawnTileZ);
        }
        if (lease != null)
        {
            bool initiallyDead;
            string startError;
            if (!WbMcBridge.Rpg.RpgRuntime.RequestStartLease(lease, spawnTileX, spawnTileZ, 5000,
                out initiallyDead, out startError))
            {
                WbMcBridge.Main.Log("[mc] " + who + ": RPG avatar start failed: " + (startError ?? "unknown"));
                SendPlayDisconnect(s, "RPG 化身创建失败：" + (startError ?? "未知错误"));
                return;
            }
            sess.RpgSpawnTileX = spawnTileX;
            sess.RpgSpawnTileY = spawnTileZ;
        }
        int spawnBx = spawnTileX * BlocksPerTile + BlocksPerTile / 2;
        // 帧行号已经翻成 MC 方向，所以 tile y → MC z 也要翻（见 WbSnapshot.FrameRow）
        int spawnBz = (sess.MapH - 1 - spawnTileZ) * BlocksPerTile + BlocksPerTile / 2;
        int spawnY = McChunkBody.SurfaceAt(sess.YGrid, sess.MapW, sess.MapH, spawnBx, spawnBz, BlocksPerTile) + 1;
        // 若地表上方有树/建筑占据，PickRpgSpawn 已保证脚和头两格为空；这里仍用实际脚下支撑高度。
        if (lease != null) spawnY = RpgFeetY(sess, spawnBx, spawnBz);

        sess.CenterCx = FloorDiv(spawnBx, 16);
        sess.CenterCz = FloorDiv(spawnBz, 16);

        McWire.Send(s, McWire.Frame(PlayGameEvent, b =>
        {
            b.WriteByte(13);                   // start waiting for level chunks
            McWire.WriteFloat(b, 0f);
        }));

        McWire.Send(s, McWire.Frame(PlayChunkCacheCenter, b =>
        {
            McWire.WriteVarInt(b, sess.CenterCx);
            McWire.WriteVarInt(b, sess.CenterCz);
        }));
        // 告诉客户端「服务端视野就是 ViewChunks」：客户端按这个值算自己的区块存储窗口
        // （ClientChunkCache.Storage 的半径 = max(2, viewDistance) + 3）。
        // 不发的话窗口由登录包里的值决定，一旦小于我们的推送半径，超出的区块就会被丢掉。
        McWire.Send(s, McWire.Frame(PlayViewDistance, b => McWire.WriteVarInt(b, ViewChunks)));

        // 世界边界：蓝白条纹的边境墙，同时挡住玩家走出地图
        SendWorldBorder(sess);

        // 先落位、再推区块：客户端靠 location 把观察区搬到出生点（新 section 标脏），
        // 区块紧随其后到达，网格就是用真数据建的。
        // 落位后不会掉下去——LocalPlayer.tick 只有在 level.hasChunkAt(脚下) 成立时才跑物理。
        SendPosition(sess, spawnBx + 0.5, spawnY, spawnBz + 0.5, 0f, 0f);

        int sentFirst = SyncChunks(sess);

        // 再来一次落位：确认玩家稳稳站在 yGrid 给出的地表上（区块已就位）。
        SendPosition(sess, spawnBx + 0.5, spawnY, spawnBz + 0.5, 0f, 0f);

        // 客户端此时把观察区里的 section 重新标脏重建成网格，这里补一遍出生点周围的区块，
        // 免得出现「能踩、看不见、挖一格才刷出来」。
        DropSentAround(sess, sess.CenterCx, sess.CenterCz, 1);
        int sentAgain = SyncChunks(sess);
        WbMcBridge.Main.Log(string.Format(
            "[mc] {0}: spawn at ({1},{2},{3}) tile({4},{5}) map {6}x{7} — {8} chunks pushed (+{9} again after teleport)",
            who, spawnBx + 0.5, spawnY, spawnBz + 0.5, spawnTileX, spawnTileZ,
            sess.MapW, sess.MapH, sentFirst, sentAgain));

        Interlocked.Increment(ref _active);
        try
        {
            // LiveView 是可选客户端插件：无插件的原版客户端对这一通道不应答，
            // 服务端保持 _liveViewActive=false，实体继续走 EntityMap 的原版生物回退。
            sess.Entities.Viewer = sess.SelfId;
            SendViewHandshake(s);

            // ---- 主循环：收客户端包；地形一变（seq 变）立刻推更新的区块 ----
            // 10 ms 一轮：帧序号一变就处理，WorldBox 里一改 MC 里约 0.1~0.3 秒跟上。
            int tick = 0;
            while (true)
            {
                Thread.Sleep(10);

                if (sess.Lease != null && !WbMcBridge.Rpg.RpgRuntime.IsLeaseValid(sess.Lease))
                {
                    SendPlayDisconnect(s, "世界已切换或会话已失效，请重新连接");
                    return;
                }

                PollPendingRpgRespawn(sess);
                PollRpgCombatFeedback(sess);
                PollMerchantPause(sess);

                // 收包（不阻塞）
                try
                {
                    while (s.DataAvailable)
                    {
                        if (!ReadPacket(s, out id, out body))
                        {
                            return;
                        }
                        if (!HandleServerbound(sess, id, body))
                        {
                            return;
                        }
                    }
                }
                catch
                {
                    return;
                }

                try
                {
                    if (++tick >= KeepAliveTicks)          // 约 2~3 秒一次 keep-alive（客户端 15 秒收不到就断）
                    {
                        tick = 0;
                        McWire.Send(s, McWire.Frame(PlayKeepAlive, b => McWire.WriteLong(b, DateTime.UtcNow.Ticks)));
                    }

                    WbFrame cur = WbMcBridge.Main.LatestFrame;
                    if (cur == null)
                    {
                        continue;
                    }
                    if (sess.Lease != null &&
                        !WbMcBridge.Rpg.RpgRuntime.IsFrameValidForLease(sess.Lease, cur.worldEpoch))
                    {
                        SendPlayDisconnect(s, "世界已切换或旧帧已失效，请重新连接");
                        return;
                    }
                    if (sess.Lease != null)
                    {
                        SyncRpgStatus(sess);
                        SyncRpgInventory(sess, false);
                    }

                    // 换图/开新世界：区块尺寸变了就重来
                    if (cur.w != sess.MapW || cur.h != sess.MapH)
                    {
                        WbMcBridge.Main.Log("[mc] " + who + ": world size changed "
                            + sess.MapW + "x" + sess.MapH + " -> " + cur.w + "x" + cur.h + ", reloading");
                        try
                        {
                            sess.Entities.Clear(s);
                        }
                        catch (Exception e)
                        {
                            WbMcBridge.Main.Log("[mc] " + who + " entity clear failed: " + e.Message);
                        }
                        sess.Sent.Clear();
                        sess.Hashes.Clear();
                        if (!ReloadFrame(sess, cur))
                        {
                            continue;
                        }
                        SendWorldBorder(sess);
                        SyncChunks(sess);
                        continue;
                    }

                    // ---- 生物同步：和地形无关，按自己的节奏跑（20 Hz，跟 MC 的 tick 对齐）----
                    // 客户端对实体位置没有"到达插值"以外的平滑（lerpTo 只跑 3 tick），
                    // 发得慢了就是一闪一闪，所以这里按毫秒卡节拍，不用固定增量累加
                    // （主循环 Thread.Sleep(10) 实际约 15 ms 一轮，累加会漂）
                    long nowMs = WbMcBridge.WbClock.Ms;
                    if (sess.HasPos && nowMs - sess.EntMs >= EntityTickMs)
                    {
                        sess.EntMs = nowMs;
                        long excludeAvatar = sess.Lease != null
                            ? WbMcBridge.Rpg.RpgRuntime.CurrentAvatarId(sess.Lease)
                            : WbMcBridge.McPlayerActor.AvatarIdOf(sess.SelfId);
                        if (sess.Lease != null)
                        {
                            WbMcBridge.Rpg.RpgLeaseView leaseView;
                            if (WbMcBridge.Rpg.RpgRuntime.TryGetLeaseView(sess.Lease, out leaseView) &&
                                leaseView.Valid && leaseView.Visibility != null &&
                                leaseView.Visibility.IsValid &&
                                leaseView.Visibility.WorldEpoch == cur.worldEpoch)
                            {
                                sess.Entities.Update(s, cur, leaseView.Visibility.Actors,
                                    sess.PX, sess.PY, sess.PZ, sess.YGrid, sess.MapW, sess.MapH,
                                    BlocksPerTile, EntityRadiusBlocks, EntityMaxCount, excludeAvatar,
                                    sess.WaterTop);
                            }
                        }
                        else
                        {
                            sess.Entities.Update(s, cur, sess.PX, sess.PY, sess.PZ,
                                sess.YGrid, sess.MapW, sess.MapH, BlocksPerTile,
                                EntityRadiusBlocks, EntityMaxCount, excludeAvatar, sess.WaterTop);
                        }
                    }

                    if (cur.seq == sess.FrameSeq)
                    {
                        continue;
                    }

                    RefreshFrame(sess, cur);
                    // 全量比对已推送的区块。哈希覆盖了每块的渲染依赖范围（含 yGrid），
                    // 所以“隔壁区块因为边界格变化而渲染变了”这种情况也能抓到。
                    ResendChanged(sess);
                }
                catch (Exception e)
                {
                    // 不能静默断线：任何异常都要留痕
                    WbMcBridge.Main.Log("[mc] " + who + " play loop failed: " + e);
                    return;
                }
            }
        }
        finally
        {
            if (sess.PendingRespawn != null)
            {
                WbMcBridge.Rpg.RpgRuntime.CancelPlayRequest(sess.PendingRespawn);
                sess.PendingRespawn = null;
            }
            Interlocked.Decrement(ref _active);
            sess.Entities.CloseAudio();
            WbMcBridge.LiveView.RemoveViewer(sess.SelfId);
            WbMcBridge.McPlayerActor.Remove(sess.SelfId);
        }
        }
        finally
        {
            if (lease != null)
            {
                WbMcBridge.Rpg.RpgRuntime.RequestRelease(lease, "connection closed");
            }
        }
    }

    /// <summary>处理 serverbound play 包；返回 false 表示连接应关闭</summary>
    private bool HandleServerbound(Session sess, int id, MemoryStream body)
    {
        if (sess.Lease != null && !WbMcBridge.Rpg.RpgRuntime.IsLeaseValid(sess.Lease))
        {
            // 旧世界/旧会话意图直接丢弃，主循环下一轮负责提示并断开。
            return true;
        }

        if (sess.PendingRespawn != null)
        {
            // 死亡界面旧输入不可以在主线程已生成新化身、但 respawn 序列尚未发给客户端时混入新生命。
            // 重复点重生只回执提示；其它包一律等到本连接下一次 Poll 发完 respawn 序列再处理。
            if (id == SbClientCommand && body.Length - body.Position >= 1)
            {
                try
                {
                    if (McWire.ReadVarInt(body) == 0)
                        SendRpgSystemText(sess, "上一次重生请求仍在处理中，请稍候");
                }
                catch { }
            }
            return true;
        }

        switch (id)
        {
            case SbMovePos:
            case SbMovePosRot:
            {
                if (body.Length - body.Position < 24)
                {
                    return true;
                }
                if (sess.Lease != null && (!sess.TeleportAccepted || sess.AwaitingTeleportId != 0))
                {
                    // 传送回执未到：客户端本地可以先动，但服务端不刷新玩法位置。
                    return true;
                }
                if (sess.Lease != null && !WbMcBridge.Rpg.RpgRuntime.IsLeaseAlive(sess.Lease))
                {
                    // 死亡/重生初始化期间不接受普通移动来刷新玩法位置。
                    return true;
                }
                double x = ReadDouble(body);
                double y = ReadDouble(body);
                double z = ReadDouble(body);
                if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y) ||
                    double.IsNaN(z) || double.IsInfinity(z))
                {
                    return true;
                }
                if (!sess.Bounds.InSquare(x, z))
                {
                    if (sess.AwaitingTeleportId == 0)
                    {
                        double edgeX = Math.Max(sess.Bounds.MinX + 0.5, Math.Min(sess.Bounds.MinX + sess.Bounds.Side - 0.5, x));
                        double edgeZ = Math.Max(sess.Bounds.MinZ + 0.5, Math.Min(sess.Bounds.MinZ + sess.Bounds.Side - 0.5, z));
                        SendPosition(sess, edgeX, y, edgeZ, 0f, 0f);
                    }
                    return true;
                }
                sess.PX = x;
                sess.PY = y;
                sess.PZ = z;
                sess.HasPos = true;
                if (sess.Lease != null)
                {
                    WbMcBridge.Rpg.RpgRuntime.SubmitPose(sess.Lease, x, y, z);
                }

                // 掉地兜底：关闭洞穴时保持“低于地表 3 格就拉回地表”；
                // 开启洞穴后玩家可合法进入地下，仅在跌破世界底部时拉回地表。
                int gx = (int)Math.Floor(x);
                int gz = (int)Math.Floor(z);
                int groundY = McChunkBody.SurfaceAt(sess.YGrid, sess.MapW, sess.MapH, gx, gz, BlocksPerTile);
                int fallLimit = McCaveGenerator.Current.Enabled ? McChunkBody.MinY - 2 : groundY - 3;
                long nowMs = WbMcBridge.WbClock.Ms;
                if (y < fallLimit && nowMs - sess.LastLiftMs > LiftCooldownMs)
                {
                    sess.LastLiftMs = nowMs;
                    SendPosition(sess, x, groundY + 1, z, 0f, 0f);
                    sess.PY = groundY + 1;
                    WbMcBridge.Main.Log("[mc] " + sess.Who + " fell to y=" + y.ToString("0.0")
                        + " (ground " + groundY + ", limit " + fallLimit + "), pulled back up");
                }

                // 告诉 WorldBox 侧该采哪一带的单位，避免全图几千个单位每帧都去取名。
                // 注意缩放：帧是 MC 方向（行 = z），而 WorldBox 的 tile y 跟它反向，
                // 所以这里把 z 翻回去，否则化身在地图上会上下颠倒。
                WbSnapshot.FocusTileX = Math.Max(0, Math.Min(sess.MapW - 1, (int)Math.Floor(x / BlocksPerTile)));
                WbSnapshot.FocusTileZ = Math.Max(0, Math.Min(sess.MapH - 1, sess.MapH - 1 - (int)Math.Floor(z / BlocksPerTile)));
                // RPG 使用自己拥有的化身；旧 Set 会造无敌国王，不能再从这条路径偷偷造出来。
                if (sess.Lease == null)
                {
                    WbMcBridge.McPlayerActor.Set(sess.SelfId, sess.Name,
                        WbSnapshot.FocusTileX, WbSnapshot.FocusTileZ, true);
                }
                int ncx = FloorDiv((int)Math.Floor(x), 16);
                int ncz = FloorDiv((int)Math.Floor(z), 16);
                if (ncx != sess.CenterCx || ncz != sess.CenterCz)
                {
                    sess.CenterCx = ncx;
                    sess.CenterCz = ncz;
                    // 顺序不能反：客户端只接受「观察区中心 ± 半径」内的区块，
                    // 先推区块再告诉它新中心，那些区块会被当成视野外直接丢掉
                    // （日志里就是满屏 "Ignoring chunk since it's not in the view range"），
                    // 而且我们这边已经记账成“发过了”，那片地就永远不再下发。
                    SendViewCenter(sess);
                    int n = SyncChunks(sess);
                    if (n > 0)
                    {
                        WbMcBridge.Main.Log("[mc] " + sess.Who + " moved to chunk (" + ncx + "," + ncz + "), pushed " + n);
                    }
                }
                return true;
            }
            case SbAcceptTeleportation:
            {
                if (body.Length - body.Position < 1) return true;
                int teleportId;
                try { teleportId = McWire.ReadVarInt(body); }
                catch { return true; }
                if (teleportId != 0 && teleportId == sess.AwaitingTeleportId)
                {
                    sess.AwaitingTeleportId = 0;
                    sess.TeleportAccepted = true;
                    if (sess.Lease != null)
                    {
                        WbMcBridge.Main.Log("[mc] " + sess.Who + ": teleport " + teleportId + " accepted");
                        if (!sess.RpgWelcomeHintSent &&
                            WbMcBridge.Rpg.RpgRuntime.IsLeaseAlive(sess.Lease))
                        {
                            sess.RpgWelcomeHintSent = true;
                            SendRpgWelcomeHint(sess);
                        }
                    }
                }
                return true;
            }
            case SbContainerClick:
            {
                if (sess.Lease == null) return true;
                WbMcBridge.Rpg.McRpgClick click;
                string clickError;
                if (!WbMcBridge.Rpg.McRpgInventoryWire.TryReadClick(body, out click, out clickError))
                {
                    WbMcBridge.Main.Log("[mc] " + sess.Who + ": invalid RPG container_click: " + clickError);
                    SyncRpgInventory(sess, true);
                    return true;
                }
                if (click.ContainerId == 1 && sess.OpenWindowId == 1)
                {
                    if (click.Slot == 2 && sess.SelectedTrade >= 0)
                    {
                        SendTownMessages(sess, WbMcBridge.Rpg.RpgRuntime.RequestBarter(
                            sess.Lease, sess.SelectedTrade, sess.OpenMerchantActorId, 2500));
                        SendMerchantWindow(sess);
                    }
                    return true;
                }
                WbMcBridge.Rpg.RpgRuntime.HandleInventoryClick(sess.Lease, click);
                // 不采信客户端预测的 changedSlots/carried，统一回权威整包。
                SyncRpgInventory(sess, true);
                return true;
            }
            case SbContainerClose:
            {
                if (sess.Lease == null) return true;
                if (body.Length - body.Position < 1) return true;
                int containerId = body.ReadByte();
                if (containerId == 0)
                {
                    WbMcBridge.Rpg.RpgRuntime.HandleContainerClose(sess.Lease);
                    SyncRpgInventory(sess, true);
                }
                else if (containerId == 1 && sess.OpenWindowId == 1)
                {
                    sess.OpenWindowId = 0;
                    sess.OpenMerchantActorId = 0;
                    sess.SelectedTrade = -1;
                    SyncRpgInventory(sess, true);
                }
                return true;
            }
            case SbSetCarriedItem:
            {
                if (sess.Lease == null) return true;
                // 1.21.1 ServerboundSetCarriedItemPacket：slot 是大端 short，不是 VarInt。
                if (body.Length - body.Position < 2) return true;
                try
                {
                    int hi = body.ReadByte();
                    int lo = body.ReadByte();
                    int slot = (short)((hi << 8) | lo);
                    WbMcBridge.Rpg.RpgRuntime.SetSelectedHotbar(sess.Lease, slot);
                }
                catch { }
                return true;
            }
            case SbSetCreativeModeSlot:
            {
                // RPG 永远不采纳创造槽写入；回权威库存清掉客户端幽灵。
                if (sess.Lease != null) SyncRpgInventory(sess, true);
                return true;
            }
            case SbUseItem:
            {
                if (sess.Lease == null) return true;
                if (body.Length - body.Position < 2) return true;
                int hand, sequence;
                try
                {
                    hand = McWire.ReadVarInt(body);
                    sequence = McWire.ReadVarInt(body);
                }
                catch { return true; }
                if (body.Length - body.Position != 8) return true;   // vec2f rotation
                if (sequence > 0)
                {
                    McWire.Send(sess.S, McWire.Frame(PlayBlockChangedAck,
                        b => McWire.WriteVarInt(b, sequence)));
                }
                if (hand == 0 && WbMcBridge.Rpg.RpgRuntime.IsHeldGuideBook(sess.Lease))
                {
                    // 原版成书由服务端发 open_book，客户端才创建 BookViewScreen。
                    McWire.Send(sess.S, McWire.Frame(PlayOpenBook,
                        b => McWire.WriteVarInt(b, hand)));
                    return true;
                }
                WbMcBridge.Rpg.RpgRuntime.RequestUseItem(sess.Lease, hand);
                return true;
            }
            case SbChatCommand:
            {
                if (sess.Lease == null) return true;
                string chatCommand;
                try { chatCommand = McWire.ReadString(body, 256); }
                catch { return true; }
                string trimmed = (chatCommand ?? string.Empty).Trim();
                if (!trimmed.StartsWith("wbrpg", StringComparison.OrdinalIgnoreCase) &&
                    !trimmed.StartsWith("/wbrpg", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (string.Equals(trimmed, "/wbrpg trade", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "wbrpg trade", StringComparison.OrdinalIgnoreCase))
                {
                    OpenMerchantWindow(sess);
                    return true;
                }
                if (string.Equals(trimmed, "/wbrpg quests", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(trimmed, "wbrpg quests", StringComparison.OrdinalIgnoreCase))
                {
                    if (sess.LastNpcActorId > 0L)
                        SendTownMessages(sess, WbMcBridge.Rpg.RpgRuntime.RequestTownNpcInteract(
                            sess.Lease, sess.LastNpcActorId, 3000));
                    return true;
                }
                SendTownMessages(sess, WbMcBridge.Rpg.RpgRuntime.RequestTownCommand(sess.Lease, trimmed, 8000));
                return true;
            }
            case SbPlayerAction:
            {
                if (sess.Lease == null || !sess.HasPos) return true;
                int status;
                long packedPos = 0L;
                try
                {
                    status = McWire.ReadVarInt(body);
                    packedPos = ReadInt64(body);
                    body.ReadByte(); // face
                    if (body.Length - body.Position > 0) McWire.ReadVarInt(body); // sequence
                }
                catch { return true; }
                if (status != 2) return true; // 只在原版破坏完成帧结算
                int bx, by, bz;
                DecodeBlockPos(packedPos, out bx, out by, out bz);
                double bdx = bx + 0.5 - sess.PX;
                double bdy = by + 0.5 - (sess.PY + 1.62);
                double bdz = bz + 0.5 - sess.PZ;
                if (bdx * bdx + bdy * bdy + bdz * bdz > 49.0) return true;
                long now = WbMcBridge.WbClock.Ms;
                if (sess.LastWorldActionPos == packedPos && now - sess.LastWorldActionMs < 150L) return true;
                sess.LastWorldActionPos = packedPos;
                sess.LastWorldActionMs = now;
                int block;
                if (!TryGetProjectedTownBlock(sess, bx, by, bz, out block) ||
                    block == McChunkBody.Blocks.Air || block == McChunkBody.Blocks.Water ||
                    block == McChunkBody.Blocks.Lava)
                    return true;
                SendTownMessages(sess, WbMcBridge.Rpg.RpgRuntime.RequestWorldAction(
                    sess.Lease, 1, bx, by, bz, block, 1500));
                return true;
            }
            case 45: // select_trade
            {
                if (sess.OpenWindowId != 1) return true;
                try { sess.SelectedTrade = McWire.ReadVarInt(body); }
                catch { sess.SelectedTrade = -1; }
                return true;
            }
            case SbUseItemOn:
            {
                if (sess.Lease == null) return true;
                int hand;
                long packedPos;
                double hitFx, hitFy, hitFz;
                try
                {
                    hand = McWire.ReadVarInt(body);
                    packedPos = ReadInt64(body);
                    McWire.ReadVarInt(body); // direction
                    if (body.Length - body.Position < 13) return true;
                    hitFx = ReadBigEndianFloat(body);
                    hitFy = ReadBigEndianFloat(body);
                    hitFz = ReadBigEndianFloat(body);
                    body.ReadByte();         // insideBlock
                    int sequence = McWire.ReadVarInt(body);
                    if (sequence > 0)
                    {
                        McWire.Send(sess.S, McWire.Frame(PlayBlockChangedAck,
                            b => McWire.WriteVarInt(b, sequence)));
                    }
                }
                catch { return true; }
                if (hand != 0) return true;
                if (WbMcBridge.Rpg.RpgRuntime.IsHeldGuideBook(sess.Lease))
                {
                    // 右键瞄准方块时客户端发 use_item_on；原版成书同样应由服务端打开。
                    McWire.Send(sess.S, McWire.Frame(PlayOpenBook,
                        b => McWire.WriteVarInt(b, hand)));
                    return true;
                }
                if (double.IsNaN(hitFx) || double.IsInfinity(hitFx) || double.IsNaN(hitFy) ||
                    double.IsInfinity(hitFy) || double.IsNaN(hitFz) || double.IsInfinity(hitFz))
                    return true;
                int bx, by, bz;
                DecodeBlockPos(packedPos, out bx, out by, out bz);
                double hitX = bx + hitFx;
                double hitY = by + hitFy;
                double hitZ = bz + hitFz;
                double eyeX = sess.PX;
                double eyeY = sess.PY + 1.62;
                double eyeZ = sess.PZ;
                double dxb = hitX - eyeX;
                double dyb = hitY - eyeY;
                double dzb = hitZ - eyeZ;
                if (dxb * dxb + dyb * dyb + dzb * dzb >
                    RpgBlockReachBlocks * RpgBlockReachBlocks)
                    return true;
                if (!HasRpgMeleeLineOfSight(sess, eyeX, eyeY, eyeZ, hitX, hitY, hitZ))
                    return true;
                int projectedBlock;
                bool inBounds = TryGetProjectedTownBlock(sess, bx, by, bz, out projectedBlock);
                if (inBounds && TryToggleDoor(sess, bx, by, bz, projectedBlock)) return true;
                int terrainSurface = McChunkBody.SurfaceAt(sess.YGrid, sess.MapW, sess.MapH, bx, bz,
                    BlocksPerTile);
                // 地表格/空气/液体不是节点交互部分；只允许结构投影在地表之上的实际方块。
                if (!WbMcBridge.Rpg.McRpgInteractionRules.IsNodeProjectedBlock(inBounds, projectedBlock,
                    terrainSurface, by))
                    return true;
                SendTownMessages(sess, WbMcBridge.Rpg.RpgRuntime.RequestTownBlockInteract(
                    sess.Lease, bx, by, bz, 3000));
                return true;
            }
            case SbClientCommand:
            {
                if (sess.Lease == null) return true;
                if (body.Length - body.Position < 1) return true;
                int action;
                try { action = McWire.ReadVarInt(body); }
                catch { return true; }
                if (action != 0) return true;
                if (sess.PendingRespawn != null)
                {
                    SendRpgSystemText(sess, "上一次重生请求仍在处理中，请稍候");
                    return true;
                }
                if (!WbMcBridge.Rpg.RpgRuntime.IsLeaseDead(sess.Lease))
                {
                    SendRpgRespawnFeedback(sess, "当前不是死亡状态");
                    return true;
                }
                int hintX = sess.RpgSpawnTileX;
                int hintY = sess.RpgSpawnTileY;
                int respawnX, respawnY;
                if (!PickRpgSpawn(sess, hintX, hintY, out respawnX, out respawnY))
                {
                    WbMcBridge.Main.Log("[mc] " + sess.Who + ": no safe RPG respawn");
                    SendRpgRespawnFeedback(sess, "没有可用的安全重生点");
                    return true;
                }
                string queueError;
                WbMcBridge.Rpg.RpgRuntime.PlayRequest request;
                if (!WbMcBridge.Rpg.RpgRuntime.QueueRespawn(sess.Lease, respawnX, respawnY,
                    RpgRespawnWaitMs, out request, out queueError))
                {
                    WbMcBridge.Main.Log("[mc] " + sess.Who + ": RPG respawn failed: " + queueError);
                    SendRpgRespawnFeedback(sess, queueError);
                    return true;
                }
                sess.PendingRespawn = request;
                return true;
            }
            case SbChunkBatchReceived:
            case SbKeepAlive:
            case SbMoveRot:
            case SbSwing:
                return true;
            case SbPlayUseEntity:
            {
                // ServerboundInteractPacket：entityId(varint) + action(varint：0 interact / 1 attack / 2 interact_at)。
                // action=2 的载荷顺序是 xyz(3 float) → hand(varint)，最后才是 secondary(bool)；
                // action=0 没有 xyz，直接 hand(varint) → secondary(bool)；action=1 之后只有 secondary(bool)。
                if (body.Length - body.Position < 2)
                {
                    return true;
                }
                int targetEntity;
                int action;
                try
                {
                    targetEntity = McWire.ReadVarInt(body);
                    action = McWire.ReadVarInt(body);
                }
                catch
                {
                    return true;
                }
                if (sess.Lease != null)
                {
                    // RPG 的玩法冷却、触及、PvP/自身保护与 getHit 结算全部在主线程 RpgRuntime。
                    // 连接线程这里只做实体映射、前置几何/视野校验和收包去抖。
                    if (action == 1 && sess.TeleportAccepted && sess.AwaitingTeleportId == 0)
                    {
                        long nowAtk = WbMcBridge.WbClock.Ms;
                        if (nowAtk - sess.LastRpgAttackPacketMs >= RpgAttackPacketGateMs)
                        {
                            sess.LastRpgAttackPacketMs = nowAtk;
                            long targetUnit = sess.Entities.UnitOf(targetEntity);
                            if (targetUnit > 0L)
                            {
                                string attackError = null;
                                if (TryValidateRpgMelee(sess, targetUnit, out attackError))
                                    WbMcBridge.Rpg.RpgRuntime.RequestAttack(sess.Lease, targetUnit);
                                else
                                    WbMcBridge.Rpg.RpgRuntime.RequestAttackRejected(sess.Lease, attackError);
                            }
                        }
                    }
                    else if ((action == 0 || action == 2) && sess.TeleportAccepted &&
                        sess.AwaitingTeleportId == 0)
                    {
                        try
                        {
                            if (action == 2)
                            {
                                if (body.Length - body.Position < 12) return true;
                                body.Position += 12;     // interact_at 的命中点 xyz（3 个 float）在 hand 之前
                            }
                            int hand = McWire.ReadVarInt(body);
                            if (body.Length - body.Position < 1) return true;
                            bool secondary = body.ReadByte() != 0;
                            if (hand != 0 || secondary) return true;
                            long targetUnit = sess.Entities.UnitOf(targetEntity);
                            if (targetUnit <= 0L) return true;
                            long nowClick = WbMcBridge.WbClock.Ms;
                            // 新客户端一次右键常先发 interact_at(2)，interactAt 未消费时再补 interact(0)。
                            // 只消费紧邻的同一个 interact_at→interact 配对，不吞后续独立交互。
                            if (sess.LastRpgNpcInteractAction == 2 && action == 0 &&
                                sess.LastRpgNpcInteractUnit == targetUnit &&
                                nowClick - sess.LastRpgNpcInteractMs >= 0L &&
                                nowClick - sess.LastRpgNpcInteractMs <= RpgNpcInteractPairWindowMs)
                            {
                                sess.LastRpgNpcInteractAction = 0;
                                sess.LastRpgNpcInteractMs = 0L;
                                sess.LastRpgNpcInteractUnit = 0L;
                                return true;
                            }
                            sess.LastRpgNpcInteractAction = action;
                            sess.LastRpgNpcInteractUnit = targetUnit;
                            var replies = WbMcBridge.Rpg.RpgRuntime.RequestTownNpcInteract(sess.Lease, targetUnit, 3000);
                            if (replies != null && replies.Count > 0 && replies[0].Color != "red")
                                sess.LastNpcActorId = targetUnit;
                            SendTownMessages(sess, replies);
                            // 主线程交互可能短暂等待；完成后重新记时间，确保紧随其后的配对 interact(0) 被合并。
                            sess.LastRpgNpcInteractMs = WbMcBridge.WbClock.Ms;
                        }
                        catch { }
                    }
                    return true;
                }
                if (action == 1)
                {
                    long nowAtk = WbMcBridge.WbClock.Ms;
                    if (nowAtk - sess.LastAttackMs < PlayerAttackIntervalMs)
                    {
                        return true;
                    }
                    sess.LastAttackMs = nowAtk;
                    long unit = sess.Entities.UnitOf(targetEntity);
                    if (unit > 0L)
                    {
                        // 不能在这里碰 Unity 对象：丢进主线程队列，下一帧在 WbSnapshot 那边结算
                        WbMcBridge.McPlayerActor.RequestHit(sess.SelfId, unit, PlayerAttackDamage);
                    }
                }
                return true;
            }
            case SbPlayCustomPayload:
            case SbDebugSampleSubscription:
                HandleCustomPayload(sess.Dh, body, sess.Entities);
                return true;
            default:
                return true;
        }
    }

    /// <summary>
    /// 处理一条 `custom_payload`：通道是 `distant_horizons:msg` 就交给 DH 会话，
    /// 其它通道（brand / register / 其它模组）一律忽略。
    /// </summary>
    internal static void HandleCustomPayload(WbMcBridge.DhSession dh, MemoryStream body,
        McEntitySync entities = null)
    {
        string channel;
        byte[] payload;
        if (!TryReadCustomPayload(body, out channel, out payload))
        {
            return;
        }

        if (channel == WbMcBridge.DhWire.Channel)
        {
            dh?.TryHandle(payload);
        }
        else if (channel == WbMcBridge.LiveView.Channel && entities != null)
        {
            entities.Accept(payload);
        }
    }

    /// <summary>
    /// 从 `custom_payload` 的 body 拆出（通道名 → 剩余载荷）。
    /// 通道名是 VarInt 长度 + UTF-8，长度必须落在剩余字节内 —— 相邻包（例如
    /// debug_sample_subscription，载荷只有一个 long）喂进来的垃圾字节不能当成长度去分配。
    /// </summary>
    private static bool TryReadCustomPayload(MemoryStream body, out string channel, out byte[] payload)
    {
        channel = null;
        payload = null;

        try
        {
            int nameLen = McWire.ReadVarInt(body);
            if (nameLen <= 0 || nameLen > 256)
            {
                return false;
            }

            if (body.Length - body.Position < nameLen)
            {
                return false;
            }

            byte[] name = new byte[nameLen];
            int read = 0;
            while (read < name.Length)
            {
                int n = body.Read(name, read, name.Length - read);
                if (n <= 0)
                {
                    return false;
                }

                read += n;
            }

            channel = Encoding.UTF8.GetString(name);

            int left = (int)(body.Length - body.Position);
            if (left <= 0)
            {
                return false;
            }

            payload = new byte[left];
            read = 0;
            while (read < payload.Length)
            {
                int n = body.Read(payload, read, payload.Length - read);
                if (n <= 0)
                {
                    return false;
                }

                read += n;
            }

            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }

    /// <summary>
    /// 把一条插件载荷封成 `custom_payload` 发出去：Identifier 通道名 + 载荷字节。
    /// 走的是该连接自己的流和现有的发送路径（McWire.Send），单包 ≤1 MiB 由 DhWire.Split 保证。
    /// 通道名不一定是 DH：`minecraft:register` 也走这里（见 DhSession.SendRegister）。
    /// </summary>
    internal static void SendCustomPayload(Stream s, int packetId, string channel, byte[] payload)
    {
        McWire.Send(s, McWire.Frame(packetId, b =>
        {
            McWire.WriteString(b, channel);
            b.Write(payload, 0, payload.Length);
        }));
    }

    internal static byte[] ChannelRegistration()
    {
        return WbMcBridge.DhWire.RegisterPayload(WbMcBridge.DhWire.Channel + "\0" +
            WbMcBridge.LiveView.Channel + "\0" + WbCreatureSounds.Channel);
    }

    internal static void SendViewHandshake(Stream s)
    {
        SendCustomPayload(s, PlayCustomPayload, "minecraft:register",
            WbMcBridge.DhWire.RegisterPayload(WbMcBridge.LiveView.Channel + "\0" + WbCreatureSounds.Channel));
        SendCustomPayload(s, PlayCustomPayload, WbMcBridge.LiveView.Channel, new byte[] { 4, 6 });
    }

    /// <summary>
    /// 回放配置阶段的 blob，但**在 finish_configuration 那一帧之前**插一帧
    /// `minecraft:register`，把 `distant_horizons:msg` 与可选的 `wbmc:view`/`wbmc:sound` 登记进客户端的 ad-hoc 通道表。
    ///
    /// 时机是这整件事的关键：DH 客户端一进 play 就在 `DhClientWorld` 构造函数里发
    /// 自己的第一条 `SessionConfigMessage`，那一刻 NeoForge 还没被登记过就会直接拒发
    /// （客户端日志 `Failed to send a message` / `NeoforgePluginPacketSender.sendToServer`），
    /// 而它只发这一次、不重试。等我们进 play 之后再补登记就晚了。
    ///
    /// blob 是一串「VarInt 长度 + 包体」的帧，最后几帧是 update_tags → finish_configuration，
    /// 所以这里逐帧拆开转发，只在 finish 之前插一帧，其余字节原样不动。
    /// </summary>
    private void SendConfigBlobWithChannelRegister(NetworkStream s)
    {
        byte[] register = McWire.Frame(ConfigCustomPayload, b =>
        {
            McWire.WriteString(b, "minecraft:register");
            byte[] payload = ChannelRegistration();
            b.Write(payload, 0, payload.Length);
        });

        var blob = new MemoryStream(_configBlob, false);
        bool inserted = false;
        while (blob.Position < blob.Length)
        {
            long frameStart = blob.Position;
            int frameLength = McWire.ReadVarInt(blob);
            long bodyStart = blob.Position;
            int packetId = McWire.ReadVarInt(blob);
            long frameEnd = bodyStart + frameLength;

            if (frameEnd > blob.Length)
            {
                throw new InvalidDataException(
                    "registry blob 帧越界: 起始 " + frameStart + " 长度 " + frameLength + " 总长 " + blob.Length);
            }

            if (!inserted && packetId == ConfigFinishConfiguration)
            {
                s.Write(register, 0, register.Length);
                inserted = true;
            }

            s.Write(_configBlob, (int)frameStart, (int)(frameEnd - frameStart));
            blob.Position = frameEnd;
        }

        if (!inserted)
        {
            // blob 里没有 finish_configuration 帧：仍然把登记帧补在末尾，后面流程照旧
            s.Write(register, 0, register.Length);
        }

        s.Flush();
    }

    private static double ReadDouble(Stream s)
    {
        long v = 0;
        for (int i = 0; i < 8; i++)
        {
            int b = s.ReadByte();
            if (b < 0)
            {
                throw new EndOfStreamException();
            }
            v = (v << 8) | (byte)b;
        }
        return BitConverter.Int64BitsToDouble(v);
    }

    // ------------------------------------------------------------------
    // 帧数据
    // ------------------------------------------------------------------

    private static bool ReloadFrame(Session sess, WbFrame frame)
    {
        if (frame == null || frame.w <= 0 || frame.h <= 0)
        {
            return false;
        }
        if (frame.tilesBytes == null)
        {
            return false;
        }
        sess.MapW = frame.w;
        sess.MapH = frame.h;
        sess.Bounds = new McWorldBounds(frame.w, frame.h, BlocksPerTile);
        sess.Tiles = frame.tilesBytes;
        sess.Heights = frame.heightsBytes;
        sess.Bases = frame.basesBytes;
        sess.Props = frame.propsBytes;
        sess.Kinds = frame.kinds.ToArray();
        sess.YGrid = McChunkBody.BuildTerrainGrid(sess.Heights, sess.Bases, sess.MapW, sess.MapH, sess.YGrid, sess.Tiles, sess.Kinds);
        sess.WaterTop = McChunkBody.BuildWaterTop(
            sess.Tiles, sess.Kinds, sess.YGrid, sess.MapW, sess.MapH, sess.WaterTop, BlocksPerTile);
        sess.Biomes = frame.biomesBytes;
        sess.BiomeNames = frame.biomes != null ? frame.biomes.ToArray() : BiomeNamesEmpty;
        sess.FrameSeq = frame.seq;
        RefreshDh(sess);
        return true;
    }

    private static void RefreshFrame(Session sess, WbFrame frame)
    {
        if (frame.tilesBytes != null) sess.Tiles = frame.tilesBytes;
        if (frame.heightsBytes != null) sess.Heights = frame.heightsBytes;
        if (frame.basesBytes != null) sess.Bases = frame.basesBytes;
        if (frame.propsBytes != null) sess.Props = frame.propsBytes;
        if (frame.biomesBytes != null) sess.Biomes = frame.biomesBytes;
        if (frame.kinds != null)
        {
            sess.Kinds = frame.kinds.ToArray();
        }
        sess.YGrid = McChunkBody.BuildTerrainGrid(sess.Heights, sess.Bases, sess.MapW, sess.MapH, sess.YGrid, sess.Tiles, sess.Kinds);
        sess.WaterTop = McChunkBody.BuildWaterTop(
            sess.Tiles, sess.Kinds, sess.YGrid, sess.MapW, sess.MapH, sess.WaterTop, BlocksPerTile);
        if (frame.biomes != null && frame.biomes.Count > 0)
        {
            sess.BiomeNames = frame.biomes.ToArray();
        }
        sess.FrameSeq = frame.seq;
        RefreshDh(sess);
    }

    /// <summary>
    /// 把这一帧的只读数组交给 DH 会话（不拷贝）。
    /// 只传 `WbFrame` 里的 `byte[]` 和本会话自己那份平滑后的 yGrid —— 采样时不碰 Unity。
    /// </summary>
    private static void RefreshDh(Session sess)
    {
        if (sess.Dh == null)
        {
            return;
        }

        var view = WbMcBridge.DhLodSource.MakeView(
            sess.MapW, sess.MapH, sess.Tiles, sess.Kinds, sess.Biomes, sess.BiomeNames,
            sess.Heights, sess.YGrid, sess.WaterTop, sess.FrameSeq);
        sess.Dh.Refresh(view);

        // 第一帧有效数据到手就主动握手：DH 客户端进服后只发自己的 SessionConfig 就等我们给
        // level key，纯被动应答会一直等下去（见 PROTOCOL-DH.md 的握手时序）
        if (view != null && view.IsReady)
        {
            sess.Dh.SendHandshake();
        }
    }

    /// <summary>
    /// 验证投影里实际会生成的方块：脚下实心且非水/岩浆、脚和头两格为空，
    /// 并检查四邻同高，避免把玩家塞进树、建筑或水墙。结构投影来自与发块相同的 BuildSections。
    /// </summary>
    private sealed class RpgSpawnProbe
    {
        private readonly Session _sess;
        private int _cx = int.MinValue;
        private int _cz = int.MinValue;
        private McChunkBody.Section[] _sections;

        internal RpgSpawnProbe(Session sess) { _sess = sess; }

        private McChunkBody.Section[] Sections(int cx, int cz)
        {
            if (_sections == null || cx != _cx || cz != _cz)
            {
                _sections = McChunkBody.BuildSections(cx, cz, _sess.MapW, _sess.MapH,
                    _sess.Tiles, _sess.Kinds, _sess.YGrid, _sess.Props, _sess.Biomes,
                    _sess.BiomeNames, BlocksPerTile, _sess.WaterTop);
                _cx = cx;
                _cz = cz;
            }
            return _sections;
        }

        internal bool IsSafe(int tileX, int tileY, out int feetY, out int blockX, out int blockZ)
        {
            feetY = 0;
            blockX = tileX * BlocksPerTile + BlocksPerTile / 2;
            blockZ = (_sess.MapH - 1 - tileY) * BlocksPerTile + BlocksPerTile / 2;
            if (tileX < 0 || tileY < 0 || tileX >= _sess.MapW || tileY >= _sess.MapH ||
                blockX < 0 || blockZ < 0 ||
                blockX >= _sess.MapW * BlocksPerTile || blockZ >= _sess.MapH * BlocksPerTile)
                return false;

            feetY = McChunkBody.SurfaceAt(_sess.YGrid, _sess.MapW, _sess.MapH, blockX, blockZ, BlocksPerTile) + 1;
            if (feetY <= McChunkBody.SeaLevel || feetY > 250) return false;
            int[] offsets = { 0, 0, 1, 0, -1, 0, 0, 1, 0, -1 };
            for (int i = 0; i < offsets.Length; i += 2)
            {
                int wx = blockX + offsets[i];
                int wz = blockZ + offsets[i + 1];
                int cx = FloorDiv(wx, 16);
                int cz = FloorDiv(wz, 16);
                var sections = Sections(cx, cz);
                int below = McChunkBody.GetWorld(sections, cx, cz, wx, feetY - 1, wz);
                if (below == McChunkBody.Blocks.Air || below == McChunkBody.Blocks.Water ||
                    below == McChunkBody.Blocks.Lava)
                    return false;
                if (McChunkBody.GetWorld(sections, cx, cz, wx, feetY, wz) != McChunkBody.Blocks.Air ||
                    McChunkBody.GetWorld(sections, cx, cz, wx, feetY + 1, wz) != McChunkBody.Blocks.Air ||
                    McChunkBody.GetWorld(sections, cx, cz, wx, feetY + 2, wz) != McChunkBody.Blocks.Air)
                    return false;
            }
            return true;
        }
    }

    private static bool PickRpgSpawn(Session sess, int hintX, int hintY, out int tileX, out int tileY)
    {
        tileX = -1;
        tileY = -1;
        var probe = new RpgSpawnProbe(sess);
        if (hintX >= 0 && hintY >= 0 &&
            ScanRpgSpawn(probe, hintX, hintY, Math.Min(48, Math.Max(sess.MapW, sess.MapH)), out tileX, out tileY))
            return true;

        int fx, fy;
        FindSpawn(sess, out fx, out fy);
        return ScanRpgSpawn(probe, fx, fy, Math.Min(24, Math.Max(sess.MapW, sess.MapH)), out tileX, out tileY);
    }

    private static bool ScanRpgSpawn(RpgSpawnProbe probe, int centerX, int centerY, int maxRadius,
        out int tileX, out int tileY)
    {
        tileX = -1;
        tileY = -1;
        int feet, bx, bz;
        for (int radius = 0; radius <= maxRadius; radius++)
        {
            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius) continue;
                    int x = centerX + dx;
                    int y = centerY + dy;
                    if (probe.IsSafe(x, y, out feet, out bx, out bz))
                    {
                        tileX = x;
                        tileY = y;
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static int RpgFeetY(Session sess, int blockX, int blockZ)
    {
        return McChunkBody.SurfaceAt(sess.YGrid, sess.MapW, sess.MapH, blockX, blockZ, BlocksPerTile) + 1;
    }

    /// <summary>
    /// RPG 近战前置核验：只用该玩家自己的同步视野快照找目标，并以主线程写入的本体化身
    /// 已接受的连续位置判断 3.5 方块触及和区块投影视线。
    /// 真正的 Player/PvP/自身保护、冷却和带攻击者的本体 getHit 仍由主线程 RpgRuntime 裁定。
    /// </summary>
    private static bool TryValidateRpgMelee(Session sess, long targetUnitId, out string error)
    {
        error = null;
        WbFrame cur = WbMcBridge.Main.LatestFrame;
        if (cur == null || !WbMcBridge.Rpg.RpgRuntime.IsFrameValidForLease(sess.Lease, cur.worldEpoch))
        {
            error = "world_frame_not_current";
            return false;
        }

        WbMcBridge.Rpg.RpgLeaseView leaseView;
        if (!WbMcBridge.Rpg.RpgRuntime.TryGetLeaseView(sess.Lease, out leaseView) ||
            !leaseView.Valid || leaseView.Dead || leaseView.Visibility == null ||
            !leaseView.Visibility.IsValid || leaseView.Visibility.WorldEpoch != cur.worldEpoch)
        {
            error = "target_not_in_player_view";
            return false;
        }
        WbActor target = null;
        IReadOnlyList<WbActor> list = leaseView.Visibility.Actors;
        if (list != null)
        {
            for (int i = 0; i < list.Count; i++)
            {
                WbActor a = list[i];
                if (a != null && a.id == targetUnitId) { target = a; break; }
            }
        }
        if (target == null || !target.alive || target.hp <= 0)
        {
            error = "target_not_in_player_view";
            return false;
        }

        double avatarBx, avatarBz;
        long poseLifeId;
        if (!WbMcBridge.Rpg.RpgRuntime.TryGetRpgMeleeOrigin(sess.Lease, cur.worldEpoch,
                out avatarBx, out avatarBz, out poseLifeId))
        {
            error = "avatar_pose_unavailable";
            return false;
        }
        if (poseLifeId != leaseView.LifeId)
        {
            error = "avatar_pose_stale";
            return false;
        }

        int agx = (int)Math.Floor(avatarBx);
        int agz = (int)Math.Floor(avatarBz);
        if (agx < 0 || agz < 0 || agx >= sess.MapW * BlocksPerTile || agz >= sess.MapH * BlocksPerTile)
        {
            error = "avatar_pose_stale";
            return false;
        }
        if (!sess.HasPos || !sess.Bounds.InMap(sess.PX, sess.PZ))
        {
            error = "out_of_reach";
            return false;
        }

        double tx = target.x * BlocksPerTile;
        double tz = (sess.MapH - target.y) * BlocksPerTile;
        int gx = (int)Math.Floor(tx);
        int gz = (int)Math.Floor(tz);
        int ground = McChunkBody.SurfaceAt(sess.YGrid, sess.MapW, sess.MapH, gx, gz, BlocksPerTile);
        double minY = ground + 1.0;
        double maxY = minY + (target.baby && EntityMap.IsHuman(target.race) ? 0.975 : 1.8);
        double eyeX = sess.PX;
        double eyeY = sess.PY + 1.62;
        double eyeZ = sess.PZ;
        double dx = tx - eyeX;
        double dz = tz - eyeZ;
        double dy = eyeY < minY ? minY - eyeY : (eyeY > maxY ? eyeY - maxY : 0.0);
        double distanceSq = dx * dx + dy * dy + dz * dz;
        if (distanceSq > RpgMeleeReachBlocks * RpgMeleeReachBlocks)
        {
            error = "out_of_reach";
            return false;
        }
        double targetY = (minY + maxY) * 0.5;
        if (!HasRpgMeleeLineOfSight(sess, eyeX, eyeY, eyeZ, tx, targetY, tz))
        {
            error = "blocked";
            return false;
        }
        return true;
    }

    private static bool HasRpgMeleeLineOfSight(Session sess, double x0, double y0, double z0,
        double x1, double y1, double z1)
    {
        double dx = x1 - x0;
        double dy = y1 - y0;
        double dz = z1 - z0;
        double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (len <= 0.2) return true;
        int steps = Math.Max(1, (int)Math.Ceiling(len / 0.1));
        int lastCx = int.MinValue;
        int lastCz = int.MinValue;
        McChunkBody.Section[] sections = null;
        int maxBlockX = sess.MapW * BlocksPerTile;
        int maxBlockZ = sess.MapH * BlocksPerTile;
        for (int i = 1; i < steps; i++)
        {
            double t = i / (double)steps;
            double travelled = t * len;
            if (travelled < 0.35 || len - travelled < 0.15) continue;
            int wx = (int)Math.Floor(x0 + dx * t);
            int wy = (int)Math.Floor(y0 + dy * t);
            int wz = (int)Math.Floor(z0 + dz * t);
            if (wx < 0 || wz < 0 || wx >= maxBlockX || wz >= maxBlockZ || wy < 0 || wy > 255)
                return false;
            int cx = FloorDiv(wx, 16);
            int cz = FloorDiv(wz, 16);
            if (sections == null || cx != lastCx || cz != lastCz)
            {
                sections = McChunkBody.BuildSections(cx, cz, sess.MapW, sess.MapH,
                    sess.Tiles, sess.Kinds, sess.YGrid, sess.Props, sess.Biomes,
                    sess.BiomeNames, BlocksPerTile, sess.WaterTop);
                lastCx = cx;
                lastCz = cz;
            }
            int block = McChunkBody.GetWorld(sections, cx, cz, wx, wy, wz);
            if (BlockOccludesRpgMelee(block)) return false;
        }
        return true;
    }

    private static bool BlockOccludesRpgMelee(int block)
    {
        if (block == McChunkBody.Blocks.Air || block == McChunkBody.Blocks.Water ||
            block == McChunkBody.Blocks.Lava)
            return false;
        switch (block)
        {
            case McChunkBody.Blocks.ShortGrass:
            case McChunkBody.Blocks.Fern:
            case McChunkBody.Blocks.DeadBush:
            case McChunkBody.Blocks.Torchflower:
            case McChunkBody.Blocks.Dandelion:
            case McChunkBody.Blocks.Poppy:
            case McChunkBody.Blocks.BlueOrchid:
            case McChunkBody.Blocks.Allium:
            case McChunkBody.Blocks.AzureBluet:
            case McChunkBody.Blocks.OxeyeDaisy:
            case McChunkBody.Blocks.Cornflower:
            case McChunkBody.Blocks.LilyOfTheValley:
            case McChunkBody.Blocks.BrownMushroom:
            case McChunkBody.Blocks.RedMushroom:
                return false;
            default:
                return true;
        }
    }

    /// <summary>从地图中心向外找最近的一块陆地格子作为出生点</summary>
    private static void FindSpawn(Session sess, out int tx, out int tz)
    {
        tx = sess.MapW / 2;
        tz = sess.MapH - 1 - sess.MapH / 2;
        int cx = sess.MapW / 2;
        int cz = sess.MapH / 2;
        long best = long.MaxValue;
        for (int z = 0; z < sess.MapH; z++)
        {
            int row = z * sess.MapW;
            for (int x = 0; x < sess.MapW; x++)
            {
                if (sess.YGrid[row + x] <= McChunkBody.SeaLevel
                    || (sess.WaterTop != null && sess.WaterTop[row + x] != McChunkBody.NoWater))
                {
                    continue;       // 海里 / 水里不站人（高地上灌了水的那片也一样）
                }
                long dx = x - cx;
                long dz = z - cz;
                long d = dx * dx + dz * dz;
                if (d < best)
                {
                    best = d;
                    tx = x;
                    tz = sess.MapH - 1 - z; // 采样行号转回 WorldBox 格坐标
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // 客户端状态包
    // ------------------------------------------------------------------

    /// <summary>告诉客户端观察区中心（区块坐标）。必须在推区块之前发。</summary>
    private static void SendViewCenter(Session sess)
    {
        McWire.Send(sess.S, McWire.Frame(PlayChunkCacheCenter, b =>
        {
            McWire.WriteVarInt(b, sess.CenterCx);
            McWire.WriteVarInt(b, sess.CenterCz);
        }));
    }

    /// <summary>
    /// 把玩家放到指定坐标：flag 是原生 u8（不是 VarInt），teleport id 会话内单调递增；
    /// 收包方必须回匹配的 accept_teleportation 才解除本会话的传送门禁。
    /// </summary>
    private static int SendPosition(Session sess, double x, double y, double z, float yaw, float pitch)
    {
        if (sess.TeleportSeq >= int.MaxValue) sess.TeleportSeq = 0L;
        int teleportId = (int)++sess.TeleportSeq;
        sess.AwaitingTeleportId = teleportId;
        sess.TeleportAccepted = false;
        McWire.Send(sess.S, McWire.Frame(PlayPlayerPosition, b =>
        {
            McWire.WriteDouble(b, x);
            McWire.WriteDouble(b, y);
            McWire.WriteDouble(b, z);
            McWire.WriteFloat(b, yaw);
            McWire.WriteFloat(b, pitch);
            b.WriteByte(0);                    // flags: 全部绝对坐标（u8）
            McWire.WriteVarInt(b, teleportId);  // 单调递增的传送 ID
        }));
        return teleportId;
    }

    /// <summary>
    /// RPG 会话专属的 TAB 状态栏（tab_list 109：header/footer 两个文本组件）。
    /// 只在 lease 存在且会话已启动时发送；正常 Java 创造模式/基岩版不调用本方法，
    /// 不会给正常游戏界面塞入任何额外信息。移动/受伤/金币/任务变化才重发，并限制 500ms。
    /// </summary>
    private static void SyncRpgTabList(Session sess, WbMcBridge.Rpg.RpgLeaseView view)
    {
        if (sess == null || sess.S == null) return;
        long now = WbMcBridge.WbClock.Ms;
        if (now < sess.RpgTabNextMs) return;
        sess.RpgTabNextMs = now + 500L;

        int px = (int)Math.Floor(sess.PX);
        int py = (int)Math.Floor(sess.PY);
        int pz = (int)Math.Floor(sess.PZ);
        string city = string.IsNullOrEmpty(view.CityName) ? "未绑定" : view.CityName;
        string compass = (string.IsNullOrEmpty(view.CompassModeLabel) ? "营地" : view.CompassModeLabel) +
            " · " + (view.CompassHasTarget && !string.IsNullOrEmpty(view.CompassTargetLabel)
                ? view.CompassTargetLabel : "无目标");
        string signature = (view.Dead ? "dead" : "alive") + "|" + view.Hp + "|" + view.MaxHp + "|" +
            view.Food + "|" + view.Experience + "|" + view.Gold + "|" + view.OpenQuests + "|" +
            city + "|" + compass + "|" + px + "," + py + "," + pz;
        if (string.Equals(sess.RpgTabSignature, signature, StringComparison.Ordinal)) return;
        sess.RpgTabSignature = signature;

        var header = new List<WbMcBridge.Rpg.RpgChatPart>
        {
            new WbMcBridge.Rpg.RpgChatPart("◆ WorldBox RPG ◆\n", "gold", true),
            new WbMcBridge.Rpg.RpgChatPart("城市 ", "gray"),
            new WbMcBridge.Rpg.RpgChatPart(city + "  ", "aqua"),
            new WbMcBridge.Rpg.RpgChatPart("指南针 ", "gray"),
            new WbMcBridge.Rpg.RpgChatPart(compass, "light_purple")
        };
        var footer = new List<WbMcBridge.Rpg.RpgChatPart>
        {
            new WbMcBridge.Rpg.RpgChatPart(view.Dead ? "状态 已倒下" : "生命 " + view.Hp + "/" + view.MaxHp, "red"),
            new WbMcBridge.Rpg.RpgChatPart("  饥饿 " + view.Food + "\n", "yellow"),
            new WbMcBridge.Rpg.RpgChatPart("金币 " + view.Gold, "gold"),
            new WbMcBridge.Rpg.RpgChatPart("  经验 " + view.Experience, "green"),
            new WbMcBridge.Rpg.RpgChatPart("  委托 " + view.OpenQuests + "/3\n", "yellow"),
            new WbMcBridge.Rpg.RpgChatPart("坐标 " + px + ", " + py + ", " + pz, "gray")
        };
        McWire.Send(sess.S, McWire.Frame(PlayTabList, b =>
            WbMcBridge.Rpg.McRpgTextWire.WriteTabList(b, header, footer)));
    }

    /// <summary>给本地玩家本人发原版 damage_event：客户端会闪红并播放受伤音效。</summary>
    private static void SendRpgDamageFeedback(Session sess)
    {
        if (sess == null || sess.S == null) return;
        byte[] damage = McEntityBody.DamageEvent(sess.SelfId);
        McWire.Send(sess.S, McWire.Frame(McEntityBody.PlayDamageEvent,
            b => b.Write(damage, 0, damage.Length)));
    }

    /// <summary>
    /// RPG 状态投影：活着时按 WorldBox 化身 HP 比例发红心（至少保留一小格），
    /// 本体确认死亡才发 0 并只触发一次死亡界面；经验按档位重算显示。
    /// 不在每个 10ms 循环重发未变化值，避免客户端持续受击闪烁。
    /// </summary>
    private static void SyncRpgStatus(Session sess)
    {
        WbMcBridge.Rpg.RpgLeaseView view;
        if (sess.Lease == null || !WbMcBridge.Rpg.RpgRuntime.TryGetLeaseView(sess.Lease, out view) ||
            !view.Valid)
            return;

        SyncRpgTabList(sess, view);

        if (view.Dead)
        {
            if (!sess.RpgDeathSent || sess.RpgLastSentLifeId != view.LifeId)
            {
                if (sess.RpgLastSentLifeId == view.LifeId && sess.RpgLastSentHp > 0)
                {
                    SendRpgDamageFeedback(sess);
                }
                sbyte food = (sbyte)Math.Max(0, Math.Min(20, view.Food));
                McWire.Send(sess.S, McWire.Frame(PlaySetHealth,
                    b => WbMcBridge.Rpg.McRpgStateWire.WriteSetHealth(b, 0f, food, 0f)));
                McWire.Send(sess.S, McWire.Frame(PlayCombatKill, b =>
                {
                    McWire.WriteVarInt(b, sess.SelfId);   // 当前 LocalPlayer 的 entity id
                    WriteNbtTextComponent(b, "你已倒下。请选择重生。");
                }));
                sess.RpgDeathSent = true;
                sess.RpgLastSentLifeId = view.LifeId;
                sess.RpgLastSentHp = 0;
                sess.RpgLastSentFood = view.Food;
                WbMcBridge.Main.Log("[mc] " + sess.Who + ": RPG death screen sent life=" + view.LifeId);
            }
            return;
        }

        // 城镇系统按玩家会话单次存入；读取状态快照本身绝不消费提示。
        WbMcBridge.Rpg.RpgTownMessage notice =
            WbMcBridge.Rpg.RpgRuntime.TakeTownNotice(sess.Lease);
        if (notice != null)
            SendTownMessages(sess, new List<WbMcBridge.Rpg.RpgTownMessage> { notice });

        if (view.LifeId != sess.RpgLastSentLifeId)
        {
            sess.RpgDeathSent = false;
            sess.RpgLastSentHp = -1;
            sess.RpgLastSentFood = -1;
            sess.RpgLastSentXp = -1;
            sess.RpgLastSentLifeId = view.LifeId;
        }

        float health = view.MaxHp > 0
            ? Math.Max(1f, Math.Min(20f, view.Hp / (float)view.MaxHp * 20f))
            : 1f;
        int healthKey = (int)Math.Round(health * 1000f);
        bool healthDropped = sess.RpgLastSentHp >= 0 && healthKey < sess.RpgLastSentHp;
        if (healthDropped)
        {
            SendRpgDamageFeedback(sess);
        }
        if (healthKey != sess.RpgLastSentHp || view.Food != sess.RpgLastSentFood)
        {
            sbyte food = (sbyte)Math.Max(0, Math.Min(20, view.Food));
            McWire.Send(sess.S, McWire.Frame(PlaySetHealth,
                b => WbMcBridge.Rpg.McRpgStateWire.WriteSetHealth(b, health, food, 0f)));
            sess.RpgLastSentHp = healthKey;
            sess.RpgLastSentFood = view.Food;
        }
        if (view.Experience != sess.RpgLastSentXp)
        {
            McWire.Send(sess.S, McWire.Frame(PlaySetExperience, b => WriteRpgExperience(b, view.Experience)));
            sess.RpgLastSentXp = view.Experience;
        }
    }

    /// <summary>发送权威 46 槽 InventoryMenu（containerId=0）与真实光标；状态/版本变化或强制同步时发。</summary>
    private static void SyncRpgInventory(Session sess, bool force)
    {
        if (sess.Lease == null) return;
        int stateId;
        long revision;
        int selected;
        System.Collections.Generic.List<WbMcBridge.Rpg.McRpgStack> items;
        WbMcBridge.Rpg.McRpgStack carried;
        if (!WbMcBridge.Rpg.RpgRuntime.TryGetInventorySnapshot(sess.Lease, out stateId, out revision,
            out items, out carried, out selected))
            return;
        if (!force && revision == sess.RpgInventoryRevision && stateId == sess.RpgInventoryStateId)
            return;
        McWire.Send(sess.S, McWire.Frame(WbMcBridge.Rpg.McRpgInventoryWire.PlayContainerSetContent, b =>
            WbMcBridge.Rpg.McRpgInventoryWire.WriteContent(b, 0, stateId, items, carried)));
        sess.RpgInventoryRevision = revision;
        sess.RpgInventoryStateId = stateId;
    }

    private static void SendMerchantWindow(Session sess)
    {
        if (sess == null || sess.S == null || sess.Lease == null) return;
        System.Collections.Generic.List<WbMcBridge.Rpg.McRpgStack> items =
            WbMcBridge.Rpg.McRpgTradeWire.BuildWindowItems(sess.Lease);
        McWire.Send(sess.S, McWire.Frame(WbMcBridge.Rpg.McRpgInventoryWire.PlayContainerSetContent, b =>
            WbMcBridge.Rpg.McRpgInventoryWire.WriteContent(b, 1, 0, items, WbMcBridge.Rpg.McRpgStack.Empty)));
    }

    private static void OpenMerchantWindow(Session sess)
    {
        if (sess == null || sess.S == null || sess.Lease == null || sess.LastNpcActorId <= 0L) return;
        sess.OpenWindowId = 1;
        sess.OpenMerchantActorId = (int)sess.LastNpcActorId;
        sess.SelectedTrade = -1;
        WbMcBridge.Rpg.RpgRuntime.RequestNpcPause(sess.Lease, sess.LastNpcActorId);
        sess.NextNpcPauseMs = WbMcBridge.WbClock.Ms + 5000L;
        McWire.Send(sess.S, McWire.Frame(WbMcBridge.Rpg.McRpgTradeWire.PlayOpenWindow,
            b => WbMcBridge.Rpg.McRpgTradeWire.WriteOpenWindow(b, 1, "以物易物")));
        McWire.Send(sess.S, McWire.Frame(WbMcBridge.Rpg.McRpgTradeWire.PlayTradeList,
            b => WbMcBridge.Rpg.McRpgTradeWire.WriteTradeList(b, 1)));
        SendMerchantWindow(sess);
    }

    private void PollMerchantPause(Session sess)
    {
        if (sess == null || sess.OpenWindowId != 1 || sess.Lease == null) return;
        long now = WbMcBridge.WbClock.Ms;
        if (now < sess.NextNpcPauseMs) return;
        sess.NextNpcPauseMs = now + 5000L;
        WbMcBridge.Rpg.RpgRuntime.RequestNpcPause(sess.Lease, sess.OpenMerchantActorId);
    }

    private static void SendTownMessages(Session sess, System.Collections.Generic.List<WbMcBridge.Rpg.RpgTownMessage> messages)
    {
        if (sess == null || sess.S == null || messages == null) return;
        for (int i = 0; i < messages.Count; i++)
        {
            WbMcBridge.Rpg.RpgTownMessage message = messages[i];
            if (message == null) continue;
            var part = new WbMcBridge.Rpg.RpgChatPart(
                message.Text ?? string.Empty,
                message.Color,
                message.Bold,
                message.Underlined,
                message.Command,
                !string.IsNullOrEmpty(message.Hover)
                    ? message.Hover
                    : (!string.IsNullOrEmpty(message.Command) ? "点击执行：" + message.Command : null));
            McWire.Send(sess.S, McWire.Frame(PlaySystemChat, b =>
                WbMcBridge.Rpg.McRpgTextWire.WriteRichSystemChat(b, part)));
        }
    }

    private static long ReadInt64(Stream s)
    {
        long v = 0L;
        for (int i = 0; i < 8; i++)
        {
            int b = s.ReadByte();
            if (b < 0) throw new EndOfStreamException();
            v = (v << 8) | (byte)b;
        }
        return v;
    }

    private static bool IsDoorState(int state)
    {
        return (state >= 4590 && state <= 4653) ||
               (state >= 11822 && state <= 12125) ||
               (state >= 12142 && state <= 12205);
    }

    private static long PackBlockPos(int x, int y, int z)
    {
        return ((long)(x & 0x3FFFFFF) << 38) | ((long)(z & 0x3FFFFFF) << 12) | (uint)(y & 0xFFF);
    }

    private static void SendBlockState(Session sess, int x, int y, int z, int state)
    {
        long pos = PackBlockPos(x, y, z);
        McWire.Send(sess.S, McWire.Frame(PlayBlockChange, b =>
        {
            McWire.WriteLong(b, pos);
            McWire.WriteVarInt(b, state);
        }));
    }

    /// <summary>右键门：翻转上下两半的 open 位，并保留到本次世界会话结束。</summary>
    private static bool TryToggleDoor(Session sess, int bx, int by, int bz, int block)
    {
        if (!IsDoorState(block)) return false;
        bool upper = (block & 8) == 0;
        int otherY = by + (upper ? -1 : 1);
        int toggled = block ^ 2;
        int other = toggled ^ 8;
        SendBlockState(sess, bx, by, bz, toggled);
        SendBlockState(sess, bx, otherY, bz, other);
        McChunkBody.SetDoorState(bx, by, bz, toggled);
        McChunkBody.SetDoorState(bx, otherY, bz, other);
        return true;
    }

    private static bool TryGetProjectedTownBlock(Session sess, int bx, int by, int bz, out int block)
    {
        block = McChunkBody.Blocks.Air;
        if (bx < 0 || bz < 0 || by < 0 || by > 255 ||
            bx >= sess.MapW * BlocksPerTile || bz >= sess.MapH * BlocksPerTile)
            return false;
        int cx = FloorDiv(bx, 16);
        int cz = FloorDiv(bz, 16);
        McChunkBody.Section[] sections = McChunkBody.BuildSections(cx, cz, sess.MapW, sess.MapH,
            sess.Tiles, sess.Kinds, sess.YGrid, sess.Props, sess.Biomes, sess.BiomeNames,
            BlocksPerTile, sess.WaterTop);
        block = McChunkBody.GetWorld(sections, cx, cz, bx, by, bz);
        return true;
    }

    private static float ReadBigEndianFloat(Stream s)
    {
        int bits = 0;
        for (int i = 0; i < 4; i++)
        {
            int b = s.ReadByte();
            if (b < 0) throw new EndOfStreamException();
            bits = (bits << 8) | (byte)b;
        }
        return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
    }

    private static void DecodeBlockPos(long packed, out int x, out int y, out int z)
    {
        long xr = (packed >> 38) & 0x3FFFFFFL;
        if ((xr & 0x2000000L) != 0L) xr -= 0x4000000L;
        long zr = (packed >> 12) & 0x3FFFFFFL;
        if ((zr & 0x2000000L) != 0L) zr -= 0x4000000L;
        x = (int)xr;
        y = (int)(packed & 0xFFFL);
        z = (int)zr;
    }

    private static void WriteRpgExperience(Stream s, int totalExperience)
    {
        int total = Math.Max(0, totalExperience);
        int level = 1;
        int remaining = total;
        for (int guard = 0; guard < 100000; guard++)
        {
            int need = 40 + 20 * (level - 1);
            if (remaining < need) break;
            remaining -= need;
            level++;
        }
        int next = 40 + 20 * (level - 1);
        float progress = next > 0 ? Math.Max(0f, Math.Min(0.999999f, remaining / (float)next)) : 0f;
        WbMcBridge.Rpg.McRpgStateWire.WriteSetExperience(s, progress, level, total);
    }

    private static void SendRpgSystemText(Session sess, string message)
    {
        if (sess == null || sess.S == null || string.IsNullOrEmpty(message)) return;
        McWire.Send(sess.S, McWire.Frame(PlaySystemChat, b =>
            WbMcBridge.Rpg.McRpgTextWire.WriteSystemChat(b, message)));
    }

    private static void SendRpgRespawnFeedback(Session sess, string error)
    {
        SendRpgSystemText(sess, WbMcBridge.Rpg.RpgRuntime.RespawnFailureFeedback(error));
    }

    /// <summary>首次传送回执后的可点击引导提示；只由该连接发送一次。</summary>
    private static void SendRpgWelcomeHint(Session sess)
    {
        if (sess == null || sess.S == null) return;
        var hint = new WbMcBridge.Rpg.RpgTownMessage(
            "右键附近的成年居民接委托或买卖；点击这里或输入 /wbrpg 打开菜单。",
            "/wbrpg", "yellow", false, false, "点击打开 WorldBox RPG 菜单");
        SendTownMessages(sess, new List<WbMcBridge.Rpg.RpgTownMessage> { hint });
    }

    /// <summary>通过连接线程把主线程已保存的最近一条战斗反馈发成动作栏。</summary>
    private static void PollRpgCombatFeedback(Session sess)
    {
        if (sess == null || sess.S == null || sess.Lease == null) return;
        if (!sess.TeleportAccepted || sess.AwaitingTeleportId != 0) return;
        long now = WbMcBridge.WbClock.Ms;
        if (now - sess.LastRpgCombatFeedbackMs < RpgCombatFeedbackMinGapMs) return;
        string message;
        if (!WbMcBridge.Rpg.RpgRuntime.TryTakeRpgCombatFeedback(sess.Lease, out message)) return;
        sess.LastRpgCombatFeedbackMs = now;
        SendRpgActionBar(sess, message);
    }

    private static void SendRpgActionBar(Session sess, string message)
    {
        if (sess == null || sess.S == null || string.IsNullOrEmpty(message)) return;
        McWire.Send(sess.S, McWire.Frame(PlaySystemChat, b =>
        {
            WbMcBridge.Rpg.McRpgTextWire.WriteRichComponent(b,
                new[] { new WbMcBridge.Rpg.RpgChatPart(message, "yellow") });
            b.WriteByte(1); // ClientboundSystemChatPacket.overlay = true（动作栏）
        }));
    }

    private static void PollPendingRpgRespawn(Session sess)
    {
        if (sess == null || sess.PendingRespawn == null) return;
        bool processed, ok;
        string error;
        if (!WbMcBridge.Rpg.RpgRuntime.TryGetPlayRequestResult(sess.PendingRespawn,
            out processed, out ok, out error) || !processed)
            return;
        WbMcBridge.Rpg.RpgRuntime.PlayRequest request = sess.PendingRespawn;
        if (ok)
        {
            // 先把 respawn 序列完整发给客户端，再清除 Pending 放行后续包。
            SendRpgRespawnSequence(sess, request.TileX, request.TileY);
            sess.PendingRespawn = null;
            return;
        }
        WbMcBridge.Main.Log("[mc] " + sess.Who + ": RPG respawn failed: " + (error ?? "unknown"));
        SendRpgRespawnFeedback(sess, error);
        sess.PendingRespawn = null;
    }

    /// <summary>同维度死亡重生：清旧实体/旧账本，重发 respawn→位置→状态→关卡加载→新区块。</summary>
    private static void SendRpgRespawnSequence(Session sess, int tileX, int tileY)
    {
        try { sess.Entities.Clear(sess.S); } catch { }
        McWire.Send(sess.S, McWire.Frame(PlayRespawn,
            b => WbMcBridge.Rpg.McRpgStateWire.WriteRespawn(b)));

        int bx = tileX * BlocksPerTile + BlocksPerTile / 2;
        int bz = (sess.MapH - 1 - tileY) * BlocksPerTile + BlocksPerTile / 2;
        int by = McChunkBody.SurfaceAt(sess.YGrid, sess.MapW, sess.MapH, bx, bz, BlocksPerTile) + 1;
        int cx = FloorDiv(bx, 16);
        int cz = FloorDiv(bz, 16);
        sess.CenterCx = cx;
        sess.CenterCz = cz;
        sess.Sent.Clear();
        sess.Hashes.Clear();

        McWire.Send(sess.S, McWire.Frame(PlayChunkCacheCenter, b =>
        {
            McWire.WriteVarInt(b, cx);
            McWire.WriteVarInt(b, cz);
        }));
        SendPosition(sess, bx + 0.5, by, bz + 0.5, 0f, 0f);
        sess.PX = bx + 0.5;
        sess.PY = by;
        sess.PZ = bz + 0.5;
        sess.HasPos = true;
        sess.RpgSpawnTileX = tileX;
        sess.RpgSpawnTileY = tileY;
        sess.RpgDeathSent = false;
        sess.RpgLastSentHp = -1;
        sess.RpgLastSentFood = -1;
        sess.RpgLastSentXp = -1;
        sess.RpgLastSentLifeId = -1L;
        sess.RpgTabNextMs = 0L;
        sess.RpgTabSignature = null;

        McWire.Send(sess.S, McWire.Frame(PlayAbilities,
            b => WbMcBridge.Rpg.McRpgStateWire.WriteAbilities(b)));
        McWire.Send(sess.S, McWire.Frame(PlayCommands,
            b => WbMcBridge.Rpg.McRpgTextWire.WriteCommands(b)));
        SyncRpgStatus(sess);
        SyncRpgInventory(sess, true);
        McWire.Send(sess.S, McWire.Frame(PlayGameEvent,
            b => WbMcBridge.Rpg.McRpgStateWire.WriteGameEvent(
                b, WbMcBridge.Rpg.McRpgStateWire.GameEventLevelChunksLoadStart, 0f)));
        int pushed = SyncChunks(sess);
        WbMcBridge.Rpg.RpgRuntime.SubmitPose(sess.Lease, bx + 0.5, by, bz + 0.5);
        WbMcBridge.Main.Log("[mc] " + sess.Who + ": RPG respawn at tile(" + tileX + "," + tileY
            + ") block(" + bx + "," + by + "," + bz + "), chunks=" + pushed);
    }

    /// <summary>
    /// 世界边界 = 地图外框（`initialize_world_border`）。
    /// 字段：中心 x/z、旧直径、新直径、速度（0 = 直接就位）、absoluteMaxSize、警告距离、警告时间。
    ///
    /// <para>**absoluteMaxSize 不能填 0**：`WorldBorder.StaticBorderExtent.updateBox()`
    /// 会把 min/max 夹到 ±absoluteMaxSize，填 0 就把整块边界压成 (0,0) 一个点，
    /// 于是全世界都跑到边界外（满屏红色边框）。这里用原版的 29999984。</para>
    ///
    /// 警告都填 0，只留蓝白条纹那面墙，同时客户端会用它挡住走出地图。
    /// </summary>
    private static void SendWorldBorder(Session sess)
    {
        // 正方形直径严格取原图长边。区块覆盖范围单独做向外取整，边界本身不扩张。
        double cx = sess.Bounds.Width * 0.5;
        double cz = sess.Bounds.Depth * 0.5;
        double diameter = sess.Bounds.Side;

        McWire.Send(sess.S, McWire.Frame(PlayWorldBorderInit, b =>
        {
            McWire.WriteDouble(b, cx);
            McWire.WriteDouble(b, cz);
            McWire.WriteDouble(b, diameter);
            McWire.WriteDouble(b, diameter);
            McWire.WriteVarInt(b, 0);          // speed (lerpTime)
            McWire.WriteVarInt(b, 29999984);   // absoluteMaxSize（原版值，别改成 0）
            McWire.WriteVarInt(b, 0);          // warning blocks
            McWire.WriteVarInt(b, 0);          // warning time
        }));
    }

    /// <summary>把发送账本里某块区域清掉，让 SyncChunks 再发一遍</summary>
    private static void DropSentAround(Session sess, int cx, int cz, int r)
    {
        for (int x = cx - r; x <= cx + r; x++)
        {
            for (int z = cz - r; z <= cz + r; z++)
            {
                long key = Key(x, z);
                sess.Sent.Remove(key);
                sess.Hashes.Remove(key);
            }
        }
    }

    // ------------------------------------------------------------------
    // 区块推送
    // ------------------------------------------------------------------

    /// <summary>把中心区块周围 ViewChunks 半径内尚未发送过的区块推下去，返回本次发送数量</summary>
    private static int SyncChunks(Session sess)
    {
        McWorldBounds bounds = sess.Bounds;
        int loX = Math.Max(bounds.MinChunkX, sess.CenterCx - ViewChunks);
        int loZ = Math.Max(bounds.MinChunkZ, sess.CenterCz - ViewChunks);
        int hiX = Math.Min(bounds.MaxChunkX, sess.CenterCx + ViewChunks);
        int hiZ = Math.Min(bounds.MaxChunkZ, sess.CenterCz + ViewChunks);

        // 客户端会把走远的区块自己卸掉，服务端不能再认为“已经发过”。
        // 留 2 格余量，落在这个范围外的就从账本里清掉，玩家走回来时会重新下发。
        int keepX0 = sess.CenterCx - ViewChunks - 2;
        int keepX1 = sess.CenterCx + ViewChunks + 2;
        int keepZ0 = sess.CenterCz - ViewChunks - 2;
        int keepZ1 = sess.CenterCz + ViewChunks + 2;
        var stale = new List<long>();
        foreach (long key in sess.Sent)
        {
            int cx = (int)(key >> 32);
            int cz = (int)(key & 0xFFFFFFFFL);
            if (cx < keepX0 || cx > keepX1 || cz < keepZ0 || cz > keepZ1)
            {
                stale.Add(key);
            }
        }
        foreach (long key in stale)
        {
            sess.Sent.Remove(key);
            sess.Hashes.Remove(key);
        }

        var batch = new List<long>();
        for (int cx = loX; cx <= hiX; cx++)
        {
            for (int cz = loZ; cz <= hiZ; cz++)
            {
                long key = Key(cx, cz);
                if (sess.Sent.Contains(key))
                {
                    continue;
                }
                batch.Add(key);
            }
        }
        if (batch.Count == 0)
        {
            return 0;
        }

        McWire.Send(sess.S, McWire.Frame(PlayChunkBatchStart, null));
        foreach (long key in batch)
        {
            int cx = (int)(key >> 32);
            int cz = (int)(key & 0xFFFFFFFFL);
            byte[] chunk = McChunkBody.Build(cx, cz, sess.MapW, sess.MapH, sess.Tiles, sess.Kinds, sess.YGrid, sess.Props, sess.Biomes, sess.BiomeNames, BlocksPerTile, sess.WaterTop);
            McWire.Send(sess.S, McWire.Frame(PlayChunkData, b => b.Write(chunk, 0, chunk.Length)));
            sess.Sent.Add(key);
            sess.Hashes[key] = ChunkHash(cx, cz, sess);
        }
        McWire.Send(sess.S, McWire.Frame(PlayChunkBatchFinished, b => McWire.WriteVarInt(b, batch.Count)));

        WbMcBridge.Main.Log(string.Format(
            "[mc] {0}: pushed {1} chunks around ({2},{3}) | total {4} | map {5}x{6} tiles = {7}x{8} chunks",
            sess.Who, batch.Count, sess.CenterCx, sess.CenterCz, sess.Sent.Count,
            sess.MapW, sess.MapH, bounds.MaxChunkX - bounds.MinChunkX + 1, bounds.MaxChunkZ - bounds.MinChunkZ + 1));

        return batch.Count;
    }

    /// <summary>
    /// 逐个比对已推送给客户端的区块，渲染结果变了的重发。
    /// 哈希覆盖每个区块的完整渲染依赖范围（本区块外扩 2 格 tile + 平滑后的 yGrid），
    /// 所以边界格变化引起的“隔壁区块渲染变化”也会被抓到。
    /// </summary>
    private static void ResendChanged(Session sess)
    {
        var dirty = new List<int>();
        foreach (long key in sess.Sent)
        {
            int cx = (int)(key >> 32);
            int cz = (int)(key & 0xFFFFFFFFL);
            long h = ChunkHash(cx, cz, sess);
            long prev;
            if (sess.Hashes.TryGetValue(key, out prev) && prev == h)
            {
                continue;
            }
            sess.Hashes[key] = h;
            dirty.Add(cx);
            dirty.Add(cz);
        }
        if (dirty.Count == 0)
        {
            return;
        }

        McWire.Send(sess.S, McWire.Frame(PlayChunkBatchStart, null));
        for (int i = 0; i < dirty.Count; i += 2)
        {
            int cx = dirty[i];
            int cz = dirty[i + 1];
            byte[] chunk = McChunkBody.Build(cx, cz, sess.MapW, sess.MapH, sess.Tiles, sess.Kinds, sess.YGrid, sess.Props, sess.Biomes, sess.BiomeNames, BlocksPerTile, sess.WaterTop);
            McWire.Send(sess.S, McWire.Frame(PlayChunkData, b => b.Write(chunk, 0, chunk.Length)));
        }
        McWire.Send(sess.S, McWire.Frame(PlayChunkBatchFinished, b => McWire.WriteVarInt(b, dirty.Count / 2)));

        WbMcBridge.Main.Log("[mc] " + sess.Who + ": resent " + (dirty.Count / 2) + " changed chunks (seq=" + sess.FrameSeq + ")");
    }

    private static long Key(int cx, int cz)
    {
        return ((long)cx << 32) | (uint)cz;
    }

    private static long ChunkHash(int cx, int cz, Session sess)
    {
        return McChunkBody.ChunkContentHash(cx, cz, sess.MapW, sess.MapH, sess.Tiles, sess.Bases,
            sess.Props, sess.Biomes, sess.YGrid, sess.WaterTop, BlocksPerTile);
    }

    private void SendDisconnect(NetworkStream s, string reason)
    {
        try
        {
            // 1.21.1 登录阶段的 login_disconnect 仍是 JSON 文本组件（VarInt 长度 + UTF-8），
            // 不是 Play 阶段用的 NBT 组件；写错会让客户端解码出多余字节。
            string json = Newtonsoft.Json.JsonConvert.SerializeObject(new { text = reason ?? string.Empty });
            McWire.Send(s, McWire.Frame(0, b => McWire.WriteString(b, json)));
        }
        catch (Exception e)
        {
            WbMcBridge.Main.Log("[mc] disconnect send failed: " + e.Message);
        }
    }

    private static void SendPlayDisconnect(NetworkStream s, string reason)
    {
        try
        {
            McWire.Send(s, McWire.Frame(PlayDisconnect, b => WriteNbtTextComponent(b, reason)));
        }
        catch (Exception e)
        {
            WbMcBridge.Main.Log("[mc] play disconnect send failed: " + e.Message);
        }
    }

    /// <summary>1.21.1 网络文本组件：匿名 NBT 字符串根（type 8 + u16 modified UTF-8 长度 + bytes）。</summary>
    private static void WriteNbtTextComponent(Stream s, string text)
    {
        string value = text ?? string.Empty;
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > 65535) throw new InvalidDataException("Text component too long.");
        s.WriteByte(8);
        s.WriteByte((byte)(bytes.Length >> 8));
        s.WriteByte((byte)(bytes.Length & 0xFF));
        s.Write(bytes, 0, bytes.Length);
    }

    /// <summary>MC 用户名只留 1~16 个字母数字下划线；这个名字会直接写进 WorldBox 单位名。</summary>
    private static string SanitizeUsername(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return "player";
        }
        var sb = new StringBuilder(16);
        for (int i = 0; i < raw.Length && sb.Length < 16; i++)
        {
            char c = raw[i];
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_')
            {
                sb.Append(c);
            }
        }
        return sb.Length == 0 ? "player" : sb.ToString();
    }

    private static int FloorDiv(int a, int b)
    {
        int q = a / b;
        if ((a % b != 0) && ((a < 0) != (b < 0))) q--;
        return q;
    }

    /// <summary>play 阶段单帧上限（区块/自定义载荷在客户端侧也不需要更大）。</summary>
    private const int MaxPlayPacketBytes = 8 * 1024 * 1024;

    /// <summary>握手 / 状态 / 登录 / 配置阶段单帧上限，这些包都很小。</summary>
    private const int MaxHandshakePacketBytes = 64 * 1024;

    /// <summary>读一整帧，返回包 id 和剩余字段（body 读完即空）</summary>
    private static bool ReadPacket(Stream s, out int id, out MemoryStream body)
    {
        return ReadPacket(s, MaxPlayPacketBytes, out id, out body);
    }

    private static bool ReadPacket(Stream s, int maxLen, out int id, out MemoryStream body)
    {
        id = -1;
        body = null;
        int len;
        try
        {
            len = McWire.ReadVarInt(s);
        }
        catch (Exception e)
        {
            WbMcBridge.Main.Log("[mc] packet length read failed: " + e.Message);
            return false;
        }
        if (len <= 0 || len > maxLen)
        {
            return false;
        }

        byte[] buf = new byte[len];
        int read = 0;
        while (read < len)
        {
            int n = s.Read(buf, read, len - read);
            if (n <= 0)
            {
                return false;
            }
            read += n;
        }

        body = new MemoryStream(buf);
        id = McWire.ReadVarInt(body);
        return true;
    }
}
