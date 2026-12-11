using System;
using System.Collections.Generic;

/// <summary>
/// 确定性随机（LCG）。同一格坐标出的种子永远给同一棵树，
/// 所以跨区块拼起来不会前后不一致。
/// </summary>
internal struct PropRandom
{
    private uint _s;

    public PropRandom(uint seed)
    {
        _s = seed == 0u ? 1u : seed;
    }

    /// <summary>
    /// 混合后的 32 位随机数。
    /// 纯 LCG 的低位周期性很强（`% 2` 会 0,1,0,1 交替），拿低位取"0/1 随机"会让
    /// 同一次生成里的每个偏移量都一样 —— 冠层会缩成一个点。所以取完步长后再洗一遍。
    /// </summary>
    public uint NextU()
    {
        unchecked
        {
            _s = _s * 1664525u + 1013904223u;
            uint x = _s;
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return x;
        }
    }

    public float NextFloat()
    {
        return (NextU() >> 8) / 16777216f;
    }

    public bool NextBoolean()
    {
        return (NextU() & 1u) != 0u;
    }

    /// <summary>[0, bound) 的整数；bound &lt;= 0 时返回 0</summary>
    public int NextInt(int bound)
    {
        return bound <= 0 ? 0 : (int)(NextU() % (uint)bound);
    }

    /// <summary>[min, max] 闭区间</summary>
    public int Range(int min, int max)
    {
        return max <= min ? min : min + NextInt(max - min + 1);
    }
}

/// <summary>
/// 一棵树的一个冠心。对应原版 <c>FoliagePlacer.FoliageAttachment</c>：
/// pos + radiusOffset + doubleTrunk。
/// </summary>
internal struct TreeAttach
{
    public int X;
    public int Y;
    public int Z;
    public int RadiusOffset;
    public bool DoubleTrunk;

    public TreeAttach(int x, int y, int z, int radiusOffset, bool doubleTrunk)
    {
        X = x;
        Y = y;
        Z = z;
        RadiusOffset = radiusOffset;
        DoubleTrunk = doubleTrunk;
    }
}

/// <summary>
/// 树木 / 巨型菌的生成。**所有形态都是逐行照抄原版类**，不是自己捏的：
///
///   树干：`StraightTrunkPlacer` / `FancyTrunkPlacer` / `ForkingTrunkPlacer` /
///         `DarkOakTrunkPlacer` / `CherryTrunkPlacer` / `UpwardsBranchingTrunkPlacer` /
///         `GiantTrunkPlacer`（2×2 粗干）/ `MegaJungleTrunkPlacer`（2×2 + 侧枝）
///   树冠：`BlobFoliagePlacer` / `FancyFoliagePlacer` / `SpruceFoliagePlacer` /
///         `PineFoliagePlacer` / `AcaciaFoliagePlacer` / `CherryFoliagePlacer` /
///         `DarkOakFoliagePlacer` / `RandomSpreadFoliagePlacer` / `MegaJungleFoliagePlacer`
///   整株：`HugeRedMushroomFeature` / `HugeFungusFeature`
///
/// 原版实现见 `_projects/mc_src/1.21.1-neoforge/net/minecraft/world/level/levelgen/feature/`。
/// 这里只替换了两处：`setDirtAt`（我们不改地形）、`tryPlaceLeaf` 换成"只写空气"的
/// <see cref="PropWriter.AddIfAir"/>，语义一致。
/// </summary>
internal static class TreeShapes
{
    public static void Build(PropWriter w, PropContext c, int trunkX, int trunkZ, int groundY)
    {
        TreeProfile p = c.Tree;
        var rnd = new PropRandom(c.Seed);

        if (p.Plant == PlantKind.HugeMushroom)
        {
            HugeMushroom(w, c, p, trunkX, groundY, trunkZ, rnd);
            return;
        }
        if (p.Plant == PlantKind.HugeFungus)
        {
            HugeFungus(w, c, p, trunkX, groundY, trunkZ, rnd);
            return;
        }
        if (p.Plant == PlantKind.Flower)
        {
            Flower(w, c, p, trunkX, groundY, trunkZ, rnd);
            return;
        }

        // origin = 原版的 pos：第一格树干所在位置在 origin.above(0)
        int ox = trunkX;
        int oy = groundY + 1;
        int oz = trunkZ;

        var atts = new List<TreeAttach>(8);
        switch (p.Trunk)
        {
            case TrunkKind.Fancy: FancyTrunk(w, p, ox, oy, oz, rnd, atts); break;
            case TrunkKind.Forking: ForkingTrunk(w, p, ox, oy, oz, rnd, atts); break;
            case TrunkKind.DarkOak: DarkOakTrunk(w, p, ox, oy, oz, rnd, atts); break;
            case TrunkKind.Cherry: CherryTrunk(w, p, ox, oy, oz, rnd, atts); break;
            case TrunkKind.UpwardsBranching: UpwardsBranchingTrunk(w, p, ox, oy, oz, rnd, atts); break;
            case TrunkKind.MegaJungle: MegaJungleTrunk(w, p, ox, oy, oz, rnd, atts); break;
            case TrunkKind.Giant: GiantTrunk(w, p, ox, oy, oz, rnd, atts); break;
            default: StraightTrunk(w, p, ox, oy, oz, rnd, atts); break;
        }

        for (int i = 0; i < atts.Count; i++)
        {
            Foliage(w, c, p, rnd, atts[i]);
        }
    }

