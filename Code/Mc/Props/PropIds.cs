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
}
