using System;

/// <summary>
/// 小花小草：一格 WorldBox 放一格 MC 植物，品种按群系挑（见 <see cref="PlantTable"/>）。
/// 原版世界里花草是成片但稀疏的，所以这里也留空一部分、而且位置在格子内随机偏一点。
/// </summary>
internal sealed class PlantPropBuilder : IPropBuilder
{
    public void Build(PropWriter w, PropContext c)
    {
        if (PlantTable.Skip(c.Seed, c.Biome))
        {
            return;
        }
        int block = PlantTable.Pick(c.Biome, c.Seed);
        if (block == 0)
        {
            return;
        }

        int scale = Math.Max(1, c.Scale);
        int x = c.TileX * scale + (int)(c.Seed % (uint)scale);
        int z = c.TileZ * scale + (int)((c.Seed / (uint)scale) % (uint)scale);
        int groundY = c.GroundAt(x, z);

        // 只往空气里放，水/岩浆/雪面之类自然会跳过
        w.AddIfAir(x, groundY + 1, z, block);
    }
}

/// <summary>
/// 树丛 / 浆果丛：贴地的一小团叶子（就是「放在地上的树冠」）。
/// 叶子用橡树叶，颜色跟着群系走，所以在枫叶林里是红的、在丛林里是亮绿的。
/// </summary>
internal sealed class BushPropBuilder : IPropBuilder
{
    public void Build(PropWriter w, PropContext c)
    {
        int scale = Math.Max(1, c.Scale);
        int cx = c.TileX * scale + scale / 2;
        int cz = c.TileZ * scale + scale / 2;
        int groundY = c.GroundAt(cx, cz);

        int leaf = c.Tree.Leaf != 0 ? c.Tree.Leaf : McChunkBody.Blocks.OakLeaves;
        int radius = c.Seed % 3 == 0 ? 2 : 1;

        for (int dx = -radius; dx <= radius; dx++)
        {
            for (int dz = -radius; dz <= radius; dz++)
            {
                if (Math.Abs(dx) == radius && Math.Abs(dz) == radius && (c.Seed >> (dx + 2)) % 2 == 0)
                {
                    continue;      // 裁角，别做成方块
                }
                int x = cx + dx;
                int z = cz + dz;
                int g = c.GroundAt(x, z);
                w.AddIfAir(x, g + 1, z, leaf);
                if (Math.Abs(dx) + Math.Abs(dz) <= 1 && c.Seed % 3 != 0)
                {
                    w.AddIfAir(x, g + 2, z, leaf);      // 中间鼓起来一格
                }
            }
        }
    }
}
