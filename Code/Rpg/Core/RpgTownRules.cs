using System;
using System.Collections.Generic;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 单个玩家档案里的城镇任务实例，供 RpgProfile 直接做 XML 序列化。
    /// 只使用 string/int 自动属性；无 Unity、库存或存档依赖。
    /// Key 是模板键，Required / Reward* / TargetKey / TurnInItemKey 是接取时的快照，
    /// 之后模板表变化不会追溯修改已接的委托。
    /// State 取值见 RpgTownRules.State* 常量。
    /// </summary>
    [Serializable]
    public sealed class RpgQuestProgress
    {
        /// <summary>任务模板键：patrol_bandit / supply_herbs / errand_watchtower / town_walk。</summary>
        public string Key { get; set; }

        /// <summary>接取时生成的实例 ID，用于协议/菜单令牌去重，不参与规则判断。</summary>
        public string InstanceId { get; set; }

        /// <summary>委托所属 WorldBox 城市 ID（运行时配置的稳定字符串）。</summary>
        public string CityId { get; set; }

        /// <summary>模板目标键快照：bandit / herb / watch_tower / town_walk。</summary>
        public string TargetKey { get; set; }

        /// <summary>交付时需从背包扣除的物品键快照；非物品任务为空字符串。</summary>
        public string TurnInItemKey { get; set; }

        /// <summary>目标数量/交付时需持有的物品数量/巡街所需 MC 水平步行格数快照。</summary>
        public int Required { get; set; }

        /// <summary>当前进度（0..Required）；草药补给由当前库存重算，不记录历史拾取；巡街累计真实步行格数。</summary>
        public int Progress { get; set; }

        /// <summary>0 Active / 1 ReadyToReport / 2 Claimed / 3 Failed / 4 Abandoned / 5 Expired。</summary>
        public int State { get; set; }

        /// <summary>金币奖励快照（领取时加给玩家）。</summary>
        public int RewardMoney { get; set; }

        /// <summary>经验奖励快照（领取时加给玩家）。</summary>
        public int RewardXp { get; set; }

        /// <summary>终态原因代码，例如 abandoned / city_lost / destination_lost；非终态为空。</summary>
        public string Reason { get; set; }

        public RpgQuestProgress()
        {
        }

        public RpgQuestProgress Clone()
        {
            return new RpgQuestProgress
            {
                Key = this.Key,
                InstanceId = this.InstanceId,
                CityId = this.CityId,
                TargetKey = this.TargetKey,
                TurnInItemKey = this.TurnInItemKey,
                Required = this.Required,
                Progress = this.Progress,
                State = this.State,
                RewardMoney = this.RewardMoney,
                RewardXp = this.RewardXp,
                Reason = this.Reason
            };
        }
    }

    /// <summary>
    /// P3 城镇样板任务的纯规则表与状态机。全部是静态只读内容数据和无 I/O 纯逻辑：
    /// - 不引用 Unity、WorldBox、Java 协议、RpgInventory 或 RpgProfile；
    /// - 世界事实（城市/NPC/建筑是否存活、距离、目标是否真的存在、本人击杀归属）
    ///   由调用方验证后以 bool/数量/事件参数传入；
    /// - 物品/金币/经验变更只返回计划（ItemPlan），由调用方先在库存与档案副本上模拟后原子提交。
    /// </summary>
    internal static class RpgTownRules
    {
        public enum QuestKind
        {
            BanditPatrol = 0,
            HerbSupply = 1,
            TowerErrand = 2,
            TownWalk = 3,
            Gather = 4
        }

        public enum QuestState
        {
            Active = 0,
            ReadyToReport = 1,
            Claimed = 2,
            Failed = 3,
            Abandoned = 4,
            Expired = 5
        }

        public enum ItemCategory
        {
            Weapon = 0,
            Food = 1,
            Medical = 2,
            Material = 3,
            Tool = 4
        }

        public const int StateActive = (int)QuestState.Active;
        public const int StateReadyToReport = (int)QuestState.ReadyToReport;
        public const int StateClaimed = (int)QuestState.Claimed;
        public const int StateFailed = (int)QuestState.Failed;
        public const int StateAbandoned = (int)QuestState.Abandoned;
        public const int StateExpired = (int)QuestState.Expired;

        /// <summary>同一玩家同时最多持有的未领取委托数（Active + ReadyToReport）。</summary>
        public const int MaxOpenQuests = 3;

        public const string DeliveryCityGiver = "city_giver";
        public const string WorkbenchStation = "workbench";
        public const string WatchTowerBuildingType = "type_watch_tower";
        public const float WatchTowerArrivalRadiusBlocks = 4f;

        public const string QuestBanditPatrol = "patrol_bandit";
        public const string QuestHerbSupply = "supply_herbs";
        public const string QuestTowerErrand = "errand_watchtower";
        public const string QuestTownWalk = "town_walk";
        public const string QuestGatherWood = "gather_wood";
        public const string QuestGatherStone = "gather_stone";
        public const string QuestGatherOre = "gather_ore";
        public const string QuestGatherWheat = "gather_wheat";

        public const string TargetBandit = "bandit";
        public const string TargetHerb = "herb";
        public const string TargetWatchTower = "watch_tower";
        public const string TargetTownWalk = "town_walk";

        public const int TownWalkRequiredBlocks = 32;

        public const string ItemSwordWood = "sword_wood";
        public const string ItemSwordStone = "sword_stone";
        public const string ItemSwordIron = "sword_iron";
        public const string ItemBread = "bread";
        public const string ItemBandage = "bandage";
        public const string ItemHerb = "herb";
        public const string ItemCloth = "cloth";
        public const string ItemWood = "wood";
        public const string ItemStone = "stone";
        public const string ItemOre = "ore";
        public const string ItemBone = "bone";
        public const string ItemRedstone = "redstone";
        public const string ItemLapis = "lapis_lazuli";
        public const string ItemQuartz = "quartz";
        public const string ItemEmerald = "emerald";
        public const string ItemDiamond = "diamond";
        public const string ItemAmethyst = "amethyst_shard";
        public const string ItemRawGold = "raw_gold";
        public const string ItemMeat = "meat";
        public const string ItemWheat = "wheat";
        public const string ItemPickWood = "wooden_pickaxe";
        public const string ItemPickStone = "stone_pickaxe";
        public const string ItemPickIron = "iron_pickaxe";
        public const string ItemPickDiamond = "diamond_pickaxe";
        public const string ItemAxeWood = "wooden_axe";
        public const string ItemAxeStone = "stone_axe";
        public const string ItemAxeIron = "iron_axe";
        public const string ItemShovelWood = "wooden_shovel";
        public const string ItemShovelStone = "stone_shovel";
        public const string ItemShovelIron = "iron_shovel";
        public const string ItemGuide = "guide_book";
        public const string ItemCompass = "compass";

        public sealed class QuestDefinition
        {
            public readonly string TemplateId;
            public readonly string DisplayName;
            public readonly QuestKind Kind;
            public readonly string TargetKey;
            public readonly string TurnInItemKey;
            public readonly int RequiredCount;
            public readonly int RewardMoney;
            public readonly int RewardXp;
            public readonly string DeliveryKind;
            public readonly string TargetBuildingType;
            public readonly float ArrivalRadiusBlocks;
            public readonly string[] AllowedGiverSpecies;

            internal QuestDefinition(
                string templateId,
                string displayName,
                QuestKind kind,
                string targetKey,
                string turnInItemKey,
                int requiredCount,
                int rewardMoney,
                int rewardXp,
                string deliveryKind,
                string targetBuildingType,
                float arrivalRadiusBlocks,
                string[] allowedGiverSpecies)
            {
                this.TemplateId = templateId;
                this.DisplayName = displayName;
                this.Kind = kind;
                this.TargetKey = targetKey;
                this.TurnInItemKey = turnInItemKey ?? "";
                this.RequiredCount = requiredCount;
                this.RewardMoney = rewardMoney;
                this.RewardXp = rewardXp;
                this.DeliveryKind = deliveryKind;
                this.TargetBuildingType = targetBuildingType ?? "";
                this.ArrivalRadiusBlocks = arrivalRadiusBlocks;
                this.AllowedGiverSpecies = allowedGiverSpecies == null ? new string[0] : (string[])allowedGiverSpecies.Clone();
            }
        }

        public sealed class ItemDefinition
        {
            public readonly string Key;
            /// <summary>Java 1.21.1 原版显示物品 ID（仅显示/协议映射；不用于任务判定）。</summary>
            public readonly string DisplayItemId;
            public readonly string DisplayName;
            public readonly ItemCategory Category;
            public readonly int MaxStack;
            /// <summary>首轮近战基础伤害（WorldBox HP），12/18/24；非武器为 0。</summary>
            public readonly int WeaponDamage;
            /// <summary>0=木、1=石、2=铁；非武器为 -1。</summary>
            public readonly int WeaponTier;
            /// <summary>治疗量（万分之一为 1%）：bandage=2500 即 25%；不治疗为 0。</summary>
            public readonly int HealBasisPoints;
            /// <summary>原版食物营养值参考（面包 5、熟牛肉 8）；非食物为 0。</summary>
            public readonly int FoodPoints;

            internal ItemDefinition(
                string key,
                string displayItemId,
                string displayName,
                ItemCategory category,
                int maxStack,
                int weaponDamage,
                int weaponTier,
                int healBasisPoints,
                int foodPoints)
            {
                this.Key = key;
                this.DisplayItemId = displayItemId;
                this.DisplayName = displayName;
                this.Category = category;
                this.MaxStack = maxStack;
                this.WeaponDamage = weaponDamage;
                this.WeaponTier = weaponTier;
                this.HealBasisPoints = healBasisPoints;
                this.FoodPoints = foodPoints;
            }
        }

        public sealed class Recipe
        {
            /// <summary>配方键，等于产物物品键；每个产物至多一个配方。</summary>
            public readonly string Key;
            public readonly string DisplayName;
            public readonly string Station;
            public readonly string[] InputKeys;
            public readonly int[] InputCounts;
            public readonly string OutputKey;
            public readonly int OutputCount;

            internal Recipe(
                string key,
                string displayName,
                string station,
                string[] inputKeys,
                int[] inputCounts,
                string outputKey,
                int outputCount)
            {
                this.Key = key;
                this.DisplayName = displayName;
                this.Station = station;
                this.InputKeys = inputKeys == null ? new string[0] : (string[])inputKeys.Clone();
                this.InputCounts = inputCounts == null ? new int[0] : (int[])inputCounts.Clone();
                this.OutputKey = outputKey;
                this.OutputCount = outputCount;
            }
        }

        public sealed class ShopOffer
        {
            /// <summary>报价键：buy_* 表示玩家向商人买，sell_* 表示玩家卖给商人。</summary>
            public readonly string Key;
            public readonly string ItemKey;
            /// <summary>true=商人出售给玩家（扣金币、加物品）；false=商人收购（扣物品、加金币）。</summary>
            public readonly bool MerchantSells;
            public readonly int UnitPrice;
            public readonly int MaxQuantity;

            internal ShopOffer(string key, string itemKey, bool merchantSells, int unitPrice, int maxQuantity)
            {
                this.Key = key;
                this.ItemKey = itemKey;
                this.MerchantSells = merchantSells;
                this.UnitPrice = unitPrice;
                this.MaxQuantity = maxQuantity;
            }
        }

        /// <summary>带符号的物品变更：正数加入玩家背包，负数从玩家背包扣除。</summary>
        public sealed class ItemDelta
        {
            public readonly string Key;
            public readonly int Count;

            internal ItemDelta(string key, int count)
            {
                this.Key = key;
                this.Count = count;
            }
        }

        /// <summary>
        /// 一次交易/制作/领取对玩家的变更计划。调用方先在副本上按 ItemDeltas 扣除再加入，
        /// 确认容量与结果后再把 GoldDelta / XpDelta 与任务状态写入同一存档版本。
        /// </summary>
        public sealed class ItemPlan
        {
            public readonly ItemDelta[] ItemDeltas;
            public readonly int GoldDelta;
            public readonly int XpDelta;

            internal ItemPlan(ItemDelta[] itemDeltas, int goldDelta, int xpDelta)
            {
                this.ItemDeltas = itemDeltas ?? new ItemDelta[0];
                this.GoldDelta = goldDelta;
                this.XpDelta = xpDelta;
            }
        }

        // WorldBox 719 ActorAssetLibrary classic civ ids: human(3392), elf(3442), orc(3513), dwarf(3581).
        // 旧版字符串来源入口和商店角色沿用这四个经典文明物种的兼容表；新 bool 来源入口的任意文明
        // 与城市告示板资格由运行时校验，不由本表决定。bandit 是不可作为委托人的 mob。
        private static readonly string[] TownSpeciesTable = new string[]
        {
            "human", "elf", "orc", "dwarf"
        };

        // WorldBox 719 BuildingLibrary: watch_tower_human(1319), watch_tower_orc(1578),
        // watch_tower_elf(1694), watch_tower_dwarf(1810); 后三者克隆 human，type 均为 type_watch_tower。
        private static readonly string[] WatchTowerAssetTable = new string[]
        {
            "watch_tower_human", "watch_tower_orc", "watch_tower_elf", "watch_tower_dwarf"
        };

        // 依据 未来.md P3 规则表：巡路 10 金币/20 XP；草药补给 6 金币/10 XP；哨塔跑腿 5 金币/10 XP。
        private static readonly QuestDefinition[] QuestTemplateTable = new QuestDefinition[]
        {
            new QuestDefinition(
                QuestBanditPatrol,
                "巡路：清除盗匪",
                QuestKind.BanditPatrol,
                TargetBandit,
                "",
                1,
                10,
                20,
                DeliveryCityGiver,
                "",
                0f,
                TownSpeciesTable),
            new QuestDefinition(
                QuestHerbSupply,
                "补给：采集草药",
                QuestKind.HerbSupply,
                TargetHerb,
                ItemHerb,
                3,
                6,
                10,
                DeliveryCityGiver,
                "",
                0f,
                TownSpeciesTable),
            new QuestDefinition(
                QuestTowerErrand,
                "跑腿：哨塔传信",
                QuestKind.TowerErrand,
                TargetWatchTower,
                "",
                1,
                5,
                10,
                DeliveryCityGiver,
                WatchTowerBuildingType,
                WatchTowerArrivalRadiusBlocks,
                TownSpeciesTable),
            new QuestDefinition(
                QuestTownWalk,
                "巡街：巡视城镇",
                QuestKind.TownWalk,
                TargetTownWalk,
                "",
                TownWalkRequiredBlocks,
                5,
                10,
                DeliveryCityGiver,
                "",
                0f,
                TownSpeciesTable),
            new QuestDefinition(QuestGatherWood, "采集：收集木材", QuestKind.Gather, ItemWood,
                ItemWood, 8, 6, 10, DeliveryCityGiver, "", 0f, TownSpeciesTable),
            new QuestDefinition(QuestGatherStone, "采集：收集石料", QuestKind.Gather, ItemStone,
                ItemStone, 8, 6, 10, DeliveryCityGiver, "", 0f, TownSpeciesTable),
            new QuestDefinition(QuestGatherOre, "采集：收集矿石", QuestKind.Gather, ItemOre,
                ItemOre, 4, 8, 15, DeliveryCityGiver, "", 0f, TownSpeciesTable),
            new QuestDefinition(QuestGatherWheat, "采集：收集小麦", QuestKind.Gather, ItemWheat,
                ItemWheat, 8, 6, 10, DeliveryCityGiver, "", 0f, TownSpeciesTable)
        };

        // 显示物品均为 Java 1.21.1 Items.java 实际注册项：
        // 1.21.1 剑(TieredItem 构造调用 Properties.durability → Item.java L404 MAX_STACK_SIZE=1) 最大堆叠 1；
        // BREAD L1045、PAPER L1280、SHORT_GRASS L233、WHITE_WOOL L240、OAK_PLANKS L74、
        // COBBLESTONE L73、RAW_IRON L937、COOKED_BEEF L1358 保持默认 64。
        // 内部键到 WorldBox 资源：herb←herbs；wood←wood；stone←stone；ore←common_metals；meat←meat。
        // cloth 与 bandage 在 WorldBox 719 没有同名资源，是 RPG 专属物品；cloth 首轮由商人出售保证配方可达。
        private static readonly ItemDefinition[] ItemTable = new ItemDefinition[]
        {
            new ItemDefinition(ItemSwordWood, "minecraft:wooden_sword", "木剑", ItemCategory.Weapon, 1, 12, 0, 0, 0),
            new ItemDefinition(ItemSwordStone, "minecraft:stone_sword", "石剑", ItemCategory.Weapon, 1, 18, 1, 0, 0),
            new ItemDefinition(ItemSwordIron, "minecraft:iron_sword", "铁剑", ItemCategory.Weapon, 1, 24, 2, 0, 0),
            new ItemDefinition(ItemBread, "minecraft:bread", "面包", ItemCategory.Food, 64, 0, -1, 0, 5),
            new ItemDefinition(ItemBandage, "minecraft:paper", "绷带", ItemCategory.Medical, 64, 0, -1, 2500, 0),
            new ItemDefinition(ItemHerb, "minecraft:short_grass", "草药", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemCloth, "minecraft:white_wool", "布料", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemWood, "minecraft:oak_planks", "木材", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemStone, "minecraft:cobblestone", "石料", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemOre, "minecraft:raw_iron", "矿石", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemBone, "minecraft:bone", "骨头", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemRedstone, "minecraft:redstone", "红石", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemLapis, "minecraft:lapis_lazuli", "青金石", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemQuartz, "minecraft:quartz", "下界石英", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemEmerald, "minecraft:emerald", "绿宝石", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemDiamond, "minecraft:diamond", "钻石", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemAmethyst, "minecraft:amethyst_shard", "紫水晶碎片", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemRawGold, "minecraft:raw_gold", "粗金", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemMeat, "minecraft:cooked_beef", "熟肉", ItemCategory.Food, 64, 0, -1, 0, 8),
            new ItemDefinition(ItemWheat, "minecraft:wheat", "小麦", ItemCategory.Material, 64, 0, -1, 0, 0),
            new ItemDefinition(ItemPickWood, "minecraft:wooden_pickaxe", "木镐", ItemCategory.Tool, 1, 4, 0, 0, 0),
            new ItemDefinition(ItemPickStone, "minecraft:stone_pickaxe", "石镐", ItemCategory.Tool, 1, 6, 1, 0, 0),
            new ItemDefinition(ItemPickIron, "minecraft:iron_pickaxe", "铁镐", ItemCategory.Tool, 1, 8, 2, 0, 0),
            new ItemDefinition(ItemPickDiamond, "minecraft:diamond_pickaxe", "钻石镐", ItemCategory.Tool, 1, 10, 3, 0, 0),
            new ItemDefinition(ItemAxeWood, "minecraft:wooden_axe", "木斧", ItemCategory.Tool, 1, 5, 0, 0, 0),
            new ItemDefinition(ItemAxeStone, "minecraft:stone_axe", "石斧", ItemCategory.Tool, 1, 7, 1, 0, 0),
            new ItemDefinition(ItemAxeIron, "minecraft:iron_axe", "铁斧", ItemCategory.Tool, 1, 9, 2, 0, 0),
            new ItemDefinition(ItemShovelWood, "minecraft:wooden_shovel", "木锹", ItemCategory.Tool, 1, 3, 0, 0, 0),
            new ItemDefinition(ItemShovelStone, "minecraft:stone_shovel", "石锹", ItemCategory.Tool, 1, 4, 1, 0, 0),
            new ItemDefinition(ItemShovelIron, "minecraft:iron_shovel", "铁锹", ItemCategory.Tool, 1, 5, 2, 0, 0),
            new ItemDefinition(ItemGuide, "minecraft:written_book", "WorldBox 冒险指南", ItemCategory.Tool, 1, 0, -1, 0, 0),
            new ItemDefinition(ItemCompass, "minecraft:compass", "冒险指南针", ItemCategory.Tool, 1, 0, -1, 0, 0)
        };

        // 未来.md：2 草药 + 1 布 → 1 绷带；木/石/铁升级。护甲等留到后续阶段。
        private static readonly Recipe[] RecipeTable = new Recipe[]
        {
            new Recipe(
                ItemBandage,
                "制作绷带",
                WorkbenchStation,
                new string[] { ItemHerb, ItemCloth },
                new int[] { 2, 1 },
                ItemBandage,
                1),
            new Recipe(
                ItemSwordWood,
                "制作木剑",
                WorkbenchStation,
                new string[] { ItemWood },
                new int[] { 2 },
                ItemSwordWood,
                1),
            new Recipe(
                ItemSwordStone,
                "升级石剑",
                WorkbenchStation,
                new string[] { ItemSwordWood, ItemStone },
                new int[] { 1, 2 },
                ItemSwordStone,
                1),
            new Recipe(
                ItemSwordIron,
                "升级铁剑",
                WorkbenchStation,
                new string[] { ItemSwordStone, ItemOre },
                new int[] { 1, 3 },
                ItemSwordIron,
                1)
        };

        // 固定价、无限存货（首版不持久化商人库存；玩家金币/材料/容量由计划与调用方校验）：
        // 面包 2、绷带 4、石剑 12 来自 未来.md 示例；布料 3 用于让绷带配方可起步。
        // 城市商人出售基础原料：木材 2、石料 2、矿石 3、草药 2、熟肉 2。
        private static readonly ShopOffer[] ShopOfferTable = new ShopOffer[]
        {
            new ShopOffer("buy_bread", ItemBread, true, 2, 64),
            new ShopOffer("buy_bandage", ItemBandage, true, 4, 64),
            new ShopOffer("buy_stone_sword", ItemSwordStone, true, 12, 1),
            new ShopOffer("buy_cloth", ItemCloth, true, 3, 64),
            new ShopOffer("buy_wood", ItemWood, true, 2, 64),
            new ShopOffer("buy_stone", ItemStone, true, 2, 64),
            new ShopOffer("buy_ore", ItemOre, true, 3, 64),
            new ShopOffer("buy_bone", ItemBone, true, 2, 64),
            new ShopOffer("buy_redstone", ItemRedstone, true, 3, 64),
            new ShopOffer("buy_lapis", ItemLapis, true, 3, 64),
            new ShopOffer("buy_quartz", ItemQuartz, true, 3, 64),
            new ShopOffer("buy_emerald", ItemEmerald, true, 8, 64),
            new ShopOffer("buy_diamond", ItemDiamond, true, 12, 64),
            new ShopOffer("buy_amethyst", ItemAmethyst, true, 3, 64),
            new ShopOffer("buy_raw_gold", ItemRawGold, true, 4, 64),
            new ShopOffer("buy_pick_wood", ItemPickWood, true, 6, 1),
            new ShopOffer("buy_pick_stone", ItemPickStone, true, 10, 1),
            new ShopOffer("buy_pick_iron", ItemPickIron, true, 18, 1),
            new ShopOffer("buy_pick_diamond", ItemPickDiamond, true, 30, 1),
            new ShopOffer("buy_herb", ItemHerb, true, 2, 64),
            new ShopOffer("buy_meat", ItemMeat, true, 2, 64),
            new ShopOffer("sell_herb", ItemHerb, false, 1, 64),
            new ShopOffer("sell_wood", ItemWood, false, 1, 64),
            new ShopOffer("sell_stone", ItemStone, false, 1, 64),
            new ShopOffer("sell_ore", ItemOre, false, 2, 64),
            new ShopOffer("sell_bone", ItemBone, false, 1, 64),
            new ShopOffer("sell_redstone", ItemRedstone, false, 1, 64),
            new ShopOffer("sell_lapis", ItemLapis, false, 1, 64),
            new ShopOffer("sell_quartz", ItemQuartz, false, 1, 64),
            new ShopOffer("sell_emerald", ItemEmerald, false, 4, 64),
            new ShopOffer("sell_diamond", ItemDiamond, false, 6, 64),
            new ShopOffer("sell_amethyst", ItemAmethyst, false, 1, 64),
            new ShopOffer("sell_raw_gold", ItemRawGold, false, 2, 64),
            new ShopOffer("sell_pick_wood", ItemPickWood, false, 2, 1),
            new ShopOffer("sell_pick_stone", ItemPickStone, false, 4, 1),
            new ShopOffer("sell_pick_iron", ItemPickIron, false, 7, 1),
            new ShopOffer("sell_pick_diamond", ItemPickDiamond, false, 12, 1),
            new ShopOffer("sell_meat", ItemMeat, false, 1, 64)
        };

        public sealed class BarterOffer
        {
            public readonly string InputAKey;
            public readonly int InputACount;
            public readonly string InputBKey;
            public readonly int InputBCount;
            public readonly string OutputKey;
            public readonly int OutputCount;

            internal BarterOffer(string inputAKey, int inputACount, string inputBKey, int inputBCount,
                string outputKey, int outputCount)
            {
                InputAKey = inputAKey;
                InputACount = inputACount;
                InputBKey = inputBKey ?? "";
                InputBCount = inputBCount;
                OutputKey = outputKey;
                OutputCount = outputCount;
            }
        }

        private static readonly BarterOffer[] BarterTable = new BarterOffer[]
        {
            new BarterOffer(ItemWheat, 6, "", 0, ItemBread, 1),
            new BarterOffer(ItemWood, 2, "", 0, ItemAxeWood, 1),
            new BarterOffer(ItemWood, 2, "", 0, ItemShovelWood, 1),
            new BarterOffer(ItemWood, 3, "", 0, ItemPickWood, 1),
            new BarterOffer(ItemWood, 3, ItemStone, 2, ItemAxeStone, 1),
            new BarterOffer(ItemWood, 3, ItemStone, 2, ItemShovelStone, 1),
            new BarterOffer(ItemWood, 3, ItemStone, 2, ItemPickStone, 1),
            new BarterOffer(ItemWood, 3, ItemOre, 2, ItemAxeIron, 1),
            new BarterOffer(ItemWood, 3, ItemOre, 2, ItemShovelIron, 1),
            new BarterOffer(ItemWood, 3, ItemOre, 2, ItemPickIron, 1),
            new BarterOffer(ItemWood, 3, ItemDiamond, 2, ItemPickDiamond, 1)
        };

        public static IReadOnlyList<BarterOffer> BarterOffers
        {
            get { return BarterTable; }
        }

        public static bool TryGetBarter(int index, out BarterOffer offer)
        {
            if (index >= 0 && index < BarterTable.Length) { offer = BarterTable[index]; return true; }
            offer = null;
            return false;
        }

        public static bool TryApplyBarter(int index, IReadOnlyDictionary<string, int> counts,
            out ItemPlan plan, out string error)
        {
            plan = null;
            error = "";
            BarterOffer offer;
            if (!TryGetBarter(index, out offer)) { error = "unknown_barter"; return false; }
            if (GetCount(counts, offer.InputAKey) < offer.InputACount ||
                (!string.IsNullOrEmpty(offer.InputBKey) && GetCount(counts, offer.InputBKey) < offer.InputBCount))
            {
                error = "not_enough_items";
                return false;
            }
            List<ItemDelta> deltas = new List<ItemDelta>();
            AddDelta(deltas, offer.InputAKey, -offer.InputACount);
            if (!string.IsNullOrEmpty(offer.InputBKey))
                AddDelta(deltas, offer.InputBKey, -offer.InputBCount);
            AddDelta(deltas, offer.OutputKey, offer.OutputCount);
            plan = new ItemPlan(deltas.ToArray(), 0, 0);
            return true;
        }

        public static IReadOnlyList<QuestDefinition> QuestTemplates
        {
            get { return QuestTemplateTable; }
        }

        public static IReadOnlyList<ItemDefinition> Items
        {
            get { return ItemTable; }
        }

        public static IReadOnlyList<Recipe> Recipes
        {
            get { return RecipeTable; }
        }

        public static IReadOnlyList<ShopOffer> ShopOffers
        {
            get { return ShopOfferTable; }
        }

        public static IReadOnlyList<string> TownSpecies
        {
            get { return TownSpeciesTable; }
        }

        public static IReadOnlyList<string> WatchTowerAssetIds
        {
            get { return WatchTowerAssetTable; }
        }

        public static bool TryGetQuestTemplate(string templateId, out QuestDefinition template)
        {
            if (templateId != null)
            {
                for (int i = 0; i < QuestTemplateTable.Length; i++)
                {
                    if (string.Equals(QuestTemplateTable[i].TemplateId, templateId, StringComparison.Ordinal))
                    {
                        template = QuestTemplateTable[i];
                        return true;
                    }
                }
            }

            template = null;
            return false;
        }

        public static bool TryGetItem(string itemKey, out ItemDefinition item)
        {
            if (itemKey != null)
            {
                for (int i = 0; i < ItemTable.Length; i++)
                {
                    if (string.Equals(ItemTable[i].Key, itemKey, StringComparison.Ordinal))
                    {
                        item = ItemTable[i];
                        return true;
                    }
                }
            }

            item = null;
            return false;
        }

        public static bool TryGetRecipe(string recipeKey, out Recipe recipe)
        {
            if (recipeKey != null)
            {
                for (int i = 0; i < RecipeTable.Length; i++)
                {
                    if (string.Equals(RecipeTable[i].Key, recipeKey, StringComparison.Ordinal))
                    {
                        recipe = RecipeTable[i];
                        return true;
                    }
                }
            }

            recipe = null;
            return false;
        }

        public static bool TryGetShopOffer(string offerKey, out ShopOffer offer)
        {
            if (offerKey != null)
            {
                for (int i = 0; i < ShopOfferTable.Length; i++)
                {
                    if (string.Equals(ShopOfferTable[i].Key, offerKey, StringComparison.Ordinal))
                    {
                        offer = ShopOfferTable[i];
                        return true;
                    }
                }
            }

            offer = null;
            return false;
        }

        /// <summary>
        /// 旧版四经典文明兼容判断（委托人字符串入口与商人沿用）；bandit、civ_* 动物文明、亡灵和怪物都返回 false。
        /// 任意文明委托人与城市告示板由运行时校验后走 TryAccept 的 bool qualifiedSource 重载。
        /// 成年、存活、属于目标城市（actor.city）和角色键绑定由运行时另行校验。
        /// </summary>
        public static bool IsTownSpecies(string actorAssetId)
        {
            if (actorAssetId == null)
            {
                return false;
            }

            for (int i = 0; i < TownSpeciesTable.Length; i++)
            {
                if (string.Equals(TownSpeciesTable[i], actorAssetId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 只把 WorldBox 719 的精确 actor.asset.id == "bandit" 认作巡路目标。
        /// bandit 在 ActorAssetLibrary 是 $mob$（humanoid、unit_other、miniciv_bandit），
        /// 不是可当委托人的 civ；盗匪船和其他生物不算目标。
        /// </summary>
        public static bool IsBanditTargetAsset(string actorAssetId)
        {
            return actorAssetId != null && string.Equals(actorAssetId, TargetBandit, StringComparison.Ordinal);
        }

        /// <summary>
        /// 四种哨塔建筑资产之一。运行时仍应核对建筑存活、所属城市/配置锚点，并验证 building.asset.type == type_watch_tower。
        /// </summary>
        public static bool IsWatchTowerAsset(string buildingAssetId)
        {
            if (buildingAssetId == null)
            {
                return false;
            }

            for (int i = 0; i < WatchTowerAssetTable.Length; i++)
            {
                if (string.Equals(WatchTowerAssetTable[i], buildingAssetId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 旧版字符串来源入口的模板物种过滤：只认模板 AllowedGiverSpecies 中的四经典文明。
        /// 运行时已校验任意文明居民/告示板时改用 TryAccept 的 bool qualifiedSource 重载。
        /// </summary>
        public static bool IsGiverSpeciesAllowed(string templateId, string actorAssetId)
        {
            QuestDefinition template;
            if (!TryGetQuestTemplate(templateId, out template) || !IsTownSpecies(actorAssetId))
            {
                return false;
            }

            for (int i = 0; i < template.AllowedGiverSpecies.Length; i++)
            {
                if (string.Equals(template.AllowedGiverSpecies[i], actorAssetId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsOpenState(int state)
        {
            return state == StateActive || state == StateReadyToReport;
        }

        public static bool IsTerminalState(int state)
        {
            return state == StateClaimed || state == StateFailed || state == StateAbandoned || state == StateExpired;
        }

        /// <summary>统计未领取委托（Active + ReadyToReport）；空列表或 null 返回 0。</summary>
        public static int CountOpenQuests(IReadOnlyList<RpgQuestProgress> quests)
        {
            if (quests == null)
            {
                return 0;
            }

            int count = 0;
            for (int i = 0; i < quests.Count; i++)
            {
                RpgQuestProgress quest = quests[i];
                if (quest != null && IsOpenState(quest.State))
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>
        /// 兼容旧调用：同一玩家（任务列表）是否出现过该模板，任何状态都算。
        /// 接取去重已改为只看开放任务；本方法保留旧的“曾接取”语义供外部调用方兼容。
        /// </summary>
        public static bool HasTakenTemplate(IReadOnlyList<RpgQuestProgress> quests, string templateId)
        {
            if (quests == null || string.IsNullOrEmpty(templateId))
            {
                return false;
            }

            for (int i = 0; i < quests.Count; i++)
            {
                RpgQuestProgress quest = quests[i];
                if (quest != null && string.Equals(quest.Key, templateId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>同一玩家是否仍持有该模板的开放任务（Active/ReadyToReport）；终态不阻止再次接取。</summary>
        public static bool HasOpenTemplate(IReadOnlyList<RpgQuestProgress> quests, string templateId)
        {
            if (quests == null || string.IsNullOrEmpty(templateId))
            {
                return false;
            }

            for (int i = 0; i < quests.Count; i++)
            {
                RpgQuestProgress quest = quests[i];
                if (quest != null && IsOpenState(quest.State) &&
                    string.Equals(quest.Key, templateId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 兼容旧调用的字符串来源入口：giverSpecies 是委托人真实 actor.asset.id，
        /// 仍按模板 AllowedGiverSpecies 与四经典文明兼容表过滤。新调用应改用 bool qualifiedSource 重载。
        /// 终态记录不阻止同模板再次接取；但同一玩家同时只允许一条同模板开放任务，且最多 3 条未领取。
        /// 调用方在接取时移除旧终态记录，以保持档案按模板的唯一键。
        /// cityAlive 由运行时按城市状态给出；targetReady 是运行时确认的发布前提：
        /// 巡路=任务区域附近有存活真实 bandit；哨塔=配置哨塔锚点存活且属于目标城市；
        /// 草药补给可传 true（由采集点/库存循环保证）；巡街无需敌人或建筑，忽略 targetReady。
        /// instanceId 为空时生成 GUID；调用方可在需要确定性时自行传入。
        /// 只创建任务对象，不修改 existing 列表，也不发奖励。
        /// </summary>
        public static bool TryAccept(
            IReadOnlyList<RpgQuestProgress> existing,
            string templateId,
            string cityId,
            string giverSpecies,
            bool cityAlive,
            bool targetReady,
            string instanceId,
            out RpgQuestProgress accepted,
            out string error)
        {
            return TryAcceptCore(existing, templateId, cityId,
                IsGiverSpeciesAllowed(templateId, giverSpecies), cityAlive, targetReady, instanceId,
                out accepted, out error);
        }

        /// <summary>
        /// 运行时已校验来源的接取入口。qualifiedSource=true 只表示来源是本城合格成年存活文明居民
        /// 或城市告示板；false 表示来源未通过资格校验。任意文明物种与告示板都由此进入，
        /// 不受四经典文明表限制；调用方不得把野兽、怪物、其他城市单位或未校验兜底值传成 true。
        /// 终态允许再次接同模板，开放态仍按模板限一条；最多 3 条未领取。
        /// 巡街无需敌人/建筑配置，忽略 targetReady；其余模板仍要求 targetReady=true。
        /// 接取不修改 existing，也不发奖励；调用方自行移除旧终态记录并生成实例 ID。
        /// </summary>
        public static bool TryAccept(
            IReadOnlyList<RpgQuestProgress> existing,
            string templateId,
            string cityId,
            bool qualifiedSource,
            bool cityAlive,
            bool targetReady,
            string instanceId,
            out RpgQuestProgress accepted,
            out string error)
        {
            return TryAcceptCore(existing, templateId, cityId, qualifiedSource, cityAlive, targetReady,
                instanceId, out accepted, out error);
        }

        private static bool TryAcceptCore(
            IReadOnlyList<RpgQuestProgress> existing,
            string templateId,
            string cityId,
            bool qualifiedSource,
            bool cityAlive,
            bool targetReady,
            string instanceId,
            out RpgQuestProgress accepted,
            out string error)
        {
            accepted = null;
            error = "";

            QuestDefinition template;
            if (!TryGetQuestTemplate(templateId, out template))
            {
                error = "unknown_template";
                return false;
            }

            if (string.IsNullOrWhiteSpace(cityId))
            {
                error = "city_required";
                return false;
            }

            if (!cityAlive)
            {
                error = "city_unavailable";
                return false;
            }

            if (!qualifiedSource)
            {
                error = "giver_species_not_allowed";
                return false;
            }

            if (HasOpenTemplate(existing, templateId))
            {
                error = "template_already_taken";
                return false;
            }

            if (CountOpenQuests(existing) >= MaxOpenQuests)
            {
                error = "too_many_open_quests";
                return false;
            }

            if (template.Kind != QuestKind.TownWalk && template.Kind != QuestKind.Gather && !targetReady)
            {
                error = "target_unavailable";
                return false;
            }

            RpgQuestProgress progress = new RpgQuestProgress();
            progress.Key = template.TemplateId;
            progress.InstanceId = string.IsNullOrWhiteSpace(instanceId) ? Guid.NewGuid().ToString("N") : instanceId;
            progress.CityId = cityId;
            progress.TargetKey = template.TargetKey ?? "";
            progress.TurnInItemKey = template.TurnInItemKey ?? "";
            progress.Required = template.RequiredCount;
            progress.Progress = 0;
            progress.State = StateActive;
            progress.RewardMoney = template.RewardMoney;
            progress.RewardXp = template.RewardXp;
            progress.Reason = "";

            accepted = progress;
            return true;
        }

        /// <summary>
        /// 巡路进度：只有调用方已确认的本人致死击杀（creditedToOwner）且发生在任务区域（inTaskRegion）才计数。
        /// 目标必须是精确 bandit；AI 击杀、环境死亡、其他生物、已领取或未激活任务都不变。
        /// </summary>
        public static bool RecordBanditKill(
            RpgQuestProgress quest,
            string targetAssetId,
            bool creditedToOwner,
            bool inTaskRegion)
        {
            if (quest == null || !string.Equals(quest.Key, QuestBanditPatrol, StringComparison.Ordinal))
            {
                return false;
            }

            if (quest.State != StateActive || quest.Required <= 0 || quest.Progress < 0 || quest.Progress >= quest.Required)
            {
                return false;
            }

            if (!creditedToOwner || !inTaskRegion || !IsBanditTargetAsset(targetAssetId))
            {
                return false;
            }

            quest.Progress++;
            if (quest.Progress >= quest.Required)
            {
                quest.State = StateReadyToReport;
            }

            return true;
        }

        /// <summary>
        /// 巡街进度：blocks 是调用方采样并验真的本任务 MC 水平步行格数（正整数）。
        /// 只对仍为 Active 的 town_walk 累加；到 Required（32）即转 ReadyToReport，之后不再接收进度。
        /// 用剩余量比较后钳制，不产生整数溢出；不校验位置/防传送，也不发奖励。
        /// </summary>
        public static bool RecordTownWalk(RpgQuestProgress quest, int blocks)
        {
            if (quest == null || !string.Equals(quest.Key, QuestTownWalk, StringComparison.Ordinal))
            {
                return false;
            }

            if (quest.State != StateActive || quest.Required <= 0 || quest.Progress < 0 || quest.Progress >= quest.Required)
            {
                return false;
            }

            if (blocks <= 0)
            {
                return false;
            }

            int remaining = quest.Required - quest.Progress;
            if (blocks >= remaining)
            {
                quest.Progress = quest.Required;
                quest.State = StateReadyToReport;
            }
            else
            {
                quest.Progress += blocks;
            }

            return true;
        }

        /// <summary>
        /// 草药补给进度完全由“当前背包草药数量”重算，不累计历史拾取；数量掉回 3 以下会从可交付退回 Active。
        /// 仅对仍开放的该任务生效；已领取/失效/已放弃的任务不因库存变化复活。
        /// </summary>
        public static bool RefreshSupplyProgress(RpgQuestProgress quest, int itemCount)
        {
            QuestDefinition template;
            if (quest == null || !TryGetQuestTemplate(quest.Key, out template) ||
                template.Kind != QuestKind.Gather)
            {
                return false;
            }

            if (!IsOpenState(quest.State) || quest.Required <= 0)
            {
                return false;
            }

            int progress = itemCount <= 0 ? 0 : (itemCount >= quest.Required ? quest.Required : itemCount);
            int state = progress >= quest.Required ? StateReadyToReport : StateActive;
            bool changed = quest.Progress != progress || quest.State != state;
            quest.Progress = progress;
            quest.State = state;
            return changed;
        }

        /// <summary>
        /// 跑腿到达：调用方确认玩家位置已在配置哨塔锚点的类型/归属匹配范围内（4 个 MC 方块），
        /// 且此任务是该模板。只从 Active 推进到 ReadyToReport，记录一次到达，之后需回城交付。
        /// </summary>
        public static bool RecordTowerArrival(
            RpgQuestProgress quest,
            bool atConfiguredTower,
            bool withinRange)
        {
            if (quest == null || !string.Equals(quest.Key, QuestTowerErrand, StringComparison.Ordinal))
            {
                return false;
            }

            if (quest.State != StateActive || quest.Required <= 0)
            {
                return false;
            }

            if (!atConfiguredTower || !withinRange)
            {
                return false;
            }

            bool changed = quest.Progress != quest.Required || quest.State != StateReadyToReport;
            quest.Progress = quest.Required;
            quest.State = StateReadyToReport;
            return changed;
        }

        /// <summary>
        /// 纯状态/库存可交付判断，不修改 quest。草药补给始终看当前 herbCount；
        /// 巡路、跑腿和巡街要求已进入 ReadyToReport 且进度达标。
        /// 城市/NPC/交付点是否仍存活、交付对象是否本城合格居民/告示板、玩家距离由运行时校验。
        /// </summary>
        public static bool IsDeliverable(RpgQuestProgress quest, int herbCount)
        {
            if (quest == null || quest.Required <= 0)
            {
                return false;
            }

            QuestDefinition template;
            if (TryGetQuestTemplate(quest.Key, out template) && template.Kind == QuestKind.Gather)
            {
                return IsOpenState(quest.State) && herbCount >= quest.Required;
            }

            if (string.Equals(quest.Key, QuestBanditPatrol, StringComparison.Ordinal)
                || string.Equals(quest.Key, QuestTowerErrand, StringComparison.Ordinal)
                || string.Equals(quest.Key, QuestTownWalk, StringComparison.Ordinal))
            {
                return quest.State == StateReadyToReport && quest.Progress >= quest.Required;
            }

            return false;
        }

        /// <summary>
        /// 结算领取：校验可交付后把任务标记为 Claimed，并返回对玩家的变更计划。
        /// 草药补给在计划中扣除 Required 份 herb；巡路/跑腿/巡街无物品扣除；金币与经验来自任务快照。
        /// 重复调用（已 Claimed）返回 false 且不产生第二份计划；每次结算只会成功一次。
        /// 调用方必须先把计划应用到库存/档案副本，和 Claimed 状态及存档 revision 一起原子提交。
        /// </summary>
        public static bool TryClaim(
            RpgQuestProgress quest,
            int herbCount,
            out ItemPlan plan,
            out string error)
        {
            plan = null;
            error = "";

            if (quest == null)
            {
                error = "quest_missing";
                return false;
            }

            if (quest.State == StateClaimed)
            {
                error = "already_claimed";
                return false;
            }

            if (IsTerminalState(quest.State))
            {
                error = "quest_terminal";
                return false;
            }

            if (!IsOpenState(quest.State))
            {
                error = "invalid_state";
                return false;
            }

            if (quest.Required <= 0 || quest.RewardMoney < 0 || quest.RewardXp < 0)
            {
                error = "invalid_quest_snapshot";
                return false;
            }

            QuestDefinition template;
            bool supply = TryGetQuestTemplate(quest.Key, out template) && template.Kind == QuestKind.Gather;
            bool patrol = string.Equals(quest.Key, QuestBanditPatrol, StringComparison.Ordinal);
            bool tower = string.Equals(quest.Key, QuestTowerErrand, StringComparison.Ordinal);
            bool walk = string.Equals(quest.Key, QuestTownWalk, StringComparison.Ordinal);
            if (!supply && !patrol && !tower && !walk)
            {
                error = "unknown_quest";
                return false;
            }

            List<ItemDelta> deltas = new List<ItemDelta>();
            if (supply)
            {
                if (herbCount < quest.Required)
                {
                    error = "not_enough_herbs";
                    return false;
                }

                string turnInKey = string.IsNullOrEmpty(quest.TurnInItemKey) ? ItemHerb : quest.TurnInItemKey;
                AddDelta(deltas, turnInKey, -quest.Required);
            }
            else
            {
                if (quest.State != StateReadyToReport || quest.Progress < quest.Required)
                {
                    error = "quest_not_ready";
                    return false;
                }
            }

            quest.Progress = quest.Required;
            quest.State = StateClaimed;
            quest.Reason = "";
            plan = new ItemPlan(deltas.ToArray(), quest.RewardMoney, quest.RewardXp);
            return true;
        }

        /// <summary>玩家主动放弃：仅开放任务转 Abandoned，无奖励；终态保持原状。</summary>
        public static bool AbandonQuest(RpgQuestProgress quest, out string error)
        {
            return TrySetTerminal(quest, StateAbandoned, "abandoned", out error);
        }

        /// <summary>
        /// 显式失败（运行时确认无法完成的特例）：仅开放任务转 Failed，无奖励。
        /// NPC 死亡/换人本身不调用这里，应由运行时把职业转给同城其他居民或告示板。
        /// </summary>
        public static bool FailQuest(RpgQuestProgress quest, string reason, out string error)
        {
            return TrySetTerminal(quest, StateFailed, NormalizeReason(reason, "failed"), out error);
        }

        /// <summary>
        /// 失效：仅开放任务转 Expired，无奖励。样例原因：city_lost（城市覆灭，所有开放任务）、
        /// destination_lost（哨塔锚点被毁，跑腿任务）。推荐保留 Progress 供玩家查看。
        /// </summary>
        public static bool ExpireQuest(RpgQuestProgress quest, string reason, out string error)
        {
            return TrySetTerminal(quest, StateExpired, NormalizeReason(reason, "expired"), out error);
        }

        private static bool TrySetTerminal(RpgQuestProgress quest, int state, string reason, out string error)
        {
            error = "";
            if (quest == null)
            {
                error = "quest_missing";
                return false;
            }

            if (quest.State == StateClaimed)
            {
                error = "already_claimed";
                return false;
            }

            if (IsTerminalState(quest.State))
            {
                error = "quest_terminal";
                return false;
            }

            if (!IsOpenState(quest.State))
            {
                error = "invalid_state";
                return false;
            }

            quest.State = state;
            quest.Reason = reason ?? "";
            return true;
        }

        private static string NormalizeReason(string reason, string fallback)
        {
            return string.IsNullOrEmpty(reason) ? fallback : reason;
        }

        /// <summary>
        /// 在给定物品数量（key→当前持有数）上检查工作台配方并生成计划：
        /// 输入按配方声明顺序扣除（同键合并），最后加入产物。材料不足或配方损坏时返回 false。
        /// 工作台锚点/等级、容量、存档提交由运行时校验；本方法不扣材料。
        /// </summary>
        public static bool TryApplyRecipe(
            string recipeKey,
            IReadOnlyDictionary<string, int> itemCounts,
            out ItemPlan plan,
            out string error)
        {
            plan = null;
            error = "";

            Recipe recipe;
            if (!TryGetRecipe(recipeKey, out recipe))
            {
                error = "unknown_recipe";
                return false;
            }

            if (recipe.InputKeys.Length != recipe.InputCounts.Length
                || string.IsNullOrEmpty(recipe.OutputKey)
                || recipe.OutputCount <= 0)
            {
                error = "invalid_recipe";
                return false;
            }

            Dictionary<string, int> required = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < recipe.InputKeys.Length; i++)
            {
                string key = recipe.InputKeys[i];
                int count = recipe.InputCounts[i];
                if (string.IsNullOrEmpty(key) || count <= 0)
                {
                    error = "invalid_recipe";
                    return false;
                }

                int existing;
                required.TryGetValue(key, out existing);
                long sum = (long)existing + (long)count;
                if (sum > int.MaxValue)
                {
                    error = "recipe_amount_overflow";
                    return false;
                }

                required[key] = (int)sum;
            }

            foreach (KeyValuePair<string, int> pair in required)
            {
                if (GetCount(itemCounts, pair.Key) < pair.Value)
                {
                    error = "missing_ingredients";
                    return false;
                }
            }

            List<ItemDelta> deltas = new List<ItemDelta>();
            for (int i = 0; i < recipe.InputKeys.Length; i++)
            {
                AddDelta(deltas, recipe.InputKeys[i], -recipe.InputCounts[i]);
            }

            AddDelta(deltas, recipe.OutputKey, recipe.OutputCount);
            plan = new ItemPlan(deltas.ToArray(), 0, 0);
            return true;
        }

        /// <summary>
        /// 在玩家金币与物品数量上检查商店报价并生成计划。
        /// buy_*（MerchantSells=true）：扣 UnitPrice×quantity 金币、加 quantity 个物品，不检查背包容量；
        /// sell_*：扣 quantity 个该物品、加 UnitPrice×quantity 金币，库存不足返回 not_enough_items。
        /// 商人是否有货/距离/是否消失由运行时校验（首版报价为无限固定存货）。
        /// </summary>
        public static bool TryPlanShopOffer(
            string offerKey,
            int quantity,
            int playerGold,
            IReadOnlyDictionary<string, int> itemCounts,
            out ItemPlan plan,
            out string error)
        {
            plan = null;
            error = "";

            ShopOffer offer;
            if (!TryGetShopOffer(offerKey, out offer))
            {
                error = "unknown_offer";
                return false;
            }

            ItemDefinition item;
            if (!TryGetItem(offer.ItemKey, out item))
            {
                error = "invalid_offer";
                return false;
            }

            if (quantity <= 0 || quantity > offer.MaxQuantity || quantity > item.MaxStack)
            {
                error = "invalid_quantity";
                return false;
            }

            if (offer.UnitPrice <= 0)
            {
                error = "invalid_offer";
                return false;
            }

            if (playerGold < 0)
            {
                error = "invalid_gold";
                return false;
            }

            long total = (long)offer.UnitPrice * (long)quantity;
            if (total > int.MaxValue)
            {
                error = "amount_overflow";
                return false;
            }

            List<ItemDelta> deltas = new List<ItemDelta>();
            if (offer.MerchantSells)
            {
                if ((long)playerGold < total)
                {
                    error = "not_enough_gold";
                    return false;
                }

                AddDelta(deltas, offer.ItemKey, quantity);
                plan = new ItemPlan(deltas.ToArray(), -(int)total, 0);
                return true;
            }

            if (GetCount(itemCounts, offer.ItemKey) < quantity)
            {
                error = "not_enough_items";
                return false;
            }

            AddDelta(deltas, offer.ItemKey, -quantity);
            plan = new ItemPlan(deltas.ToArray(), (int)total, 0);
            return true;
        }

        private static int GetCount(IReadOnlyDictionary<string, int> counts, string key)
        {
            int count;
            if (counts != null && key != null && counts.TryGetValue(key, out count) && count > 0)
            {
                return count;
            }

            return 0;
        }

        private static void AddDelta(List<ItemDelta> deltas, string key, int count)
        {
            if (deltas == null || string.IsNullOrEmpty(key) || count == 0)
            {
                return;
            }

            for (int i = 0; i < deltas.Count; i++)
            {
                if (string.Equals(deltas[i].Key, key, StringComparison.Ordinal))
                {
                    int next = deltas[i].Count + count;
                    if (next == 0)
                    {
                        deltas.RemoveAt(i);
                    }
                    else
                    {
                        deltas[i] = new ItemDelta(key, next);
                    }

                    return;
                }
            }

            deltas.Add(new ItemDelta(key, count));
        }
    }
}
