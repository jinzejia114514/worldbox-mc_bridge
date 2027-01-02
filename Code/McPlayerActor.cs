using System;
using System.Collections.Generic;
using UnityEngine;

namespace WbMcBridge
{
    /// <summary>
    /// 把一个 Minecraft 玩家在 WorldBox 的地图上显示成一个**人类单位**，并周期性闪一下作「定位提示」。
    ///
    /// <para>源码依据（.decompiled_sources）：</para>
    /// <list type="bullet">
    /// <item><c>ActorManager.spawnNewUnit(string pActorAssetID, WorldTile pTile, bool pSpawnSound,
    /// bool pMiracleSpawn, float pSpawnHeight, Subspecies, bool pGiveOwnerlessItems, bool pAdultAge)</c>
    /// —— 造单位。</item>
    /// <item><c>Actor.spawnOn(WorldTile pTile, float pZHeight = 0f)</c> —— 传送/落位。</item>
    /// <item><c>Actor.isKing()</c> 的实现是 <c>hasKingdom() &amp;&amp; kingdom.king == this</c>，
    /// 所以「君主头顶的标记」本质上是**王国**给的（UnitMetaBanners 里
    /// <c>_banner_kingdom.check = () =&gt; actor.isKingdomCiv()</c>）。
    /// 这里用 <c>KingdomManager.makeNewCivKingdom(actor, null, false)</c> 给他建一个真实王国：
    /// 该方法内部会做 <c>actor.joinKingdom(kingdom)</c> + <c>kingdom.setKing(actor)</c>，
    /// 于是 <c>isKing()</c> 为真，君主旗标自动出现。</item>
    /// <item>断开连接时把化身从世界里抹掉：<c>Actor.dieAndDestroy(AttackType)</c> 走
    /// <c>die(pDestroy: true)</c>，会从 units 池里移除；王国没人了就跟着删，免得
    /// 每次上下线都留一个空王国。</item>
    /// </list>
    /// </summary>
    public static partial class McPlayerActor
    {
        /// <summary>人类单位的 actor asset id</summary>
        public const string HumanAssetId = "human";

        private sealed class Entry
        {
            public int ConnId;
            public string Name;
            public int TileX;
            public int TileZ;
            public bool Present;
            public Actor Unit;
            public Kingdom Realm;
            public bool SpawnFailed;
            public bool RealmFailed;
            public Mc.EmbeddedPlayers.Position Player;
            public readonly BorderCursor Borders = new BorderCursor();
            public readonly TownBoard Board = new TownBoard();
            public long NextHud, NextGuard, NextShop, Territory = long.MinValue;

            /// <summary>下一次补无敌状态的时间点（WbClock.Ms，单调毫秒）</summary>
            public long InvincibleAt;
        }

        private static readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        private static readonly List<Entry> _doomed = new List<Entry>();
        private static readonly object _lock = new object();

        /// <summary>
        /// 每个连接当前化身单位的 `ActorData.id`。服务端线程要用它把自己那具化身
        /// 从 MC 生物同步里排掉（那是玩家本人，不该再长出一个兔子）。
        /// 只在主线程写，服务端线程读，读写都在 `_lock` 里。
        /// </summary>
        private static readonly Dictionary<int, long> _avatarIds = new Dictionary<int, long>();

        /// <summary>服务端线程调用：这个连接对应的化身单位 id，没有就返回 -1</summary>
        public static long AvatarIdOf(int connId)
        {
            lock (_lock)
            {
                long id;
                return _avatarIds.TryGetValue(connId, out id) ? id : -1L;
            }
        }

        /// <summary>单位 id 是否属于当前受保护的创造/旁观玩家化身。</summary>
        public static bool IsAvatar(long unitId)
        {
            if (unitId <= 0L)
            {
                return false;
            }
            lock (_lock)
            {
                return _avatarIds.ContainsValue(unitId);
            }
        }

        /// <summary>
        /// 无敌状态的续期间隔（秒）。WorldBox 的状态是带计时的，
        /// 到期就没了，所以每几秒补一次。
        /// </summary>
        private const float InvincibleRefreshSeconds = 5f;

        /// <summary>挂上去的无敌状态时长（秒），比续期间隔长很多，保证不会断档</summary>
        private const float InvincibleSeconds = 60f;

        /// <summary>待结算攻击队列上限，超过就丢，避免刷包把主线程拖死。</summary>
        private const int MaxPendingHits = 256;

        /// <summary>攻击距离（WorldBox 格）。MC 的触及距离换算过来约 1.1 格，留足延迟余量。</summary>
        private const float MaxHitRangeTiles = 3f;

