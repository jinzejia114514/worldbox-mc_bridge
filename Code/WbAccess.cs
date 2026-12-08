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
        Plant = 6,
        Other = 99,
    }

    /// <summary>
    /// 少数几个成员在原版程序集里是 internal，必须走反射。
    ///
    /// 以前编译时引用的是 NML 的 publicized 程序集，直接写 `actor.data` 也能编过；
    /// 但只要运行时的 `Assembly-CSharp` 不是 publicized 版本，
    /// JIT 就会抛 FieldAccessException（`Field 'Actor:data' is inaccessible`）。
    /// 所以这里统一成反射 + 静态缓存，两条路都能跑。
    /// </summary>
    internal static class WbAccess
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly FieldInfo ActorDataField = typeof(Actor).GetField("data", Any);
        private static readonly FieldInfo MapStatsField = typeof(MapBox).GetField("map_stats", Any);
        private static readonly FieldInfo MapStatsYearField =
            MapStatsField != null ? MapStatsField.FieldType.GetField("year", Any) : null;
        private static readonly MethodInfo IsPausedMethod = typeof(MapBox).GetMethod("isPaused", Any);
        private static readonly FieldInfo BuildingAssetField = typeof(Building).GetField("asset", Any);
        private static readonly MethodInfo SpawnOnMethod = typeof(Actor).GetMethod("spawnOn", Any, null,
            new[] { typeof(WorldTile), typeof(float) }, null);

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
                case BuildingType.Building_Plant: return WbBuildingKind.Plant;
                default: return WbBuildingKind.Other;
            }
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
