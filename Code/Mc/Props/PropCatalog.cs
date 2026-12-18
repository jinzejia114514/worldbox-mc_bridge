using System;
using System.Collections.Generic;

/// <summary>
/// 地物总表：WorldBox 的建筑资产 id → 地物编号 → 生成器 + 树种参数。
///
/// 这里是**唯一**决定「哪棵树长什么样、用什么木头/树叶」的地方：
///   * 加一种新树：<see cref="PropIds"/> 加个常量，这里加一行
///   * 改木头/树叶/形状：只改这一行
/// WbSnapshot 采集时只调 <see cref="CodeOf"/>（纯字符串处理，不碰 Unity 对象），
/// McChunkBody 砌方块时只调 <see cref="TryGet"/>。
///
/// 木头和树叶的 state id 是 1.21.1 注册表默认态，取自 minecraft-data，
/// 并且用 prismarine-chunk 反解验证过名字，不是估的。
/// </summary>
public static class PropCatalog
{
    /// <summary>
    /// 结构比一格（scale×scale 方块）大的地物：它们的方块会伸进相邻 WorldBox 格子。
    /// 这些结构在自己的足印范围内优先，相邻格的普通建筑/耕地不能把它们盖掉。
    /// </summary>
    private static readonly Dictionary<byte, string> _overhangIds = new Dictionary<byte, string>();

    /// <summary>方块列是否落在某个地物的结构足印里（用于跨格大结构的优先级）。</summary>
    public static bool ClaimsColumn(byte code, int tileX, int tileZ, int scale, int wx, int wz)
    {
        string id;
        if (!_overhangIds.TryGetValue(code, out id))
        {
            return false;
        }
        StructDef def = StructLibrary.Get(id);
        if (def == null)
        {
            return false;
        }
        int s = Math.Max(1, scale);
        int ax = tileX * s + s / 2;
        int az = tileZ * s + s / 2;
        int ox = ax - def.W / 2;
        int oz = az - def.D / 2;
        return wx >= ox && wx < ox + def.W && wz >= oz && wz < oz + def.D;
    }

