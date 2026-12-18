using System;
using System.Collections.Generic;

/// <summary>
/// 树种编号。编号只在「主线程采集 → 服务端砌方块」之间传，
/// 具体长什么样、用哪些方块全在 <see cref="PropCatalog"/> 里，
/// 所以加树种不用改这里以外的任何地方（除了这里加一个常量）。
/// </summary>
public static class PropIds
{
    public const byte None = 0;
    public const byte Oak = 1;
    public const byte Volcano = 2;
    public const byte Pine = 3;
    public const byte Palm = 4;
    public const byte Birch = 5;
    public const byte Jungle = 6;
    public const byte Savanna = 7;
    public const byte Swamp = 8;
    public const byte Desert = 9;
    public const byte Mushroom = 10;
    public const byte Crystal = 11;
    public const byte Infernal = 12;
    public const byte Corrupted = 13;
    public const byte Wasteland = 14;
    public const byte Candy = 15;
    public const byte Flower = 16;
    public const byte Celestial = 17;
    public const byte Clover = 18;
    public const byte Singularity = 19;
    public const byte Paradox = 20;
    public const byte Lemon = 21;
    public const byte Garlic = 22;
    public const byte Enchanted = 23;
    public const byte Rocklands = 24;
    public const byte Maple = 25;

    /// <summary>树丛 / 浆果丛：贴地的矮叶团，不是树</summary>
    public const byte Bush = 26;

    /// <summary>小花小草：一格高的小植物，具体品种按群系和随机数挑</summary>
    public const byte Plant = 27;

    // ---- 房屋：36 起 ----
    //
    // 帐篷：TentBase + race*2 + ruin      （36..43）
    // 房屋：HouseBase + race*10 + cls*2 + ruin  （44..83，上界见 HouseEnd）
    //
    // race: 0 人类 1 兽人 2 精灵 3 矮人
    // cls : 0 茅屋 1 小屋 2 中屋 3 大屋 4 厅
    //
    // **道路不在这个编号空间里**：世界盒子的道路是地形叠加层（`TileType.road`），
    // 地表直接铺 `dirt_path`，它不是建筑、不占格子，也就不会跟房子抢地方。

    public const byte TentBase = 36;
    public const byte HouseBase = 44;
    public const byte HouseEnd = 84;

    // ---- 耕地 / 零碎建筑：90 起 ----
    public const byte Farm = 91;
    public const byte Plaza = 92;
    public const byte Well = 93;
    public const byte Bonfire = 94;
    public const byte Windmill = 95;
    public const byte Docks = 96;
    public const byte Penned = 97;      // 库存/畜栏围栏
    public const byte FarmEmpty = 98;   // 有田没长作物：空耕地
    public const byte Temple = 99;      // 教堂 / 神殿
    public const byte Market = 100;     // 市场
    public const byte Mine = 101;       // 矿洞
    public const byte Statue = 102;     // 雕塑 / 纪念碑
    public const byte Tower = 103;      // 哨塔
    public const byte GoldenBrain = 104;
    public const byte IceTower = 105;
    public const byte FlameTower = 106;
    public const byte MineralBones = 107;
    public const byte MineralAdamantine = 108;
    public const byte MineralMythril = 109;
    public const byte MineralGems = 110;
    public const byte MineralStone = 111;
    public const byte MineralMetals = 112;
    public const byte MineralGold = 113;
    public const byte MineralSilver = 114;
}
