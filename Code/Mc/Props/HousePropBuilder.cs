using System;

/// <summary>
/// 房屋：一格 WorldBox 建筑 → 一份原版村庄结构（`.nbt`）。
///
/// 挑件规则：
///   * 编号里带着种族 / 档位 / 废墟，先按档位取件；
///   * 再看这一格周围还剩多少空地（<see cref="PropContext.FreeRoomBlocks"/>），
///     放不下就往小档退一档 —— 屋子挤在一起时不会互相插进对方身体；
///   * 只写「本格 + 空地」的方块列，别人的房子 / 道路 / 耕地一律不碰。
/// </summary>
internal sealed class HousePropBuilder : IPropBuilder
{
    public void Build(PropWriter w, PropContext c)
    {
        int race, cls;
        bool ruin;
        StructCatalog.Decode(c.Code, out race, out cls, out ruin);

        int room = c.FreeRoomBlocks();
        StructDef def = null;
        // 厅（hall）先试自己那一档；放不下最多退到「大屋」，不再往下退成小屋 ——
        // 一栋厅变成 4×4 茅屋太离谱，不如干脆不砌。
        int lowest = cls >= StructCatalog.ClassHall ? StructCatalog.ClassLarge : 0;
        for (int cand = cls; cand >= lowest; cand--)
        {
            StructDef d = StructLibrary.Get(StructCatalog.HouseId(race, cand, ruin));
            if (d == null)
            {
                continue;
            }
            if (d.W <= room && d.D <= room)
            {
                def = d;
                break;
            }
        }
        if (def == null)
        {
            return;
        }
        StructStamp.Centered(w, c, def, true, true);
    }
}

/// <summary>帐篷：比茅屋还简陋，只有一格，直接按资产映射到 tent_* 件</summary>
internal sealed class TentPropBuilder : IPropBuilder
{
    public void Build(PropWriter w, PropContext c)
    {
        bool ruin = (c.Code & 1) == 1;
        int race = (c.Code - PropIds.TentBase) / 2;
        StructDef def = StructLibrary.Get(StructCatalog.TentId(race, ruin));
        if (def == null)
        {
            def = StructLibrary.Get(StructCatalog.HouseId(race, 0, ruin));
        }
        StructStamp.Centered(w, c, def, true, true);
    }
}

/// <summary>井、广场、篝火、风车、码头这类一格小建筑</summary>
internal sealed class PlacePropBuilder : IPropBuilder
{
    private readonly string _id;
    private readonly bool _overWater;

    public PlacePropBuilder(string id, bool overWater = false)
    {
        _id = id;
        _overWater = overWater;
    }

    public void Build(PropWriter w, PropContext c)
    {
        StructDef def = StructLibrary.Get(_id);
        if (def == null)
        {
            return;
        }
        // 码头：水面那格当地面（桩子扎水里），其余按地形
        int baseY = _overWater
            ? Math.Max(c.GroundY, McChunkBody.SeaLevel)
            : -1;
        int offX = 0;
        int offZ = 0;
        if (_overWater)
        {
            // 往有陆地的那一侧挪两格，让栈桥能搭上岸，而不是飘在水中央
            int scale = Math.Max(1, c.Scale);
            int ax = c.TileX * scale + scale / 2;
            int az = c.TileZ * scale + scale / 2;
            int step = scale * 2;
            if (c.GroundAt(ax + step, az) > McChunkBody.SeaLevel) offX += 2;
            else if (c.GroundAt(ax - step, az) > McChunkBody.SeaLevel) offX -= 2;
            if (c.GroundAt(ax, az + step) > McChunkBody.SeaLevel) offZ += 2;
            else if (c.GroundAt(ax, az - step) > McChunkBody.SeaLevel) offZ -= 2;
        }
        StructStamp.Centered(w, c, def, true, !_overWater, false, baseY, offX, offZ);
    }
}

/// <summary>耕地：每一格铺 4×4 的田垄贴片（有作物 / 空耕地两种）</summary>
internal sealed class FarmPropBuilder : IPropBuilder
{
    private readonly string _id;

    public FarmPropBuilder(string id)
    {
        _id = id;
    }

    public void Build(PropWriter w, PropContext c)
    {
        StructDef def = StructLibrary.Get(_id);
        if (def == null)
        {
            return;
        }
        // 薄贴片：每列各自贴地，斜坡上不悬空
        StructStamp.Centered(w, c, def, false, false, true);
    }
}

/// <summary>道路：按四邻是不是道路挑直/拐/丁/十字/端头贴片，边对边无缝</summary>
internal sealed class RoadPropBuilder : IPropBuilder
{
    public void Build(PropWriter w, PropContext c)
    {
        int mask = 0;
        if (c.NeighbourIs(0, -1, PropIds.Road))
        {
            mask |= 1;      // 北
        }
        if (c.NeighbourIs(0, 1, PropIds.Road))
        {
            mask |= 2;      // 南
        }
        if (c.NeighbourIs(-1, 0, PropIds.Road))
        {
            mask |= 4;      // 西
        }
        if (c.NeighbourIs(1, 0, PropIds.Road))
        {
            mask |= 8;      // 东
        }
        StructDef def = StructLibrary.Get(StructCatalog.RoadId(mask));
        if (def == null)
        {
            return;
        }
        StructStamp.Centered(w, c, def, false, false, true);
    }
}