    /// <summary>编号 → 生成器 + 树种参数</summary>
    private static readonly Dictionary<byte, Entry> _byCode = new Dictionary<byte, Entry>
    {
        // ---- 非树 ----
        { PropIds.Volcano, new Entry(new VolcanoPropBuilder()) },

        // 树丛 / 浆果丛：贴地叶团（叶子跟着群系着色）
        { PropIds.Bush, new Entry(new BushPropBuilder(), new TreeProfile
            {
                Wood = McChunkBody.Blocks.OakLog, Leaf = McChunkBody.Blocks.OakLeaves,
            }) },

        // 小花小草：品种按群系在 PlantTable 里挑
        { PropIds.Plant, new Entry(new PlantPropBuilder()) },

        // ---- 温带阔叶：StraightTrunkPlacer + BlobFoliagePlacer ----
        { PropIds.Oak, Tree(PropIds.Oak, new TreeProfile
            {
                Trunk = TrunkKind.Straight, Foliage = FoliageKind.Blob,
                Wood = McChunkBody.Blocks.OakLog, Leaf = McChunkBody.Blocks.OakLeaves,
                BaseHeight = 4, RandA = 2, Radius = 2, FoliageHeight = 3,
            }) },

        { PropIds.Birch, Tree(PropIds.Birch, new TreeProfile
            {
                Trunk = TrunkKind.Straight, Foliage = FoliageKind.Blob,
                Wood = McChunkBody.Blocks.BirchLog, Leaf = McChunkBody.Blocks.BirchLeaves,
                BaseHeight = 5, RandA = 1, Radius = 2, FoliageHeight = 3,
            }) },

        { PropIds.Clover, Tree(PropIds.Clover, new TreeProfile
            {
                Trunk = TrunkKind.Straight, Foliage = FoliageKind.Blob,
                Wood = McChunkBody.Blocks.OakLog, Leaf = McChunkBody.Blocks.OakLeaves,
                BaseHeight = 3, RandA = 1, Radius = 2, FoliageHeight = 2,
            }) },

        { PropIds.Lemon, Tree(PropIds.Lemon, new TreeProfile
            {
                Trunk = TrunkKind.Straight, Foliage = FoliageKind.Blob,
                Wood = McChunkBody.Blocks.BirchLog, Leaf = McChunkBody.Blocks.BirchLeaves,
                BaseHeight = 4, RandA = 1, Radius = 2, FoliageHeight = 3,
            }) },

        { PropIds.Garlic, Tree(PropIds.Garlic, new TreeProfile
            {
                Trunk = TrunkKind.Straight, Foliage = FoliageKind.Blob,
                Wood = McChunkBody.Blocks.OakLog, Leaf = McChunkBody.Blocks.BirchLeaves,
                BaseHeight = 3, RandA = 1, Radius = 1, FoliageHeight = 2,
            }) },

        // ---- 大橡树 / 秋色：FancyTrunkPlacer + FancyFoliagePlacer ----
        { PropIds.Maple, Tree(PropIds.Maple, new TreeProfile
            {
                Trunk = TrunkKind.Fancy, Foliage = FoliageKind.Fancy,
                Wood = McChunkBody.Blocks.OakLog, Leaf = McChunkBody.Blocks.OakLeaves,
                BaseHeight = 4, RandA = 5, Radius = 2, FoliageHeight = 4, FoliageOffset = 4,
            }) },

        // ---- 针叶：StraightTrunkPlacer + SpruceFoliagePlacer ----
        { PropIds.Pine, Tree(PropIds.Pine, new TreeProfile
            {
                Trunk = TrunkKind.Straight, Foliage = FoliageKind.Spruce,
                Wood = McChunkBody.Blocks.SpruceLog, Leaf = McChunkBody.Blocks.SpruceLeaves,
                BaseHeight = 5, RandA = 3, Radius = 2, FoliageHeight = 4, Extra = 3,
            }) },

        // ---- 热带：MegaJungleTrunkPlacer + MegaJungleFoliagePlacer ----
        { PropIds.Jungle, Tree(PropIds.Jungle, new TreeProfile
            {
                Trunk = TrunkKind.MegaJungle, Foliage = FoliageKind.MegaJungle,
                Wood = McChunkBody.Blocks.JungleLog, Leaf = McChunkBody.Blocks.JungleLeaves,
                BaseHeight = 5, RandA = 1, RandB = 2, Radius = 2, FoliageHeight = 2,
            }) },

        // 棕榈 = 红树那种细高干 + 随机散冠（原版没有棕榈，这是最接近的骨架）
        { PropIds.Palm, Tree(PropIds.Palm, new TreeProfile
            {
                Trunk = TrunkKind.UpwardsBranching, Foliage = FoliageKind.RandomSpread,
                Wood = McChunkBody.Blocks.JungleLog, Leaf = McChunkBody.Blocks.JungleLeaves,
                BaseHeight = 4, RandA = 2, Radius = 2, FoliageHeight = 2, Extra = 16,
            }) },

        // ---- 稀树草原 / 荒漠：ForkingTrunkPlacer + AcaciaFoliagePlacer ----
        { PropIds.Savanna, Tree(PropIds.Savanna, new TreeProfile
            {
                Trunk = TrunkKind.Forking, Foliage = FoliageKind.Acacia,
                Wood = McChunkBody.Blocks.AcaciaLog, Leaf = McChunkBody.Blocks.AcaciaLeaves,
                BaseHeight = 5, RandA = 2, Radius = 2,
            }) },

        { PropIds.Desert, Tree(PropIds.Desert, new TreeProfile
            {
                Trunk = TrunkKind.Forking, Foliage = FoliageKind.Acacia,
                Wood = McChunkBody.Blocks.AcaciaLog, Leaf = McChunkBody.Blocks.AcaciaLeaves,
                BaseHeight = 3, RandA = 1, Radius = 2,
            }) },

        { PropIds.Rocklands, Tree(PropIds.Rocklands, new TreeProfile
            {
                Trunk = TrunkKind.Forking, Foliage = FoliageKind.Acacia,
                Wood = McChunkBody.Blocks.OakLog, Leaf = McChunkBody.Blocks.OakLeaves,
                BaseHeight = 3, RandA = 1, Radius = 2,
            }) },

        // ---- 沼泽：UpwardsBranchingTrunkPlacer + RandomSpreadFoliagePlacer（原版红树）----
        { PropIds.Swamp, Tree(PropIds.Swamp, new TreeProfile
            {
                Trunk = TrunkKind.UpwardsBranching, Foliage = FoliageKind.RandomSpread,
                Wood = McChunkBody.Blocks.MangroveLog, Leaf = McChunkBody.Blocks.MangroveLeaves,
                BaseHeight = 3, RandA = 1, Radius = 2, FoliageHeight = 2, Extra = 14,
            }) },

        // ---- 蘑菇：HugeRedMushroomFeature ----
        { PropIds.Mushroom, Tree(PropIds.Mushroom, new TreeProfile
            {
                Plant = PlantKind.HugeMushroom,
                Wood = McChunkBody.Blocks.MushroomStem, Accent = McChunkBody.Blocks.RedMushroomBlock,
                Extra = 3,
            }) },

        // ---- 巨型 2×2 粗干（GiantTrunkPlacer）+ 圆球冠，用在没有原版对应树的群系上 ----
        { PropIds.Crystal, Tree(PropIds.Crystal, new TreeProfile
            {
                Trunk = TrunkKind.Giant, Foliage = FoliageKind.Blob,
                Wood = McChunkBody.Blocks.QuartzBlock, Leaf = McChunkBody.Blocks.AmethystBlock,
                BaseHeight = 5, RandA = 3, Radius = 2, FoliageHeight = 3,
            }) },

        { PropIds.Celestial, Tree(PropIds.Celestial, new TreeProfile
            {
                Trunk = TrunkKind.Giant, Foliage = FoliageKind.Blob,
                Wood = McChunkBody.Blocks.QuartzBlock, Leaf = McChunkBody.Blocks.Calcite,
                BaseHeight = 6, RandA = 4, Radius = 2, FoliageHeight = 3,
            }) },

        { PropIds.Singularity, Tree(PropIds.Singularity, new TreeProfile
            {
                Trunk = TrunkKind.Giant, Foliage = FoliageKind.Blob,
                Wood = McChunkBody.Blocks.Blackstone, Leaf = McChunkBody.Blocks.AmethystBlock,
                BaseHeight = 6, RandA = 4, Radius = 2, FoliageHeight = 3,
            }) },

        { PropIds.Paradox, Tree(PropIds.Paradox, new TreeProfile
            {
                Trunk = TrunkKind.Giant, Foliage = FoliageKind.Blob,
                Wood = McChunkBody.Blocks.Deepslate, Leaf = McChunkBody.Blocks.AmethystBlock,
                BaseHeight = 5, RandA = 3, Radius = 2, FoliageHeight = 3,
            }) },

        // ---- 菌类：HugeFungusFeature（绯红菌）----
        { PropIds.Infernal, Tree(PropIds.Infernal, new TreeProfile
            {
                Plant = PlantKind.HugeFungus,
                Wood = McChunkBody.Blocks.CrimsonStem,
                Leaf = McChunkBody.Blocks.NetherWartBlock,
                Accent = McChunkBody.Blocks.Shroomlight,
            }) },

        // ---- 深色橡木：DarkOakTrunkPlacer + DarkOakFoliagePlacer ----
        { PropIds.Corrupted, Tree(PropIds.Corrupted, new TreeProfile
            {
                Trunk = TrunkKind.DarkOak, Foliage = FoliageKind.DarkOak,
                Wood = McChunkBody.Blocks.DarkOakLog, Leaf = McChunkBody.Blocks.DarkOakLeaves,
                BaseHeight = 6, RandA = 2, Radius = 2, FoliageHeight = 4,
            }) },

        { PropIds.Wasteland, Tree(PropIds.Wasteland, new TreeProfile
            {
                Trunk = TrunkKind.DarkOak, Foliage = FoliageKind.DarkOak,
                Wood = McChunkBody.Blocks.WarpedStem, Leaf = McChunkBody.Blocks.Moss,
                BaseHeight = 5, RandA = 2, Radius = 2, FoliageHeight = 3,
            }) },

        // ---- 樱花：CherryTrunkPlacer + CherryFoliagePlacer ----
        { PropIds.Candy, Tree(PropIds.Candy, new TreeProfile
            {
                Trunk = TrunkKind.Cherry, Foliage = FoliageKind.Cherry,
                Wood = McChunkBody.Blocks.CherryLog, Leaf = McChunkBody.Blocks.CherryLeaves,
                BaseHeight = 4, RandA = 2, Radius = 3, FoliageHeight = 6,
            }) },

        // 花群系：一根茎顶上一朵花（粉花瓣 + 蜜糖花心），原版没有对应树
        { PropIds.Flower, Tree(PropIds.Flower, new TreeProfile
            {
                Plant = PlantKind.Flower,
                Wood = McChunkBody.Blocks.OakLog,
                Leaf = McChunkBody.Blocks.PinkWool,
                Accent = McChunkBody.Blocks.HoneyBlock,
                BaseHeight = 4, RandA = 2,
            }) },

        { PropIds.Enchanted, Tree(PropIds.Enchanted, new TreeProfile
            {
                Trunk = TrunkKind.Cherry, Foliage = FoliageKind.Cherry,
                Wood = McChunkBody.Blocks.AmethystBlock, Leaf = McChunkBody.Blocks.OakLeaves,
                BaseHeight = 5, RandA = 2, Radius = 3, FoliageHeight = 6,
            }) },
    };

