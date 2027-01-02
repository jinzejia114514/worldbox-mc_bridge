using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

/// <summary>
/// 把 WorldBox 的单位同步成玩家附近的 MC 生物（按资产映射外观和命名牌）。
///
/// 每个连接一个实例。只同步玩家附近一定范围内、活着的单位，
/// 数量有上限；单位死亡或走远就 remove_entities，走回来会重新生成。
/// </summary>
public sealed partial class McEntitySync
{
    private sealed class Spawned
    {
        public int EntityId;

        /// <summary>客户端当前的位置基准（= 我们最后一次发出去的那一点，已量化到 1/4096 格）</summary>
        public double X;
        public double Y;
        public double Z;

        /// <summary>当前朝向（度）；转身是逐步转的，不直接跳到目标</summary>
        public float Yaw;

        /// <summary>上一次发出去的头部朝向字节，用来判断要不要重发 rotate_head</summary>
        public byte HeadByte;

        /// <summary>平滑后的位置（这一 tick 真正发出去的点）</summary>
        public double SampleX;
        public double SampleY;
        public double SampleZ;
        public bool HasSample;

        /// <summary>死亡动画放完之前先别删实体（WbClock.Ms 时间点，0 = 没在死）</summary>
        public long DyingUntil;

        /// <summary>客户端当前村民类型；-1 = 生成时不是村民，不参与人类村民外观更新</summary>
        public int VillagerType = -1;

        /// <summary>客户端当前收到的村民职业，用于职业变化时只增量补发元数据</summary>
        public int VillagerProfession;

        /// <summary>客户端当前收到的幼年标记（出生默认 false），用于长大后只补发一次 true→false</summary>
        public bool Baby;

        /// <summary>当前实体是否是 LiveView 的 interaction 公告板（无插件连接保持 false）。</summary>
        public bool IsLiveView;
        public readonly ActorDetails Details = new ActorDetails();
        public byte[] View;
        public bool Flip;
        public float Height, Width;
        public int Hp, MaxHp;
    }

    /// <summary>
    /// 死亡动画在客户端留多久（毫秒）。客户端 `deathTime` 从 0 数到 20 tick（1 秒），
    /// 多留半秒，免得刚好卡在最后一帧被删掉。
    /// </summary>
    private const int DyingMs = 1500;
    private const int LiveCustomPayloadPacket = 25;
    private const int InteractionEntityType = 56;

    /// <summary>
    /// 位置平滑系数：每 tick 朝采样点走掉差距的百分之多少。
    /// 0.35 ≈ 时间常数 2.5 个 tick（120 ms），足够抹平 20/21 Hz 的节拍差，
    /// 又不会让单位明显拖在后面。
    /// </summary>
    private const double SmoothFactor = 0.35;

    /// <summary>平滑位置和采样点差不到这么近就直接贴上去（格）</summary>
    private const double SnapDistance = 0.01;

    /// <summary>每 tick 最多转多少度。转身太急的话兔子会像抽搐</summary>
    private const float MaxTurnPerTick = 30f;

    /// <summary>横向位移超过这个值（格）才算"在走"，才更新朝向</summary>
    private const double TurnThreshold = 0.03;

    /// <summary>角度归一到 [-180,180]</summary>
    private static float WrapDegrees(float a)
    {
        a = a % 360f;
        if (a > 180f) a -= 360f;
        if (a < -180f) a += 360f;
        return a;
    }

    private readonly Dictionary<long, Spawned> _byUnit = new Dictionary<long, Spawned>();
    private readonly Dictionary<int, long> _byEntity = new Dictionary<int, long>();

    /// <summary>
    /// 已经处理过的事件轮次（<see cref="WbEvent.gen"/>）。WorldBox 那边的事件窗口
    /// 会保留最近几轮，这里记住处理到哪一轮，避免同一发受击被重播。
    /// </summary>
    private long _lastEventRound;

    private List<WbShot> _lastShots;
    private List<WbBlast> _lastBlasts;
    private List<WbFirework> _lastFireworks;
    private List<WbSound> _lastSounds;
    private static int _tornadoPacketLogs;

    private struct LingerBlast
    {
        public double X, Y, Z;
        public float Radius;
        public long UntilMs;
        public long NextMs;
    }

    private readonly List<LingerBlast> _lingering = new List<LingerBlast>();

    private struct TornadoSpawn
    {
        public int EntityId;
        public double X, Y, Z;
        public double SampleX, SampleY, SampleZ;
        public bool HasSample;
        public long LastMs;
        public float Height, Width;
        public byte[] View;
        public bool Flip;
        public long Gen;
    }

    private readonly Dictionary<int, TornadoSpawn> _tornadoEntities =
        new Dictionary<int, TornadoSpawn>();
    private long _tornadoGen;

    private const int MaxForwardedAudioStreams = 24;
    private long _audioCursor = long.MinValue;
    private readonly HashSet<int> _audioStreams = new HashSet<int>();
    private readonly List<WbAudioStreams.Packet> _audioBatch = new List<WbAudioStreams.Packet>();
    private bool _audioForwardLogged;
    private bool _audioRejectLogged;
    private bool _audioChunkLogged;
    private bool _audioOwnSkipped;
    private static int _liveViewers;

    private struct AudioViewer
    {
        public double TileX;
        public double TileY;
        public double RadiusTiles;
    }

    private static readonly object AudioViewerGate = new object();
    private static readonly Dictionary<McEntitySync, AudioViewer> AudioViewers =
        new Dictionary<McEntitySync, AudioViewer>();

