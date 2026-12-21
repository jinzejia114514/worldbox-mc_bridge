using System;
using System.Collections.Generic;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 矿物建筑与 Minecraft 方块的掉落映射。只做材料产出，不限制镐等级。
    /// 主产出由 WorldBox 的 mineral_* 资产决定，额外命中掉落由实际敲掉的矿块决定。
    /// </summary>
    internal static class RpgMiningRules
    {
        internal struct Drop
        {
            internal string Key;
            internal int Count;

            internal Drop(string key, int count)
            {
                Key = key;
                Count = count;
            }
        }

        private static readonly Dictionary<int, Drop> BlockDrops = BuildBlockDrops();

        private static Dictionary<int, Drop> BuildBlockDrops()
        {
            var map = new Dictionary<int, Drop>();
            Add(map, "stone", RpgTownRules.ItemStone, 1);
            Add(map, "cobblestone", RpgTownRules.ItemStone, 1);
            Add(map, "gravel", RpgTownRules.ItemStone, 1);
            Add(map, "calcite", RpgTownRules.ItemQuartz, 1);
            Add(map, "deepslate|axis=x", RpgTownRules.ItemStone, 1);
            Add(map, "deepslate|axis=y", RpgTownRules.ItemStone, 1);
            Add(map, "iron_ore", RpgTownRules.ItemOre, 1);
            Add(map, "gold_ore", RpgTownRules.ItemRawGold, 1);
            Add(map, "raw_gold_block", RpgTownRules.ItemRawGold, 2);
            Add(map, "diamond_ore", RpgTownRules.ItemDiamond, 1);
            Add(map, "emerald_ore", RpgTownRules.ItemEmerald, 1);
            Add(map, "deepslate_lapis_ore", RpgTownRules.ItemLapis, 1);
            Add(map, "lapis_block", RpgTownRules.ItemLapis, 2);
            Add(map, "deepslate_redstone_ore|lit=false", RpgTownRules.ItemRedstone, 1);
            Add(map, "redstone_block", RpgTownRules.ItemRedstone, 2);
            Add(map, "quartz_block", RpgTownRules.ItemQuartz, 2);
            Add(map, "bone_block|axis=y", RpgTownRules.ItemBone, 2);
            return map;
        }

        private static void Add(Dictionary<int, Drop> map, string state, string itemKey, int count)
        {
            int blockId;
            if (StructBlocks.TryGet(state, out blockId))
            {
                map[blockId] = new Drop(itemKey, count);
            }
        }

        internal static List<Drop> BuildDrops(string assetId, int blockId)
        {
            var drops = new List<Drop>();
            string id = (assetId ?? string.Empty).ToLowerInvariant();
            switch (id)
            {
                case "mineral_stone":
                    AddDrop(drops, RpgTownRules.ItemStone, 3);
                    break;
                case "mineral_bones":
                    AddDrop(drops, RpgTownRules.ItemBone, 3);
                    AddDrop(drops, RpgTownRules.ItemStone, 1);
                    break;
                case "mineral_metals":
                    AddDrop(drops, RpgTownRules.ItemOre, 2);
                    AddDrop(drops, RpgTownRules.ItemStone, 1);
                    break;
                case "mineral_gold":
                    AddDrop(drops, RpgTownRules.ItemRawGold, 2);
                    AddDrop(drops, RpgTownRules.ItemStone, 1);
                    break;
                case "mineral_silver":
                    AddDrop(drops, RpgTownRules.ItemQuartz, 2);
                    AddDrop(drops, RpgTownRules.ItemStone, 1);
                    break;
                case "mineral_mythril":
                    AddDrop(drops, RpgTownRules.ItemLapis, 2);
                    AddDrop(drops, RpgTownRules.ItemStone, 1);
                    break;
                case "mineral_adamantine":
                    AddDrop(drops, RpgTownRules.ItemRedstone, 2);
                    AddDrop(drops, RpgTownRules.ItemStone, 1);
                    break;
                case "mineral_gems":
                    AddDrop(drops, RpgTownRules.ItemDiamond, 1);
                    AddDrop(drops, RpgTownRules.ItemEmerald, 1);
                    AddDrop(drops, RpgTownRules.ItemAmethyst, 2);
                    AddDrop(drops, RpgTownRules.ItemStone, 1);
                    break;
            }

            Drop bonus;
            if (BlockDrops.TryGetValue(blockId, out bonus))
            {
                AddDrop(drops, bonus.Key, bonus.Count);
            }
            if (drops.Count == 0)
            {
                AddDrop(drops, RpgTownRules.ItemOre, 1);
            }
            return drops;
        }

        private static void AddDrop(List<Drop> drops, string key, int count)
        {
            if (string.IsNullOrEmpty(key) || count <= 0)
            {
                return;
            }
            for (int i = 0; i < drops.Count; i++)
            {
                if (string.Equals(drops[i].Key, key, StringComparison.Ordinal))
                {
                    Drop merged = drops[i];
                    merged.Count += count;
                    drops[i] = merged;
                    return;
                }
            }
            drops.Add(new Drop(key, count));
        }
    }
}