    /// <summary>树：生成器固定，参数来自 profile</summary>
    private static Entry Tree(byte code, TreeProfile profile)
    {
        return new Entry(new TreePropBuilder(), profile);
    }

    /// <summary>
    /// 房屋 / 道路 / 耕地 / 井这些编号是按规则批量生成的（编号空间见 <see cref="PropIds"/>），
    /// 所以在这里一次性登记，而不是一条条手写。
    /// </summary>
    static PropCatalog()
    {
        for (int i = 0; i < SpecialProp.All.Length; i++)
        {
            _byCode[(byte)(SpecialProp.Base + i)] = new Entry(SpecialProp.All[i]);
        }
        for (int race = 0; race < StructCatalog.Races.Length; race++)
        {
            for (int cls = 0; cls <= StructCatalog.ClassHall; cls++)
            {
                for (int ruin = 0; ruin < 2; ruin++)
                {
                    _byCode[StructCatalog.Encode(race, cls, ruin == 1)] = new Entry(new HousePropBuilder());
                }
            }
            _byCode[(byte)(PropIds.TentBase + race * 2)] = new Entry(new TentPropBuilder());
            _byCode[(byte)(PropIds.TentBase + race * 2 + 1)] = new Entry(new TentPropBuilder());
        }
        _byCode[PropIds.Farm] = new Entry(new FarmPropBuilder("prop_farm_norm"));
        _byCode[PropIds.FarmEmpty] = new Entry(new FarmPropBuilder("prop_farm_empty_norm"));
        _byCode[PropIds.Plaza] = new Entry(new PlacePropBuilder("prop_plaza_norm"));
        _byCode[PropIds.Well] = new Entry(new PlacePropBuilder("prop_well_norm"));
        _byCode[PropIds.Bonfire] = new Entry(new PlacePropBuilder("prop_bonfire_norm"));
        _byCode[PropIds.Windmill] = new Entry(new PlacePropBuilder("prop_windmill_norm"));
        // 码头按海平面放：水面那格当 y=0，桩子扎在水里，甲板刚好在水平面上方
        _byCode[PropIds.Docks] = new Entry(new PlacePropBuilder("prop_docks_norm", true));
        _byCode[PropIds.Penned] = new Entry(new PlacePropBuilder("prop_pen_norm"));
        _byCode[PropIds.Temple] = new Entry(new PlacePropBuilder("prop_temple_norm"));
        _byCode[PropIds.Market] = new Entry(new PlacePropBuilder("prop_market_norm"));
        _byCode[PropIds.Mine] = new Entry(new PlacePropBuilder("prop_mine_norm"));
        _byCode[PropIds.Statue] = new Entry(new PlacePropBuilder("prop_statue_norm"));
        _byCode[PropIds.Tower] = new Entry(new PlacePropBuilder("prop_tower_norm"));
        _byCode[PropIds.GoldenBrain] = new Entry(new PlacePropBuilder("prop_golden_brain_norm"));
        _byCode[PropIds.IceTower] = new Entry(new PlacePropBuilder("prop_ice_tower_norm"));
        _byCode[PropIds.FlameTower] = new Entry(new PlacePropBuilder("prop_flame_tower_norm"));
        _byCode[PropIds.MineralBones] = new Entry(new PlacePropBuilder("prop_mineral_bones_norm"));
        _byCode[PropIds.MineralAdamantine] = new Entry(new PlacePropBuilder("prop_mineral_adamantine_norm"));
        _byCode[PropIds.MineralMythril] = new Entry(new PlacePropBuilder("prop_mineral_mythril_norm"));
        _byCode[PropIds.MineralGems] = new Entry(new PlacePropBuilder("prop_mineral_gems_norm"));
        _byCode[PropIds.MineralStone] = new Entry(new PlacePropBuilder("prop_mineral_stone_norm"));
        _byCode[PropIds.MineralMetals] = new Entry(new PlacePropBuilder("prop_mineral_metals_norm"));
        _byCode[PropIds.MineralGold] = new Entry(new PlacePropBuilder("prop_mineral_gold_norm"));
        _byCode[PropIds.MineralSilver] = new Entry(new PlacePropBuilder("prop_mineral_silver_norm"));

        _overhangIds[PropIds.Bonfire] = "prop_bonfire_norm";
        _overhangIds[PropIds.Plaza] = "prop_plaza_norm";
        _overhangIds[PropIds.Windmill] = "prop_windmill_norm";
        _overhangIds[PropIds.Penned] = "prop_pen_norm";
        _overhangIds[PropIds.Temple] = "prop_temple_norm";
        _overhangIds[PropIds.Tower] = "prop_tower_norm";
        _overhangIds[PropIds.GoldenBrain] = "prop_golden_brain_norm";
        _overhangIds[PropIds.IceTower] = "prop_ice_tower_norm";
        _overhangIds[PropIds.FlameTower] = "prop_flame_tower_norm";
    }