    /// <summary>当前是否有任一 LiveView 玩家在声音所在的世界格附近，避免拦截全图远处声音。</summary>
    public static bool AnyAudioViewerNearTile(double tileX, double tileY)
    {
        lock (AudioViewerGate)
        {
            foreach (AudioViewer viewer in AudioViewers.Values)
            {
                double dx = tileX - viewer.TileX;
                double dy = tileY - viewer.TileY;
                if (dx * dx + dy * dy <= viewer.RadiusTiles * viewer.RadiusTiles)
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>任意一条连接完成了 wbmc:view 握手；生物音效据此启用运行时 FMOD 采集。</summary>
    public static bool AnyLiveViewers { get { return Volatile.Read(ref _liveViewers) > 0; } }

    /// <summary>客户端是否通过 wbmc:view 通道完成了 LiveView 握手。</summary>
    private bool _liveViewActive, _sentAppearance, _actorDetails;
    private int _playerUpdates;

    /// <summary>连接线程写入：该会话的 MC 实体号，作为玩家皮肤帧的 viewer key。</summary>
    public int Viewer;

    public bool LiveViewActive { get { return _liveViewActive; } }

    private int _nextId = 1_000_000;

    /// <summary>
    /// 世界盒子 tile y → MC 方块 z。
    /// 世界盒子的 tile y 越大越靠屏幕上方（北，`WorldTile.posV` 用的是 Unity 朝上的 y），
    /// MC 的 +z 是南，所以这里要翻一次：y=0（最南一行的格子）落在 MC 最后一行。
    /// </summary>
    private static double BlockZFromTileY(double tileY, int mapH, int blocksPerTile)
    {
        return (mapH - tileY) * blocksPerTile;
    }

    public int Count { get { return _byUnit.Count; } }

    /// <summary>
    /// 处理 wbmc:view 的回包：1 字节 0 表示客户端插件完成握手；op 2 的 4099 字节
    /// 只接受本会话的玩家皮肤帧（item = 0），最多三帧。
    /// </summary>
    public void Accept(byte[] data)
    {
        if (data == null)
        {
            return;
        }
        if (data.Length == 1 && data[0] == 0)
        {
            if (!_liveViewActive)
            {
                _liveViewActive = true;
                _sentAppearance = false;
                Interlocked.Increment(ref _liveViewers);
                _audioCursor = WbAudioStreams.Latest;
                WbMcBridge.Main.Log("[view] client handshake active, interaction sprites and PCM audio enabled");
            }
            WbMcBridge.LiveView.Ping();
            return;
        }
        if (_liveViewActive && data.Length == 1 && data[0] == 12 && !_actorDetails)
        {
            _actorDetails = true;
            _sentAppearance = false;
            WbMcBridge.LiveView.PingDetails();
            return;
        }
        if (_liveViewActive && data.Length == 1 && data[0] == 11)
        {
            _cloudRenderer = true;
            return;
        }
        if (!_liveViewActive || data.Length != WbMcBridge.LiveView.Bytes + 3 || data[0] != 2)
        {
            return;
        }
        int item = ((data[1] & 0xFF) << 8) | (data[2] & 0xFF);
        if (item == 0 && Viewer > 0 && _playerUpdates < 3)
        {
            _playerUpdates++;
            WbMcBridge.LiveView.Receive(data, Viewer);
        }
    }

    /// <summary>清空（换图/退出时把已生成的生物都去掉）</summary>
    public void Clear(Stream s)
    {
        if (_liveViewActive)
        {
            foreach (int streamId in _audioStreams)
            {
                SendAudioEnd(s, streamId);
            }
        }
        _audioStreams.Clear();
        _audioCursor = WbAudioStreams.Latest;
        lock (AudioViewerGate)
        {
            AudioViewers.Remove(this);
        }
        var removeIds = new List<int>(_byEntity.Keys);
        foreach (TornadoSpawn tornado in _tornadoEntities.Values)
        {
            removeIds.Add(tornado.EntityId);
        }
        if (removeIds.Count > 0)
        {
            McWire.Send(s, McWire.Frame(McEntityBody.PlayRemoveEntities,
                b => { byte[] d = McEntityBody.RemoveEntities(removeIds); b.Write(d, 0, d.Length); }));
        }
        _byUnit.Clear();
        _byEntity.Clear();
        _tornadoEntities.Clear();
        _lastShots = null;
        _lastBlasts = null;
        _lastFireworks = null;
        _lastSounds = null;
        _lingering.Clear();
        _clouds.Clear();
        if (_cloudRenderer) SendCloud(s, BlastKind.Ordinary, 0, 0, 0, 0);
    }

    /// <summary>连接结束时调用一次：撤销该连接的插件计数，之后新的生物音效不再启动 FMOD 采集。</summary>
    public void CloseAudio()
    {
        if (_liveViewActive)
        {
            _liveViewActive = false;
            Interlocked.Decrement(ref _liveViewers);
        }
        _audioStreams.Clear();
        _audioCursor = long.MinValue;
        lock (AudioViewerGate)
        {
            AudioViewers.Remove(this);
        }
    }

    /// <summary>
    /// 按 <paramref name="frame"/>.actors（全局采集列表）同步，并消费全局
    /// <paramref name="frame"/>.events 播受击/死亡动画。
    /// <para><paramref name="selfUnitId"/> 是发起同步那个玩家自己的化身单位 id：
    /// 那是玩家本人，不能再变成一只兔子出现在他自己眼前。</para>
    /// </summary>
    public void Update(
        Stream s, WbFrame frame,
        double px, double py, double pz,
        float[] yGrid, int mapW, int mapH, int blocksPerTile,
        double radiusBlocks, int maxEntities, long selfUnitId, short[] waterTop = null)
    {
        // 列表引用先抓成局部变量：主线程每 50 ms 就换一份新的单位表，
        // 边遍历边读 frame.actors 会拿到两份不同的表，越界或者漏读。
        // 换表本身是整份替换、发布后不再改，抓到这个引用就是稳定快照。
        IReadOnlyList<WbActor> actors = frame?.actors;
        if (actors == null || yGrid == null)
        {
            return;
        }
        int count = actors.Count;
        if (_liveViewActive)
        {
            WbMcBridge.LiveView.Ping();
            if (_actorDetails) WbMcBridge.LiveView.PingDetails();
            if (!_sentAppearance)
            {
                McWire.Send(s, McWire.Frame(LiveCustomPayloadPacket, b =>
                {
                    McWire.WriteString(b, WbMcBridge.LiveView.Channel);
                    b.WriteByte(9);
                    McWire.WriteInt(b, Math.Min(_actorDetails ? 2 : 1, WbMcBridge.BridgeSettings.Models));
                }));
                _sentAppearance = true;
            }
        }

        double r2 = radiusBlocks * radiusBlocks;
        ProcessEffects(s, frame, px, py, pz, yGrid, mapW, mapH, blocksPerTile, radiusBlocks, r2, waterTop);
        UpdateAudioViewer(px, pz, mapH, blocksPerTile);
        ProcessAudioStreams(s, px, py, pz, yGrid, mapW, mapH, blocksPerTile, r2, selfUnitId);
        var alive = new HashSet<long>();
        var toSpawn = new List<WbActor>();
        var toMove = new List<WbActor>();

        for (int i = 0; i < count; i++)
        {
            WbActor a = actors[i];
            if (a == null || !a.alive)
            {
                continue;
            }
            if (selfUnitId >= 0L && a.id == selfUnitId)
            {
                continue;       // 自己的化身：不同步成生物
            }

            double bx = a.x * blocksPerTile;
            double bz = BlockZFromTileY(a.y, mapH, blocksPerTile);
            double dx = bx - px;
            double dz = bz - pz;
            if (dx * dx + dz * dz > r2)
            {
                continue;
            }

            Spawned existing;
            bool exists = _byUnit.TryGetValue(a.id, out existing);
            bool wantLive = _liveViewActive && a.view != null;
            if (exists && existing.IsLiveView)
            {
                // 已切成公告板的实体在偶发采集失败时保持当前模式，避免来回重建闪烁。
                wantLive = _liveViewActive;
            }
            if (exists && existing.IsLiveView != wantLive)
            {
                // 握手前后/首帧贴图到达时需要切换实体类型：旧实体走删除分支，再按新类型生成。
                toSpawn.Add(a);
                continue;
            }

            alive.Add(a.id);
            if (!exists)
            {
                toSpawn.Add(a);
            }
            else
            {
                toMove.Add(a);
            }
        }

        // 受击 / 死亡：**必须排在删除之前**，否则「这一帧发现它死了」会先被下面的删除逻辑
        // 把实体 remove 掉，死亡动画还没开始就没了。
        long nowMs = WbMcBridge.WbClock.Ms;
        ConsumeEvents(s, frame, nowMs);

        // 消失的：死亡 / 走远 / 从帧里掉了
        List<int> removed = null;
        foreach (var kv in _byUnit)
        {
            if (!alive.Contains(kv.Key))
            {
                // 正在播死亡动画：等它演完再删
                if (kv.Value.DyingUntil > nowMs)
                {
                    continue;
                }
                if (removed == null) removed = new List<int>();
                removed.Add(kv.Value.EntityId);
            }
        }
        if (removed != null)
        {
            McWire.Send(s, McWire.Frame(McEntityBody.PlayRemoveEntities,
                b => { byte[] d = McEntityBody.RemoveEntities(removed); b.Write(d, 0, d.Length); }));
            for (int i = 0; i < removed.Count; i++)
            {
                long unit;
                if (_byEntity.TryGetValue(removed[i], out unit))
                {
                    _byEntity.Remove(removed[i]);
                    _byUnit.Remove(unit);
                }
            }
        }

        // 新出现的：先 add_entity 再 set_entity_data
        for (int i = 0; i < toSpawn.Count; i++)
        {
            if (_byUnit.Count >= maxEntities)
            {
                break;
            }
            WbActor a = toSpawn[i];
            int eid = _nextId++;
            double bx = a.x * blocksPerTile + 0.0;
            double bz = BlockZFromTileY(a.y, mapH, blocksPerTile);
            double by = GroundY(yGrid, mapW, mapH, bx, bz, blocksPerTile, waterTop, a);

            // LiveView 客户端使用 interaction(56) + 同帧尺寸/贴图；未装插件则继续走原版实体映射。
            EntityLook look = EntityMap.For(a.race);
            bool live = _liveViewActive && a.view != null;
            if (live)
            {
                look.TypeId = InteractionEntityType;
                look.VillagerType = -1;
                look.Baby = false;
            }
            bool humanVillager = !live && EntityMap.IsHuman(a.race);
            int profession = humanVillager
                ? EntityMap.VillagerProfessionFor(a.id, a.job)
                : EntityMap.VillagerProfessionNone;
            if (humanVillager)
            {
                // 快照的 baby 已在 Unity 主线程从 Actor.isBaby() 采集，连接线程只读纯数据。
                look.Baby = a.baby;
            }
            float liveHeight = 0f, liveWidth = 0f;
            if (live)
            {
                LiveDimensions(a, out liveHeight, out liveWidth);
            }

            byte[] add = McEntityBody.AddEntity(eid, GuidFor(a.id), look.TypeId,
                bx, by, bz, 0f, 0f, 0f, 0);
            McWire.Send(s, McWire.Frame(McEntityBody.PlayAddEntity, b => b.Write(add, 0, add.Length)));

            byte[] name = McEntityBody.SetName(eid, DisplayName(a));
            McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(name, 0, name.Length)));

            if (live)
            {
                byte[] dims = McEntityBody.SetInteractionDimensions(eid, liveWidth, liveHeight);
                McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(dims, 0, dims.Length)));
                SendViewFrame(s, eid, a);
            }
            else
            {
                if (look.VillagerType >= 0)
                {
                    byte[] vd = McEntityBody.SetVillagerData(eid, look.VillagerType,
                        profession, EntityMap.DefaultVillagerLevel);
                    McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(vd, 0, vd.Length)));
                }
                if (look.Baby)
                {
                    byte[] baby = McEntityBody.SetBaby(eid, true);
                    McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(baby, 0, baby.Length)));
                }
            }

            // 生成后再补一发 teleport：客户端的位置编解码器基准是从 (0,0,0) 起算的，
            // 不先对齐的话第一批相对位移会被当成「从世界原点飞过来」。
            byte[] tp = McEntityBody.Teleport(eid, bx, by, bz, 0f, 0f);
            McWire.Send(s, McWire.Frame(McEntityBody.PlayTeleportEntity, b => b.Write(tp, 0, tp.Length)));

            _byUnit[a.id] = new Spawned
            {
                EntityId = eid,
                X = bx,
                Y = by,
                Z = bz,
                VillagerType = look.VillagerType,
                VillagerProfession = profession,
                Baby = look.Baby,
                IsLiveView = live,
                View = live ? a.view : null,
                Flip = live && a.flip,
                Height = liveHeight,
                Width = liveWidth,
                Hp = a.hp,
                MaxHp = a.max_hp,
            };
            if (live && _actorDetails) _byUnit[a.id].Details.Sync(s, eid, a);
            _byEntity[eid] = a.id;
        }

        // 移动的：每 tick 发一次相对位移，客户端一直在插值追赶 → 连续走
        for (int i = 0; i < toMove.Count; i++)
        {
            WbActor a = toMove[i];
            Spawned sp;
            if (!_byUnit.TryGetValue(a.id, out sp))
            {
                continue;
            }
            if (sp.IsLiveView)
            {
                UpdateLiveView(s, a, sp);
                if (_actorDetails) sp.Details.Sync(s, sp.EntityId, a);
            }
            else
            {
                // 必须在移动分支的 continue 前做：站着不动的单位也可能长大或换职业。
                UpdateHumanVillager(s, a, sp);
            }
            UpdateHurtFeedback(s, a, sp);
            double bx = a.x * blocksPerTile;
            double bz = BlockZFromTileY(a.y, mapH, blocksPerTile);
            double by = GroundY(yGrid, mapW, mapH, bx, bz, blocksPerTile, waterTop, a);

            // 平滑：位置朝采样点指数逼近。
            // WorldBox 那边是 20 Hz 采一帧，我们这边 tick ≈ 21 Hz，两边节奏对不齐时
            // 会出现「这一 tick 走两步、下一 tick 一步不走」的抖动；指数逼近把采样台阶抹成匀速，
            // 之后客户端那层 lerpTo 再 polish 一遍。
            if (!sp.HasSample)
            {
                sp.SampleX = bx;
                sp.SampleY = by;
                sp.SampleZ = bz;
                sp.HasSample = true;
            }
            // 差距小于 1/100 格就直接贴上去：不然站在原地的单位会一直发 1/4096 的微小位移，永远在爬
            if (Math.Abs(bx - sp.SampleX) < SnapDistance
                && Math.Abs(by - sp.SampleY) < SnapDistance
                && Math.Abs(bz - sp.SampleZ) < SnapDistance)
            {
                sp.SampleX = bx;
                sp.SampleY = by;
                sp.SampleZ = bz;
            }
            else
            {
                sp.SampleX += (bx - sp.SampleX) * SmoothFactor;
                sp.SampleY += (by - sp.SampleY) * SmoothFactor;
                sp.SampleZ += (bz - sp.SampleZ) * SmoothFactor;
            }
            bx = sp.SampleX;
            by = sp.SampleY;
            bz = sp.SampleZ;

            // 朝向：按这一 tick 的横向位移算，够不到阈值就保持原朝向
            double hdx = bx - sp.X;
            double hdz = bz - sp.Z;
            bool moved = hdx * hdx + hdz * hdz >= TurnThreshold * TurnThreshold;
            float yaw = sp.Yaw;
            if (moved)
            {
                float want = (float)(Math.Atan2(-hdx, hdz) * (180.0 / Math.PI));
                float turn = WrapDegrees(want - sp.Yaw);
                if (turn > MaxTurnPerTick)
                {
                    turn = MaxTurnPerTick;
                }
                else if (turn < -MaxTurnPerTick)
                {
                    turn = -MaxTurnPerTick;
                }
                yaw = WrapDegrees(sp.Yaw + turn);
            }

            // 位移量化到 1/4096 格：客户端解码后就是「基准 + 增量」，所以基准也跟着量化，
            // 免得四舍五入误差一格一格攒起来。
            double ex = bx - sp.X;
            double ey = by - sp.Y;
            double ez = bz - sp.Z;
            if (Math.Abs(ex) > McEntityBody.PosMaxStep
                || Math.Abs(ey) > McEntityBody.PosMaxStep
                || Math.Abs(ez) > McEntityBody.PosMaxStep)
            {
                // 一步跨太远（传送、区块切换）：用 teleport 重设基准
                byte[] tp = McEntityBody.Teleport(sp.EntityId, bx, by, bz, yaw, 0f);
                McWire.Send(s, McWire.Frame(McEntityBody.PlayTeleportEntity, b => b.Write(tp, 0, tp.Length)));
                sp.X = bx;
                sp.Y = by;
                sp.Z = bz;
                // 平滑状态也跟着跳过去，否则传送之后还要慢慢追一段
                sp.SampleX = bx;
                sp.SampleY = by;
                sp.SampleZ = bz;
            }
            else
            {
                int qx = (int)Math.Round(ex * McEntityBody.PosSteps);
                int qy = (int)Math.Round(ey * McEntityBody.PosSteps);
                int qz = (int)Math.Round(ez * McEntityBody.PosSteps);
                bool turned = McEntityBody.AngleByte(yaw) != McEntityBody.AngleByte(sp.Yaw);
                if (qx == 0 && qy == 0 && qz == 0)
                {
                    if (!turned)
                    {
                        continue;               // 站着没动也没转身：这一 tick 什么都不用发
                    }
                    byte[] rot = McEntityBody.MoveEntityRot(sp.EntityId, yaw, 0f);
                    McWire.Send(s, McWire.Frame(McEntityBody.PlayMoveEntityRot, b => b.Write(rot, 0, rot.Length)));
                }
                else
                {
                    byte[] mv = McEntityBody.MoveEntityPosRot(sp.EntityId, qx, qy, qz, yaw, 0f);
                    McWire.Send(s, McWire.Frame(McEntityBody.PlayMoveEntityPosRot, b => b.Write(mv, 0, mv.Length)));
                    sp.X += qx / McEntityBody.PosSteps;
                    sp.Y += qy / McEntityBody.PosSteps;
                    sp.Z += qz / McEntityBody.PosSteps;
                }
            }
            sp.Yaw = yaw;

            // 头朝着身体的方向转：不发 rotate_head 的话头会一直朝着出生时的方向
            if (sp.IsLiveView)
            {
                sp.Yaw = yaw;
                continue;
            }
            byte head = McEntityBody.AngleByte(yaw);
            if (head != sp.HeadByte)
            {
                sp.HeadByte = head;
                byte[] hd = McEntityBody.RotateHead(sp.EntityId, yaw);
                McWire.Send(s, McWire.Frame(McEntityBody.PlayRotateHead, b => b.Write(hd, 0, hd.Length)));
            }
        }

        // 受击 / 死亡：不是只为玩家攻击准备的 —— WorldBox 里单位互相打、被雷劈、
        // 饿死都会让血量掉或者人消失，这些都从帧里的 events 来。
    }

    /// <summary>
    /// 同步 WorldBox 投射物和爆炸的视觉表现：每个采样快照只发一次附近粒子，
    /// 不把这些效果变成可交互实体，也不改变 WorldBox 的伤害结算。
    /// </summary>
    private void ProcessEffects(Stream s, WbFrame frame,
        double px, double py, double pz,
        float[] yGrid, int mapW, int mapH, int blocksPerTile,
        double radiusBlocks, double radiusSq, short[] waterTop)
    {
        if (frame == null)
        {
            return;
        }
        List<WbShot> shots = frame.shots;
        if (shots != null && !ReferenceEquals(shots, _lastShots))
        {
            _lastShots = shots;
            int sent = 0;
            for (int i = 0; i < shots.Count; i++)
            {
                WbShot shot = shots[i];
                double x = shot.x * blocksPerTile;
                double z = BlockZFromTileY(shot.y, mapH, blocksPerTile);
                if ((x - px) * (x - px) + (z - pz) * (z - pz) > radiusSq)
                {
                    continue;
                }
                double y = McChunkBody.SurfaceAt(yGrid, mapW, mapH, (int)x, (int)z, blocksPerTile)
                    + 1.4 + Math.Max(0.0, shot.h) * blocksPerTile;
                Particle(s, x, y, z, shot.particle, 3);
                if (++sent >= 64)
                {
                    break;
                }
            }
        }

        List<WbBlast> blasts = frame.blasts;
        if (blasts != null && !ReferenceEquals(blasts, _lastBlasts))
        {
            _lastBlasts = blasts;
            int sent = 0;
            for (int i = 0; i < blasts.Count; i++)
            {
                WbBlast blast = blasts[i];
                double x = blast.x * blocksPerTile;
                double z = BlockZFromTileY(blast.y, mapH, blocksPerTile);
                double blastRadiusBlocks = Math.Max(1f, blast.radius) * blocksPerTile;
                bool nuclear = blast.kind != BlastKind.Ordinary;
                if (nuclear)
                {
                    if (blast.serial <= _lastCloud) continue;
                    _lastCloud = blast.serial;
                }
                double limit = nuclear ? Math.Max(384, radiusBlocks + blastRadiusBlocks)
                    : radiusBlocks + blastRadiusBlocks;
                if ((x - px) * (x - px) + (z - pz) * (z - pz) > limit * limit)
                {
                    continue;
                }
                if (nuclear)
                {
                    int ground = McChunkBody.SurfaceAt(yGrid, mapW, mapH, (int)x, (int)z, blocksPerTile, waterTop);
                    int water = McChunkBody.ColumnWaterTop(waterTop, mapW, mapH, (int)x, (int)z, blocksPerTile);
                    StartCloud(s, blast.kind, x, Math.Max(ground, water) + 1.0, z, blastRadiusBlocks);
                    continue;
                }
                double y = McChunkBody.SurfaceAt(yGrid, mapW, mapH, (int)x, (int)z, blocksPerTile)
                    + 1.0 + Math.Max(0.0, blast.h) * blocksPerTile;
                float packetPower = Math.Max(1f, Math.Min(8f, (float)(blastRadiusBlocks * 0.12)));
                Explosion(s, x, y, z, packetPower);
                ExplosionParticles(s, x, y, z, (float)blastRadiusBlocks);
                _lingering.Add(new LingerBlast
                {
                    X = x,
                    Y = y,
                    Z = z,
                    Radius = (float)blastRadiusBlocks,
                    UntilMs = WbMcBridge.WbClock.Ms + 500L,
                    NextMs = 0L,
                });
                if (++sent >= 16)
                {
                    break;
                }
            }
        }

        ProcessClouds(s, WbMcBridge.WbClock.Ms);
        ProcessBlastLinger(s);
        ProcessFireworks(s, frame, px, pz, yGrid, mapW, mapH, blocksPerTile, radiusBlocks);
        ProcessTornadoes(s, frame, px, pz, yGrid, mapW, mapH, blocksPerTile, radiusBlocks);
        ProcessCreatureSounds(s, frame, px, py, pz, yGrid, mapW, mapH, blocksPerTile, radiusSq);
    }

    /// <summary>烟花是独立事件：只发 Minecraft 烟花粒子，不当作 TNT 或爆炸处理。</summary>
    private void ProcessFireworks(Stream s, WbFrame frame,
        double px, double pz, float[] yGrid, int mapW, int mapH, int blocksPerTile, double radiusBlocks)
    {
        List<WbFirework> list = frame != null ? frame.fireworks : null;
        if (list == null || ReferenceEquals(list, _lastFireworks))
        {
            return;
        }
        _lastFireworks = list;
        int sent = 0;
        double limit = radiusBlocks + 8.0;
        for (int i = 0; i < list.Count; i++)
        {
            WbFirework fw = list[i];
            double x = fw.x * blocksPerTile;
            double z = BlockZFromTileY(fw.y, mapH, blocksPerTile);
            if ((x - px) * (x - px) + (z - pz) * (z - pz) > limit * limit)
            {
                continue;
            }
            int bx = (int)Math.Floor(x);
            int bz = (int)Math.Floor(z);
            if (bx < 0 || bz < 0 || bx >= mapW * blocksPerTile || bz >= mapH * blocksPerTile)
            {
                continue;
            }
            double y = McChunkBody.SurfaceAt(yGrid, mapW, mapH, bx, bz, blocksPerTile) + 1.2;
            FireworkParticles(s, x, y, z);
            if (++sent >= 16)
            {
                break;
            }
        }
    }

    /// <summary>
    /// WorldBox 的 fx_tornado 只有 transform + scale，没有独立实体。这里按 scale 生成
    /// 一条由白色烟雾粒子组成的旋转漏斗，形状参考天境的机遇旋风（Whirlwind）。
    /// 每 50 ms 采一次，粒子位置按当前时间旋转；只发粒子，不创建服务端实体。
    /// </summary>
    private void ProcessTornadoes(Stream s, WbFrame frame,
        double px, double pz, float[] yGrid, int mapW, int mapH, int blocksPerTile, double radiusBlocks)
    {
        List<WbTornado> list = frame != null ? frame.tornadoes : null;
        if (list == null)
        {
            RemoveStaleTornadoEntities(s, ++_tornadoGen);
            return;
        }
        long gen = ++_tornadoGen;
        int budget = 96;
        int count = Math.Min(list.Count, 32);
        double phase = (WbMcBridge.WbClock.Ms % 600000L) * 0.001 * 2.4;
        for (int i = 0; i < count && budget > 0; i++)
        {
            WbTornado t = list[i];
            float scale = Math.Max(0.1f, Math.Min(5f, t.scale));
            // WorldBox 的 scale 0.1..5 映射成 Minecraft 可视半径/高度（方块）。
            double radius = 1.2 + scale * 2.4;
            double height = 2.5 + scale * 5.0;
            double x = t.x * blocksPerTile;
            double z = BlockZFromTileY(t.y, mapH, blocksPerTile);
            double limit = radiusBlocks + radius + 2.0;
            if ((x - px) * (x - px) + (z - pz) * (z - pz) > limit * limit)
            {
                continue;
            }
            int bx = (int)Math.Floor(x);
            int bz = (int)Math.Floor(z);
            if (bx < 0 || bz < 0 || bx >= mapW * blocksPerTile || bz >= mapH * blocksPerTile)
            {
                continue;
            }
            double ground = McChunkBody.SurfaceAt(yGrid, mapW, mapH, bx, bz, blocksPerTile);

            TornadoSpawn sp;
            bool existing = _tornadoEntities.TryGetValue(t.id, out sp);
            if (_liveViewActive && (existing || t.view != null))
            {
                float clipHeight = (float)height;
                float aspect = t.aspect > 0f ? t.aspect : 1f;
                float clipWidth = Math.Max(0.4f, clipHeight * aspect * 0.68f);
                double ey = ground + 0.05;
                if (!existing)
                {
                    int eid = _nextId++;
                    byte[] add = McEntityBody.AddEntity(eid, Guid.NewGuid(), InteractionEntityType,
                        x, ey, z, 0f, 0f, 0f, 0);
                    McWire.Send(s, McWire.Frame(McEntityBody.PlayAddEntity, b => b.Write(add, 0, add.Length)));
                    byte[] name = McEntityBody.SetName(eid, "龙卷风");
                    McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(name, 0, name.Length)));
                    byte[] dims = McEntityBody.SetInteractionDimensions(eid, clipWidth, clipHeight);
                    McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(dims, 0, dims.Length)));
                    SendViewFrame(s, eid, t.view, t.flip);
                    byte[] tp = McEntityBody.Teleport(eid, x, ey, z, 0f, 0f);
                    McWire.Send(s, McWire.Frame(McEntityBody.PlayTeleportEntity, b => b.Write(tp, 0, tp.Length)));
                    long spawnMs = WbMcBridge.WbClock.Ms;
                    _tornadoEntities[t.id] = new TornadoSpawn
                    {
                        EntityId = eid, X = x, Y = ey, Z = z,
                        SampleX = x, SampleY = ey, SampleZ = z, HasSample = true, LastMs = spawnMs,
                        Height = clipHeight, Width = clipWidth,
                        View = t.view, Flip = t.flip, Gen = gen,
                    };
                    if (_tornadoPacketLogs++ < 8)
                    {
                        WbMcBridge.Main.Log("[fx] tornado entity spawn eid=" + eid + " id=" + t.id +
                            " scale=" + scale + " view=" + (t.view != null));
                    }
                }
                else
                {
                    sp.Gen = gen;
                    long nowMs = WbMcBridge.WbClock.Ms;
                    double dt = Math.Max(0.01, Math.Min(0.25, (nowMs - sp.LastMs) / 1000.0));
                    sp.LastMs = nowMs;
                    if (!sp.HasSample)
                    {
                        sp.SampleX = x;
                        sp.SampleY = ey;
                        sp.SampleZ = z;
                        sp.HasSample = true;
                    }
                    // 与生物相同的采样平滑：每 tick 朝新采样点逼近。
                    if (Math.Abs(x - sp.SampleX) < SnapDistance
                        && Math.Abs(ey - sp.SampleY) < SnapDistance
                        && Math.Abs(z - sp.SampleZ) < SnapDistance)
                    {
                        sp.SampleX = x;
                        sp.SampleY = ey;
                        sp.SampleZ = z;
                    }
                    else
                    {
                        sp.SampleX += (x - sp.SampleX) * SmoothFactor;
                        sp.SampleY += (ey - sp.SampleY) * SmoothFactor;
                        sp.SampleZ += (z - sp.SampleZ) * SmoothFactor;
                    }

                    // 与生物同款 1x MC 速度上限：这里限制的是发给客户端的实体位置。
                    // 世界本体里的爆炸/地形逻辑不受影响，只影响这条视觉实体。
                    double ex = sp.SampleX - sp.X;
                    double eyDelta = sp.SampleY - sp.Y;
                    double ez = sp.SampleZ - sp.Z;
                    double distance = Math.Sqrt(ex * ex + eyDelta * eyDelta + ez * ez);
                    double maxStep = WbMcBridge.WbSpeedCap.Enabled
                        ? WbMcBridge.WbSpeedCap.MaxBlocksPerSecond * dt
                        : double.MaxValue;
                    if (distance > maxStep && distance > 0.0)
                    {
                        double scaleStep = maxStep / distance;
                        ex *= scaleStep;
                        eyDelta *= scaleStep;
                        ez *= scaleStep;
                    }
                    if (Math.Abs(ex) > McEntityBody.PosMaxStep
                        || Math.Abs(eyDelta) > McEntityBody.PosMaxStep
                        || Math.Abs(ez) > McEntityBody.PosMaxStep)
                    {
                        double nx = sp.X + ex;
                        double ny = sp.Y + eyDelta;
                        double nz = sp.Z + ez;
                        byte[] tp = McEntityBody.Teleport(sp.EntityId, nx, ny, nz, 0f, 0f);
                        McWire.Send(s, McWire.Frame(McEntityBody.PlayTeleportEntity, b => b.Write(tp, 0, tp.Length)));
                        sp.X = nx;
                        sp.Y = ny;
                        sp.Z = nz;
                    }
                    else
                    {
                        int qx = (int)Math.Round(ex * McEntityBody.PosSteps);
                        int qy = (int)Math.Round(eyDelta * McEntityBody.PosSteps);
                        int qz = (int)Math.Round(ez * McEntityBody.PosSteps);
                        if (qx != 0 || qy != 0 || qz != 0)
                        {
                            byte[] mv = McEntityBody.MoveEntityPos(sp.EntityId, qx, qy, qz);
                            McWire.Send(s, McWire.Frame(McEntityBody.PlayMoveEntityPos, b => b.Write(mv, 0, mv.Length)));
                            sp.X += qx / McEntityBody.PosSteps;
                            sp.Y += qy / McEntityBody.PosSteps;
                            sp.Z += qz / McEntityBody.PosSteps;
                        }
                    }
                    if (Math.Abs(sp.Height - clipHeight) > 0.01f || Math.Abs(sp.Width - clipWidth) > 0.01f)
                    {
                        byte[] dims = McEntityBody.SetInteractionDimensions(sp.EntityId, clipWidth, clipHeight);
                        McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(dims, 0, dims.Length)));
                        sp.Height = clipHeight;
                        sp.Width = clipWidth;
                    }
                    if (t.view != null && (!ReferenceEquals(sp.View, t.view) || sp.Flip != t.flip))
                    {
                        SendViewFrame(s, sp.EntityId, t.view, t.flip);
                        sp.View = t.view;
                        sp.Flip = t.flip;
                    }
                    _tornadoEntities[t.id] = sp;
                }
                continue;
            }

            // 无 LiveView 插件时保留粒子兜底；插件客户端优先走上面的贴图实体。
            int levels = (int)Math.Ceiling(height * 1.4);
            levels = Math.Max(6, Math.Min(20, levels));
            int arms = scale >= 2.0f ? 4 : 3;
            double spin = phase * (1.0 + scale * 0.2);
            for (int level = 0; level < levels && budget > 0; level++)
            {
                double f = (level + 0.5) / levels;
                double ring = radius * (0.28 + 0.72 * f);
                double y = ground + 0.15 + height * f;
                for (int arm = 0; arm < arms && budget > 0; arm++)
                {
                    double angle = spin + f * 5.0 + arm * (2.0 * Math.PI / arms);
                    double sx = x + Math.Cos(angle) * ring;
                    double sz = z + Math.Sin(angle) * ring;
                    Particle(s, sx, y, sz, 57, 2, 0.12f, 0.02f);
                    budget--;
                    if (budget > 0)
                    {
                        double innerAngle = angle + 0.55;
                        double innerRing = ring * 0.58;
                        Particle(s, x + Math.Cos(innerAngle) * innerRing, y + 0.08,
                            z + Math.Sin(innerAngle) * innerRing, 57, 1, 0.10f, 0.015f);
                        budget--;
                    }
                }
            }
        }
        RemoveStaleTornadoEntities(s, gen);
    }

    private void RemoveStaleTornadoEntities(Stream s, long gen)
    {
        if (_tornadoEntities.Count == 0)
        {
            return;
        }
        List<int> gone = null;
        foreach (KeyValuePair<int, TornadoSpawn> kv in _tornadoEntities)
        {
            if (kv.Value.Gen != gen)
            {
                if (gone == null) gone = new List<int>();
                gone.Add(kv.Key);
            }
        }
        if (gone == null)
        {
            return;
        }
        var ids = new List<int>(gone.Count);
        for (int i = 0; i < gone.Count; i++)
        {
            TornadoSpawn sp = _tornadoEntities[gone[i]];
            ids.Add(sp.EntityId);
            _tornadoEntities.Remove(gone[i]);
        }
        McWire.Send(s, McWire.Frame(McEntityBody.PlayRemoveEntities,
            b => { byte[] d = McEntityBody.RemoveEntities(ids); b.Write(d, 0, d.Length); }));
    }

    /// <summary>爆炸后 500 ms 继续喷少量烟和余烬，避免只在首帧出现一个很小的爆点。</summary>
    private void ProcessBlastLinger(Stream s)
    {
        if (_lingering.Count == 0)
        {
            return;
        }
        long now = WbMcBridge.WbClock.Ms;
        for (int i = _lingering.Count - 1; i >= 0; i--)
        {
            LingerBlast b = _lingering[i];
            if (now >= b.UntilMs)
            {
                _lingering.RemoveAt(i);
                continue;
            }
            if (now < b.NextMs)
            {
                continue;
            }
            b.NextMs = now + 50L;
            _lingering[i] = b;
            float spread = Math.Max(1.5f, Math.Min(8.0f, b.Radius * 0.25f));
            int smoke = Math.Max(4, Math.Min(24, (int)(b.Radius * 0.45f)));
            float lift = 0.2f + ((now / 50L) % 3L) * 0.25f;
            int puffs = Math.Max(1, Math.Min(5, (int)(b.Radius / 15f) + 1));
            long step = now / 50L;
            for (int j = 0; j < puffs; j++)
            {
                double angle = step * 0.45 + j * (Math.PI * 2.0 / puffs);
                double ring = b.Radius * (0.25 + 0.55 * ((j + step) % 3) / 2.0);
                Particle(s, b.X + Math.Cos(angle) * ring, b.Y + lift,
                    b.Z + Math.Sin(angle) * ring, 49, smoke, spread, 0.02f);
                Particle(s, b.X + Math.Cos(angle) * ring, b.Y + lift + 0.25,
                    b.Z + Math.Sin(angle) * ring, 57, Math.Max(2, smoke / 2),
                    spread * 0.8f, 0.01f);
            }
        }
    }

    private void ProcessCreatureSounds(Stream s, WbFrame frame,
        double px, double py, double pz,
        float[] yGrid, int mapW, int mapH, int blocksPerTile, double radiusSq)
    {
        List<WbSound> sounds = frame != null ? frame.sounds : null;
        if (sounds == null || ReferenceEquals(sounds, _lastSounds))
        {
            return;
        }
        _lastSounds = sounds;
        if (_liveViewActive)
        {
            return; // 插件客户端走 WbAudioStreams 的真实 PCM 流
        }
        int sent = 0;
        for (int i = 0; i < sounds.Count; i++)
        {
            WbSound sound = sounds[i];
            if (string.IsNullOrEmpty(sound.sound))
            {
                continue;
            }
            double x = sound.x * blocksPerTile;
            double z = BlockZFromTileY(sound.y, mapH, blocksPerTile);
            if ((x - px) * (x - px) + (z - pz) * (z - pz) > radiusSq)
            {
                continue;
            }
            double y = McChunkBody.SurfaceAt(yGrid, mapW, mapH, (int)x, (int)z, blocksPerTile) + 1.2;
            byte[] body = McEntityBody.SoundEffect(sound.sound, x, y, z, sound.volume, sound.pitch);
            McWire.Send(s, McWire.Frame(McEntityBody.PlaySoundEffect,
                b => b.Write(body, 0, body.Length)));
            if (++sent >= 48)
            {
                break;
            }
        }
    }

    private void UpdateAudioViewer(double px, double pz, int mapH, int blocksPerTile)
    {
        lock (AudioViewerGate)
        {
            if (!_liveViewActive)
            {
                AudioViewers.Remove(this);
                return;
            }
            AudioViewers[this] = new AudioViewer
            {
                TileX = px / blocksPerTile - 0.5,
                TileY = mapH - pz / blocksPerTile - 0.5,
                RadiusTiles = 96.0 / Math.Max(1, blocksPerTile) + 1.5,
            };
        }
    }

    /// <summary>
    /// 插件连接：把 WbAudioStreams 新发布的 Start/Chunk/End 包转发给本连接。
    /// 新流按起始坐标做距离筛选，并屏蔽来源单位正是该玩家自己的化身；
    /// 已接受的流持续转发到自然结束。
    /// </summary>
    private void ProcessAudioStreams(Stream s, double px, double py, double pz,
        float[] yGrid, int mapW, int mapH, int blocksPerTile, double radiusSq, long selfUnitId)
    {
        if (!_liveViewActive)
        {
            return;
        }
        if (_audioCursor < -1L)
        {
            _audioCursor = WbAudioStreams.Latest;
            return;
        }
        _audioBatch.Clear();
        WbAudioStreams.ReadAfter(ref _audioCursor, _audioBatch, 64);
        for (int i = 0; i < _audioBatch.Count; i++)
        {
            WbAudioStreams.Packet packet = _audioBatch[i];
            if (packet == null)
            {
                continue;
            }
            if (packet.Kind == WbAudioStreams.KindStart)
            {
                if (_audioStreams.Count >= MaxForwardedAudioStreams
                    || _audioStreams.Contains(packet.StreamId))
                {
                    continue;
                }
                if (selfUnitId > 0L && packet.ActorId == selfUnitId)
                {
                    if (!_audioOwnSkipped)
                    {
                        _audioOwnSkipped = true;
                        WbMcBridge.Main.Log("[sound] own avatar sound muted actor=" + selfUnitId);
                    }
                    continue;
                }
                double x = packet.X * blocksPerTile;
                double z = BlockZFromTileY(packet.Y, mapH, blocksPerTile);
                if ((x - px) * (x - px) + (z - pz) * (z - pz) > radiusSq)
                {
                    if (!_audioRejectLogged)
                    {
                        _audioRejectLogged = true;
                        WbMcBridge.Main.Log("[sound] PCM stream skipped by distance dx="
                            + (x - px).ToString("0") + " dz=" + (z - pz).ToString("0"));
                    }
                    continue;
                }
                SendAudioStart(s, packet.StreamId, packet.SampleRate);
                _audioStreams.Add(packet.StreamId);
                if (!_audioForwardLogged)
                {
                    _audioForwardLogged = true;
                    WbMcBridge.Main.Log("[sound] PCM stream " + packet.StreamId
                        + " forwarded at " + packet.SampleRate + " Hz");
                }
            }
            else if (packet.Kind == WbAudioStreams.KindChunk)
            {
                if (packet.Pcm != null && packet.Pcm.Length > 0 && _audioStreams.Contains(packet.StreamId))
                {
                    SendAudioChunk(s, packet.StreamId, packet.Pcm);
                    if (!_audioChunkLogged)
                    {
                        _audioChunkLogged = true;
                        WbMcBridge.Main.Log("[sound] first PCM network chunk: " + packet.Pcm.Length + " bytes");
                    }
                }
            }
            else if (packet.Kind == WbAudioStreams.KindEnd)
            {
                if (_audioStreams.Remove(packet.StreamId))
                {
                    SendAudioEnd(s, packet.StreamId);
                }
            }
        }
    }

    private static void SendAudioStart(Stream s, int streamId, int sampleRate)
    {
        McWire.Send(s, McWire.Frame(LiveCustomPayloadPacket, b =>
        {
            McWire.WriteString(b, WbCreatureSounds.Channel);
            b.WriteByte((byte)WbAudioStreams.KindStart);
            McWire.WriteInt(b, streamId);
            McWire.WriteInt(b, sampleRate);
        }));
    }

    private static void SendAudioChunk(Stream s, int streamId, byte[] pcm)
    {
        McWire.Send(s, McWire.Frame(LiveCustomPayloadPacket, b =>
        {
            McWire.WriteString(b, WbCreatureSounds.Channel);
            b.WriteByte((byte)WbAudioStreams.KindChunk);
            McWire.WriteInt(b, streamId);
            McWire.WriteInt(b, pcm.Length);
            b.Write(pcm, 0, pcm.Length);
        }));
    }

    private static void SendAudioEnd(Stream s, int streamId)
    {
        McWire.Send(s, McWire.Frame(LiveCustomPayloadPacket, b =>
        {
            McWire.WriteString(b, WbCreatureSounds.Channel);
            b.WriteByte((byte)WbAudioStreams.KindEnd);
            McWire.WriteInt(b, streamId);
        }));
    }

    private static void Particle(Stream s, double x, double y, double z, int type, int count)
    {
        Particle(s, x, y, z, type, count, 0.10f, 0.02f, false);
    }

    private static void Particle(Stream s, double x, double y, double z, int type, int count,
        float spread, float speed)
    {
        Particle(s, x, y, z, type, count, spread, speed, true);
    }

    private static void Particle(Stream s, double x, double y, double z, int type, int count,
        float spread, float speed, bool longDistance)
    {
        McWire.Send(s, McWire.Frame(41, b =>
        {
            b.WriteByte((byte)(longDistance ? 1 : 0));
            McWire.WriteDouble(b, x);
            McWire.WriteDouble(b, y);
            McWire.WriteDouble(b, z);
            McWire.WriteFloat(b, spread);
            McWire.WriteFloat(b, spread);
            McWire.WriteFloat(b, spread);
            McWire.WriteFloat(b, speed);
            McWire.WriteInt(b, count);
            McWire.WriteVarInt(b, type);
        }));
    }

    /// <summary>
    /// radius 是 Minecraft 方块半径。按半径发多个环/多个位置，不再只围绕爆炸中心发一包。
    /// </summary>
    private static void ExplosionParticles(Stream s, double x, double y, double z, float radius)
    {
        float r = Math.Max(1f, radius);
        int bands = Math.Max(1, Math.Min(8, (int)Math.Ceiling(r / 12f)));
        int points = Math.Max(8, Math.Min(24, (int)(r / 4f) + 6));
        int perPoint = Math.Max(2, Math.Min(6, (int)(r / 14f) + 2));
        float puffSpread = Math.Max(0.8f, Math.Min(8f, r * 0.06f));
        int centerSmoke = Math.Max(24, Math.Min(64, 20 + (int)(r * 0.8f)));
        float centerSpread = Math.Max(1.5f, Math.Min(5f, r * 0.15f));
        Particle(s, x, y + 0.2, z, 49, centerSmoke, centerSpread, 0.06f); // large_smoke
        Particle(s, x, y + 0.35, z, 57, Math.Max(12, centerSmoke * 3 / 4), centerSpread, 0.04f);
        for (int b = 0; b < bands; b++)
        {
            double frac = (b + 1.0) / bands;
            double ring = r * frac;
            int n = Math.Max(8, (int)(points * (0.6 + 0.4 * frac)));
            for (int a = 0; a < n; a++)
            {
                double angle = a * (Math.PI * 2.0 / n) + b * 0.37;
                double px = x + Math.Cos(angle) * ring;
                double pz = z + Math.Sin(angle) * ring;
                double py = y + 0.25 + ((a + b) % 3) * 0.25;
                Particle(s, px, py, pz, 49, perPoint, puffSpread, 0.04f);
                // Actual explosion flashes must cover the full radius too. Previously
                // only the center cb32 carried an explosion particle, so large blasts
                // looked like a tiny flash plus a wide smoke afterglow.
                Particle(s, px, py, pz, 22, 1, 0.15f, 0.0f);
                if (b >= bands - 2 && ((a + b) & 1) == 0)
                {
                    Particle(s, px, py, pz, 21, 1, 0.15f, 0.0f);
                }
                if (((a + b) & 1) == 0)
                {
                    Particle(s, px, py + 0.2, pz, 57, Math.Max(2, perPoint / 2),
                        puffSpread * 0.8f, 0.03f);
                }
            }
        }
        if (r >= 2.5f)
        {
            int n = Math.Max(6, Math.Min(16, (int)(r / 3f) + 4));
            for (int a = 0; a < n; a++)
            {
                double angle = a * (Math.PI * 2.0 / n) + 0.2;
                double ring = r * 0.65;
                Particle(s, x + Math.Cos(angle) * ring, y + 0.15,
                    z + Math.Sin(angle) * ring, 31, Math.Max(2, perPoint),
                    puffSpread * 0.7f, 0.04f);
            }
        }
    }

    private static void FireworkParticles(Stream s, double x, double y, double z)
    {
        Particle(s, x, y, z, 29, 24, 1.15f, 0.32f); // firework sparks
        Particle(s, x, y, z, 39, 1, 0.0f, 0.0f);    // flash
        Particle(s, x, y, z, 19, 14, 0.85f, 0.18f); // end_rod trails
    }

    private static void Explosion(Stream s, double x, double y, double z, float radius)
    {
        McWire.Send(s, McWire.Frame(32, b =>
        {
            McWire.WriteDouble(b, x);
            McWire.WriteDouble(b, y);
            McWire.WriteDouble(b, z);
            McWire.WriteFloat(b, radius);
            b.WriteByte(0);                 // 不附带任何方块破坏位置
            McWire.WriteFloat(b, 0f);
            McWire.WriteFloat(b, 0f);
            McWire.WriteFloat(b, 0f);
            b.WriteByte(1);                 // blockInteraction 枚举
            b.WriteByte(22);                // small explosion particle
            b.WriteByte(21);                // large explosion particle
            b.WriteByte(0);                 // direct sound holder
            McWire.WriteString(b, "minecraft:entity.generic.explode");
            b.WriteByte(0);                 // 固定音效距离（省略 range）
        }));
    }

    /// <summary>
    /// 处理单位事件：受击发 hurt_animation，死亡发 entity_status(3) 并把实体标成
    /// 「正在死」—— 删除逻辑会跳过它，等动画演完再 remove。
    ///
    /// <para>WorldBox 那边事件是**滚动窗口**发布的（最近几轮都还在表里），
    /// 所以这里必须按 <see cref="WbEvent.gen"/> 去重：处理过的轮次记在
    /// <c>_lastEventRound</c> 上，只处理更大的。不去重的话，同一发受击会在窗口的
    /// 每一轮里重播一次，单位会一直闪红。</para>
    /// </summary>
    private void ConsumeEvents(Stream s, WbFrame frame, long nowMs)
    {
        List<WbEvent> events = frame != null ? frame.events : null;
        if (events == null || events.Count == 0)
        {
            return;
        }
        long newest = _lastEventRound;
        for (int i = 0; i < events.Count; i++)
        {
            WbEvent ev = events[i];
            if (ev == null || ev.gen <= _lastEventRound)
            {
                continue;       // 这一轮已经处理过（或者更老的）
            }
            if (ev.gen > newest)
            {
                newest = ev.gen;
            }
            Spawned sp;
            if (!_byUnit.TryGetValue(ev.id, out sp))
            {
                continue;       // 没同步过这只（太远 / 已删）
            }
            if (sp.IsLiveView)
            {
                // interaction 没有 LivingEntity 的死亡动画：通知插件按同一实体播公告板倒地动画，
                // 服务端按 DyingUntil 延迟 remove_entities，等动画结束后再删。
                if (ev.kind == 2)
                {
                    if (sp.DyingUntil != 0)
                    {
                        continue;
                    }
                    SendLiveDeath(s, sp.EntityId);
                    sp.DyingUntil = nowMs + DyingMs;
                    Particle(s, sp.X, sp.Y + 0.9, sp.Z, 56, 12);
                }
                continue;
            }
            if (ev.kind == 2)
            {
                // 死亡：客户端收到 entity_status(3) 会播死亡音效并进入倒地姿态。
                // 已经在死就别重复发，免得每次采样都重置一次死亡计时。
                if (sp.DyingUntil != 0)
                {
                    continue;
                }
                byte[] st = McEntityBody.EntityEvent(sp.EntityId, 3);
                McWire.Send(s, McWire.Frame(McEntityBody.PlayEntityEvent, b => b.Write(st, 0, st.Length)));
                sp.DyingUntil = nowMs + DyingMs;
            }
            else
            {
                if (sp.DyingUntil != 0)
                {
                    continue;       // 尸体上不用再演受击
                }
                // 受击：hurt_animation 会让客户端把 hurtTime 设成 10 tick（红色闪烁 + 后仰）
                byte[] hurt = McEntityBody.HurtAnimation(sp.EntityId, sp.Yaw + 180f);
                McWire.Send(s, McWire.Frame(McEntityBody.PlayHurtAnimation, b => b.Write(hurt, 0, hurt.Length)));
            }
        }
        _lastEventRound = newest;
    }

    internal bool Locate(long unit, out double x, out double y, out double z)
    {
        Spawned sp;
        x = y = z = 0;
        if (!_byUnit.TryGetValue(unit, out sp) || sp.DyingUntil != 0) return false;
        x = sp.X; y = sp.Y; z = sp.Z;
        return true;
    }

    /// <summary>MC 实体 id → WorldBox 单位 id（玩家攻击要用）；查不到返回 -1</summary>
    public long UnitOf(int entityId)
    {
        long unit;
        return _byEntity.TryGetValue(entityId, out unit) ? unit : -1L;
    }

    /// <summary>
    /// 单位脚底位置：地表方块顶面；在水面上按游泳/漂浮区分高度，再叠加 WorldBox 的
    /// position_height。公告板/Interaction 碰撞箱和普通实体共用这一套脚底基准。
    /// </summary>
    private static double GroundY(float[] yGrid, int mapW, int mapH, double bx, double bz, int scale,
        short[] waterTop, WbActor actor)
    {
        int wx = (int)Math.Floor(bx);
        int wz = (int)Math.Floor(bz);
        double y = McChunkBody.SurfaceAt(yGrid, mapW, mapH, wx, wz, scale, waterTop) + 1.0;
        int top = McChunkBody.ColumnWaterTop(waterTop, mapW, mapH, wx, wz, scale);
        if (top != McChunkBody.NoWater)
        {
            bool swimming = actor != null &&
                (actor.race == "piranha" || actor.race == "seal" || actor.race == "turtle");
            y = Math.Max(y, top + (swimming ? -0.5 : 0.75));
        }
        return y + Math.Max(0f, actor != null ? actor.altitude : 0f) * scale;
    }

    private static void LiveDimensions(WbActor a, out float height, out float width)
    {
        height = a.displayHeight > 0f ? a.displayHeight : 1.8f;
        float aspect = a.aspect > 0f ? a.aspect : 1f;
        // 与服务端在 interaction 元数据里同步的宽度一致：公告板按 height×aspect 画，
        // 碰撞箱取其中的 0.68 比例（客户端插件里同样用 0.68 反推绘制尺寸）。
        width = Math.Max(0.4f, height * aspect * 0.68f);
    }

    private static void SendViewFrame(Stream s, int entityId, WbActor a)
    {
        if (a == null)
        {
            return;
        }
        SendViewFrame(s, entityId, a.view, a.flip);
    }

    private static void SendViewFrame(Stream s, int entityId, byte[] view, bool flip)
    {
        if (view == null || view.Length != WbMcBridge.LiveView.Bytes)
        {
            return;
        }
        McWire.Send(s, McWire.Frame(LiveCustomPayloadPacket, b =>
        {
            McWire.WriteString(b, WbMcBridge.LiveView.Channel);
            b.WriteByte(3);
            McWire.WriteInt(b, entityId);
            b.WriteByte((byte)(flip ? 1 : 0));
            b.Write(view, 0, view.Length);
        }));
    }

    private static void UpdateLiveView(Stream s, WbActor a, Spawned sp)
    {
        if (a.view != null)
        {
            float height, width;
            LiveDimensions(a, out height, out width);
            if (Math.Abs(height - sp.Height) > 0.001f || Math.Abs(width - sp.Width) > 0.02f)
            {
                byte[] dims = McEntityBody.SetInteractionDimensions(sp.EntityId, width, height);
                McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(dims, 0, dims.Length)));
                sp.Height = height;
                sp.Width = width;
            }
            if (!ReferenceEquals(a.view, sp.View) || a.flip != sp.Flip)
            {
                SendViewFrame(s, sp.EntityId, a);
                sp.View = a.view;
                sp.Flip = a.flip;
            }
        }
    }

    /// <summary>
    /// 掉血反馈：普通实体发 damage_event（客户端 LivingEntity 会闪红并播放受伤音效）；
    /// interaction 不是 LivingEntity，因此单独发 LiveView 闪红 op 5 和受伤音效实体包。
    /// 回血只发轻微粒子，不发受击包。
    /// </summary>
    private static void UpdateHurtFeedback(Stream s, WbActor a, Spawned sp)
    {
        if (sp == null || a == null)
        {
            return;
        }
        if (a.hp < sp.Hp)
        {
            if (sp.IsLiveView)
            {
                SendLiveHurtFlash(s, sp.EntityId);
                byte[] sound = McEntityBody.HurtSoundEntity(sp.EntityId);
                McWire.Send(s, McWire.Frame(McEntityBody.PlaySoundEntity,
                    b => b.Write(sound, 0, sound.Length)));
                Particle(s, sp.X, sp.Y + 1.1, sp.Z, 5, 4);
            }
            else
            {
                byte[] damage = McEntityBody.DamageEvent(sp.EntityId);
                McWire.Send(s, McWire.Frame(McEntityBody.PlayDamageEvent,
                    b => b.Write(damage, 0, damage.Length)));
            }
        }
        else if (sp.IsLiveView && a.hp > sp.Hp)
        {
            Particle(s, sp.X, sp.Y + 1.1, sp.Z, 42, 4);
        }
        sp.Hp = a.hp;
        sp.MaxHp = a.max_hp;
    }

    private static void SendLiveHurtFlash(Stream s, int entityId)
    {
        McWire.Send(s, McWire.Frame(LiveCustomPayloadPacket, b =>
        {
            McWire.WriteString(b, WbMcBridge.LiveView.Channel);
            b.WriteByte(5);
            McWire.WriteInt(b, entityId);
        }));
    }

    private static void SendLiveDeath(Stream s, int entityId)
    {
        McWire.Send(s, McWire.Frame(LiveCustomPayloadPacket, b =>
        {
            McWire.WriteString(b, WbMcBridge.LiveView.Channel);
            b.WriteByte(6);
            McWire.WriteInt(b, entityId);
        }));
    }

    /// <summary>
    /// 人类村民的增量外观更新：只在职业或幼年状态真正变化时补发对应元数据，
    /// 不重生成实体、不改名称、不动位置/移动包。其他种族直接跳过。
    /// </summary>
    private static void UpdateHumanVillager(Stream s, WbActor a, Spawned sp)
    {
        if (sp == null || sp.VillagerType < 0 || !EntityMap.IsHuman(a.race))
        {
            return;
        }

        int profession = EntityMap.VillagerProfessionFor(a.id, a.job);
        if (sp.VillagerProfession != profession)
        {
            byte[] vd = McEntityBody.SetVillagerData(sp.EntityId, sp.VillagerType,
                profession, EntityMap.DefaultVillagerLevel);
            McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(vd, 0, vd.Length)));
            sp.VillagerProfession = profession;
        }

        if (sp.Baby != a.baby)
        {
            byte[] baby = McEntityBody.SetBaby(sp.EntityId, a.baby);
            McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(baby, 0, baby.Length)));
            sp.Baby = a.baby;
        }
    }

    /// <summary>单位名字；没有名字就用种族</summary>
    private static string DisplayName(WbActor a)
    {
        if (a == null)
        {
            return "?";
        }
        string n = a.name;
        if (string.IsNullOrEmpty(n))
        {
            n = string.IsNullOrEmpty(a.race) ? "unit" : a.race;
        }
        if (n.Length > 64)
        {
            n = n.Substring(0, 64);
        }
        return n;
    }

    /// <summary>由单位 id 派生稳定的 UUID（同一单位重连后 UUID 不变）</summary>
    private static Guid GuidFor(long unitId)
    {
        var bytes = new byte[16];
        for (int i = 0; i < 8; i++)
        {
            bytes[i] = (byte)(unitId >> (i * 8));
            bytes[8 + i] = (byte)(unitId >> (i * 8) ^ 0xA5);
        }
        return new Guid(bytes);
    }
}
