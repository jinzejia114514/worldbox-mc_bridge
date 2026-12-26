using System;
using System.Reflection;

namespace WbMcBridge
{
    /// <summary>建筑大类，只关心和地物生成有关的那几个（数值同原版 `BuildingType`）</summary>
    public enum WbBuildingKind
    {
        None = 0,
        Tree = 1,
        Fruits = 2,
        Wheat = 5,
        Plant = 6,
        Civ = 11,
        Mineral = 7,
        Nature = 8,
        Mob = 9,
        Other = 99,
    }

    /// <summary>
    /// 少数几个运行时成员不是 public，统一走反射 + 静态缓存。
    ///
    /// 编译时虽然引用 NML 的 publicized 程序集，但运行时的 `Assembly-CSharp` 未必是
    /// publicized 版本，直接访问会抛 FieldAccessException（`Field 'Actor:data' is inaccessible`）。
    /// 反射对 publicized 与非 publicized 两种环境都有效。
    /// </summary>
    internal static class WbAccess
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo CityKingdom = typeof(City).GetField("kingdom", Any);
        private static readonly FieldInfo UnitStats = typeof(BaseSimObject).GetField("stats", Any);
        public static Kingdom Owner(City city) { return city == null ? null : CityKingdom?.GetValue(city) as Kingdom; }
        public static BaseStats Stats(Actor actor) { return UnitStats?.GetValue(actor) as BaseStats; }
        private static int _wheatLevelWarned;

        private static readonly FieldInfo ActorDataField = typeof(Actor).GetField("data", Any);
        private static readonly FieldInfo MapStatsField = typeof(MapBox).GetField("map_stats", Any);
        private static readonly FieldInfo MapStatsYearField =
            MapStatsField != null ? MapStatsField.FieldType.GetField("year", Any) : null;
        private static readonly MethodInfo IsPausedMethod = typeof(MapBox).GetMethod("isPaused", Any);
        private static readonly FieldInfo BuildingAssetField = typeof(Building).GetField("asset", Any);
        private static readonly FieldInfo WheatFieldField = typeof(Building).GetField("component_wheat", Any);
        private static readonly MethodInfo WheatLevelMethod =
            WheatFieldField != null ? WheatFieldField.FieldType.GetMethod("getCurrentLevel", Any, null, Type.EmptyTypes, null) : null;
        private static readonly MethodInfo SpawnOnMethod = typeof(Actor).GetMethod("spawnOn", Any, null,
            new[] { typeof(WorldTile), typeof(float) }, null);

        /// <summary>`Actor.getHit(float, bool, AttackType, BaseSimObject, bool, bool, bool)`（internal override）</summary>
        private static readonly MethodInfo GetHitMethod = typeof(Actor).GetMethod("getHit", Any, null,
            new[]
            {
                typeof(float), typeof(bool), typeof(AttackType), typeof(BaseSimObject),
                typeof(bool), typeof(bool), typeof(bool)
            }, null);

        /// <summary>`BaseSimObject.addStatusEffect(string, float, bool)`（internal）</summary>
        private static readonly MethodInfo AddStatusMethod = typeof(BaseSimObject).GetMethod("addStatusEffect", Any, null,
            new[] { typeof(string), typeof(float), typeof(bool) }, null);

        /// <summary>打一下：走 WorldBox 自己的受击流程（掉血、闪红、检查死亡）</summary>
        public static bool GetHit(Actor a, float damage, Actor attacker = null)
        {
            if (a == null || GetHitMethod == null)
            {
                return false;
            }
            try
            {
                GetHitMethod.Invoke(a, new object[] { damage, true, AttackType.Weapon, attacker, true, false, true });
                return true;
            }
            catch (Exception e)
            {
                Main.Log("[combat] getHit failed: " + e.Message);
                return false;
            }
        }

        /// <summary>挂一个状态（用来自定义无敌）："invincible" 就是 WorldBox 自己的无敌状态</summary>
        public static bool AddStatus(Actor a, string statusId, float seconds)
        {
            if (a == null || AddStatusMethod == null || string.IsNullOrEmpty(statusId))
            {
                return false;
            }
            try
            {
                AddStatusMethod.Invoke(a, new object[] { statusId, seconds, true });
                return true;
            }
            catch (Exception e)
            {
                Main.Log("[combat] addStatusEffect(" + statusId + ") failed: " + e.Message);
                return false;
            }
        }

        private static readonly MethodInfo ChopTreeMethod = typeof(Building).GetMethod("chopTree", Any);
        private static readonly MethodInfo RemoveBuildingMethod = typeof(Building).GetMethod("removeBuildingFinal", Any);
        private static readonly FieldInfo ChoppedField = typeof(Building).GetField("chopped", Any);

        /// <summary>调用本体砍树流程；已倒下的返回 false。</summary>
        public static bool TryChopTree(Building b)
        {
            if (b == null || ChopTreeMethod == null) return false;
            bool chopped = ChoppedField != null && ChoppedField.GetValue(b) is bool && (bool)ChoppedField.GetValue(b);
            if (chopped) return false;
            try
            {
                ChopTreeMethod.Invoke(b, null);
                return true;
            }
            catch (Exception e)
            {
                Main.Log("[harvest] chopTree failed: " + e.Message);
                return false;
            }
        }