        /// <summary>服务端线程调用：玩家打中了某个 WorldBox 单位，记下来到主线程去结算</summary>
        public static void RequestHit(int connId, long unitId, float damage)
        {
            if (unitId <= 0L || damage <= 0f)
            {
                return;
            }
            lock (_lock)
            {
                if (_hits.Count >= MaxPendingHits)
                {
                    return;
                }
                _hits.Add(new HitRequest { ConnId = connId, UnitId = unitId, Damage = damage });
            }
        }

        private struct HitRequest
        {
            public int ConnId;
            public long UnitId;
            public float Damage;
        }

        private static readonly List<HitRequest> _hits = new List<HitRequest>();

        /// <summary>服务端线程调用：更新某个连接对应的玩家位置</summary>
        public static void Set(int connId, string name, int tileX, int tileZ, bool present)
        {
            lock (_lock)
            {
                Entry e;
                if (!_entries.TryGetValue(connId, out e))
                {
                    e = new Entry();
                    e.ConnId = connId;
                    _entries[connId] = e;
                }
                e.Name = name;
                e.TileX = tileX;
                e.TileZ = tileZ;
                e.Present = present;
            }
        }

        /// <summary>
        /// 服务端线程调用：连接结束。这里只把条目摘下来，真正杀单位在主线程
        /// （Unity 对象不能跨线程碰）。
        /// </summary>
        public static void Remove(int connId)
        {
            lock (_lock)
            {
                Entry e;
                if (!_entries.TryGetValue(connId, out e))
                {
                    return;
                }
                _entries.Remove(connId);
                _avatarIds.Remove(connId);
                if (e.Unit != null)
                {
                    _doomed.Add(e);
                }
            }
        }

