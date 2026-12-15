using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace WbMcBridge.Be.RakNet
{
    /// <summary>
    /// RakNet 监听器：一个 UDP socket、一条后台线程、一张"远端地址 → 会话"表。
    ///
    /// 线程模型：**收包、组包、发 ACK、发数据报、清理超时全在这一条线程里**，
    /// 会话状态不加锁。外部（Unity 主线程）只经 <see cref="Send"/> 把应用层消息塞进加锁队列。
    /// </summary>
    public sealed class RakNetListener
    {
        /// <summary>多久没收到包就丢掉这条会话</summary>
        public const int SessionTimeoutMs = 15000;

        /// <summary>握手阶段的门槛：OCR2 之后这段时间内必须连上，否则清掉</summary>
        public const int HandshakeTimeoutMs = 8000;

        /// <summary>应用层消息回调。**在监听线程里调用**，实现方自己决定要不要转线程。</summary>
        public delegate void MessageHandler(RakNetSession session, byte[] message);

        /// <summary>连接状态变化（连上 / 掉线），同样在监听线程里调用</summary>
        public delegate void SessionHandler(RakNetSession session);

        private sealed class Outgoing
        {
            public IPEndPoint To;
            public byte[] Data;
        }

        private readonly Dictionary<string, RakNetSession> _sessions = new Dictionary<string, RakNetSession>(StringComparer.Ordinal);
        private readonly Queue<Outgoing> _sendQueue = new Queue<Outgoing>();
        private readonly object _lock = new object();

        private readonly byte[] _buf = new byte[64 * 1024];
        private Socket _sock;
        private Thread _thread;
        private volatile bool _running;
        private long _nextReapMs;

        public long ServerGuid { get; private set; }

        /// <summary>ping 应答里的协议号 / 版本名 / MOTD / 人数</summary>
        public int Protocol = BeVersions.MaxKnownProtocol;
        public string VersionName = "26.70";
        public string Motd = "WorldBox";
        public string SubMotd = "WorldBox MC Bridge";
        public int MaxPlayers = 20;
        public int Port;

        public MessageHandler OnMessage;
        public SessionHandler OnJoin;
        public SessionHandler OnLeave;

        public bool Running { get { return _running; } }

        /// <summary>
        /// 监听线程每个循环回调一次（参数是毫秒时钟）。上层用它做限速发送，
        /// 免得反向依赖 BeServer。异常由 Loop 捕获，不会打掉线程。
        /// </summary>
        public Action<long> Tick;

        public int SessionCount
        {
            get
            {
                lock (_lock)
                {
                    return _sessions.Count;
                }
            }
        }

        public long BytesIn;
        public long BytesOut;
        public int SendErrors;
        public long DatagramsIn;
        public long DatagramsOut;

        public bool Start(int port, string bindAddress)
        {
            if (_running)
            {
                return true;
            }
            try
            {
                Port = port;
                ServerGuid = NewGuid();
                IPAddress bind = IPAddress.Any;
                if (!string.IsNullOrEmpty(bindAddress))
                {
                    IPAddress parsed;
                    if (IPAddress.TryParse(bindAddress, out parsed))
                    {
                        bind = parsed;
                    }
                }
                _sock = new Socket(bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                _sock.Bind(new IPEndPoint(bind, port));
                _sock.ReceiveTimeout = 20;
                _sock.SendBufferSize = 1 << 20;
                _sock.ReceiveBufferSize = 1 << 20;
                if (port == 0)
                {
                    Port = ((IPEndPoint)_sock.LocalEndPoint).Port;
                }

                _running = true;
                _thread = new Thread(Loop);
                _thread.IsBackground = true;
                _thread.Name = "WbBeRakNet";
                _thread.Start();
                BeLog.Info("[be] raknet listening on " + bind + ":" + Port + " guid=" + ServerGuid);
                return true;
            }
            catch (Exception e)
            {
                BeLog.Info("[be] raknet bind failed: " + e.Message);
                _running = false;
                return false;
            }
        }

        public void Stop()
        {
            _running = false;
            try
            {
                if (_sock != null)
                {
                    _sock.Close();
                }
            }
            catch (Exception e)
            {
                BeLog.Info("[be] raknet close: " + e.Message);
            }
            _sock = null;
            if (_thread != null && _thread.IsAlive)
            {
                try
                {
                    _thread.Join(500);
                }
                catch (Exception e)
                {
                    BeLog.Info("[be] raknet thread join: " + e.Message);
                }
            }
            _thread = null;
            lock (_lock)
            {
                _sessions.Clear();
                _sendQueue.Clear();
            }
        }

        /// <summary>线程安全：把一条应用层消息排给某条会话</summary>
        public void Send(RakNetSession session, byte[] message)
        {
            if (session == null || message == null)
            {
                return;
            }
            lock (_lock)
            {
                _sendQueue.Enqueue(new Outgoing { To = session.Remote, Data = message });
            }
        }

        /// <summary>线程安全：直接发一个离线包（不排队，立刻走 socket）</summary>
        private void SendRaw(IPEndPoint to, byte[] data, int len)
        {
            Socket s = _sock;
            if (s == null || data == null)
            {
                return;
            }
            try
            {
                s.SendTo(data, 0, len, SocketFlags.None, to);
                BytesOut += len;
            }
            catch (SocketException se)
            {
                // UDP 发送失败基本等同于对方没了，交给超时回收；错误码记一次方便排查
                SendErrors++;
                if (SendErrors == 1 || SendErrors % 1000 == 0)
                {
                    BeLog.Info("[be] raknet send error: " + se.SocketErrorCode + " (total " + SendErrors + ")");
                }
            }
            catch (ObjectDisposedException e)
            {
                SendErrors++;
                if (SendErrors == 1 || SendErrors % 1000 == 0)
                {
                    BeLog.Info("[be] raknet send after close: " + e.Message + " (total " + SendErrors + ")");
                }
            }
        }

        // ------------------------------------------------------------------

        private void Loop()
        {
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

            while (_running)
            {
                try
                {
                    long now = RakNetClock.Ms;
                    DrainSendQueue();
                    Pump(now);
                    Action<long> tick = Tick;
                    if (tick != null)
                    {
                        tick(now);
                    }
                    Reap(now);

                    int n;
                    try
                    {
                        n = _sock.ReceiveFrom(_buf, ref remote);
                    }
                    catch (SocketException se)
                    {
                        if (se.SocketErrorCode == SocketError.TimedOut || se.SocketErrorCode == SocketError.WouldBlock)
                        {
                            continue;
                        }
                        if (se.SocketErrorCode == SocketError.ConnectionReset)
                        {
                            continue;   // Windows 上 ICMP 不可达会报这个，忽略
                        }
                        BeLog.Info("[be] raknet recv error: " + se.SocketErrorCode);
                        continue;
                    }
                    if (n <= 0)
                    {
                        continue;
                    }
                    BytesIn += n;
                    DatagramsIn++;
                    Handle((IPEndPoint)remote, _buf, n, RakNetClock.Ms);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception e)
                {
                    // 一条畸形包不该把监听线程打掉
                    BeLog.Info("[be] raknet loop error: " + e.Message);
                }
            }
        }

        private void DrainSendQueue()
        {
            lock (_lock)
            {
                while (_sendQueue.Count > 0)
                {
                    Outgoing o = _sendQueue.Dequeue();
                    RakNetSession s;
                    if (o.To != null && _sessions.TryGetValue(Key(o.To), out s))
                    {
                        s.Enqueue(o.Data);
                    }
                }
            }
        }

        private void Pump(long now)
        {
            List<RakNetSession> list;
            lock (_lock)
            {
                if (_sessions.Count == 0)
                {
                    return;
                }
                list = new List<RakNetSession>(_sessions.Values);
            }
            for (int i = 0; i < list.Count; i++)
            {
                RakNetSession s = list[i];
                List<byte[]> dgs = s.BuildDatagrams(now);
                for (int k = 0; k < dgs.Count; k++)
                {
                    SendRaw(s.Remote, dgs[k], dgs[k].Length);
                    DatagramsOut++;
                }
                byte[] msg;
                while ((msg = s.DequeueOrdered()) != null)
                {
                    if (HandleFramed(s, msg))
                    {
                        continue;       // 是 RakNet 自己的控制包，不属于应用层
                    }
                    MessageHandler h = OnMessage;
                    if (h != null)
                    {
                        try
                        {
                            h(s, msg);
                        }
                        catch (Exception e)
                        {
                            BeLog.Info("[be] message handler error: " + e.Message);
                        }
                    }
                }
            }
        }

        private void Reap(long now)
        {
            if (now < _nextReapMs)
            {
                return;
            }
            _nextReapMs = now + 1000;

            List<IPEndPoint> dead = null;
            lock (_lock)
            {
                if (_sessions.Count == 0)
                {
                    return;
                }
                foreach (var kv in _sessions)
                {
                    RakNetSession s = kv.Value;
                    long limit = s.Connected ? SessionTimeoutMs : HandshakeTimeoutMs;
                    if (now - s.LastRecvMs > limit)
                    {
                        if (dead == null)
                        {
                            dead = new List<IPEndPoint>();
                        }
                        dead.Add(s.Remote);
                    }
                }
                for (int i = 0; dead != null && i < dead.Count; i++)
                {
                    RakNetSession s = _sessions[Key(dead[i])];
                    _sessions.Remove(Key(dead[i]));
                    SessionHandler h = OnLeave;
                    if (h != null)
                    {
                        try
                        {
                            h(s);
                        }
                        catch (Exception e)
                        {
                            BeLog.Info("[be] leave handler error: " + e.Message);
                        }
                    }
                    BeLog.Info("[be] session timeout " + dead[i]);
                }
            }
        }

        // ------------------------------------------------------------------

        /// <summary>
        /// 处理装在帧里的 RakNet 控制包。返回 true 表示这条消息已经被 RakNet 自己吃掉，不该交给应用层。
        ///
        /// 出处在 <see href="https://minecraft.wiki/w/RakNet#Handshake_sequence"/> 原话：
        /// "Connection Request, Connection Request Accepted, and New Incoming Connection are
        /// themselves carried inside frames." —— 也就是说 OCR2/Reply2 之后，
        /// 0x09 不再是裸 UDP 包，而是帧体；只看首字节会把它们当成 Bedrock 批次。
        /// </summary>
        private bool HandleFramed(RakNetSession s, byte[] msg)
        {
            if (msg == null || msg.Length < 1)
            {
                return true;
            }
            BeLog.Info("[be] framed id=0x" + msg[0].ToString("x2") + " len=" + msg.Length + " from " + s.Remote);
            switch (msg[0])
            {
                case RakNetIds.ConnectionRequest:
                    {
                        long guid, time;
                        if (!RakNetOffline.TryParseConnectionRequest(msg, msg.Length, out guid, out time))
                        {
                            BeLog.Info("[be] bad ConnectionRequest from " + s.Remote);
                            return true;
                        }
                        byte[] acc = RakNetOffline.BuildConnectionRequestAccepted(s.Remote, time, RakNetClock.Ms);
                        s.Enqueue(acc);
                        return true;
                    }

                case RakNetIds.NewIncomingConnection:
                    {
                        int consumed;
                        if (!RakNetOffline.TryParseNewIncomingConnection(msg, msg.Length, out consumed))
                        {
                            BeLog.Info("[be] bad NewIncomingConnection from " + s.Remote);
                            return true;
                        }
                        if (!s.Connected)
                        {
                            s.Connected = true;
                            SessionHandler h = OnJoin;
                            if (h != null)
                            {
                                try
                                {
                                    h(s);
                                }
                                catch (Exception e)
                                {
                                    BeLog.Info("[be] join handler error: " + e.Message);
                                }
                            }
                            BeLog.Info("[be] connected " + s.Remote + " mtu=" + s.Mtu);
                        }
                        return true;
                    }

                case RakNetIds.ConnectedPing:
                    {
                        // 大端：RakNet 这一层全是 BE，不能拿 BeWriter 写
                        if (msg.Length >= 9)
                        {
                            byte[] pong = new byte[1 + 8 + 8];
                            pong[0] = RakNetIds.ConnectedPong;
                            RakNetWire.WriteI64BE(pong, 1, RakNetWire.ReadI64BE(msg, 1));
                            RakNetWire.WriteI64BE(pong, 9, RakNetClock.Ms);
                            s.Enqueue(pong);
                        }
                        return true;
                    }

                case RakNetIds.DisconnectionNotification:
                    Drop(s.Remote);
                    return true;
            }
            return false;
        }

        private readonly long[] _lastOfflineLog = new long[256];

        /// <summary>未连接 ping 收到过多少次（客户端发不发现得到服务器，全看这个数）</summary>
        public long Pings;

        /// <summary>各种离线包收到过多少次（索引是包 id）</summary>
        public readonly long[] OfflineSeen = new long[256];

        private void LogOffline(IPEndPoint from, byte id, int len)
        {
            OfflineSeen[id]++;
            if (id == RakNetIds.UnconnectedPing || id == RakNetIds.UnconnectedPingOpenConnections)
            {
                Pings++;
            }
            long now = RakNetClock.Ms;
            if (now - _lastOfflineLog[id] < 1000)
            {
                return;
            }
            _lastOfflineLog[id] = now;
            BeLog.Info("[be] offline id=0x" + id.ToString("x2") + " len=" + len + " from " + from
                + " (累计 " + OfflineSeen[id] + ")");
        }

        private void Handle(IPEndPoint from, byte[] d, int len, long now)
        {
            if (len < 1)
            {
                return;
            }

            if (!RakNetOffline.IsOffline(d, len))
            {
                RakNetSession sess;
                lock (_lock)
                {
                    _sessions.TryGetValue(Key(from), out sess);
                }
                if (sess == null)
                {
                    // 没握过手就直接发已连接数据报：丢弃
                    return;
                }
                sess.OnDatagram(d, len, now);
                return;
            }

            // 离线包：每种包 1 秒最多记一行。没有这一行的话，"客户端根本没连过来"和
            // "连过来了但我没记"在日志里长得一模一样，没法查。
            LogOffline(from, d[0], len);

            switch (d[0])
            {
                case RakNetIds.UnconnectedPing:
                case RakNetIds.UnconnectedPingOpenConnections:
                    {
                        long time, guid;
                        if (!RakNetOffline.TryParsePing(d, len, out time, out guid))
                        {
                            return;
                        }
                        string motd = RakNetOffline.BuildMotd(Protocol, VersionName, SessionCount, MaxPlayers,
                            ServerGuid, SubMotd, Port, Port);
                        byte[] pong = RakNetOffline.BuildPong(time, ServerGuid, motd);
                        SendRaw(from, pong, pong.Length);
                        DatagramsOut++;
                        return;
                    }

                case RakNetIds.OpenConnectionRequest1:
                    {
                        byte protocol;
                        int mtu;
                        if (!RakNetOffline.TryParseOcr1(d, len, out protocol, out mtu))
                        {
                            return;
                        }
                        if (protocol != RakNetWire.ProtocolVersion)
                        {
                            byte[] bad = RakNetOffline.BuildIncompatible(RakNetWire.ProtocolVersion, ServerGuid);
                            SendRaw(from, bad, bad.Length);
                            return;
                        }
                        if (mtu > RakNetWire.MaxMtu)
                        {
                            mtu = RakNetWire.MaxMtu;
                        }
                        byte[] reply = RakNetOffline.BuildReply1(ServerGuid, mtu);
                        SendRaw(from, reply, reply.Length);
                        DatagramsOut++;
                        return;
                    }

                case RakNetIds.OpenConnectionRequest2:
                    {
                        int mtu;
                        long guid;
                        if (!RakNetOffline.TryParseOcr2(d, len, out mtu, out guid))
                        {
                            return;
                        }
                        if (mtu < RakNetWire.LowerMtu)
                        {
                            mtu = RakNetWire.LowerMtu;
                        }
                        if (mtu > RakNetWire.MaxMtu)
                        {
                            mtu = RakNetWire.MaxMtu;
                        }
                        RakNetSession sess = GetOrCreate(from, now);
                        sess.Mtu = mtu;

                        byte[] reply = RakNetOffline.BuildReply2(ServerGuid, from, mtu);
                        SendRaw(from, reply, reply.Length);
                        DatagramsOut++;
                        return;
                    }

                case RakNetIds.ConnectionRequest:
                    {
                        long guid, time;
                        if (!RakNetOffline.TryParseConnectionRequest(d, len, out guid, out time))
                        {
                            return;
                        }
                        RakNetSession sess = GetOrCreate(from, now);
                        sess.LastRecvMs = now;
                        byte[] acc = RakNetOffline.BuildConnectionRequestAccepted(from, time, now);
                        SendRaw(from, acc, acc.Length);
                        DatagramsOut++;
                        return;
                    }

                case RakNetIds.NewIncomingConnection:
                    {
                        int consumed;
                        RakNetSession sess = GetOrCreate(from, now);
                        sess.LastRecvMs = now;
                        if (sess.Connected)
                        {
                            return;
                        }
                        if (!RakNetOffline.TryParseNewIncomingConnection(d, len, out consumed))
                        {
                            return;
                        }
                        sess.Connected = true;
                        SessionHandler h = OnJoin;
                        if (h != null)
                        {
                            try
                            {
                                h(sess);
                            }
                            catch (Exception e)
                            {
                                BeLog.Info("[be] join handler error: " + e.Message);
                            }
                        }
                        BeLog.Info("[be] connected " + from + " mtu=" + sess.Mtu);
                        return;
                    }

                case RakNetIds.DisconnectionNotification:
                    {
                        Drop(from);
                        return;
                    }

                default:
                    // 0x1e/0x1f 之类的探活、query，先不管
                    return;
            }
        }

        private RakNetSession GetOrCreate(IPEndPoint from, long now)
        {
            string key = Key(from);
            lock (_lock)
            {
                RakNetSession s;
                if (_sessions.TryGetValue(key, out s))
                {
                    return s;
                }
                s = new RakNetSession(from);
                s.LastRecvMs = now;
                _sessions[key] = s;
                return s;
            }
        }

        private void Drop(IPEndPoint from)
        {
            string key = Key(from);
            RakNetSession s;
            lock (_lock)
            {
                if (!_sessions.TryGetValue(key, out s))
                {
                    return;
                }
                _sessions.Remove(key);
            }
            SessionHandler h = OnLeave;
            if (h != null)
            {
                try
                {
                    h(s);
                }
                catch (Exception e)
                {
                    BeLog.Info("[be] leave handler error: " + e.Message);
                }
            }
            BeLog.Info("[be] disconnected " + from);
        }

        private static string Key(IPEndPoint ep)
        {
            return ep.Address.ToString() + ":" + ep.Port;
        }

        private static long NewGuid()
        {
            var rnd = new Random(Environment.TickCount ^ Guid.NewGuid().GetHashCode());
            long v = ((long)rnd.Next() << 32) | (uint)rnd.Next();
            if (v == 0)
            {
                v = 1;
            }
            return v;
        }
    }
}
