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
    public static class McPlayerActor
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
            }
        }

        /// <summary>玩家下线：单位消失，空王国一并收掉</summary>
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
    }
}
