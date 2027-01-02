using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// `level_chunk_with_light`（play，客户端包 id 39）的包体构造。
///
/// 地形高度按 WorldBox 自己的分段表换算（见 <see cref="HeightToY"/>），
/// 再做两件事让落差连续过渡：
///   1) 分段锚点之间用**单调三次 Hermite**（Fritsch–Carlson）插值 —— 斜率连续，不会在锚点上折角；
///   2) 整张高度图先做 3×3 平滑，再按格子中心做 **Catmull–Rom** 双三次采样 —— 格子之间不是折线。
/// </summary>
public static class McChunkBody
{
    public const int MinY = -64;
    public const int Height = 384;
    public const int SectionCount = Height / 16;   // 24

    /// <summary>MC 水面所在方块 y（水方块最上一层）</summary>
    public const int SeaLevel = McProjection.WaterLine;

    // ------------------------------------------------------------------
    // WorldBox 高度语义（来自 TileLibrary.init() 里各 TileType 的 height_min）
    //
    //   deep_ocean     height_min = 0     -> 0..29
    //   close_ocean    height_min = 30    -> 30..69
    //   shallow_waters height_min = 70    -> 70..97
    //   sand           height_min = 98    -> 98..107      <-- 海平面（第一块陆地）
    //   soil_low       height_min = 108   -> 108..127
    //   soil_high      height_min = 128   -> 128..198
    //   hills          height_min = 199   -> 199..209
    //   mountains      height_min = 210   -> 210..229
    //   summit         height_min = 230   -> 230..255
    //
    // TileLibrary.getTypeByDepth(tile) == _depth_list[tile.Height]，纯查表，
    // 所以 Height 区间与地形类型一一对应，可以当权威基准。
    // ------------------------------------------------------------------
    public const int WbShoreHeight = 98;
    public const int WbHeightMax = 255;

    /// <summary>WorldBox 高度锚点（严格递增）</summary>
    private static readonly float[] WbAnchor = { 0, 30, 70, 97, 98, 108, 128, 199, 210, 230, 255 };

    /// <summary>
    /// 各 TileType 的 height_min 分界（和 WbAnchor 里的 30/70/98/108/128/199/210/230 一致），
    /// 用来算某个高度属于哪一段、下一段从哪开始。
    /// </summary>
    private static readonly int[] BandEdge = { 0, 30, 70, 98, 108, 128, 199, 210, 230, 256 };

    /// <summary>高度图平滑遍数（每遍 3×3 核 [1 2 1]，半径约 1 格）</summary>
    public const int SmoothPasses = 3;

    /// <summary>坡度限制：相邻格子允许的最大高度差（方块/格）</summary>
    public const float MaxStepPerTile = 6f;

    /// <summary>坡度限制的迭代遍数（每遍把超出的高差对半分摊，体积守恒）</summary>
    public const int SlopePasses = 8;

    /// <summary>
    /// 坡度限制之后再收几遍圆角。限制器产出的是**直线**斜坡，
    /// 看起来像人工斜面；再平滑两遍就变成 S 形的自然坡。
    /// （平滑只会让坡度更缓，不会把已经限住的高差放大。）
    /// </summary>
    public const int TailSmoothPasses = 2;

    internal static float[] BuildTangents(float[] anchors)
    {
        int n = WbAnchor.Length;
        var d = new float[n - 1];
        for (int i = 0; i < n - 1; i++)
        {
            d[i] = (anchors[i + 1] - anchors[i]) / (WbAnchor[i + 1] - WbAnchor[i]);
        }
        var m = new float[n];
        m[0] = d[0];
        m[n - 1] = d[n - 2];
        for (int i = 1; i < n - 1; i++)
        {
            m[i] = (d[i - 1] + d[i]) * 0.5f;
        }
        // 单调性约束：保证不过冲、不产生假的凸包
        for (int i = 0; i < n - 1; i++)
        {
            if (d[i] == 0f)
            {
                m[i] = 0f;
                m[i + 1] = 0f;
                continue;
            }
            float a = m[i] / d[i];
            float b = m[i + 1] / d[i];
            if (a < 0f) { m[i] = 0f; a = 0f; }
            if (b < 0f) { m[i + 1] = 0f; b = 0f; }
            float s = a * a + b * b;
            if (s > 9f)
            {
                float t = 3f / (float)Math.Sqrt(s);
                m[i] = t * a * d[i];
                m[i + 1] = t * b * d[i];
            }
        }
        return m;
    }

    /// <summary>
    /// WorldBox Height(0..255) → MC 地表 y（浮点）。
    /// 锚点之间用单调三次 Hermite，斜率连续，所以坡度的变化是渐变的。
    /// </summary>
    public static float HeightToY(float wbHeight)
    {
        McProjection projection = McProjection.Current;
        float[] anchors = projection.Anchors;
        float[] slopes = projection.Slopes;
        if (wbHeight <= WbAnchor[0])
        {
            return anchors[0];
        }
        int n = WbAnchor.Length;
        if (wbHeight >= WbAnchor[n - 1])
        {
            return anchors[n - 1];
        }
        int i = 0;
        while (i < n - 2 && wbHeight > WbAnchor[i + 1])
        {
            i++;
        }
        float h = WbAnchor[i + 1] - WbAnchor[i];
        float t = (wbHeight - WbAnchor[i]) / h;
        float t2 = t * t;
        float t3 = t2 * t;
        float h00 = 2f * t3 - 3f * t2 + 1f;
        float h10 = t3 - 2f * t2 + t;
        float h01 = -2f * t3 + 3f * t2;
        float h11 = t3 - t2;
        return h00 * anchors[i] + h10 * h * slopes[i] + h01 * anchors[i + 1] + h11 * h * slopes[i + 1];
    }

    /// <summary>整数版（日志/出生点用）</summary>
    public static int HeightToYInt(float wbHeight)
    {
        return (int)Math.Round(HeightToY(wbHeight));
    }

    // ------------------------------------------------------------------
    // 高度图：WorldBox 高度 → MC y 网格，并做平滑
    // ------------------------------------------------------------------

    /// <summary>
    /// 把 WorldBox 的 height + 类型段位（<c>TileType.height_min</c>）转成 MC 地表 y 网格，并做平滑。
    ///
    /// WorldBox 的 <c>WorldTile.Height</c> 只在开图时算一次，玩家用工具改地形时
    /// <c>MapAction.increaseTile/decreaseTile</c> 只换 tile 类型、**不写 Height**。
    /// 所以地形形状必须以“当前类型所属的高度段”为准：保留 Height 在**原段内的比例**，
    /// 再映射进当前类型的段里。类型没变时结果是原值，类型变了地形就会跟着升降。
    ///
    /// <paramref name="reuse"/> 是调用方给的表（服务端每个会话一张，避免每秒重分配几 MB），可为 null。
    /// </summary>
    public static float[] BuildYGrid(byte[] heights, byte[] bases, int mapW, int mapH, float[] reuse)
    {
        int n = mapW * mapH;
        var grid = (reuse != null && reuse.Length >= n) ? reuse : new float[n];
        if (heights == null || heights.Length < n)
        {
            for (int i = 0; i < n; i++)
            {
                grid[i] = McProjection.WaterLine + 1;
            }
            return grid;
        }

        bool hasBases = bases != null && bases.Length >= n;
        for (int i = 0; i < n; i++)
        {
            int raw = heights[i];
            if (hasBases)
            {
                int b = bases[i];
                if (b != 255)
                {
                    raw = BandRelativeHeight(raw, b);
                }
            }
            grid[i] = HeightToY(raw);
        }

        // 平滑与坡度限制在复用的缓冲区里做，避免每次重算都分配几 MB
        float[] tmp = Rent(ref _bufTmp, n);
        float[] alt = Rent(ref _bufAlt, n);
        float[] cur = grid;
        float[] dst = alt;
        for (int p = 0; p < SmoothPasses; p++)
        {
            Blur3x3(cur, tmp, dst, mapW, mapH);
            float[] t = cur;
            cur = dst;
            dst = t;
        }
        for (int p = 0; p < SlopePasses; p++)
        {
            LimitSlope(cur, mapW, mapH, MaxStepPerTile);
        }
        for (int p = 0; p < TailSmoothPasses; p++)
        {
            Blur3x3(cur, tmp, dst, mapW, mapH);
            float[] t = cur;
            cur = dst;
            dst = t;
        }
        if (!ReferenceEquals(cur, grid))
        {
            Array.Copy(cur, grid, n);
        }
        return grid;
    }

    [ThreadStatic] private static float[] _bufTmp;
    [ThreadStatic] private static float[] _bufAlt;

