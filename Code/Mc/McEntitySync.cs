using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;

/// <summary>
/// 把 WorldBox 的单位同步成玩家附近的 MC 生物（当前统一用兔子 + 头顶命名牌）。
///
/// 每个连接一个实例。只同步玩家附近一定范围内、活着的单位，
/// 数量有上限；单位死亡或走远就 remove_entities，走回来会重新生成。
/// </summary>
public sealed class McEntitySync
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
    }

    /// <summary>
    /// 死亡动画在客户端留多久（毫秒）。客户端 `deathTime` 从 0 数到 20 tick（1 秒），
    /// 多留半秒，免得刚好卡在最后一帧被删掉。
    /// </summary>
    private const int DyingMs = 1500;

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

    /// <summary>清空（换图/退出时把已生成的生物都去掉）</summary>
    public void Clear(NetworkStream s)
    {
        if (_byEntity.Count > 0)
        {
            var ids = new List<int>(_byEntity.Keys);
            McWire.Send(s, McWire.Frame(McEntityBody.PlayRemoveEntities,
                b => { byte[] d = McEntityBody.RemoveEntities(ids); b.Write(d, 0, d.Length); }));
        }
        _byUnit.Clear();
        _byEntity.Clear();
    }

    /// <summary>
    /// 旧模式入口：按 <paramref name="frame"/>.actors（全局采集列表）同步，并消费全局
    /// <paramref name="frame"/>.events 播受击/死亡动画；保持旧创造/全局焦点行为的原样。
    /// <para><paramref name="selfUnitId"/> 是发起同步那个玩家自己的化身单位 id：
    /// 那是玩家本人，不能再变成一只兔子出现在他自己眼前。</para>
    /// </summary>
    public void Update(
        NetworkStream s, WbFrame frame,
        double px, double py, double pz,
        float[] yGrid, int mapW, int mapH, int blocksPerTile,
        double radiusBlocks, int maxEntities, long selfUnitId)
    {
        // 列表引用先抓成局部变量：主线程每 50 ms 就换一份新的单位表，
        // 边遍历边读 frame.actors 会拿到两份不同的表，越界或者漏读。
        // 换表本身是整份替换、发布后不再改，抓到这个引用就是稳定快照。
        IReadOnlyList<WbActor> list = frame != null ? frame.actors : null;
        UpdateCore(s, frame, list, px, py, pz, yGrid, mapW, mapH, blocksPerTile,
            radiusBlocks, maxEntities, selfUnitId, true, false);
    }

    /// <summary>
    /// RPG 入口：按调用方给出的显式不可变单位列表同步（如每位玩家独立的
    /// <c>RpgPlayerView.Actors</c>），半径/上限照常筛选。
    /// <para>**不读取也不消费** <paramref name="frame"/>.events：RPG 的死亡真值不来自全局
    /// WbEvent（全局焦点/截断会让远处玩家的事件缺失）。列表里消失的单位只 remove 实体，
    /// 不发 entity_status 也不进入死亡等待，死亡动画由 RPG 层按本体确认的死亡另行处理。</para>
    /// <para><paramref name="frame"/> 仅为调用约定保留，可传 null；<paramref name="selfUnitId"/>
    /// 仍排除玩家自己的化身。</para>
    /// <para>只有这条 RPG 路径会给人形人类（<c>human</c>/<c>civ_human</c>）套用原版平原村民的
    /// 职业和真实幼年状态；普通模式、其他种族保持原有外观。</para>
    /// </summary>
    public void Update(
        NetworkStream s, WbFrame frame, IReadOnlyList<WbActor> actors,
        double px, double py, double pz,
        float[] yGrid, int mapW, int mapH, int blocksPerTile,
        double radiusBlocks, int maxEntities, long selfUnitId)
    {
        UpdateCore(s, frame, actors, px, py, pz, yGrid, mapW, mapH, blocksPerTile,
            radiusBlocks, maxEntities, selfUnitId, false, true);
    }

    /// <summary>
    /// 同步核心：列表可能是全局列表（<paramref name="consumeGlobalEvents"/> = true，保持旧行为）
    /// 或玩家独立快照（false，不碰全局事件窗口）。两条路径共用同一套 spawn/move/remove 逻辑。
    /// <paramref name="rpgHumanAppearance"/> 只有玩家独立 RPG 快照入口传 true，
    /// 用来启用人形人类的职业与真实幼年外观；其余入口不改变外观。
    /// </summary>
    private void UpdateCore(
        NetworkStream s, WbFrame frame, IReadOnlyList<WbActor> actors,
        double px, double py, double pz,
        float[] yGrid, int mapW, int mapH, int blocksPerTile,
        double radiusBlocks, int maxEntities, long selfUnitId,
        bool consumeGlobalEvents, bool rpgHumanAppearance)
    {
        if (actors == null || yGrid == null)
        {
            return;
        }
        int count = actors.Count;

        double r2 = radiusBlocks * radiusBlocks;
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

            alive.Add(a.id);
            if (!_byUnit.ContainsKey(a.id))
            {
                toSpawn.Add(a);
            }
            else
            {
                toMove.Add(a);
            }
        }

        // 受击 / 死亡：**必须排在删除之前**，否则「这一帧发现它死了」会先被下面的删除逻辑
        // 把实体 remove 掉，死亡动画还没开始就没了。RPG 显式列表路径不消费全局事件。
        long nowMs = WbMcBridge.WbClock.Ms;
        if (consumeGlobalEvents)
        {
            ConsumeEvents(s, frame, nowMs);
        }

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
            double by = GroundY(yGrid, mapW, mapH, bx, bz, blocksPerTile);

            // 什么单位变什么生物：全在 EntityMap 里（种族判断、村民 biome、幼年体都在那）
            EntityLook look = EntityMap.For(a.race);
            bool rpgHumanVillager = rpgHumanAppearance && EntityMap.IsHuman(a.race);
            int profession = rpgHumanVillager
                ? EntityMap.VillagerProfessionFor(a.id, a.job)
                : EntityMap.VillagerProfessionNone;
            if (rpgHumanVillager)
            {
                // RPG 快照的 baby 已在 Unity 主线程从 Actor.isBaby() 采集，连接线程只读纯数据。
                look.Baby = a.baby;
            }

            byte[] add = McEntityBody.AddEntity(eid, GuidFor(a.id), look.TypeId,
                bx, by, bz, 0f, 0f, 0f, 0);
            McWire.Send(s, McWire.Frame(McEntityBody.PlayAddEntity, b => b.Write(add, 0, add.Length)));

            byte[] name = McEntityBody.SetName(eid, DisplayName(a));
            McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(name, 0, name.Length)));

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
            };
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
            if (rpgHumanAppearance)
            {
                // 必须在移动分支的 continue 前做：站着不动的单位也可能长大或换职业。
                UpdateRpgHumanVillager(s, a, sp);
            }
            double bx = a.x * blocksPerTile;
            double bz = BlockZFromTileY(a.y, mapH, blocksPerTile);
            double by = GroundY(yGrid, mapW, mapH, bx, bz, blocksPerTile);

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
    /// 处理单位事件：受击发 hurt_animation，死亡发 entity_status(3) 并把实体标成
    /// 「正在死」—— 删除逻辑会跳过它，等动画演完再 remove。
    ///
    /// <para>WorldBox 那边事件是**滚动窗口**发布的（最近几轮都还在表里），
    /// 所以这里必须按 <see cref="WbEvent.gen"/> 去重：处理过的轮次记在
    /// <c>_lastEventRound</c> 上，只处理更大的。不去重的话，同一发受击会在窗口的
    /// 每一轮里重播一次，单位会一直闪红。</para>
    /// </summary>
    private void ConsumeEvents(NetworkStream s, WbFrame frame, long nowMs)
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
            if (ev.kind == 2)
            {
                // 死亡：客户端收到 entity_status(3) 会播死亡音效并进入倒地姿态。
                // 已经在死就别重复发，免得每次采样都重置一次死亡计时。
                if (sp.DyingUntil > nowMs)
                {
                    continue;
                }
                byte[] st = McEntityBody.EntityEvent(sp.EntityId, 3);
                McWire.Send(s, McWire.Frame(McEntityBody.PlayEntityEvent, b => b.Write(st, 0, st.Length)));
                sp.DyingUntil = nowMs + DyingMs;
            }
            else
            {
                if (sp.DyingUntil > nowMs)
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

    /// <summary>MC 实体 id → WorldBox 单位 id（玩家攻击要用）；查不到返回 -1</summary>
    public long UnitOf(int entityId)
    {
        long unit;
        return _byEntity.TryGetValue(entityId, out unit) ? unit : -1L;
    }

    /// <summary>单位脚下的地面 y（兔子脚底 = 地表方块顶面）</summary>
    private static double GroundY(float[] yGrid, int mapW, int mapH, double bx, double bz, int scale)
    {
        int wx = (int)Math.Floor(bx);
        int wz = (int)Math.Floor(bz);
        int y = McChunkBody.SurfaceAt(yGrid, mapW, mapH, wx, wz, scale);
        return y + 1.0;
    }

    /// <summary>
    /// RPG 人类村民的增量外观更新：只在职业或幼年状态真正变化时补发对应元数据，
    /// 不重生成实体、不改名称、不动位置/移动包。其他种族直接跳过。
    /// </summary>
    private static void UpdateRpgHumanVillager(NetworkStream s, WbActor a, Spawned sp)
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
