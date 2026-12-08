using System;

/// <summary>向当前区块写方块。按**世界坐标**投放，超出本区块范围的自动丢弃。</summary>
internal sealed class PropWriter
{
    private readonly McChunkBody.Section[] _sections;
    private readonly int _cx;
    private readonly int _cz;

    public PropWriter(McChunkBody.Section[] sections, int cx, int cz)
    {
        _sections = sections;
        _cx = cx;
        _cz = cz;
    }

    public void Add(int wx, int y, int wz, int block)
    {
        McChunkBody.SetWorld(_sections, _cx, _cz, wx, y, wz, block);
    }

    /// <summary>
    /// 只有原本是空气才写。
    ///
    /// 树叶必须走这个口：原版 `FoliagePlacer.tryPlaceLeaf` 只在
    /// `validTreePos`（空气或可替换方块）上放叶子，所以树冠永远不会吃掉树干；
    /// 我们之前无条件覆盖，树叶就把树干抹掉了。
    /// </summary>
    public void AddIfAir(int wx, int y, int wz, int block)
    {
        if (McChunkBody.GetWorld(_sections, _cx, _cz, wx, y, wz) == 0)
        {
            McChunkBody.SetWorld(_sections, _cx, _cz, wx, y, wz, block);
        }
    }

    /// <summary>这个位置已经写过非空气方块了吗（垂叶判断用）</summary>
    public bool Has(int wx, int y, int wz)
    {
        return McChunkBody.GetWorld(_sections, _cx, _cz, wx, y, wz) > 0;
    }
}

/// <summary>一次地物生成需要的全部上下文</summary>
internal struct PropContext
{
    /// <summary>WorldBox 格子坐标</summary>
    public int TileX;
    public int TileZ;

    /// <summary>该格地表方块 y</summary>
    public int GroundY;

    /// <summary>由格子坐标派生的确定性随机种子</summary>
    public uint Seed;

    /// <summary>一格 = 多少方块</summary>
    public int Scale;

    public int MapW;
    public int MapH;

    /// <summary>整张图的地表高度栅格（<see cref="McChunkBody.BuildYGrid"/> 的产物）</summary>
    public float[] YGrid;

    /// <summary>这个地物的树种参数（非树地物是 default）</summary>
    public TreeProfile Tree;

    /// <summary>这一格的 WorldBox 群系 id（花草原按它挑品种）</summary>
    public string Biome;

    /// <summary>
    /// 取**任意世界坐标那一列**的地表 y。
    ///
    /// 必须按列采样，不能用格子中心的 <see cref="GroundY"/>：
    /// 树干在格子内是随机偏移的（1 格宽，落在 ox/oz 上），
    /// 斜坡上格子中心与树干所在列的高度能差好几格，
    /// 用中心值就会让树悬空或埋进土里。
    /// </summary>
    public int GroundAt(int wx, int wz)
    {
        if (YGrid == null)
        {
            return GroundY;
        }
        return McChunkBody.SurfaceAt(YGrid, MapW, MapH, wx, wz, Scale);
    }
}

/// <summary>地物生成器。实现类只负责把方块投到 world 坐标，不关心区块边界</summary>
internal interface IPropBuilder
{
    void Build(PropWriter w, PropContext c);
}