    /// <summary>先在格心高度图里恢复窄河谷，再由同一张图计算溢流、水岸和方块插值。</summary>
    public static float[] BuildTerrainGrid(byte[] heights, byte[] bases, int w, int h, float[] reuse,
        byte[] tiles, string[] kinds)
    {
        float[] grid = BuildYGrid(heights, bases, w, h, reuse);
        int n = w * h;
        if (tiles == null || tiles.Length < n || kinds == null || heights == null || heights.Length < n)
            return grid;

        // 两侧是岸的窄河道最容易被平滑抹掉。只恢复一、两格宽的河道，
        // 不沿整条湖岸挖沟。弯道处的多个修正取最大值，不叠加挖深。
        float[] cut = Rent(ref _bufTmp, n);
        Array.Clear(cut, 0, n);
        bool changed = false;
        for (int i = 0; i < n; i++)
        {
            if (grid[i] <= SeaLevel - 2 || !WaterCell(tiles, kinds, i)) continue;
            int x = i % w, z = i / w;
            if (x > 0 && x < w - 1 && z > 0 && z < h - 1
                && !WaterCell(tiles, kinds, i - 1) && !WaterCell(tiles, kinds, i + 1)
                && !WaterCell(tiles, kinds, i - w) && !WaterCell(tiles, kinds, i + w))
            {
                // 单格山塘以最低岸口为准。只在格心恢复浅洼，陡坡上不造悬空水池。
                float rim = Math.Min(Math.Min(grid[i - 1], grid[i + 1]), Math.Min(grid[i - w], grid[i + w]));
                float hollow = Math.Min(4f, grid[i] - (float)Math.Floor(rim) + 3.5f);
                if (hollow > 0)
                {
                    cut[i] = Math.Max(cut[i], hollow);
                    changed = true;
                }
                continue;
            }
            if (!NarrowChannel(tiles, kinds, i, x, w, n)) continue;
            // 浅滩深度沿河缓慢变化。山地只修出浅槽，留给局部水位决定是否出水。
            float target = SeaLevel - 1.7f + .65f * SmoothNoise(x, z, 3, 0x52);
            float depth = Math.Min(grid[i] - target, 1.75f * MaxStepPerTile);
            if (depth <= 0) continue;
            changed = true;
            for (int dz = Math.Max(-2, -z); dz <= Math.Min(2, h - 1 - z); dz++)
            for (int dx = Math.Max(-2, -x); dx <= Math.Min(2, w - 1 - x); dx++)
            {
                int j = i + dz * w + dx;
                float t = 1f - (dx * dx + dz * dz) / 9f;
                float weight = t * t * t;
                cut[j] = Math.Max(cut[j], depth * weight);
            }
        }
        if (!changed) return grid;
        for (int i = 0; i < n; i++)
        {
            if (cut[i] <= 0) continue;
            float floor = WaterCell(tiles, kinds, i) ? SeaLevel - 2 : SeaLevel + 1;
            if (grid[i] > floor) grid[i] = Math.Max(floor, grid[i] - cut[i]);
        }
        LimitSlope(grid, w, h, MaxStepPerTile);
        return grid;
    }

    private static bool WaterCell(byte[] tiles, string[] kinds, int i)
    {
        return tiles[i] < kinds.Length && IsWaterKind(kinds[tiles[i]]);
    }

    private static bool NarrowChannel(byte[] tiles, string[] kinds, int i, int x, int w, int n)
    {
        bool west = x > 0 && !WaterCell(tiles, kinds, i - 1);
        bool east = x + 1 < w && !WaterCell(tiles, kinds, i + 1);
        bool north = i >= w && !WaterCell(tiles, kinds, i - w);
        bool south = i < n - w && !WaterCell(tiles, kinds, i + w);
        if (west && east && north && south) return false;
        if ((west && east) || (north && south)) return true;
        // 两岸呈直角时，排除内侧 2×2 全是水的湖角。
        if ((west || east) && (north || south))
        {
            if (x == 0 || x == w - 1 || i < w || i >= n - w) return false;
            return !WaterCell(tiles, kinds, i + (west ? 1 : -1) + (north ? w : -w));
        }
        // 两格宽的水道也可能被抹平。
        return (west && x + 2 < w && !WaterCell(tiles, kinds, i + 2))
            || (east && x >= 2 && !WaterCell(tiles, kinds, i - 2))
            || (north && i < n - 2 * w && !WaterCell(tiles, kinds, i + 2 * w))
            || (south && i >= 2 * w && !WaterCell(tiles, kinds, i - 2 * w));
    }

    private static float[] Rent(ref float[] buf, int n)
    {
        if (buf == null || buf.Length < n)
        {
            buf = new float[n];
        }
        return buf;
    }

    /// <summary>某个高度落在哪一段（返回该段的起始高度）</summary>
    private static int BandStart(int h)
    {
        int lo = BandEdge[0];
        for (int i = 0; i < BandEdge.Length; i++)
        {
            if (h >= BandEdge[i])
            {
                lo = BandEdge[i];
            }
            else
            {
                break;
            }
        }
        return lo;
    }

    /// <summary>某个高度所在段的下一个段的起点（即本段上界 +1）</summary>
    private static int BandEnd(int h)
    {
        int lo = BandStart(h);
        for (int i = 0; i < BandEdge.Length; i++)
        {
            if (BandEdge[i] > lo)
            {
                return BandEdge[i];
            }
        }
        return 255;
    }

    /// <summary>
    /// 保持 raw 在“原段”内的比例，搬到 baseH 所在的段。
    /// 段没变时返回值 == raw（原始地形一个格子都不动）。
    /// </summary>
    public static int BandRelativeHeight(int raw, int baseH)
    {
        if (baseH < 0 || baseH >= 255)
        {
            return raw;
        }
        int oldLo = BandStart(raw);
        int oldHi = BandEnd(raw);
        int newLo = BandStart(baseH);
        int newHi = BandEnd(baseH);
        if (oldLo == newLo)
        {
            return raw;
        }
        float frac = (raw - oldLo) / (float)Math.Max(1, oldHi - oldLo);
        int v = (int)Math.Round(newLo + frac * Math.Max(1, newHi - newLo));
        if (v < newLo)
        {
            v = newLo;
        }
        if (v > newHi - 1)
        {
            v = newHi - 1;
        }
        return v;
    }

    /// <summary>
    /// 坡度限制（talus）：相邻格高差超过 maxStep 时，把超出部分对半分给两边。
    /// 体积守恒，断崖会被摊成斜坡，而不是直接削平。
    /// </summary>
    private static void LimitSlope(float[] grid, int mapW, int mapH, float maxStep)
    {
        // 横向
        for (int z = 0; z < mapH; z++)
        {
            int row = z * mapW;
            for (int x = 0; x + 1 < mapW; x++)
            {
                int a = row + x;
                int b = a + 1;
                float d = grid[b] - grid[a];
                float ad = d < 0f ? -d : d;
                if (ad <= maxStep)
                {
                    continue;
                }
                float half = (ad - maxStep) * 0.5f;
                if (d > 0f)
                {
                    grid[a] += half;
                    grid[b] -= half;
                }
                else
                {
                    grid[a] -= half;
                    grid[b] += half;
                }
            }
        }
        // 纵向
        for (int z = 0; z + 1 < mapH; z++)
        {
            int rowA = z * mapW;
            int rowB = rowA + mapW;
            for (int x = 0; x < mapW; x++)
            {
                int a = rowA + x;
                int b = rowB + x;
                float d = grid[b] - grid[a];
                float ad = d < 0f ? -d : d;
                if (ad <= maxStep)
                {
                    continue;
                }
                float half = (ad - maxStep) * 0.5f;
                if (d > 0f)
                {
                    grid[a] += half;
                    grid[b] -= half;
                }
                else
                {
                    grid[a] -= half;
                    grid[b] += half;
                }
            }
        }
    }

    /// <summary>可分离 3×3 平滑，核 [1 2 1]（先横后纵），src/dst 可不同、tmp 用作中间结果</summary>
    private static void Blur3x3(float[] src, float[] tmp, float[] dst, int mapW, int mapH)
    {
        for (int z = 0; z < mapH; z++)
        {
            int row = z * mapW;
            for (int x = 0; x < mapW; x++)
            {
                int a = row + (x > 0 ? x - 1 : 0);
                int b = row + x;
                int c = row + (x < mapW - 1 ? x + 1 : mapW - 1);
                tmp[row + x] = (src[a] + 2f * src[b] + src[c]) * 0.25f;
            }
        }
        for (int z = 0; z < mapH; z++)
        {
            int zu = (z > 0 ? z - 1 : 0) * mapW;
            int zc = z * mapW;
            int zd = (z < mapH - 1 ? z + 1 : mapH - 1) * mapW;
            for (int x = 0; x < mapW; x++)
            {
                dst[zc + x] = (tmp[zu + x] + 2f * tmp[zc + x] + tmp[zd + x]) * 0.25f;
            }
        }
    }

    /// <summary>
    /// 在 y 网格上取某个世界方块坐标处的地表 y（浮点）。
    /// 格子中心对齐，再做 Catmull–Rom 双三次采样，格子之间是曲线而不是折线。
    /// </summary>
    public static float SampleY(float[] yGrid, int mapW, int mapH, int wx, int wz, int scale)
    {
        if (yGrid == null || mapW <= 0 || mapH <= 0)
        {
            return McProjection.WaterLine + 1;
        }
        if (scale < 1)
        {
            scale = 1;
        }

        float gx = (wx + 0.5f) / scale - 0.5f;
        float gz = (wz + 0.5f) / scale - 0.5f;
        int x1 = (int)Math.Floor(gx);
        int z1 = (int)Math.Floor(gz);
        float fx = gx - x1;
        float fz = gz - z1;

        float c0 = Cubic1D(G(yGrid, mapW, mapH, x1 - 1, z1 - 1), G(yGrid, mapW, mapH, x1, z1 - 1),
                           G(yGrid, mapW, mapH, x1 + 1, z1 - 1), G(yGrid, mapW, mapH, x1 + 2, z1 - 1), fx);
        float c1 = Cubic1D(G(yGrid, mapW, mapH, x1 - 1, z1), G(yGrid, mapW, mapH, x1, z1),
                           G(yGrid, mapW, mapH, x1 + 1, z1), G(yGrid, mapW, mapH, x1 + 2, z1), fx);
        float c2 = Cubic1D(G(yGrid, mapW, mapH, x1 - 1, z1 + 1), G(yGrid, mapW, mapH, x1, z1 + 1),
                           G(yGrid, mapW, mapH, x1 + 1, z1 + 1), G(yGrid, mapW, mapH, x1 + 2, z1 + 1), fx);
        float c3 = Cubic1D(G(yGrid, mapW, mapH, x1 - 1, z1 + 2), G(yGrid, mapW, mapH, x1, z1 + 2),
                           G(yGrid, mapW, mapH, x1 + 1, z1 + 2), G(yGrid, mapW, mapH, x1 + 2, z1 + 2), fx);

        return Cubic1D(c0, c1, c2, c3, fz);
    }

