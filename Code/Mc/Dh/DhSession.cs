using System;
using System.Collections.Generic;
using System.IO;

namespace WbMcBridge
{
    /// <summary>
    /// 每条连接一份的 Distant Horizons 会话（3.4.1 / 协议 17），报文格式见仓库根目录 PROTOCOL-DH.md。
    ///
    /// 无状态也能跑：DH 客户端连上后自己发 `RequestLevelInitMessage`，所以我们不在登录时主动打招呼，
    /// 只是在它问的时候按顺序回。整条会话只做三件事：
    ///
    ///   1. `RequestLevelInit`(3) → `LevelInit`(2) **紧接着** `SessionConfig`(4)
    ///      （顺序不能反：只回 LevelInit 的话客户端停在 LEVELS_ONLY，永远不会请求 LOD）
    ///   2. `FullDataSourceRequest`(7) → `DhLodSource` 采样 + `DhLodEncoder.Encode` →
    ///      `FullDataSplit`(10) × N（第一片 isFirst=true）→ `FullDataSourceResponse`(8)
    ///   3. `Cancel`(5) 和所有不认识的 id 一律忽略（协议号不对的包在 <see cref="DhWire.TryOpen"/> 就被丢掉）
    ///
    /// 编码结果按 (sectionPos, 帧序号) 缓存：地形没变时重复请求直接复用，
    /// 否则客户端一次要几十个 section，每个 tick 重新编码会把连接线程卡住。
    ///
    /// 线程模型：只在连接自己的服务端线程上被调用，`_send` 也是往同一个流里写，
    /// 所以和 McServer 现有发包一样，不需要额外加锁。
    /// </summary>
    internal sealed class DhSession
    {
        /// <summary>
        /// 缓存的 section 上限；超了就整批丢掉（地形一变本来也要重算）。
        /// 一个 section 编码后 30~40 KB，256 个 ≈ 10 MB —— detail 6 下已经覆盖 4096 个区块，
        /// 远比 DH 的请求半径大。
        /// </summary>
        private const int MaxCachedSections = 256;

        private readonly Action<string, byte[]> _send;
        private readonly string _who;
        private readonly Dictionary<long, byte[]> _cache = new Dictionary<long, byte[]>();

        private DhLodView _view;
        private long _cacheSeq = long.MinValue;
        private long _seqUnixMs;
        private int _nextBufferId = 1;
        private bool _initLogged;
        private bool _handshakeSent;
        private readonly HashSet<int> _seenMessageIds = new HashSet<int>();

        /// <summary>服务过多少 section（日志/排查用）</summary>
        public long SectionsServed { get; private set; }

        public DhSession(Action<string, byte[]> send, string who)
        {
            if (send == null)
            {
                throw new ArgumentNullException(nameof(send));
            }

            _send = send;
            _who = who;
        }

        /// <summary>发一条 distanthorizons:msg 载荷</summary>
        private void SendDh(byte[] payload)
        {
            _send(DhWire.Channel, payload);
        }

        /// <summary>
        /// 发 `minecraft:register`，把 DH 通道登记进客户端的 ad-hoc 通道表。
        ///
        /// NeoForge 客户端对自定义载荷有两道校验：S→C 的包要能查到注册，C→S 的 send 也要能查到
        /// （`NetworkRegistry.checkPacket` / `hasChannel`）。它留了一个后门：
        /// 收到 `minecraft:register` 就把通道塞进 ad-hoc 集合，绕过静态注册
        /// （`NetworkRegistry.onMinecraftRegister`）。Bukkit 插件端能跟 NeoForge 客户端通，
        /// 靠的就是服务端注册 outgoing channel 后下发的这个包。
        ///
        /// 载荷格式是 Dinnerbone 通道表：一个字符串，通道名用 \0 分隔（末尾也要有一个）。
        /// </summary>
        private void SendRegister()
        {
            var ms = new MemoryStream();
            McWire.WriteString(ms, DhWire.Channel + "\0");
            _send("minecraft:register", ms.ToArray());
        }

        // ------------------------------------------------------------------
        // 帧数据
        // ------------------------------------------------------------------

