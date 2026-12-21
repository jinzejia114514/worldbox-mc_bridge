using System;
using System.Collections.Generic;

namespace WbMcBridge.Rpg
{
    internal static partial class RpgRuntime
    {
        /// <summary>
        /// 玩家左键破坏世界投影方块后的本体收获。只处理树、麦田和矿物建筑：
        /// 树调用本体 chopTree，作物/矿物移除本体建筑，掉落直接进 RPG 背包。
        /// </summary>
        private static List<RpgTownMessage> HandleBarterLocked(RpgLease lease, TownRequest request,
            out bool deferred)
        {
            deferred = false;
            if (lease == null || lease.Inventory == null) return TownFail("背包不可用。");
            Actor merchant = MapBox.instance != null && MapBox.instance.units != null
                ? MapBox.instance.units.get(request.ActorId) : null;
            if (merchant == null || !merchant.isAlive() || !PlayerNearActorLocked(lease, merchant, 8f))
                return TownFail("商人已经离开，请重新与居民交谈。");
            merchant.makeWait(30f);
            Dictionary<string, int> counts = ItemCountsLocked(lease);
            RpgTownRules.ItemPlan plan;
            string error;
            if (!RpgTownRules.TryApplyBarter(request.BarterIndex, counts, out plan, out error))
                return TownFail(error == "not_enough_items" ? "材料不足，无法交换。" : "交易项无效。");
            RpgInventory trial;
            if (!TryApplyItemPlanLocked(lease.Inventory, plan, out trial, out error))
                return TownFail("交换失败：" + (error == "inventory_full" ? "背包已满。" : error));
            RpgProfile candidate;
            if (!TryBuildInventoryCandidateLocked(lease, trial, out candidate, out error))
                return TownFail("保存准备失败：" + error);
            List<RpgTownMessage> success = Single(Good("以物易物完成，物品已放入背包。"));
            if (!TryDeferTownSaveLocked(lease, request, candidate, trial, success, out error))
                return TownFail("保存准备失败：" + error);
            deferred = true;
            return null;
        }

        private static List<RpgTownMessage> HandleWorldHarvestLocked(RpgLease lease, TownRequest request,
            out bool deferred)
        {
            deferred = false;
            if (lease == null || lease.Inventory == null || !lease.Started) return null;
            if (!PlayerNearBlockLocked(lease, request.BlockX, request.BlockZ, 7f)) return null;
            int scale = Math.Max(1, McServer.BlocksPerTile);
            int tileX = (int)Math.Floor(request.BlockX / (double)scale);
            int tileRow = (int)Math.Floor(request.BlockZ / (double)scale);
            int tileY = MapBox.height - 1 - tileRow;
            MapBox world = MapBox.instance;
            if (world == null || tileX < 0 || tileY < 0 || tileX >= MapBox.width || tileY >= MapBox.height)
                return null;
            WorldTile tile = world.GetTile(tileX, tileY);
            Building building = tile != null ? tile.building : null;
            if (building == null) return null;
            WbMcBridge.WbBuildingKind kind = WbMcBridge.WbAccess.BuildingKind(building);
            string actionText = null;
            bool removeAfterCheck = false;
            List<RpgMiningRules.Drop> drops = null;
            if (kind == WbMcBridge.WbBuildingKind.Tree)
            {
                if (!WbMcBridge.WbAccess.TryChopTree(building)) return null;
                drops = new List<RpgMiningRules.Drop>
                {
                    new RpgMiningRules.Drop(RpgTownRules.ItemWood, 3),
                };
                actionText = "砍倒树木";
            }
            else if (kind == WbMcBridge.WbBuildingKind.Wheat)
            {
                if (!WbMcBridge.WbAccess.RemoveBuilding(building)) return null;
                drops = new List<RpgMiningRules.Drop>
                {
                    new RpgMiningRules.Drop(RpgTownRules.ItemWheat, 2),
                };
                actionText = "收割小麦";
            }
            else if (kind == WbMcBridge.WbBuildingKind.Mineral)
            {
                string asset = WbMcBridge.WbAccess.BuildingAssetId(building) ?? string.Empty;
                drops = RpgMiningRules.BuildDrops(asset, request.BlockId);
                actionText = "开采矿物";
                removeAfterCheck = true;
            }
            if (drops == null || drops.Count == 0) return null;

            RpgInventory trial = lease.Inventory.Clone();
            for (int i = 0; i < drops.Count; i++)
            {
                if (!trial.TryAdd(drops[i].Key, drops[i].Count))
                {
                    return TownFail("背包已满，无法放入收获物。");
                }
            }
            RpgProfile candidate;
            string error;
            if (!TryBuildInventoryCandidateLocked(lease, trial, out candidate, out error))
                return TownFail("收获保存准备失败：" + error);
            if (removeAfterCheck && !WbMcBridge.WbAccess.RemoveBuilding(building))
                return null;

            var summary = new System.Text.StringBuilder();
            for (int i = 0; i < drops.Count; i++)
            {
                RpgTownRules.ItemDefinition item;
                RpgTownRules.TryGetItem(drops[i].Key, out item);
                string name = item != null ? item.DisplayName : drops[i].Key;
                if (summary.Length > 0) summary.Append('、');
                summary.Append(name).Append(" ×").Append(drops[i].Count);
            }
            List<RpgTownMessage> success = Single(Good(actionText + "：获得 " + summary + "。"));
            if (!TryDeferTownSaveLocked(lease, request, candidate, trial, success, out error))
                return TownFail("收获保存准备失败：" + error);
            deferred = true;
            return null;
        }
    }
}