    private static float G(float[] grid, int mapW, int mapH, int x, int z)
    {
        if (x < 0) x = 0;
        if (z < 0) z = 0;
        if (x > mapW - 1) x = mapW - 1;
        if (z > mapH - 1) z = mapH - 1;
        return grid[z * mapW + x];
    }

    private static float Cubic1D(float p0, float p1, float p2, float p3, float t)
    {
        float v = 0.5f * ((2f * p1)
                        + (-p0 + p2) * t
                        + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t * t
                        + (-p0 + 3f * p1 - 3f * p2 + p3) * t * t * t);
        return v;
    }

    /// <summary>抖动强度：1 = 满强度；调 0 = 关闭抖动（回到死板台阶）</summary>
    public const float DitherStrength = 1f;

    /// <summary>
    /// 抖动场的相关长度（方块）。抖动值在这个尺度的格点上取值再做平滑插值，
    /// 所以相邻格子之间是渐变的，不会一格一格乱跳。
    /// </summary>
    public const int DitherCell = 8;

    /// <summary>
    /// 浮点地表高度 → 方块 y，带**相关噪声抖动**。
    ///
    /// 直接 <c>Round</c>：等高线是一条条笔直的台阶（人造梯田）。
    /// 逐方块随机抖动：坡度平缓的地方相邻格高差不到 1，取整全由随机数决定，
    ///   会碎成一片孤立的一格坑/凸（看起来就是噪点）。
    /// 这里用**平滑的抖动场**：值域仍是 [0,1)，所以整数高度（平地）取整结果不变、平地仍然平；
    /// 但阈值在 8 格尺度上连续变化，等高线被打散成起伏的曲线，两级台阶会时并时分。
    /// </summary>
    public static int QuantizeY(float y, int wx, int wz)
    {
        if (DitherStrength <= 0f)
        {
            return (int)Math.Round(y);
        }
        return (int)Math.Floor(y + DitherField(wx, wz) * DitherStrength);
    }

    /// <summary>平滑抖动场，值域 [0,1)：格点随机 + smoothstep 双线性插值</summary>
    private static float DitherField(int wx, int wz)
    {
        int gx = FloorDiv(wx, DitherCell);
        int gz = FloorDiv(wz, DitherCell);
        float fx = (wx - gx * DitherCell) / (float)DitherCell;
        float fz = (wz - gz * DitherCell) / (float)DitherCell;
        fx = fx * fx * (3f - 2f * fx);
        fz = fz * fz * (3f - 2f * fz);

        float v00 = LatticeValue(gx, gz);
        float v10 = LatticeValue(gx + 1, gz);
        float v01 = LatticeValue(gx, gz + 1);
        float v11 = LatticeValue(gx + 1, gz + 1);
        float a = v00 + (v10 - v00) * fx;
        float b = v01 + (v11 - v01) * fx;
        return a + (b - a) * fz;
    }

    private static float LatticeValue(int lx, int lz)
    {
        return (Hash2(lx, lz, 0x5EED) & 0xFFFF) / 65536f;
    }

    /// <summary>
    /// 表面微起伏强度（单位：方块）。0 = 完全平滑的坡面（会出现一行行平行台阶）。
    /// 只叠在最后一步，三个波长都是平滑噪声，不会产生孤立的坑。
    /// </summary>
    public const float RoughnessStrength = 1f;

    /// <summary>
    /// 多尺度微起伏：波长 ~26 / 9 / 4 方块的平滑噪声，总幅度约 ±0.6 格。
    ///
    /// 单纯的平滑坡面取整后，等高线是一圈圈平行台阶（图里那种梯田）。
    /// 叠一点点低频起伏之后，相邻两级台阶会时并时分、等高线不再是等间距的平行线，
    /// 观感就接近自然地表。幅度控制在 1 格以内，所以不改地形形状。
    /// </summary>
    public static float Roughness(int wx, int wz)
    {
        if (RoughnessStrength <= 0f)
        {
            return 0f;
        }
        float v = SmoothNoise(wx, wz, 26, 0x11) * 0.34f
                + SmoothNoise(wx, wz, 9, 0x22) * 0.18f
                + SmoothNoise(wx, wz, 4, 0x33) * 0.08f;
        return v * RoughnessStrength;
    }

    /// <summary>平滑噪声，值域 [-1,1]</summary>
    private static float SmoothNoise(int wx, int wz, int period, int salt)
    {
        int gx = FloorDiv(wx, period);
        int gz = FloorDiv(wz, period);
        float fx = (wx - gx * period) / (float)period;
        float fz = (wz - gz * period) / (float)period;
        fx = fx * fx * (3f - 2f * fx);
        fz = fz * fz * (3f - 2f * fz);

        float v00 = (Hash2(gx, gz, salt) & 0xFFFF) / 32768f - 1f;
        float v10 = (Hash2(gx + 1, gz, salt) & 0xFFFF) / 32768f - 1f;
        float v01 = (Hash2(gx, gz + 1, salt) & 0xFFFF) / 32768f - 1f;
        float v11 = (Hash2(gx + 1, gz + 1, salt) & 0xFFFF) / 32768f - 1f;
        float a = v00 + (v10 - v00) * fx;
        float b = v01 + (v11 - v01) * fx;
        return a + (b - a) * fz;
    }

    /// <summary>某一列的地表高度（浮点，已含微起伏；取整前）</summary>
    public static float SurfaceFSample(float[] yGrid, int mapW, int mapH, int wx, int wz, int scale)
    {
        return SampleY(yGrid, mapW, mapH, wx, wz, scale) + Roughness(wx, wz);
    }

    /// <summary>某个世界方块坐标处的地表 y（整数，带抖动）</summary>
    public static int SurfaceAt(float[] yGrid, int mapW, int mapH, int wx, int wz, int scale)
    {
        return SurfaceAt(yGrid, mapW, mapH, wx, wz, scale, null);
    }

    internal static int SurfaceAt(float[] yGrid, int mapW, int mapH, int wx, int wz, int scale, short[] waterTop)
    {
        scale = Math.Max(1, scale);
        if (wx < 0 || wz < 0 || wx >= mapW * scale || wz >= mapH * scale) return McProjection.Current.DeepBed;
        if (yGrid == null) return McProjection.WaterLine + 1;
        int y = QuantizeY(SurfaceFSample(yGrid, mapW, mapH, wx, wz, scale), wx, wz);
        if (waterTop == null) return y;

        // 水位按格算，地表逐方块插值。岸格中心高于水面时，边缘仍可能低于水面。
        // 只补紧贴水体的那一列岸，跨区块也按相同的世界坐标采样。
        int tx = wx / scale, tz = wz / scale;
        if (WaterTopAt(waterTop, mapW, mapH, tx, tz) != NoWater)
        {
            if (y < SeaLevel || y < ColumnWaterTop(waterTop, mapW, mapH, wx, wz, scale)) return y;
            // 溪岸可在同一格内露出。把岸边补到紧邻的上游水位，避免侧漏。
            y = Math.Max(y, ColumnWaterTop(waterTop, mapW, mapH, wx - 1, wz, scale));
            y = Math.Max(y, ColumnWaterTop(waterTop, mapW, mapH, wx + 1, wz, scale));
            y = Math.Max(y, ColumnWaterTop(waterTop, mapW, mapH, wx, wz - 1, scale));
            return Math.Max(y, ColumnWaterTop(waterTop, mapW, mapH, wx, wz + 1, scale));
        }
        int dx = wx - tx * scale, dz = wz - tz * scale;
        if (dx == 0) y = Math.Max(y, tx == 0 ? SeaLevel : ColumnWaterTop(waterTop, mapW, mapH, wx - 1, wz, scale));
        if (dx == scale - 1) y = Math.Max(y, tx == mapW - 1 ? SeaLevel : ColumnWaterTop(waterTop, mapW, mapH, wx + 1, wz, scale));
        if (dz == 0) y = Math.Max(y, tz == 0 ? SeaLevel : ColumnWaterTop(waterTop, mapW, mapH, wx, wz - 1, scale));
        if (dz == scale - 1) y = Math.Max(y, tz == mapH - 1 ? SeaLevel : ColumnWaterTop(waterTop, mapW, mapH, wx, wz + 1, scale));
        return y;
    }

    /// <summary>
    /// 一个区块的渲染依赖指纹：覆盖本区块外扩 <paramref name="pad"/> 格 tile，
    /// 纳入材质、类型段位、地物、群系、平滑后的地表高度和实际水面。
    ///
    /// **Java 与基岩两条连接线共用这一份实现**：两边只是包格式不同，
    /// "哪块需要重发"的判定必须完全一致，否则改一边忘另一边就会出现一边正常一边卡旧图。
    /// </summary>
    public static long ChunkContentHash(
        int cx, int cz, int mapW, int mapH,
        byte[] tiles, byte[] bases, byte[] props, byte[] biomes,
        float[] yGrid, short[] waterTop, int blocksPerTile, int pad = 5, ushort[] architecture = null)
    {
        if (tiles == null || mapW <= 0 || mapH <= 0)
        {
            return 0L;
        }
        if (blocksPerTile < 1)
        {
            blocksPerTile = 1;
        }
        unchecked
        {
            long h = 1469598103934665603L;
            if (architecture != null) pad = Math.Max(pad, CivDesign.Padding(blocksPerTile));
            h = (h ^ McCaveGenerator.Current.ConfigHash) * 1099511628211L;
            // 反推首尾列而非将区块号乘整数商，适用于任意边长和负坐标补海。
            int b0x = FloorDiv(cx * 16, blocksPerTile) - pad;
            int b1x = FloorDiv(cx * 16 + 15, blocksPerTile) + pad;
            int b0z = FloorDiv(cz * 16, blocksPerTile) - pad;
            int b1z = FloorDiv(cz * 16 + 15, blocksPerTile) + pad;
            for (int tz = b0z; tz <= b1z; tz++)
            {
                if (tz < 0 || tz >= mapH)
                {
                    continue;
                }
                int row = tz * mapW;
                for (int tx = b0x; tx <= b1x; tx++)
                {
                    if (tx < 0 || tx >= mapW)
                    {
                        continue;
                    }
                    int i = row + tx;
                    h = (h ^ tiles[i]) * 1099511628211L;
                    if (bases != null)
                    {
                        h = (h ^ bases[i]) * 1099511628211L;
                    }
                    if (props != null)
                    {
                        h = (h ^ props[i]) * 1099511628211L;
                        if (architecture != null && architecture[i]!=0) h = (h ^ architecture[i]) * 1099511628211L;
                    }
                    if (biomes != null)
                    {
                        h = (h ^ biomes[i]) * 1099511628211L;
                    }
                    if (yGrid != null)
                    {
                        // 量化到 1/64 方块：比抖动幅度细得多，能抓到“只动一点”的变化
                        h = (h ^ (int)(yGrid[i] * 64f)) * 1099511628211L;
                    }
                    if (waterTop != null)
                    {
                        // 水面也要进哈希：倒一格水、或者水面被邻格带高，都得重推这片区块
                        h = (h ^ waterTop[i]) * 1099511628211L;
                    }
                }
            }
            return h;
        }
    }