        /// <summary>移除本体建筑（收割小麦/矿物等）；只走本体移除流程。</summary>
        public static bool RemoveBuilding(Building b)
        {
            if (b == null || RemoveBuildingMethod == null) return false;
            try
            {
                RemoveBuildingMethod.Invoke(b, null);
                return true;
            }
            catch (Exception e)
            {
                Main.Log("[harvest] removeBuilding failed: " + e.Message);
                return false;
            }
        }

        /// <summary>MapBox.isPaused()（原版是私有方法）</summary>
        public static bool IsPaused(MapBox world)
        {
            if (world == null || IsPausedMethod == null)
            {
                return false;
            }
            object v = IsPausedMethod.Invoke(world, null);
            return v is bool && (bool)v;
        }

        /// <summary>取 Building.asset（字段本身是 non-public，只反射这一层）</summary>
        public static BuildingAsset AssetOf(Building b)
        {
            if (b == null || BuildingAssetField == null)
            {
                return null;
            }
            return BuildingAssetField.GetValue(b) as BuildingAsset;
        }

        /// <summary>建筑素材 id</summary>
        public static string BuildingAssetId(Building b)
        {
            BuildingAsset a = AssetOf(b);
            return a != null ? a.id : null;
        }

        /// <summary>
        /// 这个建筑是树还是花草。树、浆果丛、小花小草都是 `WorldTile.building`，
        /// 靠 `BuildingAsset.building_type` 区分；只按 id 判断会把小草当整棵树。
        /// </summary>
        public static WbBuildingKind BuildingKind(Building b)
        {
            BuildingAsset a = AssetOf(b);
            if (a == null)
            {
                return WbBuildingKind.None;
            }
            switch (a.building_type)
            {
                case BuildingType.Building_Tree: return WbBuildingKind.Tree;
                case BuildingType.Building_Fruits: return WbBuildingKind.Fruits;
                case BuildingType.Building_Wheat: return WbBuildingKind.Wheat;
                case BuildingType.Building_Plant: return WbBuildingKind.Plant;
                case BuildingType.Building_Civ: return WbBuildingKind.Civ;
                case BuildingType.Building_Nature: return WbBuildingKind.Nature;
                case BuildingType.Building_Mob: return WbBuildingKind.Mob;
                case BuildingType.Building_Mineral: return WbBuildingKind.Mineral;
                default: return WbBuildingKind.Other;
            }
        }

        /// <summary>房子的升级等级（`BuildingAsset.upgrade_level`，0 是茅屋）</summary>
        public static int BuildingLevel(Building b)
        {
            BuildingAsset a = AssetOf(b);
            return a != null ? a.upgrade_level : 0;
        }

        /// <summary>
        /// 麦田长到第几级（0 = 刚播下去，地上什么都没有）。
        ///
        /// 两条路取：先走 `Building.component_wheat` → `Wheat.getCurrentLevel()`（internal 字段 + 公开方法）；
        /// 拿不到就退回 `building.animData_index` —— `Wheat.checkSprite()` 每次生长都会
        /// `setAnimData(_current_level)`，而 `setAnimData` 会把下标写进 `animData_index`，
        /// 所以它天然就是成长等级（公开字段，不依赖反射）。
        /// </summary>
        public static int WheatLevel(Building b)
        {
            if (b == null)
            {
                return 1;
            }
            BuildingAsset a = AssetOf(b);
            if (a == null || !a.wheat)
            {
                return 1;
            }
            object component = WheatFieldField != null ? WheatFieldField.GetValue(b) : null;
            if (component != null && WheatLevelMethod != null)
            {
                try
                {
                    object v = WheatLevelMethod.Invoke(component, null);
                    if (v is int)
                    {
                        return (int)v;
                    }
                }
                catch (Exception e)
                {
                    // 落到下面的兜底；只报一次，免得每块麦田都刷日志
                    if (System.Threading.Interlocked.Exchange(ref _wheatLevelWarned, 1) == 0)
                    {
                        Main.Log("[wheat] getCurrentLevel failed, using animData_index: " + e.Message);
                    }
                }
            }
            return b.animData_index;
        }

        /// <summary>
        /// 这栋房子是不是已成废墟。
        /// `Building.isRuin()` 是 internal，但 `isNormal()` 是 public，取反即可
        /// （建造中由 construction_progress 单独记录，不改 state）。
        /// </summary>
        public static bool BuildingRuin(Building b)
        {
            return b != null && !b.isNormal();
        }

        /// <summary>Actor.spawnOn(WorldTile, float)（原版是 protected）</summary>
        public static void ForceSpawnOn(Actor actor, WorldTile tile)
        {
            if (actor == null || tile == null || SpawnOnMethod == null)
            {
                return;
            }
            SpawnOnMethod.Invoke(actor, new object[] { tile, 0f });
        }

        /// <summary>取 actor.data（原版是 internal 字段）</summary>
        public static ActorData Data(Actor actor)
        {
            if (actor == null || ActorDataField == null)
            {
                return null;
            }
            return ActorDataField.GetValue(actor) as ActorData;
        }

        /// <summary>取 MapBox.map_stats.year（原版是 internal 字段）</summary>
        public static long Year(MapBox world)
        {
            if (world == null || MapStatsField == null || MapStatsYearField == null)
            {
                return 0L;
            }
            object stats = MapStatsField.GetValue(world);
            if (stats == null)
            {
                return 0L;
            }
            object v = MapStatsYearField.GetValue(stats);
            if (v == null)
            {
                return 0L;
            }
            try
            {
                return Convert.ToInt64(v);
            }
            catch
            {
                return 0L;
            }
        }
    }
}
