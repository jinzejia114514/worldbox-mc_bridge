using System;

/// <summary>向当前区块写方块。按**世界坐标**投放，超出本区块范围的自动丢弃。</summary>
internal sealed class PropWriter
{
    private readonly McChunkBody.Section[] _sections;
    private readonly int _cx;
    private readonly int _cz;
    private PropContext _owner;

    public PropWriter(McChunkBody.Section[] sections, int cx, int cz)
    {
        _sections = sections;
        _cx = cx;
        _cz = cz;
    }

    /// <summary>当前正在砌的地物（用来判断这一列归不归它管）</summary>
    public void SetOwner(PropContext owner)
    {
        _owner = owner;
    }

    /// <summary>
    /// 这一列能不能被当前地物改写：自己的那一格、空地、植被都能；别的建筑（房子 / 道路 /
    /// 耕地 / 井）不能，**哪怕是同一种建筑**（两栋一样的房子挨着也不能互相吃）。
    /// 树冠靠这一层检查避免盖穿隔壁房子的墙。
    /// </summary>
    private bool AllowedAt(int wx, int wz)
    {
        if (_owner.Props == null)
        {
            return true;
        }
        int scale = Math.Max(1, _owner.Scale);
        int tx = wx / scale;
        int tz = wz / scale;
        if (wx < 0 || wz < 0 || tx >= _owner.MapW || tz >= _owner.MapH)
        {
            return false;
        }
        // 跨格大结构（风车、哨塔等）在自己的足印内优先，盖住伸进相邻格的方块
        if (PropCatalog.ClaimsColumn(_owner.Code, _owner.TileX, _owner.TileZ, scale, wx, wz))
        {
            return true;
        }
        if (tx == _owner.TileX && tz == _owner.TileZ)
        {
            // 自己的格子被相邻的大结构足印罩住时让位，否则会把风车等切掉一块
            return !ClaimedByNeighbourOverhang(tx, tz, scale, wx, wz);
        }
        byte other = _owner.Props[tz * _owner.MapW + tx];
        return other < PropIds.TentBase;
    }

    private bool ClaimedByNeighbourOverhang(int tx, int tz, int scale, int wx, int wz)
    {
        for (int dz = -1; dz <= 1; dz++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dz == 0)
                {
                    continue;
                }
                int nx = tx + dx;
                int nz = tz + dz;
                if (nx < 0 || nz < 0 || nx >= _owner.MapW || nz >= _owner.MapH)
                {
                    continue;
                }
                if (nx == _owner.TileX && nz == _owner.TileZ)
                {
                    continue;
                }
                byte code = _owner.Props[nz * _owner.MapW + nx];
                if (code != 0 && PropCatalog.ClaimsColumn(code, nx, nz, scale, wx, wz))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal bool Intersects(int x,int z,int radius)
    {
        return x+radius>=16*_cx && x-radius<16*_cx+16 && z+radius>=16*_cz && z-radius<16*_cz+16;
    }

    public void Add(int wx, int y, int wz, int block)
    {
        if (!AllowedAt(wx, wz))
        {
            return;
        }
        McChunkBody.SetWorld(_sections, _cx, _cz, wx, y, wz, block);
    }

    /// <summary>
    /// 只有原本是空气才写。
    ///
    /// 树叶必须走这个口：原版 `FoliagePlacer.tryPlaceLeaf` 只在
    /// `validTreePos`（空气或可替换方块）上放叶子，所以树冠永远不会吃掉树干；
    /// 无条件覆盖会让树叶把树干抹掉。
    /// </summary>
    public void AddIfAir(int wx, int y, int wz, int block)
    {
        if (!AllowedAt(wx, wz))
        {
            return;
        }
        if (McChunkBody.GetWorld(_sections, _cx, _cz, wx, y, wz) == 0)
        {
            McChunkBody.SetWorld(_sections, _cx, _cz, wx, y, wz, block);
        }
    }

    /// <summary>检查垂叶的支撑方块。</summary>
    public bool IsBlock(int wx, int y, int wz, int block)
    {
        return McChunkBody.GetWorld(_sections, _cx, _cz, wx, y, wz) == block;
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

    /// <summary>本格的地物编号（房子要从里面解出种族/档位/废墟）</summary>
    public byte Code;

    /// <summary>整张图的地物编号（判断邻居格是房子还是空地）</summary>
    public byte[] Props;
    public ushort[] Designs;

    /// <summary>取**任意世界坐标那一列**的地表 y。</summary>
    public int GroundAt(int wx, int wz)
    {
        if (YGrid == null)
        {
            return GroundY;
        }
        return McChunkBody.SurfaceAt(YGrid, MapW, MapH, wx, wz, Scale);
    }

    /// <summary>
    /// 这个方块列归不归本格「管」：本格自己、空地、或者花草（房子可以吃掉小植物）。
    /// 注意**同编号的邻居建筑也算别人的**：两栋一样的房子挨着时不能互相插进去。
    /// </summary>
    public bool Claimable(int wx, int wz)
    {
        if (Props == null)
        {
            return true;
        }
        int scale = Math.Max(1, Scale);
        int tx = wx / scale;
        int tz = wz / scale;
        if (wx < 0 || wz < 0 || tx >= MapW || tz >= MapH)
        {
            return false;
        }
        if (tx == TileX && tz == TileZ)
        {
            return true;
        }
        if (Designs!=null && Designs[tz*MapW+tx]!=0) return false;
        if (PropCatalog.ClaimsColumn(Code, TileX, TileZ, scale, wx, wz))
        {
            return true;
        }
        byte other = Props[tz * MapW + tx];
        return other < PropIds.TentBase;
    }

    /// <summary>以本格为中心、四周全空（没有别的建筑）的最大方块边长</summary>
    public int FreeRoomBlocks()
    {
        if (Props == null)
        {
            return 4 * Math.Max(1, Scale);
        }
        int scale = Math.Max(1, Scale);
        int maxRing = Math.Max(1, 32 / scale);
        int r = 0;
        while (r < maxRing)
        {
            int nr = r + 1;
            bool ok = true;
            for (int dz = -nr; dz <= nr && ok; dz++)
            {
                for (int dx = -nr; dx <= nr && ok; dx++)
                {
                    if (dx > -nr && dx < nr && dz > -nr && dz < nr)
                    {
                        continue;       // 只看外环
                    }
                    if (!Claimable((TileX + dx) * scale + scale / 2, (TileZ + dz) * scale + scale / 2))
                    {
                        ok = false;
                    }
                }
            }
            if (!ok)
            {
                break;
            }
            r = nr;
        }
        return (2 * r + 1) * scale;
    }

    /// <summary>邻居格是不是同一种地物（道路连通用）</summary>
    public bool NeighbourIs(int dx, int dz, byte code)
    {
        if (Props == null)
        {
            return false;
        }
        int tx = TileX + dx;
        int tz = TileZ + dz;
        if (tx < 0 || tz < 0 || tx >= MapW || tz >= MapH)
        {
            return false;
        }
        return Props[tz * MapW + tx] == code;
    }
}

/// <summary>地物生成器。实现类只负责把方块投到 world 坐标，不关心区块边界</summary>
internal interface IPropBuilder
{
    void Build(PropWriter w, PropContext c);
}