    /// <summary>兼容旧签名：直接从 WorldBox 高度取地表 y</summary>
    public static int SurfaceAt(int wx, int wz, int mapW, int mapH, byte[] heights, int scale)
    {
        if (heights == null || heights.Length < mapW * mapH || mapW <= 0 || mapH <= 0)
        {
            return McProjection.WaterLine + 1;
        }
        if (scale < 1) scale = 1;
        if (wx < 0 || wz < 0 || wx >= mapW * scale || wz >= mapH * scale) return McProjection.Current.DeepBed;
        int tx = wx / scale, tz = wz / scale;
        return HeightToYInt(heights[tz * mapW + tx]);
    }

    // ------------------------------------------------------------------
    // 方块表
    // ------------------------------------------------------------------

    public static class Blocks
    {
        public const int Air = 0;
        public const int Stone = 1;
        public const int Dirt = 10;
        public const int Grass = 9;
        public const int Sand = 112;
        public const int Water = 80;
        public const int Lava = 96;
        public const int OakLog = 131;
        public const int OakLeaves = 264;
        public const int Snow = 5781;
        public const int Ice = 5780;
        public const int Moss = 24843;
        public const int Basalt = 5853;
        public const int SmoothBasalt = 26557;
        public const int Blackstone = 19460;
        public const int Magma = 12543;
        public const int Obsidian = 2354;
        public const int Calcite = 22316;
        public const int Bedrock = 79;
        public const int Deepslate = 24905;
        public const int CoarseDirt = 11;
        public const int Clay = 5798;
        public const int DirtPath = 12513;
        public const int Netherrack = 5849;

        // ---- 特殊群系的地表（1.21.1 default state）----
        public const int PinkWool = 2053;
        public const int DiamondBlock = 4276;
        public const int HoneyBlock = 19445;

        // ---- 树种用的木头 / 树叶（id 取自 1.21.1 blocks 注册表，default state）----
        public const int SpruceLog = 134;
        public const int SpruceLeaves = 292;
        public const int BirchLog = 137;
        public const int BirchLeaves = 320;
        public const int JungleLog = 140;
        public const int JungleLeaves = 348;
        public const int AcaciaLog = 143;
        public const int AcaciaLeaves = 376;
        public const int CherryLogX = 145;
        public const int CherryLog = 146;
        public const int CherryLogZ = 147;
        public const int CherryLeaves = 404;
        public const int DarkOakLog = 149;
        public const int DarkOakLeaves = 432;
        public const int MangroveLog = 152;
        public const int MangroveLeaves = 460;
        public const int MushroomStem = 6677;
        public const int RedMushroomBlock = 6613;
        public const int BrownMushroomBlock = 6549;
        public const int AmethystBlock = 21031;
        public const int QuartzBlock = 9235;
        public const int NetherWartBlock = 12544;
        public const int CrimsonStem = 18597;
        public const int WarpedStem = 18580;
        public const int Shroomlight = 18610;

        // ---- 小花小草（1.21.1 default state）----
        public const int ShortGrass = 2005;
        public const int Fern = 2006;
        public const int DeadBush = 2007;
        public const int Torchflower = 2076;
        public const int Dandelion = 2075;
        public const int Poppy = 2077;
        public const int BlueOrchid = 2078;
        public const int Allium = 2079;
        public const int AzureBluet = 2080;
        public const int OxeyeDaisy = 2085;
        public const int Cornflower = 2086;
        public const int LilyOfTheValley = 2088;
        public const int BrownMushroom = 2089;
        public const int RedMushroom = 2090;
    }

    /// <summary>
    /// 材质名 → MC 方块 state id。
    /// 名字由 WorldBox 侧的 <c>WbSnapshot.Material()</c> 产生（只看地面类型 + 雪/冰覆盖），
    /// 这里是精确表；后半段保留旧的子串兜底，防止旧帧或未知类型。
    /// </summary>
    public static int BlockFor(string kind)
    {
        string k = (kind ?? "").ToLowerInvariant();

        switch (k)
        {
            // WorldBox 特殊覆盖层（WbSnapshot.OverlayMaterial 产出 wb_* 名称）。
            case "wb_tnt":
            case "wb_tnt_timed":
            case "wb_water_bomb":
            case "wb_landmine":
                return 2095; // tnt
            case "wb_fireworks": return 5955; // purple_stained_glass: firework ground marker
            case "wb_fuse": return 2061; // red_wool
            case "wb_biomass": return 10364; // slime_block
            case "wb_corrupted": return 5851; // soul_soil
            case "wb_crystal": return 21031; // amethyst_block
            case "wb_cybertile": return 22941; // oxidized_copper
            case "wb_tumor": return 12544; // nether_wart_block
            case "wb_infernal": return 5849; // netherrack
            case "wb_paradox": return 12704; // purple_glazed_terracotta
            case "wb_singularity": return 2354; // obsidian
            case "wb_celestial": return 9235; // quartz_block
            case "wb_candy": return 12750; // pink_concrete_powder
            case "wb_permafrost": return 10746; // packed_ice
            case "wb_wasteland": return 11; // coarse_dirt
            case "wb_pumpkin": return 9357; // orange_terracotta
            case "wb_rocklands": return 21081; // tuff
            case "lava": return Blocks.Lava;
            case "volcano": return Blocks.Basalt;
            case "basalt": return Blocks.Basalt;
            case "blackstone": return Blocks.Blackstone;
            case "magma": return Blocks.Magma;
            case "water": return Blocks.Water;
            case "snow": return Blocks.Snow;
            case "ice": return Blocks.Ice;
            case "sand": return Blocks.Sand;
            case "road": return Blocks.DirtPath;
            case "farm": return StructBlocks.Farmland;      // 「field」地形：翻好的耕地
            case "wall": return Blocks.Stone;
            case "goo": return Blocks.Moss;
            case "pit": return Blocks.Stone;
            case "hills": return Blocks.Stone;
            case "mountain": return Blocks.Stone;
            case "summit": return Blocks.Deepslate;
            case "grass": return Blocks.Grass;
        }

        if (k.Contains("lava") || k.Contains("magma")) return Blocks.Lava;
        if (k.Contains("water") || k.Contains("ocean") || k.Contains("lake") || k.Contains("river")) return Blocks.Water;
        if (k.Contains("snow") || k.Contains("glacier") || k.Contains("frozen")) return Blocks.Snow;
        if (k.Contains("ice")) return Blocks.Ice;
        if (k.Contains("sand") || k.Contains("beach") || k.Contains("desert")) return Blocks.Sand;
        if (k.Contains("summit")) return Blocks.Deepslate;
        if (k.Contains("rock") || k.Contains("mountain") || k.Contains("hill") || k.Contains("stone")) return Blocks.Stone;
        if (k.Contains("swamp") || k.Contains("moss") || k.Contains("goo")) return Blocks.Moss;
        if (k.Contains("road") || k.Contains("path")) return Blocks.DirtPath;
        if (k.Contains("wasteland") || k.Contains("ash") || k.Contains("cursed")) return Blocks.Basalt;
        if (k.Contains("clay")) return Blocks.Clay;
        if (k.Contains("gravel")) return Blocks.Stone;
        return Blocks.Grass;
    }

    /// <summary>这种材质是不是岩石（整列都用石头，不留草皮和土层）</summary>
    public static bool IsRock(int block)
    {
        return block == Blocks.Stone || block == Blocks.Deepslate || block == Blocks.Basalt || block == Blocks.Calcite;
    }

    // ------------------------------------------------------------------
    // 水体
    //
    // 水和冰是水源。孤立干坑保持干燥，岸边低坑可被海水填入。

    /// <summary>水面高度的哨兵：0 = 这一列没有水</summary>
    public const int NoWater = 0;

    /// <summary>水面从水边往外铺的最大距离（方块）</summary>
    public const int WaterSpreadBlocks = 16;

    /// <summary>这种材质在像素格里是不是水（`WbSnapshot.Material()` 的产出）</summary>
    public static bool IsWaterKind(string kind)
    {
        return kind == "water" || kind == "ice";
    }

    /// <summary>某个 tile 的水面 y（<see cref="NoWater"/> = 没水）</summary>
    public static int WaterTopAt(short[] waterTop, int mapW, int mapH, int tx, int tz)
    {
        if (waterTop == null || mapW <= 0 || mapH <= 0) return NoWater;
        if (tx < 0 || tz < 0 || tx >= mapW || tz >= mapH) return NoWater;
        int i = (tz * mapW) + tx;
        return i < waterTop.Length ? waterTop[i] : NoWater;
    }