        /// <summary>地形变了就换视图；帧序号一变就把 section 缓存整批作废</summary>
        public void Refresh(DhLodView view)
        {
            _view = view;
            if (view == null)
            {
                return;
            }

            if (view.Seq != _cacheSeq)
            {
                _cache.Clear();
                _cacheSeq = view.Seq;
                _seqUnixMs = NowUnixMs();
            }
        }

        // ------------------------------------------------------------------
        // 报文
        // ------------------------------------------------------------------

        /// <summary>处理一条 DH 通道载荷；返回 false 表示根本不是 DH 包（协议号不对 / 太短）</summary>
        public bool TryHandle(byte[] payload)
        {
            int messageId;
            MemoryStream body;
            if (!DhWire.TryOpen(payload, out messageId, out body))
            {
                return false;
            }

            if (_seenMessageIds.Add(messageId))
            {
                Main.Log("[dh] " + _who + ": 收到消息 id=" + messageId + " (" + NameOf(messageId) + ")");
            }

            switch (messageId)
            {
                case DhWire.MsgRequestLevelInit:
                    HandleRequestLevelInit(body);
                    break;
                case DhWire.MsgFullDataSourceRequest:
                    HandleDataSourceRequest(body);
                    break;
                case DhWire.MsgCancel:
                case DhWire.MsgSessionConfig:       // 客户端自己那一份协商值，服务端按自己的发
                case DhWire.MsgCloseReason:
                case DhWire.MsgCodecCrash:
                    break;
                default:
                    // 8/9/10 是 S→C，6 我们自己发；其余未知 id 一律忽略
                    break;
            }

            return true;
        }

        /// <summary>
        /// 主动发 LevelInit + SessionConfig（每条连接一次）。
        /// DH 客户端进服时先把自己的 `SessionConfigMessage` 发过来、然后就停在
        /// 「等服务端给 level key」的状态（`DhClientWorld.ensureLevelKeyWhenAvailable`），
        /// 只被动应答会让它一直等下去，所以第一帧采到之后就主动打一声招呼。
        /// </summary>
        public void SendHandshake()
        {
            if (_handshakeSent)
            {
                return;
            }

            _handshakeSent = true;
            SendInit();
        }

        private void SendInit()
        {
            string levelKey = LevelKey();

            // 顺序：先登记通道，再发 DH 报文，否则 NeoForge 客户端会把我们的包当未注册载荷拒掉
            SendRegister();
            SendDh(DhWire.LevelInit(Dimension, ServerKey, levelKey, NowUnixMs()));
            // 必须紧跟着发，客户端收到 SessionConfig 才进 FULL 状态开始要 LOD
            SendDh(DhWire.SessionConfig());

            if (!_initLogged)
            {
                _initLogged = true;
                Main.Log("[dh] " + _who + ": 已下发 LevelInit + SessionConfig (key=" + levelKey + ")");
            }
        }

        private void HandleRequestLevelInit(MemoryStream body)
        {
            string dimension;
            try
            {
                dimension = DhWire.ReadString(body);   // 客户端报的维度；我们只有主世界，不回显
            }
            catch (EndOfStreamException)
            {
                return;
            }

            // 客户端主动问就再答一次（幂等）
            SendInit();
        }

        private static string NameOf(int messageId)
        {
            switch (messageId)
            {
                case DhWire.MsgCloseReason: return "CloseReason";
                case DhWire.MsgLevelInit: return "LevelInit";
                case DhWire.MsgRequestLevelInit: return "RequestLevelInit";
                case DhWire.MsgSessionConfig: return "SessionConfig";
                case DhWire.MsgCancel: return "Cancel";
                case DhWire.MsgException: return "Exception";
                case DhWire.MsgFullDataSourceRequest: return "FullDataSourceRequest";
                case DhWire.MsgFullDataSourceResponse: return "FullDataSourceResponse";
                case DhWire.MsgFullDataPartialUpdate: return "FullDataPartialUpdate";
                case DhWire.MsgFullDataSplit: return "FullDataSplit";
                case DhWire.MsgCodecCrash: return "CodecCrash";
                default: return "unknown";
            }
        }

