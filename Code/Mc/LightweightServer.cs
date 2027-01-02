using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

using WbMcBridge;
using WbMcBridge.Mc;
using Position = WbMcBridge.Mc.EmbeddedPlayers.Position;

/// <summary>Local creative projection. Only the Unity thread publishes terrain and consumes positions.</summary>
public sealed partial class McServer
{
    private const int MaxConfigPackets = 32;
    const int PlayKeepAlive = 38;
    const int PlayChunkData = 39;               // level_chunk_with_light
    const int PlayChunkBatchStart = 13;         // 无字段
    const int PlayChunkBatchFinished = 12;      // VarInt 数量
    const int PlayGameEvent = 34;
    const int PlayAbilities = 56;
    const int PlayLogin = 43;
    const int PlayPlayerPosition = 64;
    const int PlayChunkCacheCenter = 84;        // update_view_position
    const int PlayViewDistance = 85;            // update_view_distance
    const int PlayWorldBorderInit = 37;         // initialize_world_border
    // ---- serverbound login/configuration ----
    const int LoginSuccessOut = 2;              // login clientbound game_profile
    const int SbLoginAck = 3;
    const int SbFinishConfiguration = 3;
    const int SbPlayCustomPayload = 18;         // serverbound play
    /// <summary>serverbound play `use_entity`：玩家左键/右键实体（攻击就是 action=1）</summary>
    const int SbPlayUseEntity = 22;
    const int ConfigCustomPayload = 1;          // clientbound configuration
    const int ConfigFinishConfiguration = 3;    // clientbound configuration，blob 的最后一帧
    const int SbConfigCustomPayload = 2;        // serverbound configuration

    // ---- serverbound play 包 id（同一张表）----
    const int SbAcceptTeleportation = 0;
    const int SbMovePos = 26;                   // double x,y,z + byte flags
    const int SbMovePosRot = 27;                // double x,y,z + float yaw,pitch + byte flags

