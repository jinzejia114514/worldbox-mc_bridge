/// <summary>
/// 树干生成器。名字直接对应原版 `trunkplacers/` 里的类，
/// 参数含义也一样：<see cref="TreeProfile.BaseHeight"/> 是 base_height，
/// <see cref="TreeProfile.RandA"/> / <see cref="TreeProfile.RandB"/> 是 height_rand_a / height_rand_b，
/// 树高 = base + rnd(0..randA) + rnd(0..randB)（`TrunkPlacer.getTreeHeight`）。
/// </summary>
public enum TrunkKind
{
    /// <summary>`StraightTrunkPlacer`</summary>
    Straight,

    /// <summary>`FancyTrunkPlacer`：高干 + 随机方位角伸枝，冠心在枝头</summary>
    Fancy,

    /// <summary>`ForkingTrunkPlacer`：主干到一定高度后分叉（原版金合欢就是这个）</summary>
    Forking,

    /// <summary>`DarkOakTrunkPlacer`：2×2 粗干，向上逐渐偏一格</summary>
    DarkOak,

    /// <summary>`CherryTrunkPlacer`：主干 + 两根水平枝</summary>
    Cherry,

    /// <summary>`UpwardsBranchingTrunkPlacer`：每格按概率伸枝（原版红树）</summary>
    UpwardsBranching,

    /// <summary>`GiantTrunkPlacer`：2×2 粗干但不偏移（原版巨型云杉/丛林）</summary>
    Giant,

    /// <summary>`GiantTrunkPlacer` + `MegaJungleTrunkPlacer` 的侧枝</summary>
    MegaJungle,
}

/// <summary>树冠生成器，对应原版 `foliageplacers/` 里的类</summary>
public enum FoliageKind
{
    /// <summary>`BlobFoliagePlacer`：一层层收的圆球冠</summary>
    Blob,

    /// <summary>`FancyFoliagePlacer`：圆形裁角的冠，中间层更宽</summary>
    Fancy,

    /// <summary>`SpruceFoliagePlacer`：窄塔，半径周期性收缩</summary>
    Spruce,

    /// <summary>`PineFoliagePlacer`：中间最宽、两头收</summary>
    Pine,

    /// <summary>`AcaciaFoliagePlacer`：三层扁冠，往一侧摊开</summary>
    Acacia,

    /// <summary>`CherryFoliagePlacer`：分层圆冠 + 垂叶</summary>
    Cherry,

    /// <summary>`DarkOakFoliagePlacer`：平顶宽冠，2×2 干时更宽</summary>
    DarkOak,

    /// <summary>`RandomSpreadFoliagePlacer`：在椭球里随机撒叶子（原版红树）</summary>
    RandomSpread,

    /// <summary>`MegaJungleFoliagePlacer`：层数少、半径大的巨冠</summary>
    MegaJungle,
}

/// <summary>非树地物用的整株形态（原版巨型蘑菇 / 菌类）</summary>
public enum PlantKind
{
    None,

    /// <summary>`HugeRedMushroomFeature`：菌柄 + 红菇盖</summary>
    HugeMushroom,

    /// <summary>`HugeFungusFeature`：菌柄 + 疣块帽（原版绯红/诡异菌）</summary>
    HugeFungus,

    /// <summary>
    /// 巨型花：一根茎，顶上一朵平铺的花（花瓣一圈 + 花心），
    /// 外圈再翻下一层大花瓣。原版没有对应的树，是给花朵群系专门画的。
    /// </summary>
    Flower,
}

/// <summary>
/// 一种地物的全部参数。方块用 1.21.1 的 state id（见 <see cref="McChunkBody.Blocks"/>）。
/// 数值默认值都照抄原版对应 TreeConfiguration 的 JSON 参数，注释里写了出处。
/// </summary>
public struct TreeProfile
{
    public TrunkKind Trunk;
    public FoliageKind Foliage;

    /// <summary>树干方块</summary>
    public int Wood;

    /// <summary>树叶方块；0 = 不长叶</summary>
    public int Leaf;

    /// <summary>点缀方块（菌盖、垂叶、发光菌光体）；0 = 用 <see cref="Leaf"/></summary>
    public int Accent;

    /// <summary>base_height</summary>
    public int BaseHeight;

    /// <summary>height_rand_a</summary>
    public int RandA;

    /// <summary>height_rand_b</summary>
    public int RandB;

    /// <summary>foliage radius</summary>
    public int Radius;

    /// <summary>foliage radius offset（冠心自带的半径补偿）</summary>
    public int RadiusOffset;

    /// <summary>foliage height</summary>
    public int FoliageHeight;

    /// <summary>foliage offset（冠心比树顶低/高多少格）</summary>
    public int FoliageOffset;

    /// <summary>个别生成器的额外数值：云杉的 trunk_height、蘑菇的 foliage_radius</summary>
    public int Extra;

    /// <summary>整株形态（蘑菇/菌），None 表示走树</summary>
    public PlantKind Plant;

    /// <summary>冠层里随机点缀的方块（花树的花簇之类），0 = 不加</summary>
    public int Sprinkle;

    /// <summary>点缀出现概率百分比（0..100）</summary>
    public int SprinkleChance;

    /// <summary>点缀方块；没配就用树叶</summary>
    public int AccentOrLeaf
    {
        get { return Accent != 0 ? Accent : Leaf; }
    }
}