        private void HandleDataSourceRequest(MemoryStream body)
        {
            int futureId;
            string levelName;
            long sectionPos;
            if (!DhWire.TryReadDataSourceRequest(body, out futureId, out levelName, out sectionPos))
            {
                return;
            }

            if (_view == null || !_view.IsReady)
            {
                // 世界还没采到一帧：回一个白名单异常让客户端稍后重试，
                // 不能回空 section（那会把「没数据」写进客户端缓存）
                SendRejected(futureId, levelName);
                return;
            }

            byte[] dto;
            try
            {
                dto = GetSection(sectionPos);
            }
            catch (Exception e)
            {
                // 采样/编码出错就按协议回异常，别发半截字节（解码异常会让客户端关掉整条 DH 会话）
                Main.Log("[dh] " + _who + ": encode section " + Describe(sectionPos) + " failed: " + e.Message);
                SendRejected(futureId, levelName);
                return;
            }

            int bufferId = NextBufferId();
            int offset = 0;
            bool first = true;
            while (offset < dto.Length)
            {
                int n = Math.Min(DhWire.SplitSizeMax, dto.Length - offset);
                SendDh(DhWire.Split(bufferId, dto, offset, n, first));
                first = false;
                offset += n;
            }

            // 分片全部发完才发 response：客户端收到 response 时才去拼解码
            SendDh(DhWire.DataSourceResponse(futureId, bufferId));

            SectionsServed++;
            if (SectionsServed <= 4)
            {
                Main.Log("[dh] " + _who + ": section " + Describe(sectionPos) + " level='" + levelName
                    + "' -> " + dto.Length + " B in " + ((dto.Length + DhWire.SplitSizeMax - 1) / DhWire.SplitSizeMax)
                    + " split(s)");
            }
        }

        private void SendRejected(int futureId, string levelName)
        {
            // 2 = RequestRejectedException（EXCEPTION_LIST 里唯一允许「暂时没数据」的）
            SendDh(DhWire.Exception(futureId, 2, "worldbox: no lod data for '" + (levelName ?? "") + "' yet"));
        }

        // ------------------------------------------------------------------
        // 编码与缓存
        // ------------------------------------------------------------------

        private byte[] GetSection(long sectionPos)
        {
            byte[] bytes;
            if (_cache.TryGetValue(sectionPos, out bytes))
            {
                return bytes;
            }

            if (_cache.Count >= MaxCachedSections)
            {
                _cache.Clear();
            }

            bytes = DhLodEncoder.Encode(sectionPos, DhLodSource.Sampler(_view, sectionPos), DhLodSource.Mapping, _seqUnixMs);
            _cache[sectionPos] = bytes;
            return bytes;
        }

        private int NextBufferId()
        {
            int id = _nextBufferId;
            _nextBufferId = _nextBufferId >= int.MaxValue ? 1 : _nextBufferId + 1;
            return id;
        }

        // ------------------------------------------------------------------
        // 常量
        // ------------------------------------------------------------------

        /// <summary>我们只有主世界</summary>
        private const string Dimension = "minecraft:overworld";

        /// <summary>固定服务端标识，用来让客户端把 LOD 缓存挂在这个 key 下面</summary>
        private const string ServerKey = "worldbox";

        /// <summary>
        /// levelKey 带地图尺寸：换图/开新世界时 key 一变，客户端那边的旧 LOD 缓存自然失效，
        /// 不会把旧地形的远景继续画在新地图上。
        /// </summary>
        private string LevelKey()
        {
            if (_view == null || _view.W <= 0 || _view.H <= 0)
            {
                return ServerKey;
            }

            return ServerKey + "_" + _view.W + "x" + _view.H;
        }

        private static long NowUnixMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        private static string Describe(long sectionPos)
        {
            return "detail=" + DhLodEncoder.Detail(sectionPos)
                + " (" + DhLodEncoder.PosX(sectionPos) + "," + DhLodEncoder.PosZ(sectionPos) + ")";
        }
    }
}