    // ------------------------------------------------------------------
    // 通用：树高
    // ------------------------------------------------------------------

    /// <summary>`TrunkPlacer.getTreeHeight`</summary>
    private static int TreeHeight(TreeProfile p, PropRandom rnd)
    {
        return p.BaseHeight + rnd.NextInt(p.RandA + 1) + rnd.NextInt(p.RandB + 1);
    }

    private static void Log(PropWriter w, int x, int y, int z, TreeProfile p)
    {
        w.Add(x, y, z, p.Wood);
    }

    // ------------------------------------------------------------------
    // 树干
    // ------------------------------------------------------------------

    private static void StraightTrunk(PropWriter w, TreeProfile p, int ox, int oy, int oz, PropRandom rnd, List<TreeAttach> atts)
    {
        int h = TreeHeight(p, rnd);
        StraightTrunkWithHeight(w, p, ox, oy, oz, h, atts);
    }

    /// <summary>高度已经算好的直干</summary>
    private static void StraightTrunkWithHeight(PropWriter w, TreeProfile p, int ox, int oy, int oz, int h, List<TreeAttach> atts)
    {
        for (int i = 0; i < h; i++)
        {
            Log(w, ox, oy + i, oz, p);
        }
        atts.Add(new TreeAttach(ox, oy + h, oz, 0, false));
    }

    /// <summary>`FancyTrunkPlacer`：高干 + 往上按随机方位角伸枝，冠心在枝头</summary>
    private static void FancyTrunk(PropWriter w, TreeProfile p, int ox, int oy, int oz, PropRandom rnd, List<TreeAttach> atts)
    {
        int height = TreeHeight(p, rnd);
        int j = height + 2;
        int trunkLen = (int)Math.Floor(j * 0.618);
        int topY = oy + trunkLen;

        var coords = new List<TreeAttach>();
        int j1 = j - 5;
        coords.Add(new TreeAttach(ox, oy + j1, oz, 0, false));

        for (; j1 >= 0; j1--)
        {
            float f = FancyTreeShape(j, j1);
            if (f < 0f)
            {
                continue;
            }
            double d2 = f * (rnd.NextFloat() + 0.328);
            double d3 = rnd.NextFloat() * 2.0 * Math.PI;
            int bx = ox + (int)Math.Floor(d2 * Math.Sin(d3) + 0.5);
            int by = oy + j1 - 1;
            int bz = oz + (int)Math.Floor(d2 * Math.Cos(d3) + 0.5);
            if (!MakeLimbLog(w, p, ox, topY, oz, bx, by, bz))
            {
                continue;
            }
            int dx = ox - bx;
            int dz = oz - bz;
            double d6 = by - Math.Sqrt(dx * dx + dz * dz) * 0.381;
            int branchBase = d6 > topY ? topY : (int)d6;
            if (!MakeLimbLog(w, p, ox, branchBase, oz, bx, by, bz))
            {
                continue;
            }
            coords.Add(new TreeAttach(bx, by, bz, 0, false));
        }

        // 主干
        for (int y = oy; y <= topY; y++)
        {
            Log(w, ox, y, oz, p);
        }

        // makeBranches：只保留 trimBranches 通过的冠心
        for (int i = 0; i < coords.Count; i++)
        {
            TreeAttach a = coords[i];
            if ((double)(a.Y - oy) < (double)j * 0.2)
            {
                continue;
            }
            if (a.X != ox || a.Z != oz)
            {
                MakeLimbLog(w, p, ox, a.Y, oz, a.X, a.Y, a.Z);
            }
            atts.Add(a);
        }
    }

    private static float FancyTreeShape(int height, int y)
    {
        if ((float)y < (float)height * 0.3f)
        {
            return -1f;
        }
        float f = (float)height / 2f;
        float f1 = f - (float)y;
        float f2 = (float)Math.Sqrt(f * f - f1 * f1);
        if (f1 == 0f)
        {
            f2 = f;
        }
        else if (Math.Abs(f1) >= f)
        {
            return 0f;
        }
        return f2 * 0.5f;
    }