    private readonly byte[] _configBlob;
    private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, Port);
    private readonly HashSet<TcpClient> _clients = new HashSet<TcpClient>();
    private readonly Dictionary<int, Position> _positions = new Dictionary<int, Position>();
    private readonly Dictionary<int, McPlayerActor.BorderCursor> _borders = new Dictionary<int, McPlayerActor.BorderCursor>();
    private readonly Dictionary<int, byte[]> _pendingBorders = new Dictionary<int, byte[]>();
    private volatile bool _running;
    private volatile Lazy<TerrainSource> _terrain;
    private long _connections, _sent = -1;
    private int _active;
    private float _next;

    public bool HasClients => Volatile.Read(ref _active) > 0;
    internal bool Running => _running;
    public McServer(string modFolder)
    {
        _configBlob = File.ReadAllBytes(Path.Combine(modFolder, "Resources", "registry_blob.bin"));
    }

    internal void Start()
    {
        _listener.Start();
        _running = true;
        new Thread(Accept) { IsBackground = true, Name = "WBMC lightweight" }.Start();
        Main.Log("[light] ready 127.0.0.1:" + Port);
    }

    internal void Stop()
    {
        _running = false;
        _listener.Stop();
        ResetWorld();
    }

    internal void ResetWorld()
    {
        lock (_clients)
        {
            foreach (var c in _clients) c.Close();
            _clients.Clear();
            foreach (int id in _positions.Keys) McPlayerActor.Remove(id);
            _positions.Clear();
            _borders.Clear();
            _pendingBorders.Clear();
            WbSnapshot.JavaFoci = null;
            _terrain = null;
            _sent = -1;
            _next = 0;
        }
        McPlayerActor.FlushRemoved();
    }

    internal bool ApplyPlayers()
    {
        lock (_clients)
        {
            if (_positions.Count == 0) WbSnapshot.JavaFoci = null;
            else
            {
                var copy = new Position[_positions.Count];
                _positions.Values.CopyTo(copy, 0);
                WbSnapshot.JavaFoci = copy;
                foreach (var p in copy) {
                    McPlayerActor.Set(p.Id, p.Name, p.X, p.Z, true);
                    if (!p.LiveView || _pendingBorders.ContainsKey(p.Id)) continue;
                    if (!_borders.TryGetValue(p.Id, out var cursor))
                        _borders[p.Id] = cursor = new McPlayerActor.BorderCursor();
                    var packet = cursor.Next(MapBox.instance, WbClock.Ms);
                    if (packet != null) _pendingBorders[p.Id] = packet;
                }
            }
        }
        return HasClients;
    }

    internal void InvalidateTerrain() { _terrain = null; }

    internal void Publish(WbFrame f, float now)
    {
        if (!HasClients) { _terrain = null; return; }
        if (_terrain != null && (f.seq == _sent || now < _next)) return;
        var copy = TerrainSource.Copy(f);
        int scale = BlocksPerTile;
        // Shared across connections. Resolve only on a connection thread.
        _terrain = new Lazy<TerrainSource>(() => new TerrainSource(copy, scale));
        _sent = f.seq;
        _next = now + 0.25f;
    }

    private void Accept()
    {
        while (_running)
        {
            try
            {
                var client = _listener.AcceptTcpClient();
                lock (_clients)
                {
                    if (!_running) { client.Close(); return; }
                    _clients.Add(client);
                }
                int id = (int)(Interlocked.Increment(ref _connections) & int.MaxValue);
                new Thread(() => Serve(client, id), 4 * 1024 * 1024)
                    { IsBackground = true, Name = "WBMC player " + id }.Start();
            }
            catch (Exception e)
            {
                if (!_running) return;
                Main.Log("[light] accept failed: " + e.Message);
                Thread.Sleep(250);
            }
        }
    }

    private void Serve(TcpClient client, int connId)
    {
        string who = "local";
        try
        {
            client.SendTimeout = 15000;
            who = client.Client.RemoteEndPoint.ToString();
            client.NoDelay = true;
            client.ReceiveTimeout = 30000;
            NetworkStream s = client.GetStream();

            int id;
            MemoryStream body;
            if (!ReadPacket(s, MaxHandshakePacketBytes, out id, out body) || id != 0)
            {
                Main.Log("[mc] " + who + ": bad handshake");
                return;
            }
            int protocol = McWire.ReadVarInt(body);
            McWire.ReadString(body, 256);
            body.ReadByte();
            body.ReadByte();
            int nextState = McWire.ReadVarInt(body);
            Main.Log(string.Format("[mc] {0}: handshake protocol={1} next={2}", who, protocol, nextState));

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

            if (nextState != 2) return;
            lock (BridgeSettings.SessionGate) Interlocked.Increment(ref _active);
            try { HandleLoginAndPlay(client, s, who, connId); }
            finally { Interlocked.Decrement(ref _active); }
        }
        catch (IOException e) { Main.Log("[light] " + who + " disconnected: " + e.Message); }
        catch (Exception e)
        {
            bool report;
            lock (_clients) report = _clients.Contains(client);
            if (report) Main.Log("[light] " + who + ": " + e);
        }
        finally
        {
            lock (_clients)
            {
                _clients.Remove(client);
                _positions.Remove(connId);
                _borders.Remove(connId);
                _pendingBorders.Remove(connId);
                McPlayerActor.Remove(connId);
            }
            client.Close();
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
                    + "\"players\":{\"max\":20,\"online\":" + Volatile.Read(ref _active) + "},"
                    + "\"description\":{\"text\":\"WorldBox (Lightweight)\"}}";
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

    private sealed class Session
    {
        public NetworkStream S;
        public TerrainSource Terrain;
        public McWorldBounds Bounds => Terrain.Bounds;
        public int CenterCx, CenterCz, Radius, SelfId, TeleportSeq, AwaitingTeleportId;
        public double PX, PY, PZ;
        public long LastAttackMs;
        public DhSession Dh;
        public readonly McEntitySync Entities = new McEntitySync();
        public readonly Dictionary<long, long> Hashes = new Dictionary<long, long>();
        public readonly Queue<long> Pending = new Queue<long>();
    }

    private void HandleLoginAndPlay(TcpClient client, NetworkStream s, string who, int connId)
    {
        int id;
        MemoryStream body;
        if (!ReadPacket(s, MaxHandshakePacketBytes, out id, out body) || id != 0)
        {
            Main.Log("[mc] " + who + ": expected login start");
            return;
        }
        string rawUsername = McWire.ReadString(body, 64);
        string username = SanitizeUsername(rawUsername);
        Guid uuid = Guid.NewGuid();
        McWire.Send(s, McWire.Frame(LoginSuccessOut, b =>
        {
            McWire.WriteUuid(b, uuid);
            McWire.WriteString(b, username);
            McWire.WriteVarInt(b, 0);   // properties
            b.WriteByte(0);             // strict error handling = false
        }));

        if (!ReadPacket(s, MaxHandshakePacketBytes, out id, out body) || id != SbLoginAck) return;
        // ---- Distant Horizons 会话 ----
        // 客户端在 configuration 阶段就可能来握手，所以先建会话；
        // `inPlay` 决定 DH 载荷封成 configuration 还是 play 的 custom_payload。
        bool inPlay = false;
        var dh = new DhSession(
            (channel, payload) => SendCustomPayload(s, inPlay ? PlayCustomPayload : ConfigCustomPayload, channel, payload), who);

        // ---- configuration：原样回放预生成的注册表字节流 ----
        // 帧顺序：select_known_packs → registry_data ×9 → update_tags → finish_configuration。
        // DH 的通道登记必须插在 finish_configuration **之前**：客户端一进 play 就会在
        // DhClientWorld 构造函数里发 SessionConfig，那时通道还没登记就会被 NeoForge 拒掉
        // （日志：Failed to send a message / NeoforgePluginPacketSender.sendToServer）。
        SendConfigBlobWithChannelRegister(s);
        Main.Log("[mc] " + who + ": sent " + _configBlob.Length + " bytes of configuration");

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
            else if (id == SbConfigCustomPayload)
            {
                HandleCustomPayload(dh, body);
            }
        }
        if (!finished)
        {
            Main.Log("[mc] " + who + ": client never finished configuration");
            return;
        }
        Main.Log("[mc] " + who + ": configuration done, entering play");

        for (int i = 0; _terrain == null && i < 300 && client.Connected; i++) Thread.Sleep(25);
        var source = _terrain;
        if (source == null)
        {
            Main.Log("[light] No map available for " + who);
            return;
        }
        inPlay = true;
        var sess = new Session { S = s, SelfId = connId, Dh = dh, Terrain = source.Value };
        sess.Entities.Viewer = connId;
        sess.Terrain.Spawn(out int x, out int y, out int z);
        McWire.Send(s, McWire.Frame(PlayLogin, b =>
        {
            byte[] login = McLoginBody.Build(connId, 1, BridgeSettings.LightView);
            b.Write(login, 0, login.Length);
        }));
        try
        {
            McWire.Send(s, McWire.Frame(PlayAbilities, b =>
            {
                b.WriteByte(0x0d); // invulnerable, may fly, creative
                McWire.WriteFloat(b, 0.05f);
                McWire.WriteFloat(b, 0.1f);
            }));
            McWire.Send(s, McWire.Frame(PlayGameEvent, b => { b.WriteByte(13); McWire.WriteFloat(b, 0); }));
            SendWorldBorder(sess);
            SendPosition(sess, x + 0.5, y, z + 0.5);
            SendViewHandshake(s);
            long keepAlive = WbClock.Ms, entities = 0;
            bool first = true;
            while (_running && client.Connected)
            {
                if (client.Client.Poll(0, SelectMode.SelectRead) && !s.DataAvailable) return;
                for (int i = 0; i < 64 && s.DataAvailable; i++)
                {
                    if (!ReadPacket(s, out id, out body)) return;
                    HandleServerbound(sess, id, body);
                }
                long now = WbClock.Ms;
                if (now - keepAlive >= 5000)
                {
                    McWire.Send(s, McWire.Frame(PlayKeepAlive, b => McWire.WriteLong(b, now)));
                    keepAlive = now;
                }
                var next = _terrain;
                if (next == null) return;
                bool changed = first || next != source;
                if (changed)
                {
                    source = next;
                    sess.Terrain = source.Value;
                    dh.Refresh(sess.Terrain.Lod);
                    dh.SendHandshake();
                    first = false;
                }
                dh.Pump();
                SyncChunks(sess, changed);
                if (now - entities >= EntityTickMs)
                {
                    entities = now;
                    var p = sess.Terrain.Player(connId, username, sess.PX, sess.PZ);
                    p.LiveView = sess.Entities.LiveViewActive;
                    byte[] border;
                    lock (_clients)
                    {
                        if (!_clients.Contains(client)) return;
                        _positions[connId] = p;
                        if (_pendingBorders.TryGetValue(connId, out border)) _pendingBorders.Remove(connId);
                    }
                    if (border != null) SendCustomPayload(s, PlayCustomPayload, LiveView.Channel, border);
                    var frame = Main.LatestFrame;
                    if (frame != null) sess.Terrain.Entities(sess.Entities, s, frame, sess.PX, sess.PY, sess.PZ);
                }
                Thread.Sleep(10);
            }
        }
        finally
        {
            sess.Entities.CloseAudio();
            LiveView.RemoveViewer(connId);
        }
    }

    private static void HandleServerbound(Session sess, int id, MemoryStream body)
    {
        switch (id)
        {
            case SbMovePos:
            case SbMovePosRot:
            {
                if (sess.AwaitingTeleportId != 0 || body.Length - body.Position < 24) return;
                double x = ReadDouble(body);
                double y = ReadDouble(body);
                double z = ReadDouble(body);
                if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y) ||
                    double.IsNaN(z) || double.IsInfinity(z))
                {
                    return;
                }

                if (!sess.Bounds.InSquare(x, z))
                {
                    SendPosition(sess, sess.PX, sess.PY, sess.PZ);
                    return;
                }
                if (y < -64)
                {
                    SendPosition(sess, x, sess.Terrain.Ground((int)Math.Floor(x), (int)Math.Floor(z)) + 1, z);
                    return;
                }
                sess.PX = x;
                sess.PY = y;
                sess.PZ = z;
                return;
            }
            case SbAcceptTeleportation:
                if (McWire.ReadVarInt(body) == sess.AwaitingTeleportId) sess.AwaitingTeleportId = 0;
                return;
            case SbPlayUseEntity:
                int target = McWire.ReadVarInt(body);
                if (McWire.ReadVarInt(body) != 1) return;
                long now = WbClock.Ms;
                if (now - sess.LastAttackMs < PlayerAttackIntervalMs) return;
                sess.LastAttackMs = now;
                long unit = sess.Entities.UnitOf(target);
                if (unit > 0) McPlayerActor.RequestHit(sess.SelfId, unit, PlayerAttackDamage);
                return;
            case SbPlayCustomPayload:
                HandleCustomPayload(sess.Dh, body, sess.Entities);
                return;
        }
    }

    private static void SyncChunks(Session sess, bool changed)
    {
        int x = (int)Math.Floor(sess.PX / 16), z = (int)Math.Floor(sess.PZ / 16);
        int radius = BridgeSettings.LightView;
        if (sess.Radius != radius || x != sess.CenterCx || z != sess.CenterCz || changed)
        {
            bool moved = sess.Radius == 0 || x != sess.CenterCx || z != sess.CenterCz;
            if (sess.Radius != radius)
                McWire.Send(sess.S, McWire.Frame(PlayViewDistance, b => McWire.WriteVarInt(b, radius)));
            sess.Radius = radius;
            sess.CenterCx = x;
            sess.CenterCz = z;
            if (moved) SendViewCenter(sess);

            var stale = new List<long>();
            foreach (var pair in sess.Hashes)
            {
                int cx = (int)(pair.Key >> 32), cz = (int)pair.Key;
                if (Math.Abs(cx - x) > radius || Math.Abs(cz - z) > radius ||
                    (changed && pair.Value != sess.Terrain.Hash(cx, cz))) stale.Add(pair.Key);
            }
            foreach (long key in stale) sess.Hashes.Remove(key);
            sess.Pending.Clear();
            var bounds = sess.Bounds;
            // Walk square rings from the player outwards, visiting each corner once.
            for (int r = 0; r <= radius; r++)
            for (int dx = -r; dx <= r; dx++)
            {
                int step = Math.Abs(dx) == r ? 1 : 2 * r;
                for (int dz = -r; dz <= r; dz += step)
                {
                    int cx = x + dx, cz = z + dz;
                    if (cx < bounds.MinChunkX || cx > bounds.MaxChunkX ||
                        cz < bounds.MinChunkZ || cz > bounds.MaxChunkZ) continue;
                    long key = ((long)cx << 32) | (uint)cz;
                    if (!sess.Hashes.ContainsKey(key)) sess.Pending.Enqueue(key);
                }
            }
        }
        int count = Math.Min(8, sess.Pending.Count);
        if (count == 0) return;
        McWire.Send(sess.S, McWire.Frame(PlayChunkBatchStart, null));
        for (int i = 0; i < count; i++)
        {
            long key = sess.Pending.Dequeue();
            int cx = (int)(key >> 32), cz = (int)key;
            byte[] chunk = sess.Terrain.PlayChunk(cx, cz);
            McWire.Send(sess.S, McWire.Frame(PlayChunkData, b => b.Write(chunk, 0, chunk.Length)));
            sess.Hashes[key] = sess.Terrain.Hash(cx, cz);
        }
        McWire.Send(sess.S, McWire.Frame(PlayChunkBatchFinished, b => McWire.WriteVarInt(b, count)));
    }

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
    private static void SendPosition(Session sess, double x, double y, double z)
    {
        sess.PX = x;
        sess.PY = y;
        sess.PZ = z;
        if (sess.TeleportSeq == int.MaxValue) sess.TeleportSeq = 0;
        int teleportId = sess.AwaitingTeleportId = ++sess.TeleportSeq;
        McWire.Send(sess.S, McWire.Frame(PlayPlayerPosition, b =>
        {
            McWire.WriteDouble(b, x);
            McWire.WriteDouble(b, y);
            McWire.WriteDouble(b, z);
            McWire.WriteFloat(b, 0);
            McWire.WriteFloat(b, 0);
            b.WriteByte(0);                    // flags: 全部绝对坐标（u8）
            McWire.WriteVarInt(b, teleportId);  // 单调递增的传送 ID
        }));
    }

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
            Main.Log("[mc] disconnect send failed: " + e.Message);
        }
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
            Main.Log("[mc] packet length read failed: " + e.Message);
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