    /// <summary>WorldBox 资产 id → 地物编号（精确表）</summary>
    private static readonly Dictionary<string, byte> _byAssetId = new Dictionary<string, byte>(StringComparer.Ordinal)
    {
        { "volcano", PropIds.Volcano },
        { "tree_green_1", PropIds.Oak },
        { "tree_green_2", PropIds.Oak },
        { "tree_green_3", PropIds.Oak },
        { "pine_tree", PropIds.Pine },
        { "palm_tree", PropIds.Palm },
        { "birch_tree", PropIds.Birch },
        { "jungle_tree", PropIds.Jungle },
        { "savanna_tree", PropIds.Savanna },
        { "savanna_tree_1", PropIds.Savanna },
        { "savanna_tree_2", PropIds.Savanna },
        { "savanna_tree_big", PropIds.Savanna },
        { "savanna_tree_big_1", PropIds.Savanna },
        { "savanna_tree_big_2", PropIds.Savanna },
        { "swamp_tree", PropIds.Swamp },
        { "desert_tree", PropIds.Desert },
        { "cacti_tree", PropIds.Desert },
        { "mushroom_tree", PropIds.Mushroom },
        { "crystal_tree", PropIds.Crystal },
        { "infernal_tree", PropIds.Infernal },
        { "infernal_tree_big", PropIds.Infernal },
        { "infernal_tree_small", PropIds.Infernal },
        { "corrupted_tree", PropIds.Corrupted },
        { "corrupted_tree_big", PropIds.Corrupted },
        { "wasteland_tree", PropIds.Wasteland },
        { "candy_tree", PropIds.Candy },
        { "flower_tree_1", PropIds.Flower },
        { "flower_tree_2", PropIds.Flower },
        { "flower_tree_3", PropIds.Flower },
        { "celestial_tree", PropIds.Celestial },
        { "celestial_tree_small", PropIds.Celestial },
        { "tree_celestial", PropIds.Celestial },
        { "clover_tree", PropIds.Clover },
        { "singularity_tree", PropIds.Singularity },
        { "paradox_tree", PropIds.Paradox },
        { "lemon_tree", PropIds.Lemon },
        { "garlic_tree", PropIds.Garlic },
        { "enchanted_tree", PropIds.Enchanted },
        { "rocklands_tree", PropIds.Rocklands },
        { "maple_tree", PropIds.Maple },
        { "mapple_tree", PropIds.Maple },
    };

