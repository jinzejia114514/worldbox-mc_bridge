using System;
using System.Collections.Generic;
using UnityEngine;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 一位 Java RPG 玩家的独立单位视野请求。只在 Unity 主线程填写并交给 <see cref="RpgVisibility.Build"/>。
    /// <para>
    /// <see cref="X"/>/<see cref="Y"/> 与 <see cref="WbActor"/> 相同，是 WorldBox 连续格坐标（格心 = 格号 + 0.5）。
    /// MC 方块坐标用 <see cref="RpgVisibility.FromBlockPosition"/> 换算：x = blockX / 4，y = mapH - blockZ / 4。
    /// </para>
    /// </summary>
    internal sealed class RpgViewRequest
    {
        /// <summary>会话所属的稳定玩家键（如 java-offline:name）；每名玩家必须不同。</summary>
        internal string PlayerKey;

        /// <summary>WorldBox 连续格坐标 X（世界盒子的 x，一格 = 4 个 MC 方块）。</summary>
        internal float X;

        /// <summary>WorldBox 连续格坐标 Y（世界盒子的 y，一格 = 4 个 MC 方块；不是 MC 的 z）。</summary>
        internal float Y;

        /// <summary>可见半径（MC 方块，水平 XZ 距离）；&lt;= 0 用 <see cref="RpgVisibility.DefaultRadiusBlocks"/>，默认 96。</summary>
        internal int RadiusBlocks = RpgVisibility.DefaultRadiusBlocks;

        /// <summary>该玩家视野的可见单位上限；&lt;= 0 用 <see cref="RpgVisibility.DefaultMaxUnits"/>，默认 64。</summary>
        internal int MaxUnits = RpgVisibility.DefaultMaxUnits;

        /// <summary>
        /// 交互目标 / 委托人等优先单位 id（<see cref="ActorData.id"/>）。这些单位只要活着且仍在半径内，
        /// 就先占名额，之后才按距离补普通单位；顺序即优先顺序。可空。
        /// </summary>
        internal long[] PriorityActorIds;

        /// <summary>调用方认为的当前地图宽（格）；0 表示由 <see cref="MapBox.width"/> 读取，非 0 时必须与之一致。</summary>
        internal int MapW;

        /// <summary>调用方认为的当前地图高（格）；0 表示由 <see cref="MapBox.height"/> 读取，非 0 时必须与之一致。</summary>
        internal int MapH;

        /// <summary>可选的运行代号（<c>worldEpoch</c>），仅原样回显到快照，不做校验。</summary>
        internal long WorldEpoch;
    }

    /// <summary>
    /// 一位玩家在某个 revision 的独立可见单位快照。只在 Unity 主线程由 <see cref="RpgVisibility"/> 构造；
    /// 发布后不再修改。只含 <see cref="WbActor"/> 纯数据拷贝与字符串，不持有 <c>Actor</c> / Unity 对象，
    /// 可交给连接线程只读。
    /// <para>
    /// 语义：快照只断言“本轮可见的单位”。<see cref="Actors"/> 里没有某单位只表示本轮不可见，
    /// **不表示它死亡**。离开半径、跨图、断线都要由调用方按“移除实体但不播死亡”处理；
    /// 本体确认死亡（<c>checkDeath/getHit</c> 归属或真实存活状态）才可触发死亡流程。
    /// </para>
    /// </summary>
    internal sealed class RpgPlayerView
    {
        private static readonly WbActor[] NoActors = new WbActor[0];

        private readonly WbActor[] _actors;

        internal readonly string PlayerKey;
        internal readonly long Revision;
        internal readonly long WorldEpoch;

        /// <summary>本轮实际入选的单位数（= <see cref="Actors"/> 的 Count）。</summary>
        internal readonly int Count;

        /// <summary>半径内活着的单位数（限额截断前）；用于日志/调参。</summary>
        internal readonly int InRangeCount;

        /// <summary>入选单位中由优先名单保留的名额数。</summary>
        internal readonly int PriorityIncluded;

        /// <summary>半径内活着的单位数超过 <see cref="RpgViewRequest.MaxUnits"/> 时为 true。</summary>
        internal readonly bool Truncated;

        /// <summary>null 表示有效快照；非 null 表示本次请求被拒绝，Actors 为空。</summary>
        internal readonly string Error;

        internal bool IsValid { get { return Error == null; } }

        /// <summary>本轮可见单位，按距离（近→远）、同距按单位 id 升序排列。不可在原处修改。</summary>
        internal IReadOnlyList<WbActor> Actors { get { return _actors; } }

        internal WbActor GetActor(int index) { return _actors[index]; }

        private RpgPlayerView(string playerKey, long revision, long worldEpoch, WbActor[] actors,
            int inRangeCount, int priorityIncluded, bool truncated, string error)
        {
            PlayerKey = playerKey;
            Revision = revision;
            WorldEpoch = worldEpoch;
            _actors = actors ?? NoActors;
            Count = _actors.Length;
            InRangeCount = inRangeCount;
            PriorityIncluded = priorityIncluded;
            Truncated = truncated;
            Error = error;
        }

        internal static RpgPlayerView Invalid(string playerKey, long revision, long worldEpoch, string error)
        {
            return new RpgPlayerView(playerKey, revision, worldEpoch, NoActors, 0, 0, false,
                string.IsNullOrEmpty(error) ? "invalid request" : error);
        }

        internal static RpgPlayerView Valid(string playerKey, long revision, long worldEpoch, WbActor[] actors,
            int inRangeCount, int priorityIncluded, bool truncated)
        {
            return new RpgPlayerView(playerKey, revision, worldEpoch, actors, inRangeCount, priorityIncluded,
                truncated, null);
        }
    }

    /// <summary>
    /// 按玩家独立中心查询可见单位。**只能由 Unity 主线程调用**，只在一次调用内读取
    /// <c>MapBox.instance.units</c> 和 <c>Actor</c>，绝不把 <c>Actor</c> / Unity 对象放进返回值。
    /// <para>
    /// 与现有的全局采集完全分离：不读也不写 <c>WbSnapshot.FocusTileX/FocusTileZ</c>，不依赖
    /// <c>WbSnapshot.LastActors</c>（它会被全局焦点和 256 上限截断），也不产生死亡事件。
    /// </para>
    /// <para>
    /// 预算：一次 <see cref="Build"/> 对 <c>world.units.getSimpleList()</c> 只扫一遍（O(U)）；
    /// 每个活单位对 P 名玩家做一次距离判定（O(U·P)）；随后每名玩家只在本玩家半径内的候选
    /// （C_p 个）上做有界堆选择（O(C_p log K_p)，K_p = MaxUnits ≤ <see cref="MaxUnitsHardCap"/>）
    /// 与 O(K_p log K_p) 排序。输出只为每名玩家入选的至多 K_p 个单位新建 <see cref="WbActor"/>
    /// 拷贝与一份数组；共享候选/临时表在调用内复用，并在调用结束时清空。
    /// </para>
    /// <para>
    /// 选择规则：半径内、活着（<c>isAlive()</c> 且 <c>health &gt; 0</c>）的单位先按
    /// <see cref="RpgViewRequest.PriorityActorIds"/> 顺序占名额（最多 MaxUnits 个，重复 id 只算一次），
    /// 剩余名额按距离近→远、同距按 id 升序补普通单位；最后整份入选集合仍按距离近→远、同距按 id
    /// 升序输出，因此优先单位不会因为更远而挤掉更近的普通单位名额，但仍会占据总名额。
    /// </para>
    /// </summary>
    internal static class RpgVisibility
    {
        /// <summary>与区块、角色及近战距离使用相同的实时投影倍率。</summary>
        internal static int BlocksPerTile { get { return McServer.BlocksPerTile; } }

        /// <summary>默认可见半径（MC 方块），与基岩版单位同步的 96 格贴近。</summary>
        internal const int DefaultRadiusBlocks = 96;

        /// <summary>默认每名玩家可见单位上限。</summary>
        internal const int DefaultMaxUnits = 64;

        /// <summary>单名玩家 MaxUnits 的硬上限，防止调用方传入无界值。</summary>
        internal const int MaxUnitsHardCap = 256;

        /// <summary>每次请求最多读取的优先 id 数量（超出部分忽略）。</summary>
        internal const int MaxPriorityIds = 256;

        /// <summary>玩家位置允许超出地图边缘的容差（WorldBox 格），用来容纳贴边与瞬时越界。</summary>
        private const float PositionMarginTiles = 4f;

        private static readonly WbActor[] NoActors = new WbActor[0];
        private static readonly Dictionary<string, long> Revisions =
            new Dictionary<string, long>(StringComparer.Ordinal);

        // 仅主线程使用、单次调用内复用的临时表；调用结束一律 Clear。
        private static readonly List<Candidate> Candidates = new List<Candidate>(2048);
        private static readonly List<Entry> Entries = new List<Entry>(256);
        private static readonly List<Entry> Selected = new List<Entry>(128);
        private static readonly List<Entry> PriorityPicks = new List<Entry>(16);
        private static readonly List<Entry> Heap = new List<Entry>(128);

        private struct Candidate
        {
            internal Actor Actor;
            internal ActorData Data;
            internal float X;
            internal float Y;
            internal long Id;
        }

        private struct Entry
        {
            internal int CandidateIndex;
            internal double Dist2;
            internal long Id;
            internal int PriorityRank;
        }

        private sealed class Slot
        {
            internal RpgViewRequest Request;
            internal string Key;
            internal long Revision;
            internal long WorldEpoch;
            internal int MaxUnits;
            internal double RadiusSq;
            internal Dictionary<long, int> PriorityRanks;
            internal string Error;
        }

        /// <summary>
        /// 把 MC 玩家方块位置直接换算成 WorldBox 连续格坐标（与 <see cref="WbActor.x"/>/<see cref="WbActor.y"/> 同一套）：
        /// <c>x = blockX / 4</c>、<c>y = mapH - blockZ / 4</c>。不读 Unity 状态，可在主线程任意外使用。
        /// </summary>
        internal static void FromBlockPosition(double blockX, double blockZ, int mapH, out float tileX, out float tileY)
        {
            tileX = (float)(blockX / BlocksPerTile);
            tileY = (float)(mapH - blockZ / BlocksPerTile);
        }

        /// <summary>
        /// 世界切换 / 卸载时丢弃临时表与玩家 revision 目录。只能在 Unity 主线程调用，
        /// 且必须确认上一世界的全部快照都已丢弃（否则同名玩家的 revision 可能从 1 重新开始）。
        /// </summary>
        internal static void ResetForWorldChange()
        {
            Candidates.Clear();
            Entries.Clear();
            Selected.Clear();
            PriorityPicks.Clear();
            Heap.Clear();
            Revisions.Clear();
        }

        /// <summary>
        /// 为这一轮的每位玩家构造独立视野。返回列表与 <paramref name="requests"/> 等长、同序；
        /// 单个请求无效时对应快照的 <see cref="RpgPlayerView.IsValid"/> 为 false 且 <see cref="RpgPlayerView.Error"/>
        /// 给出原因，不影响同批其他玩家。
        /// </summary>
        internal static List<RpgPlayerView> Build(MapBox world, IList<RpgViewRequest> requests)
        {
            int count = requests != null ? requests.Count : 0;
            var views = new List<RpgPlayerView>(count);
            if (count == 0)
            {
                return views;
            }

            int w = MapBox.width;
            int h = MapBox.height;
            bool worldOk = world != null && w > 0 && h > 0 && world.units != null;

            var slots = new List<Slot>(count);
            bool anyUsable = false;
            for (int i = 0; i < count; i++)
            {
                Slot slot = Prepare(requests[i], w, h, worldOk);
                slots.Add(slot);
                if (slot.Error == null)
                {
                    anyUsable = true;
                }
            }

            try
            {
                if (anyUsable)
                {
                    CollectCandidates(world, w, h, slots);
                }

                for (int i = 0; i < slots.Count; i++)
                {
                    views.Add(BuildView(slots[i]));
                }
            }
            finally
            {
                // 不把任何 Actor / ActorData 引用留到本次主线程调用之外。
                Candidates.Clear();
                Entries.Clear();
                Selected.Clear();
                PriorityPicks.Clear();
                Heap.Clear();
            }

            return views;
        }

        private static Slot Prepare(RpgViewRequest request, int w, int h, bool worldOk)
        {
            var slot = new Slot();
            slot.Request = request;
            if (request == null)
            {
                slot.Error = "请求为空";
                return slot;
            }

            slot.Key = request.PlayerKey;
            slot.WorldEpoch = request.WorldEpoch;

            if (string.IsNullOrEmpty(request.PlayerKey))
            {
                slot.Error = "PlayerKey 为空";
                return slot;
            }

            slot.Revision = NextRevision(request.PlayerKey);

            if (!worldOk)
            {
                slot.Error = "WorldBox 世界未就绪";
                return slot;
            }
            if ((request.MapW != 0 && request.MapW != w) || (request.MapH != 0 && request.MapH != h))
            {
                slot.Error = "地图尺寸不匹配: request=" + request.MapW + "x" + request.MapH
                    + " world=" + w + "x" + h;
                return slot;
            }
            float padX = Math.Max(0, h - w) * 0.5f + PositionMarginTiles;
            float padY = Math.Max(0, w - h) * 0.5f + PositionMarginTiles;
            if (float.IsNaN(request.X) || float.IsInfinity(request.X)
                || float.IsNaN(request.Y) || float.IsInfinity(request.Y)
                || request.X < -padX || request.Y < -padY || request.X > w + padX || request.Y > h + padY)
            {
                slot.Error = "玩家位置无效: " + request.X + "," + request.Y;
                return slot;
            }

            int radiusBlocks = request.RadiusBlocks;
            if (radiusBlocks <= 0)
            {
                radiusBlocks = DefaultRadiusBlocks;
            }
            // 超过整张地图的半径与整图等价；夹到地图跨度，避免无界距离计算。
            int maxRadiusBlocks = (Math.Max(w, h) + 4) * BlocksPerTile;
            if (radiusBlocks > maxRadiusBlocks)
            {
                radiusBlocks = maxRadiusBlocks;
            }

            int maxUnits = request.MaxUnits;
            if (maxUnits <= 0)
            {
                maxUnits = DefaultMaxUnits;
            }
            if (maxUnits > MaxUnitsHardCap)
            {
                maxUnits = MaxUnitsHardCap;
            }

            long[] priorities = request.PriorityActorIds;
            if (priorities != null && priorities.Length > 0)
            {
                int n = Math.Min(priorities.Length, MaxPriorityIds);
                var ranks = new Dictionary<long, int>(n);
                for (int i = 0; i < n; i++)
                {
                    long id = priorities[i];
                    if (id > 0 && !ranks.ContainsKey(id))
                    {
                        ranks[id] = ranks.Count;    // 首次出现的位置即优先顺序
                    }
                }
                if (ranks.Count > 0)
                {
                    slot.PriorityRanks = ranks;
                }
            }

            slot.MaxUnits = maxUnits;
            double rb = radiusBlocks;
            slot.RadiusSq = rb * rb;
            return slot;
        }

        private static long NextRevision(string playerKey)
        {
            long revision;
            if (Revisions.TryGetValue(playerKey, out revision))
            {
                if (revision == long.MaxValue)
                {
                    revision = 0L;
                }
                revision++;
            }
            else
            {
                revision = 1L;
            }
            Revisions[playerKey] = revision;
            return revision;
        }

        /// <summary>
        /// 共享采集：只遍历一次世界单位表，把“至少落在一名有效玩家半径内”的活单位放进候选表，
        /// 之后的逐玩家距离筛选只在这份更小的候选表上做。候选表只持有本次主线程调用内的引用。
        /// </summary>
        private static void CollectCandidates(MapBox world, int w, int h, List<Slot> slots)
        {
            List<Actor> units = world.units.getSimpleList();
            if (units == null)
            {
                return;
            }

            for (int i = 0; i < units.Count; i++)
            {
                Actor actor = units[i];
                if (actor == null || !actor.isAlive())
                {
                    continue;
                }

                // 与 WbSnapshot 一致：死到 0 血但还挂着 isAlive 的单位不算可见活单位。
                ActorData data = actor.getData() as ActorData;
                if (data == null || data.health <= 0 || data.id <= 0)
                {
                    continue;
                }

                float x;
                float y;
                if (!TryPosition(actor, w, h, out x, out y))
                {
                    continue;
                }

                bool nearAny = false;
                for (int p = 0; p < slots.Count; p++)
                {
                    Slot slot = slots[p];
                    if (slot.Error != null)
                    {
                        continue;
                    }
                    double dx = (x - slot.Request.X) * (double)BlocksPerTile;
                    double dz = (y - slot.Request.Y) * (double)BlocksPerTile;
                    if (dx * dx + dz * dz <= slot.RadiusSq)
                    {
                        nearAny = true;
                        break;
                    }
                }
                if (!nearAny)
                {
                    continue;
                }

                Candidates.Add(new Candidate
                {
                    Actor = actor,
                    Data = data,
                    X = x,
                    Y = y,
                    Id = data.id,
                });
            }
        }

        private static RpgPlayerView BuildView(Slot slot)
        {
            if (slot.Error != null)
            {
                return RpgPlayerView.Invalid(slot.Key ?? "", slot.Revision, slot.WorldEpoch, slot.Error);
            }

            float px = slot.Request.X;
            float py = slot.Request.Y;
            double radiusSq = slot.RadiusSq;
            int maxUnits = slot.MaxUnits;

            Entries.Clear();
            for (int i = 0; i < Candidates.Count; i++)
            {
                Candidate c = Candidates[i];
                double dx = (c.X - px) * (double)BlocksPerTile;
                double dz = (c.Y - py) * (double)BlocksPerTile;
                double dist2 = dx * dx + dz * dz;
                if (dist2 > radiusSq)
                {
                    continue;
                }

                int rank = -1;
                if (slot.PriorityRanks != null)
                {
                    int found;
                    if (slot.PriorityRanks.TryGetValue(c.Id, out found))
                    {
                        rank = found;
                    }
                }

                Entries.Add(new Entry
                {
                    CandidateIndex = i,
                    Dist2 = dist2,
                    Id = c.Id,
                    PriorityRank = rank,
                });
            }

            // 1) 优先目标准先占名额（按请求里的 id 顺序）。
            PriorityPicks.Clear();
            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].PriorityRank >= 0)
                {
                    PriorityPicks.Add(Entries[i]);
                }
            }
            PriorityPicks.Sort(CompareByPriorityRank);

            Selected.Clear();
            int priorityIncluded = 0;
            for (int i = 0; i < PriorityPicks.Count && Selected.Count < maxUnits; i++)
            {
                Selected.Add(PriorityPicks[i]);
                priorityIncluded++;
            }

            // 2) 剩余名额用有界大顶堆保留最近的普通单位：根是“当前入选里最差的一个”。
            int remaining = maxUnits - Selected.Count;
            if (remaining > 0)
            {
                Heap.Clear();
                for (int i = 0; i < Entries.Count; i++)
                {
                    Entry e = Entries[i];
                    if (e.PriorityRank >= 0)
                    {
                        continue;
                    }
                    HeapOffer(e, remaining);
                }
                for (int i = 0; i < Heap.Count; i++)
                {
                    Selected.Add(Heap[i]);
                }
            }

            // 3) 入选集合统一按距离近→远、同距按 id 升序输出。
            Selected.Sort(CompareByDistanceThenId);

            WbActor[] actors = Selected.Count == 0 ? NoActors : new WbActor[Selected.Count];
            for (int i = 0; i < Selected.Count; i++)
            {
                Entry e = Selected[i];
                Candidate c = Candidates[e.CandidateIndex];
                Actor a = c.Actor;
                ActorData data = c.Data;

                var dto = new WbActor();
                dto.id = c.Id;
                dto.race = a.asset != null && a.asset.id != null ? a.asset.id : "unknown";
                dto.x = c.X;
                dto.y = c.Y;
                dto.hp = data.health;
                dto.max_hp = a.getMaxHealth();
                dto.kingdom = a.kingdom != null ? (int)a.kingdom.id : 0;
                // 不调用 actor.getName()：它可能现场生成名字并改写本体数据；这里只读已存的纯字符串。
                dto.name = data.name ?? "";
                if (a.citizen_job != null)
                {
                    dto.job = a.citizen_job.id;
                }
                // 这里仍在 Unity 主线程：只把本体真实生长状态拷进纯数据快照，连接线程不碰 Actor。
                dto.baby = a.isBaby();
                dto.alive = true;
                dto.altitude = a.position_height;
                LiveView.FillActor(dto, a);
                actors[i] = dto;
            }

            return RpgPlayerView.Valid(slot.Key, slot.Revision, slot.WorldEpoch, actors,
                Entries.Count, priorityIncluded, Entries.Count > maxUnits);
        }

        /// <summary>
        /// 位置规则与 WbSnapshot 一致：优先用合法的连续位置 <c>current_position</c>，否则退回格心
        /// （<c>current_tile.pos + 0.5</c>）。两者都不可用时跳过，绝不把 -100000 的空向量当真位置。
        /// </summary>
        private static bool TryPosition(Actor actor, int w, int h, out float x, out float y)
        {
            WorldTile tile = actor.current_tile;
            bool hasTile = tile != null;
            x = 0f;
            y = 0f;
            if (hasTile)
            {
                x = tile.pos.x + 0.5f;
                y = tile.pos.y + 0.5f;
            }

            Vector2 cp = actor.current_position;
            bool cpValid = cp.x >= -1f && cp.y >= -1f && cp.x <= w + 1f && cp.y <= h + 1f;
            if (cpValid)
            {
                x = cp.x;
                y = cp.y;
            }
            return hasTile || cpValid;
        }

        private static int CompareByPriorityRank(Entry a, Entry b)
        {
            return a.PriorityRank.CompareTo(b.PriorityRank);
        }

        private static int CompareByDistanceThenId(Entry a, Entry b)
        {
            int c = a.Dist2.CompareTo(b.Dist2);
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        }

        /// <summary>有界大顶堆：只保留当前最优的 <paramref name="capacity"/> 项（小 Distance² / 小 id 更优）。</summary>
        private static void HeapOffer(Entry e, int capacity)
        {
            if (capacity <= 0)
            {
                return;
            }
            if (Heap.Count < capacity)
            {
                Heap.Add(e);
                int i = Heap.Count - 1;
                while (i > 0)
                {
                    int parent = (i - 1) >> 1;
                    if (CompareByDistanceThenId(Heap[i], Heap[parent]) <= 0)
                    {
                        break;      // 新项不比父项差（父堆已满足大顶性质）
                    }
                    Entry tmp = Heap[i];
                    Heap[i] = Heap[parent];
                    Heap[parent] = tmp;
                    i = parent;
                }
                return;
            }

            // 候选不优于当前最差（根）就直接丢弃；否则替换根并下沉。
            if (CompareByDistanceThenId(e, Heap[0]) >= 0)
            {
                return;
            }
            Heap[0] = e;
            int cur = 0;
            while (true)
            {
                int left = cur * 2 + 1;
                if (left >= Heap.Count)
                {
                    break;
                }
                int right = left + 1;
                int worst = left;
                if (right < Heap.Count && CompareByDistanceThenId(Heap[right], Heap[left]) > 0)
                {
                    worst = right;
                }
                if (CompareByDistanceThenId(Heap[worst], Heap[cur]) <= 0)
                {
                    break;
                }
                Entry tmp = Heap[worst];
                Heap[worst] = Heap[cur];
                Heap[cur] = tmp;
                cur = worst;
            }
        }
    }
}