        /// <summary>Unity 主线程调用</summary>
        public static void Tick()
        {
            MapBox world = MapBox.instance;
            if (world == null || world.units == null)
            {
                return;
            }

            KillDoomed(world);
            ApplyHits(world);

            Entry[] list;
            lock (_lock)
            {
                if (_entries.Count == 0)
                {
                    return;
                }
                list = new Entry[_entries.Count];
                int i = 0;
                foreach (var kv in _entries)
                {
                    list[i] = kv.Value;
                    i++;
                }
            }

            for (int i = 0; i < list.Length; i++)
            {
                Entry e = list[i];
                if (!e.Present)
                {
                    continue;
                }

                WorldTile tile = world.GetTile(e.TileX, e.TileZ);
                if (tile == null)
                {
                    continue;
                }

                if (e.Unit == null || e.Unit.isRekt())
                {
                    if (e.Unit != null)
                    {
                        LiveView.UnbindPlayerActor(e.Unit);
                    }
                    e.Unit = null;
                    e.Realm = null;
                    if (e.SpawnFailed)
                    {
                        continue;
                    }
                    Actor made = world.units.spawnNewUnit(HumanAssetId, tile, false, false, 0f, null, false, true);
                    if (made == null)
                    {
                        e.SpawnFailed = true;
                        Main.Log("[player] spawnNewUnit('" + HumanAssetId + "') 返回 null，检查 actor asset id");
                        continue;
                    }
                    e.Unit = made;
                    try
                    {
                        ActorData data = WbAccess.Data(made);
                        if (data != null)
                        {
                            long unitId = data.id;
                            lock (_lock)
                            {
                                _avatarIds[e.ConnId] = unitId;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Main.Log("[player] 记录化身单位 id 失败: " + ex.Message);
                    }
                    // LiveView 客户端回传的皮肤按会话号绑定到这个单位；未装插件时没有图标，自动保留人类外观。
                    LiveView.BindPlayerActor(e.ConnId, made);
                    try
                    {
                        WbAccess.Data(made).name = e.Name;
                    }
                    catch (Exception ex)
                    {
                        Main.Log("[player] 设置名字失败: " + ex.Message);
                    }
                }
                else
                {
                    // 每帧强行落位：WorldBox 的 AI 会自己走开，这里以 MC 的位置为准
                    WbAccess.ForceSpawnOn(e.Unit, tile);
                }

                if (e.Player != null) MirrorVitals(e);
                // 化身无敌：挂 WorldBox 自己的 "invincible" 状态。
                // 状态是带计时的，到期就掉，所以隔几秒续一次；
                // 生效点在 `Actor.canBeAttacked`：`!hasHealth() || is_invincible` 直接返回 false。
                long nowInv = WbClock.Ms;
                if (e.Unit != null && !e.Unit.isRekt() && nowInv >= e.InvincibleAt)
                {
                    if (WbAccess.AddStatus(e.Unit, "invincible", InvincibleSeconds))
                    {
                        e.InvincibleAt = nowInv + (long)(InvincibleRefreshSeconds * 1000f);
                    }
                    else
                    {
                        e.InvincibleAt = nowInv + 1000L;      // 挂失败就一秒后再试
                    }
                }

                // 给他一个真实的王国：kingdom.setKing(actor) 之后 isKing() 为真，
                // UnitMetaBanners 的王国旗帜（君主头顶那个标记）就会自动出现。
                if (e.Realm == null && !e.RealmFailed)
                {
                    try
                    {
                        e.Realm = world.kingdoms.makeNewCivKingdom(e.Unit, null, false);
                        if (e.Realm != null)
                        {
                            Main.Log("[player] " + e.Name + " 建立王国 id=" + e.Realm.id
                                + " tile=" + e.TileX + "," + e.TileZ
                                + " king=" + (e.Realm.king != null ? e.Realm.king.getName() : "null"));
                        }
                    }
                    catch (Exception ex)
                    {
                        e.RealmFailed = true;
                        Main.Log("[player] makeNewCivKingdom 失败: " + ex);
                    }
                }
                else if (e.Realm != null && e.Realm.king != e.Unit)
                {
                    // 王位被系统换掉（继承/内乱）就抢回来，保证标记一直在
                    try
                    {
                        e.Unit.joinKingdom(e.Realm);
                        e.Realm.setKing(e.Unit);
                    }
                    catch
                    {
                        e.Realm = null;
                    }
                }
                if (e.Player != null && e.Player.Dimension == 0)
                    UpdateKingdom(world, e, tile);
            }
        }

        /// <summary>玩家下线：单位消失，空王国一并收掉</summary>
        internal static void FlushRemoved()
        {
            if (MapBox.instance!=null) KillDoomed(MapBox.instance);
        }
        private static void KillDoomed(MapBox world)
        {
            Entry[] gone;
            lock (_lock)
            {
                if (_doomed.Count == 0)
                {
                    return;
                }
                gone = _doomed.ToArray();
                _doomed.Clear();
            }

            for (int i = 0; i < gone.Length; i++)
            {
                Actor actor = gone[i].Unit;
                Kingdom realm = gone[i].Realm;
                if (actor != null)
                {
                    LiveView.UnbindPlayerActor(actor);
                }
                try
                {
                    if (actor != null && !actor.isRekt())
                    {
                        actor.dieAndDestroy(AttackType.None);
                    }
                }
                catch (Exception ex)
                {
                    Main.Log("[player] 下线清理单位失败: " + ex.Message);
                }
                try
                {
                    if (realm != null && (realm.king == null || realm.king.isRekt()) && realm.countUnits() <= 0)
                    {
                        world.kingdoms.removeObject(realm);
                    }
                }
                catch (Exception ex)
                {
                    Main.Log("[player] 下线清理王国失败: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// 结算玩家打过来的这一批攻击。只在主线程跑：按单位 id 找到 Actor，
        /// 走 WorldBox 自己的 `getHit`，所以掉血、闪红、死亡判定、掉落全都跟着原版走。
        /// </summary>
        private static void ApplyHits(MapBox world)
        {
            HitRequest[] hits;
            lock (_lock)
            {
                if (_hits.Count == 0)
                {
                    return;
                }
                hits = _hits.ToArray();
                _hits.Clear();
            }

            var units = world.units.getSimpleList();
            if (units == null || units.Count == 0)
            {
                return;
            }
            // 一批命中只建一次 id → Actor 表，避免每次命中都线性扫一遍全图单位
            var byId = new Dictionary<long, Actor>(units.Count);
            for (int i = 0; i < units.Count; i++)
            {
                Actor a = units[i];
                if (a == null || a.isRekt())
                {
                    continue;
                }
                ActorData ad = WbAccess.Data(a);
                if (ad != null)
                {
                    byId[ad.id] = a;
                }
            }
            for (int h = 0; h < hits.Length; h++)
            {
                Actor target;
                if (!byId.TryGetValue(hits[h].UnitId, out target) || target == null || target.isRekt())
                {
                    continue;
                }
                if (!WithinReach(hits[h].ConnId, target))
                {
                    continue;
                }
                if (!IsAvatar(hits[h].UnitId)) WbAccess.GetHit(target, hits[h].Damage);
            }
        }

        /// <summary>目标是否还在发起攻击的玩家身边（主线程调用，读的是最新的世界位置）。</summary>
        private static bool WithinReach(int connId, Actor target)
        {
            int tx;
            int tz;
            lock (_lock)
            {
                Entry e;
                if (!_entries.TryGetValue(connId, out e))
                {
                    return false;
                }
                tx = e.TileX;
                tz = e.TileZ;
            }
            Vector2 cp = target.current_position;
            float dx = cp.x - (tx + 0.5f);
            float dy = cp.y - (tz + 0.5f);
            return dx * dx + dy * dy <= MaxHitRangeTiles * MaxHitRangeTiles;
        }
    }
}