    private sealed class Fuzzy
    {
        public readonly string Key;
        public readonly byte Code;

        public Fuzzy(string key, byte code)
        {
            Key = key;
            Code = code;
        }
    }

    /// <summary>精确表里没有的 id 用子串兜底（模组加的树也能落到最接近的形态）。**按顺序匹配**</summary>
    private static readonly Fuzzy[] _fuzzy =
    {
        new Fuzzy("pine", PropIds.Pine),
        new Fuzzy("palm", PropIds.Palm),
        new Fuzzy("birch", PropIds.Birch),
        new Fuzzy("jungle", PropIds.Jungle),
        new Fuzzy("savanna", PropIds.Savanna),
        new Fuzzy("swamp", PropIds.Swamp),
        new Fuzzy("desert", PropIds.Desert),
        new Fuzzy("cact", PropIds.Desert),
        new Fuzzy("mushroom", PropIds.Mushroom),
        new Fuzzy("crystal", PropIds.Crystal),
        new Fuzzy("infernal", PropIds.Infernal),
        new Fuzzy("corrupted", PropIds.Corrupted),
        new Fuzzy("wasteland", PropIds.Wasteland),
        new Fuzzy("candy", PropIds.Candy),
        new Fuzzy("flower", PropIds.Flower),
        new Fuzzy("celestial", PropIds.Celestial),
        new Fuzzy("clover", PropIds.Clover),
        new Fuzzy("singularity", PropIds.Singularity),
        new Fuzzy("paradox", PropIds.Paradox),
        new Fuzzy("lemon", PropIds.Lemon),
        new Fuzzy("garlic", PropIds.Garlic),
        new Fuzzy("enchanted", PropIds.Enchanted),
        new Fuzzy("rocklands", PropIds.Rocklands),
        new Fuzzy("mapple", PropIds.Maple),
        new Fuzzy("maple", PropIds.Maple),
    };