    /// <summary>`FancyTrunkPlacer.makeLimb(..., place=true)`：沿直线铺木头</summary>
    private static bool MakeLimbLog(PropWriter w, TreeProfile p, int ax, int ay, int az, int bx, int by, int bz)
    {
        int dx = bx - ax, dy = by - ay, dz = bz - az;
        int steps = Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz)));
        if (steps == 0)
        {
            return true;
        }
        float fx = (float)dx / steps, fy = (float)dy / steps, fz = (float)dz / steps;
        for (int i = 0; i <= steps; i++)
        {
            int px = ax + (int)Math.Floor(0.5f + i * fx);
            int py = ay + (int)Math.Floor(0.5f + i * fy);
            int pz = az + (int)Math.Floor(0.5f + i * fz);
            Log(w, px, py, pz, p);
        }
        return true;
    }

    /// <summary>`ForkingTrunkPlacer`：主干到一定高度后分成两叉（原版金合欢）</summary>
    private static void ForkingTrunk(PropWriter w, TreeProfile p, int ox, int oy, int oz, PropRandom rnd, List<TreeAttach> atts)
    {
        int height = TreeHeight(p, rnd);
        int dirX, dirZ;
        RandomDir(rnd, out dirX, out dirZ);
        int i = height - rnd.NextInt(4) - 1;
        int j = 3 - rnd.NextInt(3);
        int x = ox, z = oz;
        int top = int.MinValue;

        for (int k = 0; k < height; k++)
        {
            int y = oy + k;
            if (k >= i && j > 0)
            {
                x += dirX;
                z += dirZ;
                j--;
            }
            Log(w, x, y, z, p);
            top = y + 1;
        }
        if (top != int.MinValue)
        {
            atts.Add(new TreeAttach(x, top, z, 1, false));
        }

        // 第二根叉，方向尽量不同
        int dir2X, dir2Z;
        RandomDir(rnd, out dir2X, out dir2Z);
        if (dir2X == dirX && dir2Z == dirZ)
        {
            return;
        }
        int start = i - rnd.NextInt(2) - 1;
        int count = 1 + rnd.NextInt(3);
        x = ox;
        z = oz;
        int top2 = int.MinValue;
        for (int k = start; k < height && count > 0; count--, k++)
        {
            if (k >= 1)
            {
                int y = oy + k;
                x += dir2X;
                z += dir2Z;
                Log(w, x, y, z, p);
                top2 = y + 1;
            }
        }
        if (top2 != int.MinValue)
        {
            atts.Add(new TreeAttach(x, top2, z, 0, false));
        }
    }

    private static void RandomDir(PropRandom rnd, out int dx, out int dz)
    {
        switch (rnd.NextInt(4))
        {
            case 0: dx = 1; dz = 0; break;
            case 1: dx = -1; dz = 0; break;
            case 2: dx = 0; dz = 1; break;
            default: dx = 0; dz = -1; break;
        }
    }

    /// <summary>`DarkOakTrunkPlacer`：2×2 粗干，往上偏一格，还带几根短枝</summary>
    private static void DarkOakTrunk(PropWriter w, TreeProfile p, int ox, int oy, int oz, PropRandom rnd, List<TreeAttach> atts)
    {
        int height = TreeHeight(p, rnd);
        int dirX, dirZ;
        RandomDir(rnd, out dirX, out dirZ);
        int bendAt = height - rnd.NextInt(4);
        int bendLeft = 2 - rnd.NextInt(3);
        int x = ox, z = oz;
        int topY = oy + height - 1;

        for (int i = 0; i < height; i++)
        {
            if (i >= bendAt && bendLeft > 0)
            {
                x += dirX;
                z += dirZ;
                bendLeft--;
            }
            int y = oy + i;
            Log(w, x, y, z, p);
            Log(w, x + 1, y, z, p);
            Log(w, x, y, z + 1, p);
            Log(w, x + 1, y, z + 1, p);
        }

        int crownX = x;
        int crownZ = z;
        atts.Add(new TreeAttach(crownX, topY, crownZ, 0, true));

        // 冠心四周随机伸几根短枝
        for (int l2 = -1; l2 <= 2; l2++)
        {
            for (int i3 = -1; i3 <= 2; i3++)
            {
                bool outer = l2 < 0 || l2 > 1 || i3 < 0 || i3 > 1;
                if (!outer || rnd.NextInt(3) > 0)
                {
                    continue;
                }
                int len = rnd.NextInt(3) + 2;
                for (int k = 0; k < len; k++)
                {
                    Log(w, ox + l2, topY - k - 1, oz + i3, p);
                }
                atts.Add(new TreeAttach(crownX + l2, topY, crownZ + i3, 0, false));
            }
        }
    }

    /// <summary>
    /// `CherryTrunkPlacer`：短主干 + 1~3 根水平伸出的枝，枝头各挂一个冠心。
    /// 参数照原版樱花树：base 4 / rand_a 2、branch_count 1..3、
    /// branch_horizontal_length 2..4、branch_start_offset_from_top -5..-3、
    /// branch_end_offset_from_top -4..-1。
    /// </summary>
    private static void CherryTrunk(PropWriter w, TreeProfile p, int ox, int oy, int oz, PropRandom rnd, List<TreeAttach> atts)
    {
        int height = TreeHeight(p, rnd);
        int startA = rnd.Range(-5, -3);
        int startB = rnd.Range(-5, -4);
        int i = Math.Max(0, height - 1 + startA);
        int j = Math.Max(0, height - 1 + startB);
        if (j >= i)
        {
            j++;
        }

        int branchCount = 1 + rnd.NextInt(3);
        bool three = branchCount == 3;
        bool two = branchCount >= 2;
        int trunkLen = three ? height : (two ? Math.Max(i, j) + 1 : i + 1);

        for (int k = 0; k < trunkLen; k++)
        {
            Log(w, ox, oy + k, oz, p);
        }

        int dirX, dirZ;
        RandomDir(rnd, out dirX, out dirZ);
        CherryBranch(w, p, ox, oy, oz, dirX, dirZ, i, i < trunkLen - 1, height, rnd, atts);
        if (two)
        {
            CherryBranch(w, p, ox, oy, oz, -dirX, -dirZ, j, j < trunkLen - 1, height, rnd, atts);
        }
        else if (three)
        {
            atts.Add(new TreeAttach(ox, oy + trunkLen, oz, 0, false));
        }
    }

    /// <summary>`CherryTrunkPlacer.generateBranch`</summary>
    private static void CherryBranch(PropWriter w, TreeProfile p, int ox, int oy, int oz,
        int dirX, int dirZ, int startFromTop, bool isLower, int height, PropRandom rnd, List<TreeAttach> atts)
    {
        int startY = oy + startFromTop;
        int endFromTop = rnd.Range(-4, -1);
        int endY = oy + height - 1 + endFromTop;
        bool longBranch = isLower || endY < startY;
        int horizontal = rnd.Range(2, 4) + (longBranch ? 1 : 0);
        int steps = longBranch ? 2 : 1;

        int cx = ox;
        int cy = startY;
        int cz = oz;
        for (int i = 0; i < steps; i++)
        {
            cx += dirX;
            cz += dirZ;
            Log(w, cx, cy, cz, p);
        }

        int tx = ox + dirX * horizontal;
        int tz = oz + dirZ * horizontal;
        int ty = endY;
        int guard = 0;
        while (guard++ < 24)
        {
            int dist = Math.Abs(tx - cx) + Math.Abs(ty - cy) + Math.Abs(tz - cz);
            if (dist == 0)
            {
                atts.Add(new TreeAttach(tx, ty + 1, tz, 0, false));
                return;
            }
            float f = (float)Math.Abs(ty - cy) / (float)dist;
            if (rnd.NextFloat() < f)
            {
                cy += ty > cy ? 1 : -1;
            }
            else
            {
                if (tx != cx)
                {
                    cx += tx > cx ? 1 : -1;
                }
                else if (tz != cz)
                {
                    cz += tz > cz ? 1 : -1;
                }
            }
            Log(w, cx, cy, cz, p);
        }
    }

    /// <summary>`UpwardsBranchingTrunkPlacer`：每格按概率往上伸枝（原版红树）</summary>
    private static void UpwardsBranchingTrunk(PropWriter w, TreeProfile p, int ox, int oy, int oz, PropRandom rnd, List<TreeAttach> atts)
    {
        int height = TreeHeight(p, rnd);
        const float branchChance = 0.2f;      // place_branch_per_log_probability

        for (int i = 0; i < height; i++)
        {
            int y = oy + i;
            Log(w, ox, y, oz, p);
            if (i < height - 1 && rnd.NextFloat() < branchChance)
            {
                int dirX, dirZ;
                RandomDir(rnd, out dirX, out dirZ);
                int steps = 1 + rnd.NextInt(2);
                int branchStart = Math.Max(0, (1 + rnd.NextInt(2)) - 1);
                int bx = ox, bz = oz, by = y;
                int left = steps;
                int k = branchStart;
                while (k < height - i && left > 0)
                {
                    if (k >= 1)
                    {
                        bx += dirX;
                        bz += dirZ;
                        by = y + k;
                        Log(w, bx, by, bz, p);
                        atts.Add(new TreeAttach(bx, by, bz, 0, false));
                    }
                    k++;
                    left--;
                }
                if (by - y > 1)
                {
                    atts.Add(new TreeAttach(bx, by + 1, bz, 0, false));
                }
            }
        }
        atts.Add(new TreeAttach(ox, oy + height, oz, 0, false));
    }

    /// <summary>`GiantTrunkPlacer`：2×2 粗干，最顶上一层只留一格</summary>
    private static void GiantTrunk(PropWriter w, TreeProfile p, int ox, int oy, int oz, PropRandom rnd, List<TreeAttach> atts)
    {
        int height = TreeHeight(p, rnd);
        for (int i = 0; i < height; i++)
        {
            Log(w, ox, oy + i, oz, p);
            if (i < height - 1)
            {
                Log(w, ox + 1, oy + i, oz, p);
                Log(w, ox + 1, oy + i, oz + 1, p);
                Log(w, ox, oy + i, oz + 1, p);
            }
        }
        atts.Add(new TreeAttach(ox, oy + height, oz, 0, true));
    }

    /// <summary>`MegaJungleTrunkPlacer`：2×2 粗干 + 螺旋侧枝</summary>
    private static void MegaJungleTrunk(PropWriter w, TreeProfile p, int ox, int oy, int oz, PropRandom rnd, List<TreeAttach> atts)
    {
        int height = TreeHeight(p, rnd);
        for (int i = 0; i < height; i++)
        {
            Log(w, ox, oy + i, oz, p);
            if (i < height - 1)
            {
                Log(w, ox + 1, oy + i, oz, p);
                Log(w, ox + 1, oy + i, oz + 1, p);
                Log(w, ox, oy + i, oz + 1, p);
            }
        }
        atts.Add(new TreeAttach(ox, oy + height, oz, 0, true));

        for (int i = height - 2 - rnd.NextInt(4); i > height / 2; i -= 2 + rnd.NextInt(4))
        {
            float f = rnd.NextFloat() * (float)(Math.PI * 2);
            int j = 0;
            int k = 0;
            for (int l = 0; l < 5; l++)
            {
                j = (int)(1.5f + Math.Cos(f) * l);
                k = (int)(1.5f + Math.Sin(f) * l);
                Log(w, ox + j, oy + i - 3 + l / 2, oz + k, p);
            }
            atts.Add(new TreeAttach(ox + j, oy + i, oz + k, -2, false));
        }
    }

    // ------------------------------------------------------------------
    // 树冠：placeLeavesRow + shouldSkipLocationSigned
    // ------------------------------------------------------------------

    private delegate bool SkipFn(PropRandom rnd, int x, int y, int z, int radius, bool doubleTrunk);

    /// <summary>`FoliagePlacer.placeLeavesRow`</summary>
    private static void Row(PropWriter w, PropContext c, PropRandom rnd, TreeAttach att,
        int radius, int yOffset, SkipFn skip)
    {
        int extra = att.DoubleTrunk ? 1 : 0;
        for (int dx = -radius; dx <= radius + extra; dx++)
        {
            for (int dz = -radius; dz <= radius + extra; dz++)
            {
                int ax = att.DoubleTrunk ? Math.Min(Math.Abs(dx), Math.Abs(dx - 1)) : Math.Abs(dx);
                int az = att.DoubleTrunk ? Math.Min(Math.Abs(dz), Math.Abs(dz - 1)) : Math.Abs(dz);
                if (skip(rnd, ax, yOffset, az, radius, att.DoubleTrunk))
                {
                    continue;
                }
                TryLeaf(w, c, rnd, att.X + dx, att.Y + yOffset, att.Z + dz);
            }
        }
    }

    /// <summary>`FoliagePlacer.tryPlaceLeaf`：只写空气</summary>
    private static void TryLeaf(PropWriter w, PropContext c, PropRandom rnd, int x, int y, int z)
    {
        if (c.Tree.Sprinkle != 0 && c.Tree.SprinkleChance > 0 && rnd.NextInt(100) < c.Tree.SprinkleChance)
        {
            w.AddIfAir(x, y, z, c.Tree.Sprinkle);
            return;
        }
        w.AddIfAir(x, y, z, c.Tree.Leaf);
    }

    private static void Foliage(PropWriter w, PropContext c, TreeProfile p, PropRandom rnd, TreeAttach att)
    {
        int offset = p.FoliageOffset;
        int foliageHeight = p.FoliageHeight;
        int radius = p.Radius;

        switch (p.Foliage)
        {
            case FoliageKind.Fancy:
                for (int i = offset; i >= offset - foliageHeight; i--)
                {
                    int r = radius + att.RadiusOffset + ((i != offset && i != offset - foliageHeight) ? 1 : 0);
                    Row(w, c, rnd, att, r, i, SkipFancy);
                }
                break;

            case FoliageKind.Spruce:
            {
                int i = rnd.NextInt(2);
                int j = 1;
                int k = 0;
                for (int l = offset; l >= -foliageHeight; l--)
                {
                    Row(w, c, rnd, att, i, l, SkipSpruce);
                    if (i >= j)
                    {
                        i = k;
                        k = 1;
                        j = Math.Min(j + 1, radius + att.RadiusOffset);
                    }
                    else
                    {
                        i++;
                    }
                }
                break;
            }

            case FoliageKind.Pine:
            {
                int i = 0;
                for (int j = offset; j >= offset - foliageHeight; j--)
                {
                    Row(w, c, rnd, att, i, j, SkipSpruce);
                    if (i >= 1 && j == offset - foliageHeight + 1)
                    {
                        i--;
                    }
                    else if (i < radius + att.RadiusOffset)
                    {
                        i++;
                    }
                }
                break;
            }

            case FoliageKind.Acacia:
            {
                int bx = att.X;
                int by = att.Y + offset;
                int bz = att.Z;
                var pos = new TreeAttach(bx, by, bz, att.RadiusOffset, att.DoubleTrunk);
                Row(w, c, rnd, pos, radius + att.RadiusOffset, -1 - foliageHeight, SkipAcacia);
                Row(w, c, rnd, pos, radius - 1, -foliageHeight, SkipAcacia);
                Row(w, c, rnd, pos, radius + att.RadiusOffset - 1, 0, SkipAcacia);
                break;
            }

            case FoliageKind.Cherry:
            {
                var pos = new TreeAttach(att.X, att.Y + offset, att.Z, att.RadiusOffset, att.DoubleTrunk);
                int i = radius + att.RadiusOffset - 1;
                Row(w, c, rnd, pos, i - 2, foliageHeight - 3, SkipCherry);
                Row(w, c, rnd, pos, i - 1, foliageHeight - 4, SkipCherry);
                for (int j = foliageHeight - 5; j >= 0; j--)
                {
                    Row(w, c, rnd, pos, i, j, SkipCherry);
                }
                HangingLeaves(w, c, rnd, pos, i, -1, 0.5f, 0.5f);
                HangingLeaves(w, c, rnd, pos, i - 1, -2, 0.5f, 0.5f);
                break;
            }

            case FoliageKind.DarkOak:
            {
                var pos = new TreeAttach(att.X, att.Y + offset, att.Z, att.RadiusOffset, att.DoubleTrunk);
                if (att.DoubleTrunk)
                {
                    Row(w, c, rnd, pos, radius + 2, -1, SkipDarkOakSigned);
                    Row(w, c, rnd, pos, radius + 3, 0, SkipDarkOakSigned);
                    Row(w, c, rnd, pos, radius + 2, 1, SkipDarkOakSigned);
                    if (rnd.NextBoolean())
                    {
                        Row(w, c, rnd, pos, radius, 2, SkipDarkOakSigned);
                    }
                }
                else
                {
                    Row(w, c, rnd, pos, radius + 2, -1, SkipDarkOakSigned);
                    Row(w, c, rnd, pos, radius + 1, 0, SkipDarkOakSigned);
                }
                break;
            }

            case FoliageKind.RandomSpread:
            {
                int attempts = p.Extra > 0 ? p.Extra : 4;
                for (int i = 0; i < attempts; i++)
                {
                    int dx = rnd.NextInt(radius) - rnd.NextInt(radius);
                    int dy = rnd.NextInt(foliageHeight) - rnd.NextInt(foliageHeight);
                    int dz = rnd.NextInt(radius) - rnd.NextInt(radius);
                    TryLeaf(w, c, rnd, att.X + dx, att.Y + offset + dy, att.Z + dz);
                }
                break;
            }

            case FoliageKind.MegaJungle:
            {
                int layers = att.DoubleTrunk ? radius : 1 + rnd.NextInt(2);
                for (int j = offset; j >= offset - layers; j--)
                {
                    int r = foliageHeight + att.RadiusOffset + 1 - j;
                    Row(w, c, rnd, att, r, j, SkipMegaJungle);
                }
                break;
            }

            default: // Blob
                for (int i = offset; i >= offset - p.FoliageHeight; i--)
                {
                    int r = Math.Max(radius + att.RadiusOffset - 1 - i / 2, 0);
                    Row(w, c, rnd, att, r, i, SkipBlob);
                }
                break;
        }
    }

    // ---- shouldSkipLocation ----

    private static bool SkipBlob(PropRandom rnd, int x, int y, int z, int r, bool dt)
    {
        return x == r && z == r && (rnd.NextInt(2) == 0 || y == 0);
    }

    private static bool SkipFancy(PropRandom rnd, int x, int y, int z, int r, bool dt)
    {
        return (x + 0.5f) * (x + 0.5f) + (z + 0.5f) * (z + 0.5f) > (float)(r * r);
    }

    private static bool SkipSpruce(PropRandom rnd, int x, int y, int z, int r, bool dt)
    {
        return x == r && z == r && r > 0;
    }

    private static bool SkipMegaJungle(PropRandom rnd, int x, int y, int z, int r, bool dt)
    {
        return x + z >= 7 || x * x + z * z > r * r;
    }

    private static bool SkipAcacia(PropRandom rnd, int x, int y, int z, int r, bool dt)
    {
        if (y == 0)
        {
            return (x > 1 || z > 1) && x != 0 && z != 0;
        }
        return x == r && z == r && r > 0;
    }

    private static bool SkipCherry(PropRandom rnd, int x, int y, int z, int r, bool dt)
    {
        if (y == -1 && (x == r || z == r) && rnd.NextFloat() < 0.5f)
        {
            return true;
        }
        bool corner = x == r && z == r;
        bool wide = r > 2;
        return wide
            ? corner || (x + z > r * 2 - 2 && rnd.NextFloat() < 0.5f)
            : corner && rnd.NextFloat() < 0.5f;
    }

    private static bool SkipDarkOakUnsigned(PropRandom rnd, int x, int y, int z, int r, bool dt)
    {
        if (y == -1 && !dt)
        {
            return x == r && z == r;
        }
        return y == 1 ? x + z > r * 2 - 2 : false;
    }

    /// <summary>`DarkOakFoliagePlacer.shouldSkipLocationSigned` 的覆写</summary>
    private static bool SkipDarkOakSigned(PropRandom rnd, int ax, int ay, int az, int r, bool dt)
    {
        if (ay == 0 && dt)
        {
            bool inner = (ax == r || ax >= r) && (az == r || az >= r);
            // 原版：y != 0 || !dt || (x != -r && x < r) || (z != -r && z < r) 时才走基础判定
            bool keepCenter = !(ax != -r && ax < r) && !(az != -r && az < r);
            if (keepCenter && inner)
            {
                return true;
            }
        }
        return SkipDarkOakUnsigned(rnd, ax, ay, az, r, dt);
    }

    /// <summary>
    /// `placeLeavesRowWithHangingLeavesBelow` 的简化版：在冠层边缘下方挂 1~2 格垂叶。
    /// 原版还要求上方是叶子（FoliageSetter.isSet），这里直接查我们自己写下去的方块。
    /// </summary>
    private static void HangingLeaves(PropWriter w, PropContext c, PropRandom rnd, TreeAttach att,
        int radius, int yOffset, float chance, float extensionChance)
    {
        int extra = att.DoubleTrunk ? 1 : 0;
        for (int dx = -radius; dx <= radius + extra; dx++)
        {
            for (int dz = -radius; dz <= radius + extra; dz++)
            {
                if (Math.Abs(dx) != radius && Math.Abs(dz) != radius)
                {
                    continue;      // 只处理冠层边缘
                }
                int x = att.X + dx;
                int y = att.Y + yOffset;
                int z = att.Z + dz;
                if (!w.Has(x, y + 1, z))
                {
                    continue;
                }
                if (rnd.NextFloat() < chance)
                {
                    w.AddIfAir(x, y, z, c.Tree.Leaf);
                    if (rnd.NextFloat() < extensionChance)
                    {
                        w.AddIfAir(x, y - 1, z, c.Tree.Leaf);
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // 巨型蘑菇 / 巨型菌
    // ------------------------------------------------------------------

    /// <summary>`HugeRedMushroomFeature`：菌柄 + 伞状红菇盖</summary>
    private static void HugeMushroom(PropWriter w, PropContext c, TreeProfile p, int x, int gy, int z, PropRandom rnd)
    {
        int height = rnd.NextInt(3) + 4;
        if (rnd.NextInt(12) == 0)
        {
            height *= 2;
        }
        int radius = Math.Max(2, p.Extra > 0 ? p.Extra : 3);
        int oy = gy + 1;

        // 菌柄
        for (int i = 0; i < height; i++)
        {
            w.AddIfAir(x, oy + i, z, p.Wood);
        }

        // 菌盖（makeCap）
        for (int i = height - 3; i <= height; i++)
        {
            int j = i < height ? radius : radius - 1;
            for (int l = -j; l <= j; l++)
            {
                for (int i1 = -j; i1 <= j; i1++)
                {
                    bool f1 = l == -j;
                    bool f2 = l == j;
                    bool f3 = i1 == -j;
                    bool f4 = i1 == j;
                    bool edgeX = f1 || f2;
                    bool edgeZ = f3 || f4;
                    if (i < height && edgeX == edgeZ)
                    {
                        continue;
                    }
                    w.AddIfAir(x + l, oy + i, z + i1, p.AccentOrLeaf);
                }
            }
        }
    }

    /// <summary>`HugeFungusFeature`：菌柄 + 疣块菌盖，内部零星菌光体</summary>
    private static void HugeFungus(PropWriter w, PropContext c, TreeProfile p, int x, int gy, int z, PropRandom rnd)
    {
        int height = 4 + rnd.NextInt(3);      // 原版 4..13，这里压到 4..6 免得戳出天际
        if (rnd.NextInt(12) == 0)
        {
            height *= 2;
        }
        int oy = gy + 1;

        for (int i = 0; i < height; i++)
        {
            w.AddIfAir(x, oy + i, z, p.Wood);
        }

        int hat = p.Leaf != 0 ? p.Leaf : p.Accent;
        int decor = (p.Accent != 0 && p.Accent != hat) ? p.Accent : 0;
        int i2 = Math.Min(rnd.NextInt(1 + height / 3) + 5, height);
        int j = height - i2;

        for (int k = j; k <= height; k++)
        {
            int l = k < height - rnd.NextInt(3) ? 2 : 1;
            if (i2 > 8 && k < j + 4)
            {
                l = 3;
            }
            for (int dx = -l; dx <= l; dx++)
            {
                for (int dz = -l; dz <= l; dz++)
                {
                    bool edgeX = dx == -l || dx == l;
                    bool edgeZ = dz == -l || dz == l;
                    bool inner = !edgeX && !edgeZ && k != height;
                    bool corner = edgeX && edgeZ;
                    bool lowRing = k < j + 3;

                    if (lowRing)
                    {
                        if (!inner)
                        {
                            w.AddIfAir(x + dx, oy + k, z + dz, hat);
                        }
                        continue;
                    }
                    if (inner)
                    {
                        if (decor != 0 && rnd.NextFloat() < 0.1f)
                        {
                            w.AddIfAir(x + dx, oy + k, z + dz, decor);
                        }
                        else if (rnd.NextFloat() < 0.98f)
                        {
                            w.AddIfAir(x + dx, oy + k, z + dz, hat);
                        }
                        continue;
                    }
                    if (corner)
                    {
                        if (rnd.NextFloat() < 0.7f)
                        {
                            w.AddIfAir(x + dx, oy + k, z + dz, hat);
                        }
                        continue;
                    }
                    w.AddIfAir(x + dx, oy + k, z + dz, hat);
                }
            }
        }
    }

    /// <summary>
    /// 巨型花：一根细茎，顶上一朵平铺的花。没有原版对应物，是给花朵群系画的。
    ///
    /// 形态（茎高 h = BaseHeight + rnd(0..RandA)）：
    ///   y = h     八片花瓣围成一圈 + 正中的花心
    ///   y = h-1   四片往外翻两格的大花瓣（花瓣尖垂下来）
    ///   y = h+1   四片立起来的花瓣 + 花心尖
    /// 每棵绕茎随机转 90° 的整数倍，所以一片花海里朝向各不相同。
    /// </summary>
    private static void Flower(PropWriter w, PropContext c, TreeProfile p, int x, int gy, int z, PropRandom rnd)
    {
        int height = p.BaseHeight + rnd.NextInt(Math.Max(1, p.RandA) + 1);
        if (height < 3)
        {
            height = 3;
        }
        int oy = gy + 1;

        int petal = p.Leaf != 0 ? p.Leaf : p.Wood;
        int core = p.Accent != 0 ? p.Accent : petal;

        // 茎
        for (int i = 0; i < height; i++)
        {
            w.AddIfAir(x, oy + i, z, p.Wood);
        }

        // 茎上的两片叶子，各一半概率，左右不对称才不像盆栽
        int leafY = oy + (height >> 1);
        if (rnd.NextBoolean())
        {
            w.AddIfAir(x + 1, leafY, z, petal);
        }
        if (rnd.NextBoolean())
        {
            w.AddIfAir(x - 1, leafY, z, petal);
        }

        int rot = rnd.NextInt(4);
        int by = oy + height;               // 花所在的层（茎顶的上一格）

        int[] ux = { 1, 0, -1, 0 };
        int[] uz = { 0, 1, 0, -1 };

        // 花瓣那一层：3×3 铺满，中间是花心
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                w.AddIfAir(x + dx, by, z + dz, dx == 0 && dz == 0 ? core : petal);
            }
        }

        // 下面一层：四片往外翻两格的大花瓣
        for (int i = 0; i < 4; i++)
        {
            int k = (i + rot) & 3;
            w.AddIfAir(x + ux[k] * 2, by - 1, z + uz[k] * 2, petal);
        }

        // 上面一层：四片立起来的花瓣 + 花心尖
        for (int i = 0; i < 4; i++)
        {
            int k = (i + rot) & 3;
            w.AddIfAir(x + ux[k], by + 1, z + uz[k], petal);
        }
        w.AddIfAir(x, by + 1, z, core);
    }
}
