using System;

/// <summary>
/// 火山：玄武岩锥 + 口部岩浆湖 + 一道溢流。
///
/// 尺寸按**方块**算并按世界坐标投放，所以一座火山会跨好几个区块，
/// 每个区块各自裁掉不属于自己的部分（<see cref="PropWriter"/> 负责裁剪），
/// 只要形状由格子坐标派生的种子决定，跨区块拼起来就是同一座山。
/// </summary>
internal sealed class VolcanoPropBuilder : IPropBuilder
{
    public void Build(PropWriter w, PropContext c)
    {
        int scale = c.Scale < 2 ? 2 : c.Scale;
        int cx = c.TileX * scale + scale / 2;
        int cz = c.TileZ * scale + scale / 2;
        uint seed = c.Seed;

        int radius = 5 + scale;                          // scale=4 → 半径 9 方块（直径 19）
        int height = 9 + (int)((seed >> 7) % 5);         // 9..13
        int crater = Math.Max(2, radius / 4);            // 口部半径

        // ---- 锥体 ----
        for (int dz = -radius; dz <= radius; dz++)
        {
            for (int dx = -radius; dx <= radius; dx++)
            {
                double dist = Math.Sqrt(dx * dx + dz * dz);
                double noise = Hash01(dx, dz, seed);       // 打散规整的同心圆
                if (dist - noise * 1.6 > radius) continue;

                int ground = c.GroundAt(cx + dx, cz + dz);
                double t = 1.0 - dist / (radius + 0.5);
                if (t < 0.0) t = 0.0;
                int h = (int)Math.Floor(height * Math.Pow(t, 1.7) + noise * 1.8);

                bool insideCrater = dist <= crater;
                if (insideCrater)
                {
                    h = height - 1;
                }

                int top = ground + h;
                for (int y = ground - 1; y <= top; y++)
                {
                    int block = PickBlock(dx, dz, y, ground, top, noise, insideCrater);
                    w.Add(cx + dx, y, cz + dz, block);
                }

                // 口内掏空，底部铺岩浆
                if (insideCrater)
                {
                    int floorY = ground + height - 3;
                    for (int y = floorY + 1; y <= top; y++)
                    {
                        w.Add(cx + dx, y, cz + dz, 0);          // 空气
                    }
                    w.Add(cx + dx, floorY, cz + dz, McChunkBody.Blocks.Lava);
                }
            }
        }

        // ---- 溢流：从口沿朝一个方向流下山 ----
        double angle = (seed % 6283) / 1000.0;               // 0..2π
        double ax = Math.Cos(angle);
        double az = Math.Sin(angle);
        int flowLen = radius + 3;
        for (int k = crater; k <= flowLen; k++)
        {
            int fx = cx + (int)Math.Round(ax * k);
            int fz = cz + (int)Math.Round(az * k);
            int ground = c.GroundAt(fx, fz);
            // 顺着坡面往下淌，表面一格岩浆，下面一格托底
            w.Add(fx, ground, fz, McChunkBody.Blocks.Lava);
            w.Add(fx, ground - 1, fz, McChunkBody.Blocks.Magma);
            if (k % 3 == 0)
            {
                w.Add(fx + 1, ground, fz, McChunkBody.Blocks.Lava);
            }
        }
    }

    private static int PickBlock(int dx, int dz, int y, int ground, int top, double noise, bool insideCrater)
    {
        // 山脚一圈黑石，往上玄武岩，靠近口部用平滑玄武岩，零星嵌岩浆块发光
        if (y <= ground + 1)
        {
            return McChunkBody.Blocks.Blackstone;
        }
        if (insideCrater || y >= top - 1)
        {
            return McChunkBody.Blocks.SmoothBasalt;
        }
        if (noise > 0.93 && y > ground + 3)
        {
            return McChunkBody.Blocks.Magma;
        }
        return McChunkBody.Blocks.Basalt;
    }

    /// <summary>确定性 0..1 噪声：同坐标同种子永远同值，跨区块拼得上</summary>
    private static double Hash01(int x, int z, uint seed)
    {
        uint h = (uint)(x * 374761393 + z * 668265263) ^ (seed * 2246822519u);
        h = (h ^ (h >> 13)) * 1274126177u;
        h ^= h >> 16;
        return (h & 0xFFFFFF) / 16777216.0;
    }
}