    internal sealed class Entry
    {
        public readonly IPropBuilder Builder;
        public readonly TreeProfile Tree;

        public Entry(IPropBuilder builder)
        {
            Builder = builder;
        }

        public Entry(IPropBuilder builder, TreeProfile tree)
        {
            Builder = builder;
            Tree = tree;
        }
    }

    /// <summary>
    /// 建筑资产 id + 大类 → 地物编号。
    /// **大树类才走树种表**；花草只给 `Plant`，浆果丛只给 `Bush`。
    /// 只按 id 子串判断会把小花小草当树（花群系满地樱花树就是这么来的）。
    /// </summary>
    public static byte CodeOf(string buildingAssetId, WbMcBridge.WbBuildingKind kind)
    {
        return CodeOf(buildingAssetId, kind, 0, false, 1);
    }

    /// <summary>
    /// <paramref name="level"/> 是房子升级等级（0..5），<paramref name="ruin"/> 是「已成废墟」，
    /// <paramref name="wheatLevel"/> 是麦田长到第几级（0 = 空耕地）。
    /// 普通树/花草不看这几个参数。
    /// </summary>
    public static byte CodeOf(string buildingAssetId, WbMcBridge.WbBuildingKind kind, int level, bool ruin,
        int wheatLevel = 1)
    {
        byte special = SpecialProp.CodeOf(buildingAssetId);
        if (special != 0)
        {
            return special;
        }
        switch (kind)
        {
            case WbMcBridge.WbBuildingKind.Tree:
                return CodeOfTree(buildingAssetId);
            case WbMcBridge.WbBuildingKind.Fruits:
                return PropIds.Bush;
            case WbMcBridge.WbBuildingKind.Plant:
                return IsBushId(buildingAssetId) ? PropIds.Bush : PropIds.Plant;
            case WbMcBridge.WbBuildingKind.Wheat:
                return wheatLevel > 0 ? PropIds.Farm : PropIds.FarmEmpty;
            case WbMcBridge.WbBuildingKind.Civ:
                return CodeOfCiv(buildingAssetId, level, ruin);
            case WbMcBridge.WbBuildingKind.Nature:
                return buildingAssetId == "golden_brain" ? PropIds.GoldenBrain : PropIds.None;
            case WbMcBridge.WbBuildingKind.Mob:
                if (buildingAssetId == "ice_tower") return PropIds.IceTower;
                if (buildingAssetId == "flame_tower") return PropIds.FlameTower;
                return PropIds.None;
            case WbMcBridge.WbBuildingKind.Mineral:
                return CodeOfMineral(buildingAssetId);
            default:
                return PropIds.None;
        }
    }

    private static byte CodeOfMineral(string id)
    {
        switch (id)
        {
            case "mineral_bones": return PropIds.MineralBones;
            case "mineral_adamantine": return PropIds.MineralAdamantine;
            case "mineral_mythril": return PropIds.MineralMythril;
            case "mineral_gems": return PropIds.MineralGems;
            case "mineral_stone": return PropIds.MineralStone;
            case "mineral_metals": return PropIds.MineralMetals;
            case "mineral_gold": return PropIds.MineralGold;
            case "mineral_silver": return PropIds.MineralSilver;
            default: return PropIds.None;
        }
    }