    // 在相连的溪流格心之间插值。干岸不参与权重，对角相接的两个湖也不会串水。
    internal static int ColumnWaterTop(short[] top, int w, int h, int wx, int wz, int scale)
    {
        if (wx < 0 || wz < 0 || top == null) return NoWater;
        int x = wx / scale, z = wz / scale;
        int level = WaterTopAt(top, w, h, x, z);
        if (level == NoWater) return NoWater;
        int dx = 2 * (wx % scale) + 1 - scale, dz = 2 * (wz % scale) + 1 - scale;
        int nx = x + Math.Sign(dx), nz = z + Math.Sign(dz);
        int a = WaterTopAt(top, w, h, nx, z), b = WaterTopAt(top, w, h, x, nz);
        if (a == 0 && b == 0) return level;
        int c = WaterTopAt(top, w, h, nx, nz);
        if ((a == 0 || a == level) && (b == 0 || b == level) && (c == 0 || c == level)) return level;
        int fx = Math.Abs(dx), fz = Math.Abs(dz), rx = 2 * scale - fx, rz = 2 * scale - fz;
        int sum = level * rx * rz, weight = rx * rz;
        if (a != 0) { sum += a * fx * rz; weight += fx * rz; }
        if (b != 0) { sum += b * rx * fz; weight += rx * fz; }
        if (c != 0) { sum += c * fx * fz; weight += fx * fz; }
        return (sum + weight / 2) / weight;
    }

    /// <summary>
    /// 算每个 tile 的水面 y。返回 w*h 的表，0 = 没水。
    /// 只依赖像素材质和已经平滑好的 yGrid，不碰 Unity，服务端线程随便调。
    /// </summary>
    public static short[] BuildWaterTop(
        byte[] tileKindIdx, string[] kinds, float[] yGrid,
        int mapW, int mapH, short[] reuse, int blocksPerTile = 4)
    {
        if (mapW <= 0 || mapH <= 0)
        {
            return reuse;
        }
        int n = checked(mapW * mapH);
        var top = (reuse != null && reuse.Length >= n) ? reuse : new short[n];
        Array.Clear(top, 0, n);
        if (tileKindIdx == null || kinds == null || yGrid == null
            || tileKindIdx.Length < n || yGrid.Length < n)
        {
            return top;
        }

        // 从最低的出水口向湖内推进。每个高度一条链表，复用同一个下标数组，
        // 每格最多入队一次。地图边缘接补海，陆地和露出水面的脊线都可作岸。
        const short source = -1, lava = -2;
        int[] queue = RentInts(ref _bufWaterQueue, n);
        int[] heads = RentInts(ref _bufWaterHeads, MinY + Height);
        for (int y = SeaLevel; y < heads.Length; y++) heads[y] = -1;

        for (int i = 0; i < n; i++)
        {
            int kind = tileKindIdx[i];
            if (kind < kinds.Length && IsWaterKind(kinds[kind]))
            {
                top[i] = source;
            }
            else if (kind < kinds.Length && kinds[kind] == "lava")
            {
                top[i] = lava;
            }
        }
        for (int i = 0; i < n; i++)
        {
            int x = i % mapW;
            bool water = top[i] == source;
            if (water)
            {
                if (x != 0 && x != mapW - 1 && i >= mapW && i < n - mapW) continue;
                top[i] = SeaLevel;
            }
            else if ((x == 0 || top[i - 1] != source) && (x == mapW - 1 || top[i + 1] != source)
                  && (i < mapW || top[i - mapW] != source) && (i >= n - mapW || top[i + mapW] != source))
            {
                continue;
            }
            int spill = SpillLevel(yGrid[i], SeaLevel);
            queue[i] = heads[spill];
            heads[spill] = i;
        }

        // 按水位从低到高访问。第一次到达时已经找到了最低出口。
        // 共边的可见水面会取同一高度。若遇更高的河床，越过它才可能进入高湖。
        for (int level = SeaLevel; level < heads.Length; level++)
        {
            while (heads[level] >= 0)
            {
                int i = heads[level], x = i % mapW;
                heads[level] = queue[i];
                for (int dir = 0; dir < 4; dir++)
                {
                    int j = WaterNeighbor(i, x, dir, mapW, n);
                    if (j < 0 || top[j] != source) continue;
                    top[j] = (short)level;
                    int spill = SpillLevel(yGrid[j], level);
                    queue[j] = heads[spill];
                    heads[spill] = j;
                }
            }
        }

        // 高湖的最低岸已经高于湖面，只有海平面水体可能漫进岸边低坑。
        // 多源广度优先搜索，每一层前进一格。不穿过高地、岩浆或对角缝隙。
        int end = 0;
        for (int i = 0; i < n; i++)
        {
            if (top[i] > NoWater && yGrid[i] >= top[i]) top[i] = NoWater;
            else if (top[i] == SeaLevel) queue[end++] = i;
        }
        int first = 0, reach = WaterSpreadBlocks / Math.Max(1, blocksPerTile);
        for (int d = 0; d < reach && first < end; d++)
        {
            int stop = end;
            while (first < stop)
            {
                int i = queue[first++], x = i % mapW;
                for (int dir = 0; dir < 4; dir++)
                {
                    int j = WaterNeighbor(i, x, dir, mapW, n);
                    if (j < 0 || top[j] != NoWater || yGrid[j] >= SeaLevel) continue;
                    top[j] = SeaLevel;
                    queue[end++] = j;
                }
            }
        }
        for (int i = 0; i < n; i++)
            if (top[i] == lava) top[i] = NoWater;
        AddStreams(top, tileKindIdx, kinds, yGrid, mapW, n, blocksPerTile, queue);
        return top;
    }

    // 湖盆先按出口蓄水。未蓄水的窄河与入海口浅滩可按河床局部高度形成溪流。
    private static void AddStreams(short[] top, byte[] tiles, string[] kinds, float[] bed,
        int w, int n, int scale, int[] queue)
    {
        int count = 0, step = Math.Max(1, scale / 2);
        for (int i = w; i < n - w; i++)
        {
            if (top[i] > SeaLevel || bed[i] < SeaLevel - 1.5f || !WaterCell(tiles, kinds, i)) continue;
            int x = i % w;
            if (x == 0 || x == w - 1 || !NarrowChannel(tiles, kinds, i, x, w, n)) continue;
            int level = (int)Math.Floor(bed[i] + 2.5f);
            bool rising = false;
            for (int dir = 0; dir < 4; dir++)
            {
                int j = WaterNeighbor(i, x, dir, w, n);
                if (!WaterCell(tiles, kinds, j)) level = Math.Min(level, (int)Math.Floor(bed[j]));
                else if (bed[j] < SeaLevel) level = Math.Min(level, SeaLevel + step);
                else rising = true;
            }
            if (top[i] == SeaLevel && !rising) continue;
            if (level <= bed[i] + .5f || level <= top[i]) continue;
            top[i] = (short)level;
            queue[count++] = i;
        }
        // 保留陡坎作分水岭。先标记高侧再清除，避免从地图两端扫描得到不同的河道。
        for (int k = 0; k < count; k++)
        {
            int i = queue[k], x = i % w;
            for (int dir = 0; dir < 4; dir++)
            {
                int other = top[WaterNeighbor(i, x, dir, w, n)];
                if (other == 0 || top[i] - other <= step) continue;
                queue[k] = ~i;
                break;
            }
        }
        for (int k = 0; k < count; k++)
            if (queue[k] < 0) top[~queue[k]] = NoWater;
    }

    // 水位最多到最低岸顶下方一个方块，不能低于已经经过的出口。
    private static int SpillLevel(float bed, int level)
    {
        return Math.Min(MinY + Height - 1, Math.Max(level, (int)Math.Floor(bed) - 1));
    }

    private static int WaterNeighbor(int i, int x, int dir, int w, int n)
    {
        switch (dir)
        {
            case 0: return x > 0 ? i - 1 : -1;
            case 1: return x + 1 < w ? i + 1 : -1;
            case 2: return i >= w ? i - w : -1;
            default: return i < n - w ? i + w : -1;
        }
    }

    [ThreadStatic] private static int[] _bufWaterQueue;
    [ThreadStatic] private static int[] _bufWaterHeads;

    private static int[] RentInts(ref int[] buf, int n)
    {
        if (buf == null || buf.Length < n)
        {
            buf = new int[n];
        }
        return buf;
    }

    // ------------------------------------------------------------------
    // 生物群系
    //
    // 群系决定草方块/树叶/水的颜色（客户端按方块所在群系取 tint），
    // 也决定特殊群系的特殊地面。映射表全在 Code/Mc/WbBiome.cs 里，这里只做查询。
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // 区块包体
    // ------------------------------------------------------------------

    public static byte[] Build(
        int cx, int cz,
        int mapW, int mapH,
        byte[] tileKindIdx,
        string[] kinds,
        float[] yGrid,
        int blocksPerTile)
    {
        return Build(cx, cz, mapW, mapH, tileKindIdx, kinds, yGrid, null, null, null, blocksPerTile);
    }

    public static byte[] Build(
        int cx, int cz,
        int mapW, int mapH,
        byte[] tileKindIdx,
        string[] kinds,
        float[] yGrid,
        byte[] props,
        int blocksPerTile)
    {
        return Build(cx, cz, mapW, mapH, tileKindIdx, kinds, yGrid, props, null, null, blocksPerTile);
    }

