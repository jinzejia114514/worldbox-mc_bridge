using System;

/// <summary>
/// 橡树。骨架逐行照搬原版：
///   普通橡树 = StraightTrunkPlacer(4,2,0) + BlobFoliagePlacer(2,0,3)
///   大橡树   = FancyTrunkPlacer(3,11,0) + FancyFoliagePlacer(2,4,4)
/// 树干始终 1 格粗；大橡树的区别在于更高、上方按随机方位角伸枝、多个冠心。
/// </summary>
internal sealed class OakPropBuilder : IPropBuilder
{
    private struct Lcg
    {
        private uint _s;
        public Lcg(uint seed) { _s = seed == 0u ? 1u : seed; }
        public uint NextU() { _s = _s * 1664525u + 1013904223u; return _s; }
        public float NextFloat() { return (NextU() >> 8) / 16777216f; }
        public int NextInt(int bound) { return bound <= 0 ? 0 : (int)(NextU() % (uint)bound); }
    }

    public void Build(PropWriter w, PropContext c)
    {
        int scale = Math.Max(2, c.Scale);
        uint seed = c.Seed;

        // 树干在格子内随机挑一格（1 格宽）
        int ox = (int)(seed % (uint)scale);
        int oz = (int)((seed / (uint)scale) % (uint)scale);
        int trunkX = c.TileX * scale + ox;
        int trunkZ = c.TileZ * scale + oz;

        bool fancy = ((seed >> 19) & 3) == 0;      // 约 1/4 是大橡树

        // 按**树干那一列**取地表，不是格子中心：斜坡上两者能差好几格，
        // 用中心值就会浮空（或埋进土里）。
        int groundY = c.GroundAt(trunkX, trunkZ);

        if (fancy)
        {
            BuildFancy(w, c, trunkX, trunkZ, groundY);
        }
        else
        {
            BuildNormal(w, c, trunkX, trunkZ, groundY);
        }
    }

    // ---------------- 普通橡树 ----------------

    private static void BuildNormal(PropWriter w, PropContext c, int trunkX, int trunkZ, int groundY)
    {
        var rnd = new Lcg(c.Seed);
        int freeHeight = 4 + rnd.NextInt(3);          // StraightTrunkPlacer(4,2,0)
        int topY = groundY + freeHeight;

        for (int y = groundY + 1; y <= topY; y++)
        {
            w.Add(trunkX, y, trunkZ, c.LogBlock);
        }

        // 原版 FoliageAttachment 在**树顶上一格**：
        //   StraightTrunkPlacer.placeTrunk 返回 new FoliageAttachment(pos.above(height), ...)
        // 树叶行从这一格往下排，所以最顶上一格原木会被树冠盖住。
        // 之前按 topY 对齐，顶上那格原木就露在外面。
        int crownY = topY + 1;

        // BlobFoliagePlacer(radius 2, offset 0, height 3)
        const int radius = 2;
        const int offset = 0;
        const int foliageHeight = 3;
        for (int i = offset; i >= offset - foliageHeight; i--)
        {
            int r = Math.Max(radius + 0 - 1 - i / 2, 0);
            for (int dx = -r; dx <= r; dx++)
            {
                for (int dz = -r; dz <= r; dz++)
                {
                    int adx = Math.Abs(dx);
                    int adz = Math.Abs(dz);
                    if (adx == r && adz == r)
                    {
                        // shouldSkipLocation: 随机裁角，底行必裁
                        if (rnd.NextInt(2) == 0 || i == 0) continue;
                    }
                    w.AddIfAir(trunkX + dx, crownY + i, trunkZ + dz, c.LeafBlock);
                }
            }
        }
    }

    // ---------------- 大橡树 ----------------

    private static float TreeShape(int height, int y)
    {
        if ((float)y < (float)height * 0.3f) return -1f;
        float f = (float)height / 2f;
        float f1 = f - (float)y;
        float f2 = (float)Math.Sqrt(f * f - f1 * f1);
        if (f1 == 0f) f2 = f;
        else if (Math.Abs(f1) >= f) return 0f;
        return f2 * 0.5f;
    }