    /// <summary>城市建筑：房子 / 帐篷 / 井，其余先不管</summary>
    private static byte CodeOfCiv(string id, int level, bool ruin)
    {
        if (string.IsNullOrEmpty(id))
        {
            return PropIds.None;
        }
        int race = StructCatalog.RaceOf(id);
        if (StructCatalog.IsTentId(id))
        {
            return (byte)(PropIds.TentBase + race * 2 + (ruin ? 1 : 0));
        }
        if (StructCatalog.IsHouseId(id))
        {
            int cls = StructCatalog.ClassForLevel(level, StructCatalog.IsHallId(id));
            return StructCatalog.Encode(race, cls, ruin);
        }
        if (id == "well")
        {
            return PropIds.Well;
        }
        if (id == "bonfire")
        {
            return PropIds.Bonfire;
        }
        if (id.IndexOf("windmill", StringComparison.Ordinal) >= 0)
        {
            return PropIds.Windmill;
        }
        if (id.IndexOf("dock", StringComparison.Ordinal) >= 0)
        {
            return PropIds.Docks;
        }
        if (id.IndexOf("stockpile", StringComparison.Ordinal) >= 0
            || id.IndexOf("animal_pen", StringComparison.Ordinal) >= 0)
        {
            return PropIds.Penned;
        }
        if (id.IndexOf("temple", StringComparison.Ordinal) >= 0)
        {
            return PropIds.Temple;
        }
        if (id.IndexOf("market", StringComparison.Ordinal) >= 0)
        {
            return PropIds.Market;
        }
        if (id == "mine" || id.StartsWith("mine_", StringComparison.Ordinal))
        {
            return PropIds.Mine;
        }
        if (id.IndexOf("statue", StringComparison.Ordinal) >= 0)
        {
            return PropIds.Statue;
        }
        // watch_tower_human / _orc / _elf / _dwarf 都是同一座塔，不分种族
        if (id.IndexOf("watch_tower", StringComparison.Ordinal) >= 0)
        {
            return PropIds.Tower;
        }
        return PropIds.None;
    }

    /// <summary>老签名：没有类型信息时按树处理（只给工具/测试用）</summary>
    public static byte CodeOf(string buildingAssetId)
    {
        byte special = SpecialProp.CodeOf(buildingAssetId);
        return special != 0 ? special : CodeOfTree(buildingAssetId);
    }

    /// <summary>树：精确表 → 子串兜底 → 认不出来按橡树</summary>
    public static byte CodeOfTree(string buildingAssetId)
    {
        if (string.IsNullOrEmpty(buildingAssetId))
        {
            return PropIds.None;
        }
        byte code;
        if (_byAssetId.TryGetValue(buildingAssetId, out code))
        {
            return code;
        }
        string id = buildingAssetId.ToLowerInvariant();
        if (id.IndexOf("volcano", StringComparison.Ordinal) >= 0)
        {
            return PropIds.Volcano;
        }
        for (int i = 0; i < _fuzzy.Length; i++)
        {
            if (id.IndexOf(_fuzzy[i].Key, StringComparison.Ordinal) >= 0)
            {
                return _fuzzy[i].Code;
            }
        }
        if (id.IndexOf("tree", StringComparison.Ordinal) >= 0)
        {
            return PropIds.Oak;
        }
        return PropIds.None;
    }

    /// <summary>花草里带 bush / berry 的其实是浆果丛，按矮树丛放</summary>
    private static bool IsBushId(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return false;
        }
        string k = id.ToLowerInvariant();
        return k.IndexOf("bush", StringComparison.Ordinal) >= 0
            || k.IndexOf("berry", StringComparison.Ordinal) >= 0
            || k.IndexOf("fruit", StringComparison.Ordinal) >= 0;
    }

    internal static bool TryGet(byte code, out Entry entry)
    {
        return _byCode.TryGetValue(code, out entry);
    }

    /// <summary>给离线工具用：取某个编号的树种参数（非树返回 false）</summary>
    public static bool TryGetTree(byte code, out TreeProfile tree)
    {
        Entry e;
        if (_byCode.TryGetValue(code, out e) && (e.Tree.Wood != 0 || e.Tree.Plant != PlantKind.None))
        {
            tree = e.Tree;
            return true;
        }
        tree = default(TreeProfile);
        return false;
    }

    public static bool IsKnown(byte code)
    {
        return _byCode.ContainsKey(code);
    }
}
