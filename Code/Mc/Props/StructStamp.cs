using System;

/// <summary>把 <see cref="StructDef"/> 砸进世界：按世界坐标投，跨区块的部分由 PropWriter 裁掉。</summary>
internal static class StructStamp
{
    /// <summary>
    /// 以格子中心对齐结构，结构 y=0 落在锚点那一列的地表上。
    /// <paramref name="clipToOwnTiles"/>：true 时只写「本格 + 空地」的列（房子之间不互相吃），
    /// 道路 / 耕地这种一格一贴片的写 false。
    /// <paramref name="followGround"/>：每一列各自贴地（道路、耕地这种薄贴片必须开，
    /// 不然斜坡上会一半悬空一半埋土）；房子不开，房子是一整栋、靠裙边补地基。
    /// </summary>
    public static void Centered(PropWriter w, PropContext c, StructDef def, bool clipToOwnTiles, bool skirt,
        bool followGround = false, int baseYOverride = -1, int offX = 0, int offZ = 0)
    {
        if (def == null)
        {
            return;
        }
        int scale = Math.Max(1, c.Scale);
        int ax = c.TileX * scale + scale / 2 + offX;
        int az = c.TileZ * scale + scale / 2 + offZ;
        int baseY = baseYOverride >= 0 ? baseYOverride : c.GroundAt(ax, az);
        int ox = ax - def.W / 2;
        int oz = az - def.D / 2;

        for (int i = 0; i < def.Count; i++)
        {
            int wx = ox + def.Xs[i];
            int wz = oz + def.Zs[i];
            if (clipToOwnTiles && !c.Claimable(wx, wz))
            {
                continue;
            }
            int y = (followGround ? c.GroundAt(wx, wz) : baseY) + def.Ys[i];
            w.Add(wx, y, wz, def.State[i]);
        }

        if (!skirt)
        {
            return;
        }

        // 地基裙边：底层的列往下补到当地地表，斜坡上不悬空
        int fill = StructBlocks.Cobblestone;
        for (int i = 0; i < def.Count; i++)
        {
            if (def.Ys[i] != 0)
            {
                continue;
            }
            int wx = ox + def.Xs[i];
            int wz = oz + def.Zs[i];
            if (clipToOwnTiles && !c.Claimable(wx, wz))
            {
                continue;
            }
            int groundY = c.GroundAt(wx, wz);
            for (int y = baseY - 1; y > groundY; y--)
            {
                w.Add(wx, y, wz, fill);
            }
        }
    }
}