    /// <summary>
    /// <paramref name="tileBiomeIdx"/> 是每格群系下标，<paramref name="biomeNames"/> 是名字表；
    /// <paramref name="waterTop"/> 是 <see cref="BuildWaterTop"/> 的产物（缺省时退回「低于海平面就算水」）
    /// </summary>
    public static byte[] Build(
        int cx, int cz,
        int mapW, int mapH,
        byte[] tileKindIdx,
        string[] kinds,
        float[] yGrid,
        byte[] props,
        byte[] tileBiomeIdx,
        string[] biomeNames,
        int blocksPerTile,
        short[] waterTop = null, ushort[] architecture = null)
    {
        var b = new MemoryStream(64 * 1024);

        McWire.WriteInt(b, cx);
        McWire.WriteInt(b, cz);

        long[] heightsPacked = BuildHeightmap(cx, cz, mapW, mapH, yGrid, blocksPerTile, waterTop);
        WriteHeightmapsNbt(b, heightsPacked);

        var sections = BuildProjectedSections(cx, cz, mapW, mapH, tileKindIdx, kinds, yGrid, props, tileBiomeIdx, biomeNames, blocksPerTile, waterTop, architecture);
        var chunkData = new MemoryStream(32 * 1024);
        foreach (var sec in sections)
        {
            WriteSection(chunkData, sec);
        }
        byte[] cd = chunkData.ToArray();
        McWire.WriteVarInt(b, cd.Length);
        b.Write(cd, 0, cd.Length);

        McWire.WriteVarInt(b, 0);               // blockEntities

        WriteBitSet(b, allSections: true);      // skyLightMask
        WriteBitSet(b, allSections: false);     // blockLightMask
        WriteBitSet(b, allSections: false);     // emptySkyLightMask
        WriteBitSet(b, allSections: true);      // emptyBlockLightMask

        byte[][] skyLight = BuildSkyLight(sections);
        McWire.WriteVarInt(b, SectionCount);
        for (int i = 0; i < SectionCount; i++)
        {
            McWire.WriteVarInt(b, 2048);
            b.Write(skyLight[i], 0, 2048);
        }

        McWire.WriteVarInt(b, 0);               // blockLight

        return b.ToArray();
    }

    private static readonly Dictionary<long, int> DoorOverrides = new Dictionary<long, int>();
    private static long DoorKey(int x, int y, int z)
    {
        return ((long)(x & 0x3FFFFFF) << 38) | ((long)(z & 0x3FFFFFF) << 12) | (uint)(y & 0xFFF);
    }

    internal static void SetDoorState(int x, int y, int z, int state)
    {
        lock (DoorOverrides) DoorOverrides[DoorKey(x, y, z)] = state;
    }

    private static void ApplyDoorOverrides(Section[] sections, int cx, int cz)
    {
        if (DoorOverrides.Count == 0) return;
        int minX = cx * 16, maxX = minX + 15, minZ = cz * 16, maxZ = minZ + 15;
        lock (DoorOverrides)
        {
            foreach (KeyValuePair<long, int> pair in DoorOverrides)
            {
                long key = pair.Key;
                int x = (int)((key >> 38) & 0x3FFFFFF);
                int z = (int)((key >> 12) & 0x3FFFFFF);
                if ((x & 0x2000000) != 0) x |= ~0x3FFFFFF;
                if ((z & 0x2000000) != 0) z |= ~0x3FFFFFF;
                if (x < minX || x > maxX || z < minZ || z > maxZ) continue;
                SetWorld(sections, cx, cz, x, (int)(key & 0xFFF), z, pair.Value);
            }
        }
    }

    internal sealed class Section
    {
        public ushort[] Blocks = new ushort[4096];
        public int[] Biome = new int[64];
    }

    // Retain the terrain-only entry point for the standalone water and cave probes.
    internal static Section[] BuildSections(
        int cx, int cz, int mapW, int mapH, byte[] tileIdx, string[] kinds, float[] yGrid,
        byte[] props, byte[] tileBiomeIdx, string[] biomeNames, int scale, short[] waterTop)
    {
        return BuildProjectedSections(cx,cz,mapW,mapH,tileIdx,kinds,yGrid,props,tileBiomeIdx,biomeNames,scale,waterTop,null);
    }

    internal static Section[] BuildProjectedSections(
        int cx, int cz, int mapW, int mapH, byte[] tileIdx, string[] kinds, float[] yGrid,
        byte[] props, byte[] tileBiomeIdx, string[] biomeNames, int scale, short[] waterTop, ushort[] architecture = null)
    {
        scale = Math.Max(1, scale);
        var sections = new Section[SectionCount];
        for (int i = 0; i < SectionCount; i++)
        {
            sections[i] = new Section();
        }
        var surfaceY = new int[256];
        var isLiquid = new bool[256];
        var isPadding = new bool[256];
        var canOpenEntrance = new bool[256];

        for (int lz = 0; lz < 16; lz++)
        {
            for (int lx = 0; lx < 16; lx++)
            {
                int wx = cx * 16 + lx;
                int wz = cz * 16 + lz;
                int col = lz * 16 + lx;

                int surface = SurfaceAt(yGrid, mapW, mapH, wx, wz, scale, waterTop);
                bool padding = wx < 0 || wz < 0 || wx >= mapW * scale || wz >= mapH * scale;
                surfaceY[col] = surface;
                isPadding[col] = padding;

                int tx = FloorDiv(wx, scale);
                int tz = FloorDiv(wz, scale);
                string kind = null;
                string biome = null;
                if (tileIdx != null && tx >= 0 && tz >= 0 && tx < mapW && tz < mapH)
                {
                    int ci = tz * mapW + tx;
                    int ti = tileIdx[ci];
                    if (kinds != null && ti >= 0 && ti < kinds.Length)
                    {
                        kind = kinds[ti];
                    }
                    if (tileBiomeIdx != null && biomeNames != null)
                    {
                        int bi = tileBiomeIdx[ci];
                        if (bi >= 0 && bi < biomeNames.Length)
                        {
                            biome = biomeNames[bi];
                        }
                    }
                }

                // 水面表已包含海水能漫入的低坑。
                // 老路径（没传水面表）退回「低于海平面就算水」。
                int wTop = ColumnWaterTop(waterTop, mapW, mapH, wx, wz, scale);
                bool water;
                if (padding)
                {
                    water = true;
                    wTop = SeaLevel;
                }
                else if (waterTop != null)
                {
                    // 插值后的坡地可以高过水面，让岸线从水格内部穿过。
                    water = wTop != NoWater && wTop > surface;
                }
                else
                {
                    water = surface < SeaLevel;     // 老路径：低于海平面就算水
                    wTop = SeaLevel;
                }

                // 道路格：地表就是土径（BlockFor("road")），地上别长草
                bool roadTile = kind != null && kind == "road";

                int surfaceBlock = BlockFor(kind);
                bool lava = surfaceBlock == Blocks.Lava;
                // 岩浆不进水体那套：还按老的「低于海平面就灌到 SeaLevel」
                bool liquid = water || (lava && surface < SeaLevel);
                int liquidTop = water ? wTop : SeaLevel;
                isLiquid[col] = liquid;
                canOpenEntrance[col] = !padding && !liquid && !roadTile && !lava && !IsRock(surfaceBlock)
                    && surfaceBlock != Blocks.Water && surfaceBlock != Blocks.Ice;

                if (water)
                {
                    surfaceBlock = Blocks.Water;    // 河床以上全是水（结冰这一版先当水）
                }
                else
                {
                    // 只有“水面露头”的过渡带才换成沙滩；**岩浆必须保持岩浆**，
                    // 把 Lava 也换成 Sand 会让喷出来的熔岩变成沙子。
                    if (surfaceBlock == Blocks.Water)
                    {
                        surfaceBlock = Blocks.Sand;
                    }
                    else if (surfaceBlock != Blocks.Lava
                             && surface <= SeaLevel + 2
                             && !IsRock(surfaceBlock)
                             && surfaceBlock != Blocks.Snow
                             && surfaceBlock != Blocks.Ice)
                    {
                        surfaceBlock = Blocks.Sand;     // 海岸沙滩带
                    }
                }

                // ---- 群系：一格 WorldBox 决定它底下 4×4 方块的群系 ----
                // 群系容器是 4×4×4，索引 = ((ly*4 + z/4)*4 + x/4)，见 PalettedContainer.Strategy。
                // 这里把一整列（四个 y 单元、24 个 section）都填成地表群系：
                // 草/树叶/水的 tint 只看方块所在位置那一格，而天空和迷雾看的是玩家所在格，两者要一致。
                int biomeId = padding ? WbBiome.Mc.DeepOcean : WbBiome.McId(biome, surfaceBlock);

                // 特殊群系不铺草（冻土→雪、炼狱→黑石、腐化→深板岩…），映射见 WbBiome.Surface
                surfaceBlock = WbBiome.Surface(biome, surfaceBlock);

                int biomeCell = (lz >> 2) * 4 + (lx >> 2);
                for (int s = 0; s < SectionCount; s++)
                {
                    int[] bs = sections[s].Biome;
                    bs[biomeCell] = biomeId;
                    bs[biomeCell + 16] = biomeId;
                    bs[biomeCell + 32] = biomeId;
                    bs[biomeCell + 48] = biomeId;
                }

                Set(sections, MinY, lx, lz, Blocks.Bedrock);
                if (liquid)
                {
                    for (int y = MinY + 1; y < surface; y++)
                    {
                        Set(sections, y, lx, lz, Blocks.Stone);
                    }
                    Set(sections, surface, lx, lz,
                        lava ? Blocks.Basalt
                        : surface >= 55 ? Blocks.Sand : Blocks.Stone);
                    for (int y = surface + 1; y <= liquidTop; y++)
                    {
                        Set(sections, y, lx, lz, lava ? Blocks.Lava : Blocks.Water);
                    }
                }
                else
                {
                    // 岩石材质整列都用石头（山体断面不该露出土层）；
                    // 土质才是“表层 + 4 层土层 + 石头”；岩浆下面是玄武岩
                    bool rock = IsRock(surfaceBlock);
                    int liner = rock ? Blocks.Stone
                              : surfaceBlock == Blocks.Sand ? Blocks.Sand
                              : surfaceBlock == Blocks.Netherrack ? Blocks.Netherrack
                              : surfaceBlock == Blocks.Lava ? Blocks.Basalt
                              : Blocks.Dirt;
                    int soilTop = Math.Max(MinY + 1, surface - 4);
                    for (int y = MinY + 1; y < soilTop; y++)
                    {
                        Set(sections, y, lx, lz, Blocks.Stone);
                    }
                    for (int y = soilTop; y < surface; y++)
                    {
                        Set(sections, y, lx, lz, liner);
                    }
                    Set(sections, surface, lx, lz, surfaceBlock);

                    if (!roadTile && WbBiome.GreenGround(surfaceBlock) && Hash2(wx, wz, 0x1234) % 11 == 0)
                    {
                        Set(sections, surface + 1, lx, lz, Blocks.ShortGrass);
                    }

                    // ---- 地物（WorldBox 的建筑）砌成纯方块结构 ----

                }
            }
        }

        // 地下洞穴雕刻：在铺完实体柱之后、地物落位之前执行，不破坏地表与建筑
        McCaveGenerator.CarveChunk(sections, cx, cz, mapW, mapH, yGrid, scale, props, surfaceY, isLiquid, isPadding, canOpenEntrance);

        // 地形铺完之后，一次性砌出本区块范围内的地物（树/火山…）
        PropRegistry.StampChunk(sections, cx, cz, mapW, mapH, props, tileBiomeIdx, biomeNames, yGrid, scale, architecture, waterTop);
        ApplyDoorOverrides(sections, cx, cz);

        return sections;
    }