    private static bool LimbHits(int ax, int ay, int az, int bx, int by, int bz, int wx, int wy, int wz)
    {
        int dx = bx - ax, dy = by - ay, dz = bz - az;
        int steps = Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz)));
        if (steps == 0) return wx == ax && wy == ay && wz == az;
        float fx = (float)dx / steps, fy = (float)dy / steps, fz = (float)dz / steps;
        for (int i = 0; i <= steps; i++)
        {
            int px = ax + (int)Math.Floor(0.5f + i * fx);
            int py = ay + (int)Math.Floor(0.5f + i * fy);
            int pz = az + (int)Math.Floor(0.5f + i * fz);
            if (px == wx && py == wy && pz == wz) return true;
        }
        return false;
    }

    private static void BuildFancy(PropWriter w, PropContext c, int trunkX, int trunkZ, int groundY)
    {
        var rnd = new Lcg(c.Seed);
        int freeH = 3 + rnd.NextInt(12);              // FancyTrunkPlacer(3,11,0)
        int j = freeH + 2;
        int trunkLen = (int)Math.Floor(j * 0.618);
        int posY = groundY;
        int topY = posY + trunkLen;

        var att = new System.Collections.Generic.List<int[]>();
        int j1 = j - 5;
        att.Add(new int[] { trunkX, posY + j1, trunkZ, topY });

        for (; j1 >= 0; j1--)
        {
            float f = TreeShape(j, j1);
            if (f < 0f) continue;
            double d2 = f * (rnd.NextFloat() + 0.328);
            double d3 = rnd.NextFloat() * 2.0 * Math.PI;
            int bpx = trunkX + (int)Math.Floor(d2 * Math.Sin(d3) + 0.5);
            int bpy = posY + j1 - 1;
            int bpz = trunkZ + (int)Math.Floor(d2 * Math.Cos(d3) + 0.5);
            int l1 = trunkX - bpx;
            int i2 = trunkZ - bpz;
            double d6 = bpy - Math.Sqrt(l1 * l1 + i2 * i2) * 0.381;
            int branchBase = d6 > topY ? topY : (int)d6;
            att.Add(new int[] { bpx, bpy, bpz, branchBase });
        }

        // 主干
        for (int y = posY + 1; y <= topY; y++)
        {
            w.Add(trunkX, y, trunkZ, c.LogBlock);
        }

        // 枝干（makeBranches）：只保留 trimBranches 通过的冠心
        for (int a = 0; a < att.Count; a++)
        {
            int[] p = att[a];
            int bb = p[3];
            if ((double)(bb - posY) < (double)j * 0.2) continue;
            int minX = Math.Min(trunkX, p[0]) - 1, maxX = Math.Max(trunkX, p[0]) + 1;
            int minZ = Math.Min(trunkZ, p[2]) - 1, maxZ = Math.Max(trunkZ, p[2]) + 1;
            for (int y = bb; y <= p[1] + 1; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        if (LimbHits(trunkX, bb, trunkZ, p[0], p[1], p[2], x, y, z))
                        {
                            w.Add(x, y, z, c.LogBlock);
                        }
                    }
                }
            }
        }

        // 叶子：FancyFoliagePlacer(radius 2, offset 4, height 4)
        const int radius = 2;
        const int offset = 4;
        const int foliageHeight = 4;
        for (int a = 0; a < att.Count; a++)
        {
            int[] p = att[a];
            if ((double)(p[3] - posY) < (double)j * 0.2) continue;
            for (int i = offset; i >= offset - foliageHeight; i--)
            {
                int r = radius + ((i != offset && i != offset - foliageHeight) ? 1 : 0);
                for (int dx = -r; dx <= r; dx++)
                {
                    for (int dz = -r; dz <= r; dz++)
                    {
                        double sq = (Math.Abs(dx) + 0.5) * (Math.Abs(dx) + 0.5)
                                  + (Math.Abs(dz) + 0.5) * (Math.Abs(dz) + 0.5);
                        if (sq > (double)(r * r)) continue;      // shouldSkipLocation
                        w.AddIfAir(p[0] + dx, p[1] + i, p[2] + dz, c.LeafBlock);
                    }
                }
            }
        }
    }
}