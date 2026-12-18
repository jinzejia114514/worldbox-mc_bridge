using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;
using RpgActor = Actor;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 一个 Java RPG 玩家在 WorldBox 里的自有化身。
    ///
    /// 这里只做本体单位层的事情：
    /// - 用 WorldBox 自己的 createNewUnit 创建 adult "human"；不走旧 McPlayerActor.Set 的
    ///   无敌 + makeNewCivKingdom 分支，也不加 invincible 状态；
    /// - 只绑定 (Actor 引用, ActorData.id, lifeId)，所有状态查询都回到本体对象上；
    /// - 位置只在显式调用 <see cref="PlaceAt"/> 时写，不提供“每帧强制落位”；
    /// - 近战攻击用本体 Actor.getHit(..., pAttacker: 真实化身, ...)，死亡结论只认本体
    ///   isAlive()/checkDeath 的结果，不认 hasHealth()==false 或单位从列表消失。
    ///
    /// 不负责：触及/冷却/视线/阵营/城镇居民保护（由 P1 玩法层先校验后再调用 ApplyHit）。
    /// 也不关闭 WorldBox 的 AI：化身仍是普通单位，WorldBox 自己的行为可能在两次 PlaceAt
    /// 之间把它挪走；调用方只在收到玩家新位置或确认需要纠正漂移时调 PlaceAt，
    /// 静止时不要每 tick 重落位。
    ///
    /// 创建时通过 ActorManager.createNewUnit(..., pSpawnWithItems: false) 关闭默认武器/装备，
    /// 避免替 RPG 背包生成 WorldBox 物品；仍会走 finalizeActor → checkDefaultKingdom，
    /// 因此单位会挂在 WorldBox 自己的 wild kingdom（不是新建文明王国/城市）。不要清空该
    /// kingdom：本体多处 AI 代码直接解引用 actor.kingdom.asset。
    /// </summary>
    internal sealed class RpgAvatar
    {
        public const string HumanAssetId = "human";

        private const BindingFlags AnyInstance =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly Type[] GetHitTypes =
        {
            typeof(float), typeof(bool), typeof(AttackType), typeof(BaseSimObject),
            typeof(bool), typeof(bool), typeof(bool)
        };

        private static readonly MethodInfo GetHitMethod = typeof(RpgActor).GetMethod(
            "getHit", AnyInstance, null, GetHitTypes, null);

        private static readonly MethodInfo SpawnOnMethod = typeof(RpgActor).GetMethod(
            "spawnOn", AnyInstance, null, new[] { typeof(WorldTile), typeof(float) }, null);

        private static readonly FieldInfo ActorDataField = typeof(RpgActor).GetField("data", AnyInstance);

        private static readonly object Gate = new object();
        private static readonly Dictionary<RpgActor, RpgAvatar> ByActor =
            new Dictionary<RpgActor, RpgAvatar>(ReferenceComparer<RpgActor>.Instance);
        private static readonly Dictionary<ActorData, RpgAvatar> ByData =
            new Dictionary<ActorData, RpgAvatar>(ReferenceComparer<ActorData>.Instance);

        private static long _nextLifeId;
        private static int _warnedNoGetHit;

        private ActorData _data;
        private bool _cleanedUp;

        public RpgActor Actor { get; private set; }
        public long ActorId { get; private set; }
        public long LifeId { get; private set; }
        public int TileX { get; private set; }
        public int TileY { get; private set; }

        /// <summary>清理（主动 DespawnCleanup）后为 true；用于和战斗死亡区分。</summary>
        public bool CleanedUp { get { return _cleanedUp; } }

        /// <summary>本体 isAlive()，并先验证 Actor/Data 绑定没有被对象池回收或换图复用。</summary>
        public bool IsAlive
        {
            get
            {
                if (_cleanedUp) return false;
                RpgActor actor = Actor;
                return actor != null && BindingMatches(actor) && actor.isAlive();
            }
        }

        public int Hp
        {
            get
            {
                RpgActor actor = Actor;
                if (actor == null || !BindingMatches(actor)) return 0;
                return actor.getHealth();
            }
        }

        public int MaxHp
        {
            get
            {
                RpgActor actor = Actor;
                if (actor == null || !BindingMatches(actor)) return 0;
                return actor.getMaxHealth();
            }
        }

        public float HealthRatio
        {
            get
            {
                int max = MaxHp;
                if (max <= 0) return 0f;
                return Mathf.Clamp01(Hp / (float)max);
            }
        }

        /// <summary>getHit / spawnOn / ActorData.data 三个反射句柄是否都拿到了。</summary>
        public static bool IsReflectionAvailable
        {
            get { return GetHitMethod != null && SpawnOnMethod != null && ActorDataField != null; }
        }

        /// <summary>
        /// 只在 WorldBox 空闲且世界 ready 时创建一具人类化身。失败返回 null 并给 error。
        /// 不挂 invincible，不建王国/不入城，不生成 WorldBox 默认武器。
        /// </summary>
        public static RpgAvatar Spawn(string displayName, int tileX, int tileY, out string error)
        {
            error = null;
            if (!WorldUsable(out error)) return null;
            if (!IsReflectionAvailable)
            {
                error = "WorldBox 719 反射句柄不可用（getHit/spawnOn/Actor.data）";
                return null;
            }

            MapBox world = MapBox.instance;
            WorldTile tile;
            try
            {
                if (tileX < 0 || tileY < 0 || tileX >= MapBox.width || tileY >= MapBox.height)
                {
                    error = "出生格超出当前地图范围: " + tileX + "," + tileY;
                    return null;
                }
                tile = world.GetTile(tileX, tileY);
            }
            catch (Exception ex)
            {
                error = "读取出生格失败: " + ex.Message;
                return null;
            }
            if (tile == null)
            {
                error = "出生格不存在: " + tileX + "," + tileY;
                return null;
            }

            RpgActor actor = null;
            try
            {
                // 直接走 createNewUnit：和 spawnNewUnit 相同的 create/finalize 路径，但显式关掉
                // pSpawnWithItems，避免给 RPG 化身生成 WorldBox 默认武器并挂进 items 存档。
                actor = world.units.createNewUnit(
                    HumanAssetId,
                    tile,
                    false,   // pMiracleSpawn
                    0f,      // pSpawnHeight
                    null,    // pSubspecies
                    null,    // pSubspeciesMutateFrom
                    false,   // pSpawnWithItems: 不生成 WorldBox 默认武器/装备
                    true,    // pAdultAge
                    false,   // pGiveOwnerlessItems
                    false);  // pSapientSubspecies
            }
            catch (Exception ex)
            {
                error = "createNewUnit('human') 失败: " + ex.Message;
                return null;
            }
            if (actor == null)
            {
                error = "createNewUnit('human') 返回 null（资产未加载或世界未就绪）";
                return null;
            }

            ActorData data = DataOf(actor);
            if (data == null || data.id < 0)
            {
                SafeCleanupSpawned(actor);
                error = "化身没有有效的 ActorData/data.id";
                return null;
            }

            try
            {
                string cleanName = string.IsNullOrEmpty(displayName) ? string.Empty : displayName.Trim();
                if (cleanName.Length == 0) cleanName = "Player";
                if (cleanName.Length > 64) cleanName = cleanName.Substring(0, 64);
                actor.setName(cleanName, false);
            }
            catch (Exception ex)
            {
                SafeCleanupSpawned(actor);
                error = "设置化身显示名失败: " + ex.Message;
                return null;
            }

            if (!actor.isAlive())
            {
                error = "createNewUnit 返回的化身不是存活状态";
                return null;
            }

            RpgAvatar avatar = new RpgAvatar
            {
                Actor = actor,
                ActorId = data.id,
                LifeId = Interlocked.Increment(ref _nextLifeId),
                _data = data,
                TileX = tile.pos.x,
                TileY = tile.pos.y,
                _cleanedUp = false
            };

            lock (Gate)
            {
                ByActor[actor] = avatar;
                ByData[data] = avatar;
            }
            return avatar;
        }

        /// <summary>
        /// 显式位置更新：只在收到玩家新的已校验位置或确认漂移时调用。
        /// 走保护级 Actor.spawnOn(tile, 0f)，同时更新 current_tile 与 current_position；
        /// 不停止/重启 AI，不碰 attackedBy/attack_target。失败返回 false，不改 TileX/TileY。
        /// </summary>
        public bool PlaceAt(int tileX, int tileY)
        {
            if (_cleanedUp) return false;
            RpgActor actor = Actor;
            if (actor == null || !BindingMatches(actor) || !actor.isAlive()) return false;
            if (!WorldUsable(out _)) return false;
            if (SpawnOnMethod == null) return false;

            WorldTile tile;
            try
            {
                if (tileX < 0 || tileY < 0 || tileX >= MapBox.width || tileY >= MapBox.height) return false;
                tile = MapBox.instance.GetTile(tileX, tileY);
            }
            catch (Exception ex)
            {
                Main.Log("[rpg] PlaceAt 读取格子失败: " + ex.Message);
                return false;
            }
            if (tile == null) return false;

            try
            {
                SpawnOnMethod.Invoke(actor, new object[] { tile, 0f });
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException && ex.InnerException != null
                    ? ex.InnerException : ex;
                Main.Log("[rpg] PlaceAt spawnOn 失败: " + inner.Message);
                return false;
            }

            // spawnOn 的第一行是 setCurrentTilePosition(tile)，current_tile 必须指到新格。
            if (!ReferenceEquals(actor.current_tile, tile)) return false;
            TileX = tile.pos.x;
            TileY = tile.pos.y;
            return true;
        }

        /// <summary>
        /// 近距离普通攻击：用本体 getHit，pAttacker 传真实化身引用。
        /// 调用方负责触及距离、冷却、视线、目标类型/城镇居民保护等玩法校验。
        /// 返回 true 仅表示目标 HP 较 hpBefore 实际下降；false 表示参数/世界无效或 getHit
        /// 被无敌等分支吞掉。pSkipIfShake 传 false，避免目标正处于受击抖动时丢掉已过冷却的一击。
        /// confirmedKilled 只反映本次调用返回这一刻目标 isAlive() 已为 false；本体 checkDeath 是
        /// 异步排队的，通常这里为 false，调用方必须后续以目标 Actor.isAlive()/checkDeath 观察死亡，
        /// 绝不能把 hp==0 或 hasHealth()==false 当成确认死亡。
        /// </summary>
        public bool ApplyHit(RpgAvatar attacker, RpgActor target, float damage,
            out float hpBefore, out bool confirmedKilled)
        {
            hpBefore = 0f;
            confirmedKilled = false;

            RpgAvatar source = attacker ?? this;
            if (source == null || !source.IsAlive) return false;
            if (target == null || !target.isAlive()) return false;

            RpgActor attackerActor = source.Actor;
            if (attackerActor == null || ReferenceEquals(target, attackerActor)) return false;
            if (!WorldUsable(out _)) return false;
            if (float.IsNaN(damage) || float.IsInfinity(damage) || damage <= 0f) return false;

            // 首版关 PvP：不通过这条 P1 路径伤害任何仍绑定的 RPG 化身。
            RpgAvatar targetAvatar;
            if (TryGetAlive(target, out targetAvatar)) return false;

            int hp0 = target.getHealth();
            hpBefore = hp0;
            if (hp0 <= 0) return false;

            if (GetHitMethod == null)
            {
                if (Interlocked.Exchange(ref _warnedNoGetHit, 1) == 0)
                    Main.Log("[rpg] Actor.getHit(7 args) not found; ApplyHit disabled");
                return false;
            }

            try
            {
                GetHitMethod.Invoke(target, new object[]
                {
                    damage, true, AttackType.Weapon, attackerActor, false, false, true
                });
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException && ex.InnerException != null
                    ? ex.InnerException : ex;
                Main.Log("[rpg] ApplyHit getHit 失败: " + inner.Message);
                return false;
            }

            int hp1 = target.getHealth();
            confirmedKilled = hp0 > 0 && !target.isAlive();
            return hp1 < hp0;
        }

        /// <summary>
        /// 主动清理（断线/换图/重生时旧身体）：不经过 checkDeath，不计战斗死亡。
        /// 用 dieAndDestroy(AttackType.None)；若正处 SmoothLoader 加载/切图则不解引用半清理的
        /// 管理器，交给本体的 clearWorld 销毁旧世界全部单位。幂等。
        /// </summary>
        public void DespawnCleanup()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;

            RpgActor actor = Actor;
            ActorData data = _data;
            WbMcBridge.LiveView.UnbindPlayerActor(actor);
            Unregister(this);

            if (actor == null || data == null) return;
            if (!WorldUsable(out _)) return;

            try
            {
                ActorData currentData = DataOf(actor);
                if (!ReferenceEquals(currentData, data) || currentData.id != ActorId) return;

                MapBox world = MapBox.instance;
                if (world == null || world.units == null) return;
                // 已经被本体移除/回收的 Actor 不再调用 dieAndDestroy，避免二次 scheduleDestroy。
                if (!ReferenceEquals(world.units.get(ActorId), actor)) return;

                actor.dieAndDestroy(AttackType.None);
            }
            catch (Exception ex)
            {
                Main.Log("[rpg] DespawnCleanup 失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 仅当 actor 是当前仍存活的 RPG 化身时返回 true。按 Actor 引用 + ActorData 引用 +
        /// ActorData.id 三重核对，旧世界/对象池回收/同 id 新单位都不会误认。
        /// </summary>
        public static bool TryGetAlive(RpgActor actor, out RpgAvatar avatar)
        {
            avatar = null;
            if (actor == null) return false;

            RpgAvatar found;
            lock (Gate)
            {
                if (!ByActor.TryGetValue(actor, out found)) return false;
            }
            if (found == null || found._cleanedUp) return false;
            if (!found.BindingMatches(actor)) return false;
            if (!actor.isAlive()) return false;

            avatar = found;
            return true;
        }

        /// <summary>
        /// 供 SavedMap.create 的 postfix 调用：从待序列化的 actors_data 中剔除所有仍登记的
        /// RPG 化身数据对象（按 ActorData 引用匹配，避免只按 id 误删同 id 的普通居民）。
        /// 返回剔除条数。无注册项时几乎零开销。
        /// </summary>
        internal static int StripFromSavedMap(SavedMap map)
        {
            if (map == null || map.actors_data == null || map.actors_data.Count == 0) return 0;
            int removed = 0;
            lock (Gate)
            {
                if (ByData.Count == 0) return 0;
                List<ActorData> list = map.actors_data;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    ActorData d = list[i];
                    if (d != null && ByData.ContainsKey(d))
                    {
                        list.RemoveAt(i);
                        removed++;
                    }
                }
            }
            return removed;
        }

        private bool BindingMatches(RpgActor actor)
        {
            ActorData data = _data;
            if (actor == null || data == null) return false;
            ActorData live = DataOf(actor);
            return ReferenceEquals(live, data) && live.id == ActorId;
        }

        private static ActorData DataOf(RpgActor actor)
        {
            if (actor == null || ActorDataField == null) return null;
            return ActorDataField.GetValue(actor) as ActorData;
        }

        private static bool WorldUsable(out string error)
        {
            error = null;
            if (!Config.game_loaded)
            {
                error = "世界尚未加载（Config.game_loaded=false）";
                return false;
            }
            if (SmoothLoader.isLoading())
            {
                error = "WorldBox 正在加载/切换世界（SmoothLoader.isLoading=true）";
                return false;
            }
            MapBox world = MapBox.instance;
            if (world == null || world.units == null)
            {
                error = "MapBox/units 尚未就绪";
                return false;
            }
            if (MapBox.width <= 0 || MapBox.height <= 0)
            {
                error = "地图尺寸尚未就绪";
                return false;
            }
            return true;
        }

        private static void SafeCleanupSpawned(RpgActor actor)
        {
            if (actor == null) return;
            try
            {
                actor.dieAndDestroy(AttackType.None);
            }
            catch
            {
                // 创建失败后的尽力清理；不覆盖原始错误。
            }
        }

        private static void Unregister(RpgAvatar avatar)
        {
            if (avatar == null) return;
            lock (Gate)
            {
                RpgAvatar current;
                RpgActor actor = avatar.Actor;
                if (actor != null && ByActor.TryGetValue(actor, out current) && ReferenceEquals(current, avatar))
                    ByActor.Remove(actor);

                ActorData data = avatar._data;
                if (data != null && ByData.TryGetValue(data, out current) && ReferenceEquals(current, avatar))
                    ByData.Remove(data);
            }
        }

        private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
        {
            public static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();

            public bool Equals(T x, T y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(T obj)
            {
                return obj == null ? 0 : RuntimeHelpers.GetHashCode(obj);
            }
        }
    }
}