    public static int[] DebugSectionCounts(
        int cx, int cz, int mapW, int mapH, byte[] tileIdx, string[] kinds, float[] yGrid, byte[] props, int scale)
    {
        return DebugSectionCounts(cx, cz, mapW, mapH, tileIdx, kinds, yGrid, props, null, null, scale);
    }

    public static int[] DebugSectionCounts(
        int cx, int cz, int mapW, int mapH, byte[] tileIdx, string[] kinds, float[] yGrid,
        byte[] props, byte[] tileBiomeIdx, string[] biomeNames, int scale, short[] waterTop = null)
    {
        var sections = BuildSections(cx, cz, mapW, mapH, tileIdx, kinds, yGrid, props, tileBiomeIdx, biomeNames, scale, waterTop);
        var counts = new int[SectionCount];
        for (int s = 0; s < SectionCount; s++)
        {
            int n = 0;
            for (int i = 0; i < 4096; i++)
            {
                if (sections[s].Blocks[i] != Blocks.Air) n++;
            }
            counts[s] = n;
        }
        return counts;
    }

    /// <summary>
    /// 把一格 WorldBox 地物铺成方块结构。一格的脚印是 scale×scale 个方块，
    /// 每个方块列独立计算，所以只用「本列在格子里的偏移」决定它是树干、树冠还是火山锥。
    /// </summary>
    /// <summary>按世界坐标写方块（供地物模块使用），越界自动丢弃</summary>
    /// <summary>读世界坐标处的方块；越界返回 -1</summary>
    internal static int GetWorld(Section[] sections, int cx, int cz, int wx, int y, int wz)
    {
        int lx = wx - cx * 16;
        int lz = wz - cz * 16;
        if (lx < 0 || lx > 15 || lz < 0 || lz > 15)
        {
            return -1;
        }
        if (y < MinY || y >= MinY + Height)
        {
            return -1;
        }
        int si = (y - MinY) / 16;
        int ly = (y - MinY) % 16;
        return sections[si].Blocks[(ly * 16 + lz) * 16 + lx];
    }

    internal static void SetWorld(Section[] sections, int cx, int cz, int wx, int y, int wz, int block)
    {
        int lx = wx - cx * 16;
        int lz = wz - cz * 16;
        if (lx < 0 || lx > 15 || lz < 0 || lz > 15)
        {
            return;
        }
        Set(sections, y, lx, lz, block);
    }

    /// <summary>地物用的确定性哈希</summary>
    internal static int Hash(int nx, int nz)
    {
        return Hash2(nx, nz, 0x51ED);
    }
    private static void Set(Section[] sections, int y, int lx, int lz, int block)
    {
        if (y < MinY || y >= MinY + Height)
        {
            return;
        }
        int si = (y - MinY) / 16;
        int ly = (y - MinY) % 16;
        int idx = (ly * 16 + lz) * 16 + lx;
        sections[si].Blocks[idx] = (ushort)block;
    }

    private static void WriteSection(Stream s, Section sec)
    {
        int nonAir = 0;
        for (int i = 0; i < 4096; i++)
        {
            if (sec.Blocks[i] != Blocks.Air)
            {
                nonAir++;
            }
        }
        WriteShort(s, nonAir);

        WritePalettedContainer(s, sec.Blocks, 4096);
        WriteBiomeContainer(s, sec.Biome, 64);
    }

    /// <summary>
    /// 方块调色板容器。严格照 PalettedContainer$Data.write：
    ///   byte bits
    ///   palette.write：varint count + 每个 varint 值（bits=0 时 count 恒为 1）
    ///   varint longCount + long[longCount]
    /// </summary>
    private static void WritePalettedContainer(Stream s, ushort[] data, int count)
    {
        var palette = new List<int>();
        var map = new Dictionary<ushort, int>();
        var indices = new int[count];

        for (int i = 0; i < count; i++)
        {
            ushort v = data[i];
            int p;
            if (!map.TryGetValue(v, out p))
            {
                p = palette.Count;
                palette.Add(v);
                map[v] = p;
            }
            indices[i] = p;
        }

        if (palette.Count == 1)
        {
            s.WriteByte(0);
            McWire.WriteVarInt(s, palette[0]);
            McWire.WriteVarInt(s, 0);
            return;
        }

        int bits = 4;
        while ((1 << bits) < palette.Count)
        {
            bits++;
        }
        if (bits > 8)
        {
            bits = 15;
        }

        s.WriteByte((byte)bits);
        McWire.WriteVarInt(s, palette.Count);
        foreach (int p in palette)
        {
            McWire.WriteVarInt(s, p);
        }

        int perLong = 64 / bits;
        int longs = (count + perLong - 1) / perLong;
        long mask = (1L << bits) - 1;
        var outLongs = new long[longs];
        for (int i = 0; i < count; i++)
        {
            int li = i / perLong;
            int shift = (i % perLong) * bits;
            outLongs[li] |= ((long)indices[i] & mask) << shift;
        }

        McWire.WriteVarInt(s, longs);
        for (int i = 0; i < longs; i++)
        {
            WriteLong(s, outLongs[i]);
        }
    }

    /// <summary>
    /// 群系调色板容器，严格照原版 <c>PalettedContainer.Strategy.SECTION_BIOMES</c> 的写法：
    ///   bits=0            单值调色板（LinearPalette 家族之外），写 varint 1 + varint id + 0 个 long
    ///   bits=1,2,3        最多 2/4/8 个群系，写 count + ids + long[]
    ///   bits=6（>8 个）    全局调色板：**不写 ids**，数组里直接存注册表下标
    /// 客户端 <c>PalettedContainer.read</c> 用 <c>createOrReuseData(bits)</c> 反推存储位数，
    /// 所以位宽必须是上面这几个值之一（4、5 会被当成全局调色板）。
    /// </summary>
    private static void WriteBiomeContainer(Stream s, int[] data, int count)
    {
        var palette = new List<int>();
        var map = new Dictionary<int, int>();
        var indices = new int[count];
        for (int i = 0; i < count; i++)
        {
            int v = data[i];
            int p;
            if (!map.TryGetValue(v, out p))
            {
                p = palette.Count;
                palette.Add(v);
                map[v] = p;
            }
            indices[i] = p;
        }

        int n = palette.Count;
        if (n == 1)
        {
            // SingleValuePalette.write 只写 id，**没有 count**（和方块容器同一条规矩）。
            // 这里多写一个 count 会让每个 section 多 1 字节，客户端从第二个 section 起全部错位，
            // 表现为 chunk 包解析失败 + LinearPalette 越界 + Sodium 建模时 MissingPaletteEntry。
            s.WriteByte(0);
            McWire.WriteVarInt(s, palette[0]);
            McWire.WriteVarInt(s, 0);
            return;
        }

        int bits = n <= 2 ? 1 : n <= 4 ? 2 : n <= 8 ? 3 : 6;
        s.WriteByte((byte)bits);
        if (bits != 6)
        {
            McWire.WriteVarInt(s, n);
            for (int i = 0; i < n; i++)
            {
                McWire.WriteVarInt(s, palette[i]);
            }
        }
        else
        {
            // GlobalPalette：数组里的值就是注册表下标，不再写调色板
            for (int i = 0; i < count; i++)
            {
                indices[i] = data[i];
            }
        }

        int perLong = 64 / bits;
        int longs = (count + perLong - 1) / perLong;
        long mask = (1L << bits) - 1;
        var outLongs = new long[longs];
        for (int i = 0; i < count; i++)
        {
            int li = i / perLong;
            int shift = (i % perLong) * bits;
            outLongs[li] |= ((long)indices[i] & mask) << shift;
        }
        McWire.WriteVarInt(s, longs);
        for (int i = 0; i < longs; i++)
        {
            WriteLong(s, outLongs[i]);
        }
    }

    private static readonly byte[] FullLight = CreateFilledLight(0xFF);
    private static readonly byte[] ZeroLight = CreateFilledLight(0x00);

    private static byte[] CreateFilledLight(byte fill)
    {
        var arr = new byte[2048];
        if (fill != 0)
        {
            for (int i = 0; i < arr.Length; i++) arr[i] = fill;
        }
        return arr;
    }

    private static bool IsSkyTransparent(int block)
    {
        switch (block)
        {
            case Blocks.Air:
            case Blocks.ShortGrass:
            case Blocks.Fern:
            case Blocks.DeadBush:
            case Blocks.Dandelion:
            case Blocks.Poppy:
            case Blocks.BlueOrchid:
            case Blocks.Allium:
            case Blocks.AzureBluet:
            case Blocks.OxeyeDaisy:
            case Blocks.Cornflower:
            case Blocks.LilyOfTheValley:
            case Blocks.Torchflower:
            case Blocks.BrownMushroom:
            case Blocks.RedMushroom:
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// 简易天空光衰减：垂直方向从顶向下遮挡，并在洞口/屋檐边界做轻量 6 邻域扩散。
    /// 地表保持明亮，洞口自然渐暗，深层洞穴为 0。
    /// </summary>
    private static byte[][] BuildSkyLight(Section[] sections)
    {
        var result = new byte[SectionCount][];
        if (!McCaveGenerator.Current.Enabled)
        {
            for (int s = 0; s < SectionCount; s++) result[s] = FullLight;
            return result;
        }

        var light = new byte[Height * 256]; // 索引 = (yOff * 256) + (lz * 16) + lx
        var trans = new bool[Height * 256];
        int minLitY = Height;
        int maxSolidY = -1;

        // 1) 垂直遮挡扫频
        for (int lz = 0; lz < 16; lz++)
        {
            for (int lx = 0; lx < 16; lx++)
            {
                int col = (lz << 4) | lx;
                int cur = 15;
                for (int yOff = Height - 1; yOff >= 0; yOff--)
                {
                    int si = yOff >> 4;
                    int ly = yOff & 15;
                    int blk = sections[si].Blocks[(ly << 8) | col];
                    int idx = (yOff << 8) | col;
                    if (IsSkyTransparent(blk))
                    {
                        trans[idx] = true;
                        light[idx] = (byte)cur;
                        if (cur > 0 && yOff < minLitY) minLitY = yOff;
                    }
                    else if (blk == Blocks.Water || blk == Blocks.Ice)
                    {
                        trans[idx] = true;
                        if (cur > 0) cur = Math.Max(0, cur - 2);
                        light[idx] = (byte)cur;
                        if (cur > 0 && yOff < minLitY) minLitY = yOff;
                        if (yOff > maxSolidY) maxSolidY = yOff;
                    }
                    else
                    {
                        cur = 0;
                        if (yOff > maxSolidY) maxSolidY = yOff;
                    }
                }
            }
        }

        // 2) 仅在边界处做轻量 BFS 扩散（让洞口形成平滑渐暗）
        if (maxSolidY >= 0 && minLitY <= maxSolidY)
        {
            int yLo = Math.Max(0, minLitY - 1);
            int yHi = Math.Min(Height - 1, maxSolidY + 1);
            var queue = new Queue<int>(256);

            for (int yOff = yLo; yOff <= yHi; yOff++)
            {
                int yBase = yOff << 8;
                for (int lz = 0; lz < 16; lz++)
                {
                    int rowBase = yBase | (lz << 4);
                    for (int lx = 0; lx < 16; lx++)
                    {
                        int idx = rowBase | lx;
                        byte lv = light[idx];
                        if (!trans[idx] || lv <= 1) continue;
                        int need = lv - 1;
                        if ((lx > 0 && trans[idx - 1] && light[idx - 1] < need)
                            || (lx < 15 && trans[idx + 1] && light[idx + 1] < need)
                            || (lz > 0 && trans[idx - 16] && light[idx - 16] < need)
                            || (lz < 15 && trans[idx + 16] && light[idx + 16] < need)
                            || (yOff > 0 && trans[idx - 256] && light[idx - 256] < need)
                            || (yOff < Height - 1 && trans[idx + 256] && light[idx + 256] < need))
                        {
                            queue.Enqueue(idx);
                        }
                    }
                }
            }

            while (queue.Count > 0)
            {
                int idx = queue.Dequeue();
                int next = light[idx] - 1;
                if (next <= 0) continue;

                int lx = idx & 15;
                int lz = (idx >> 4) & 15;
                int yOff = idx >> 8;

                if (lx > 0 && trans[idx - 1] && light[idx - 1] < next) { light[idx - 1] = (byte)next; if (next > 1) queue.Enqueue(idx - 1); }
                if (lx < 15 && trans[idx + 1] && light[idx + 1] < next) { light[idx + 1] = (byte)next; if (next > 1) queue.Enqueue(idx + 1); }
                if (lz > 0 && trans[idx - 16] && light[idx - 16] < next) { light[idx - 16] = (byte)next; if (next > 1) queue.Enqueue(idx - 16); }
                if (lz < 15 && trans[idx + 16] && light[idx + 16] < next) { light[idx + 16] = (byte)next; if (next > 1) queue.Enqueue(idx + 16); }
                if (yOff > 0 && trans[idx - 256] && light[idx - 256] < next) { light[idx - 256] = (byte)next; if (next > 1) queue.Enqueue(idx - 256); }
                if (yOff < Height - 1 && trans[idx + 256] && light[idx + 256] < next) { light[idx + 256] = (byte)next; if (next > 1) queue.Enqueue(idx + 256); }
            }
        }

        // 3) 打包成 2048 字节 nibble 数组（全 15 或全 0 复用共享缓冲）
        for (int s = 0; s < SectionCount; s++)
        {
            int baseIdx = s * 4096;
            bool allFull = true;
            bool allZero = true;
            for (int i = 0; i < 4096; i++)
            {
                byte v = light[baseIdx + i];
                if (v != 15) allFull = false;
                if (v != 0) allZero = false;
                if (!allFull && !allZero) break;
            }
            if (allFull) { result[s] = FullLight; continue; }
            if (allZero) { result[s] = ZeroLight; continue; }

            var buf = new byte[2048];
            for (int i = 0; i < 4096; i += 2)
            {
                buf[i >> 1] = (byte)((light[baseIdx + i] & 0xF) | ((light[baseIdx + i + 1] & 0xF) << 4));
            }
            result[s] = buf;
        }
        return result;
    }

    private static void WriteBitSet(Stream s, bool allSections)
    {
        if (!allSections)
        {
            McWire.WriteVarInt(s, 0);
            return;
        }
        McWire.WriteVarInt(s, 1);
        WriteLong(s, (1L << SectionCount) - 1);
    }

    private static long[] BuildHeightmap(
        int cx, int cz, int mapW, int mapH, float[] yGrid, int scale, short[] waterTop)
    {
        scale = Math.Max(1, scale);
        var cols = new int[256];
        for (int lz = 0; lz < 16; lz++)
        {
            for (int lx = 0; lx < 16; lx++)
            {
                int wx = cx * 16 + lx;
                int wz = cz * 16 + lz;
                int top = SurfaceAt(yGrid, mapW, mapH, wx, wz, scale, waterTop);
                int wTop = ColumnWaterTop(waterTop, mapW, mapH, wx, wz, scale);
                if (wTop != NoWater)
                {
                    top = Math.Max(wTop, top);      // 水列最高点是水面
                }
                else if (top < SeaLevel)
                {
                    top = SeaLevel;                     // 岩浆湖列最高点是岩浆面
                }
                cols[lz * 16 + lx] = top + 1 - MinY;
            }
        }

        var longs = new long[37];
        for (int i = 0; i < 256; i++)
        {
            longs[i / 7] |= ((long)(cols[i] & 0x1FF)) << ((i % 7) * 9);
        }
        return longs;
    }

    private static void WriteHeightmapsNbt(Stream s, long[] packed)
    {
        var inner = new MemoryStream();
        WriteLongArrayTag(inner, "MOTION_BLOCKING", packed);
        WriteLongArrayTag(inner, "WORLD_SURFACE", packed);
        byte[] body = inner.ToArray();

        s.WriteByte(10);                        // TAG_Compound
        s.Write(body, 0, body.Length);          // 网络 NBT：无长度前缀
        s.WriteByte(0);                         // TAG_End
    }

    private static void WriteLongArrayTag(Stream s, string name, long[] values)
    {
        s.WriteByte(12);                        // TAG_Long_Array
        WriteShort(s, name.Length);
        foreach (char c in name)
        {
            s.WriteByte((byte)c);
        }
        McWire.WriteInt(s, values.Length);       // NBT 数组长度定长 int
        foreach (long v in values)
        {
            WriteLong(s, v);
        }
    }

    private static void WriteShort(Stream s, int v)
    {
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    private static void WriteLong(Stream s, long v)
    {
        for (int i = 7; i >= 0; i--)
        {
            s.WriteByte((byte)(v >> (i * 8)));
        }
    }

    private static int FloorDiv(int a, int b)
    {
        int q = a / b;
        if ((a % b != 0) && ((a < 0) != (b < 0))) q--;
        return q;
    }

    /// <summary>WorldBox 格子坐标 → MC 区块坐标</summary>
    public static void ChunkOf(int tileX, int tileY, int scale, out int cx, out int cz)
    {
        if (scale < 1)
        {
            scale = 1;
        }
        cx = FloorDiv(tileX * scale, 16);
        cz = FloorDiv(tileY * scale, 16);
    }

    /// <summary>区块 key（和 McServer 里的一致）</summary>
    public static long ChunkKey(int cx, int cz)
    {
        return ((long)cx << 32) | (uint)cz;
    }

    private static int Hash2(int x, int z, int salt)
    {
        unchecked
        {
            uint h = (uint)(x * 0x9E3779B1) ^ (uint)(z * 0x85EBCA6B) ^ (uint)salt;
            h ^= h >> 15;
            h *= 0x2545F491;
            h ^= h >> 13;
            return (int)(h & 0x7FFFFFFF);
        }
    }
}
