using System;

/// <summary>
/// 洞穴生成配置（不可变快照，可安全跨线程读取）。
/// 对应 <c>bridge.json</c> 中的 <c>Caves</c> 字段。
/// </summary>
internal sealed class McCaveSettings
{
    public static readonly McCaveSettings Default = new McCaveSettings(true, 1337, true);

    public readonly bool Enabled;
    public readonly int Seed;
    public readonly bool Entrances;
    public readonly int ConfigHash;

    public McCaveSettings(bool enabled, int seed, bool entrances)
    {
        Enabled = enabled;
        Seed = seed;
        Entrances = entrances;
        unchecked
        {
            int h = enabled ? 17 : 31;
            h = h * 31 + seed;
            h = h * 31 + (entrances ? 1 : 0);
            ConfigHash = h;
        }
    }
}

/// <summary>
/// 基于 3D 柏林噪声（Perlin Noise）的地下洞穴雕刻器。
///
/// 设计原则：
/// - 纯 C#、无 Unity 依赖、线程安全，Java 与基岩版共用 <c>McChunkBody.BuildSections</c> 入口；
/// - 严格以 WorldBox 地表为权威：默认在陆地地表下保留保护层，水体/岩浆列保留更厚保护层；
/// - 仅在远离水体、道路、岩石山地和建筑地物的陆地上，通过低频噪声偶发少量天然洞口；
/// - 采用 4×4×4 粗网格采样 + 三线性插值（与 Minecraft 原版密度场一致），降低推块开销。
/// </summary>
internal static class McCaveGenerator
{
    // 洞穴形态参数（意面隧道 + 奶酪溶洞）
    private const double SpaghettiScale = 0.038;
    private const double SpaghettiYScale = 0.056;
    private const double SpaghettiThresholdSq = 0.022;

    private const double CheeseScale = 0.019;
    private const double CheeseYScale = 0.032;
    private const double CheeseThreshold = -0.36;

    // 保护层与地表开口参数
    private const int LandRoof = 5;       // 陆地默认保留 5 格顶棚
    private const int LiquidRoof = 8;     // 水体/岩浆列保留更厚顶棚，避免倒灌
    private const int EntranceCell = 48;  // 洞口候选网格步长（方块），值越大越稀疏
    private const int EntranceMinClearY = 3; // 洞口中心须高出水平面的安全余量
    private const int EntranceMaxDepth = 26; // 天然洞口竖/斜井最大贯通深度

    // 4×4×4 粗网格（16×16×H 的区块 => 5×5 个水平采样点，垂直按 4 格一档）
    private const int Step = 4;
    private const int GridXZ = 16 / Step + 1; // 5

    private static volatile McCaveSettings _current = McCaveSettings.Default;
    private static volatile PerlinTable _table = new PerlinTable(McCaveSettings.Default.Seed);

    internal static McCaveSettings Current { get { return _current; } }

    internal static void Publish(McCaveSettings settings)
    {
        McCaveSettings next = settings ?? McCaveSettings.Default;
        if (_table == null || _table.Seed != next.Seed)
        {
            _table = new PerlinTable(next.Seed);
        }
        _current = next;
    }

    /// <summary>
    /// 在已铺好实体柱的区块上雕刻地下洞穴。
    /// 调用时机：<c>BuildSections</c> 填完地表与衬垫之后、<c>PropRegistry.StampChunk</c> 之前。
    /// </summary>
    internal static void CarveChunk(
        McChunkBody.Section[] sections,
        int cx, int cz,
        int mapW, int mapH,
        float[] yGrid,
        int scale,
        byte[] props,
        int[] surfaceY,
        bool[] isLiquid,
        bool[] isPadding,
        bool[] canOpenEntrance)
    {
        McCaveSettings cfg = _current;
        if (!cfg.Enabled)
        {
            return;
        }

        PerlinTable perm = _table;
        int worldBaseX = cx * 16;
        int worldBaseZ = cz * 16;

        // 计算本区块需要雕刻的最高 Y（加速：避免扫到高空）
        int maxCarveY = McChunkBody.MinY;
        for (int i = 0; i < 256; i++)
        {
            if (isPadding[i]) continue;
            int roof = isLiquid[i] ? LiquidRoof : LandRoof;
            int cap = surfaceY[i] - roof;
            if (cap > maxCarveY)
            {
                maxCarveY = cap;
            }
        }
        if (maxCarveY <= McChunkBody.MinY + 1)
        {
            return;
        }

        int minY = McChunkBody.MinY + 1; // 保留 y = -64 基岩
        int maxY = Math.Min(McChunkBody.MinY + McChunkBody.Height - 2, maxCarveY);
        // 插值会读取 gy 与 gy + 1，网格需比最高可雕刻格多留一层上界采样点
        int gridYCount = ((maxY - McChunkBody.MinY) / Step) + 2;

        // 4×4×4 密度场缓存：true/false 连续值（< 0 表示洞穴空气）
        // Spaghetti 密度 = n1^2 + n2^2 - threshold；Cheese 密度 = n3 - threshold
        // 这里合并存单个浮点场：值 < 0 则挖空
        float[] density = new float[GridXZ * GridXZ * gridYCount];
        for (int gz = 0; gz < GridXZ; gz++)
        {
            int wz = worldBaseZ + gz * Step;
            for (int gx = 0; gx < GridXZ; gx++)
            {
                int wx = worldBaseX + gx * Step;
                int baseCol = (gz * GridXZ + gx) * gridYCount;
                for (int gy = 0; gy < gridYCount; gy++)
                {
                    int wy = McChunkBody.MinY + gy * Step;

                    // 1) 意面洞穴（两条正交扰动噪声的平方和）
                    double n1 = perm.Noise3D(wx * SpaghettiScale, wy * SpaghettiYScale, wz * SpaghettiScale);
                    double n2 = perm.Noise3D(wx * SpaghettiScale + 31.7, wy * SpaghettiYScale - 17.3, wz * SpaghettiScale + 53.1);
                    double spaghetti = (n1 * n1 + n2 * n2) - SpaghettiThresholdSq;

                    // 2) 奶酪溶洞（低频大腔体，在地下中深层更明显）
                    double n3 = perm.Noise3D(wx * CheeseScale - 91.2, wy * CheeseYScale + 44.8, wz * CheeseScale - 19.6);
                    // 靠近地表（y > 32）逐步抑制大型奶酪洞，避免浅层塌成一片
                    double cheeseBias = wy > 32 ? (wy - 32) * 0.012 : 0.0;
                    double cheese = (n3 + cheeseBias) - CheeseThreshold;

                    // 归一化到同一个“< 0 即挖空”的标量场，保留意面与奶酪的平滑边界
                    double spNorm = spaghetti / 0.025;
                    double chNorm = cheese / 0.16;
                    density[baseCol + gy] = (float)Math.Min(spNorm, chNorm);
                }
            }
        }

        // 逐列插值雕刻（仅在可雕刻高度内）
        for (int lz = 0; lz < 16; lz++)
        {
            int gz = lz >> 2;
            float fz = (lz & 3) * 0.25f;
            for (int lx = 0; lx < 16; lx++)
            {
                int col = lz * 16 + lx;
                if (isPadding[col]) continue;

                int surf = surfaceY[col];
                int roof = isLiquid[col] ? LiquidRoof : LandRoof;
                int top = Math.Min(maxY, surf - roof);
                if (top < minY) continue;

                int gx = lx >> 2;
                float fx = (lx & 3) * 0.25f;

                int c00 = (gz * GridXZ + gx) * gridYCount;
                int c10 = (gz * GridXZ + gx + 1) * gridYCount;
                int c01 = ((gz + 1) * GridXZ + gx) * gridYCount;
                int c11 = ((gz + 1) * GridXZ + gx + 1) * gridYCount;

                for (int y = minY; y <= top; y++)
                {
                    int offY = y - McChunkBody.MinY;
                    int gy = offY >> 2;
                    float fy = (offY & 3) * 0.25f;

                    float d000 = density[c00 + gy];
                    float d100 = density[c10 + gy];
                    float d010 = density[c01 + gy];
                    float d110 = density[c11 + gy];
                    float d001 = density[c00 + gy + 1];
                    float d101 = density[c10 + gy + 1];
                    float d011 = density[c01 + gy + 1];
                    float d111 = density[c11 + gy + 1];

                    float x00 = d000 + (d100 - d000) * fx;
                    float x10 = d010 + (d110 - d010) * fx;
                    float x01 = d001 + (d101 - d001) * fx;
                    float x11 = d011 + (d111 - d011) * fx;

                    float y0 = x00 + (x10 - x00) * fz;
                    float y1 = x01 + (x11 - x01) * fz;

                    float d = y0 + (y1 - y0) * fy;
                    if (d < 0f)
                    {
                        SetBlock(sections, y, lx, lz, McChunkBody.Blocks.Air);
                    }
                }
            }
        }

        // 偶发少量天然洞口（仅在符合条件的陆地区域）
        if (cfg.Entrances)
        {
            CarveEntrances(sections, perm, cfg.Seed, worldBaseX, worldBaseZ, mapW, mapH, yGrid, scale, props, surfaceY, isLiquid, isPadding, canOpenEntrance);
        }
    }

    private static void CarveEntrances(
        McChunkBody.Section[] sections,
        PerlinTable perm,
        int seed,
        int worldBaseX, int worldBaseZ,
        int mapW, int mapH,
        float[] yGrid,
        int scale,
        byte[] props,
        int[] surfaceY,
        bool[] isLiquid,
        bool[] isPadding,
        bool[] canOpenEntrance)
    {
        // 只检查可能影响当前区块的洞口候选格（扩 1 格覆盖斜井偏移）
        int cellMinX = FloorDiv(worldBaseX - 12, EntranceCell);
        int cellMaxX = FloorDiv(worldBaseX + 27, EntranceCell);
        int cellMinZ = FloorDiv(worldBaseZ - 12, EntranceCell);
        int cellMaxZ = FloorDiv(worldBaseZ + 27, EntranceCell);

        for (int cz = cellMinZ; cz <= cellMaxZ; cz++)
        {
            for (int cx = cellMinX; cx <= cellMaxX; cx++)
            {
                uint h = HashCell(cx, cz, seed ^ 0x51A7);
                // 约 28% 的 48×48 候选区尝试开一个天然洞口 -> 稀疏自然分布
                if ((h % 100u) >= 28u)
                {
                    continue;
                }

                int ex = cx * EntranceCell + 8 + (int)((h >> 8) % (uint)(EntranceCell - 16));
                int ez = cz * EntranceCell + 8 + (int)((h >> 16) % (uint)(EntranceCell - 16));

                // 跨区块统一的洞口中心安全性与高度判定，避免区块边界接缝
                if (ex < 0 || ez < 0 || ex >= mapW * scale || ez >= mapH * scale)
                {
                    continue;
                }
                if (HasNearbyProp(ex, ez, mapW, mapH, scale, props))
                {
                    continue;
                }
                int startY = McChunkBody.SurfaceAt(yGrid, mapW, mapH, ex, ez, scale);
                if (startY < McChunkBody.SeaLevel + EntranceMinClearY)
                {
                    continue;
                }
                // 如果中心恰好在本区块内，再确认中心本身不是液体/道路/岩石
                if (ex >= worldBaseX && ex < worldBaseX + 16 && ez >= worldBaseZ && ez < worldBaseZ + 16)
                {
                    int centerCol = (ez - worldBaseZ) * 16 + (ex - worldBaseX);
                    if (isPadding[centerCol] || isLiquid[centerCol] || !canOpenEntrance[centerCol])
                    {
                        continue;
                    }
                }

                // 斜井方向：向随机方向略微倾斜，更像自然山洞口而非纯直井
                double angle = ((h >> 24) & 0xFF) / 256.0 * (Math.PI * 2.0);
                double driftX = Math.Cos(angle) * 0.42;
                double driftZ = Math.Sin(angle) * 0.42;
                double baseRadius = 2.0 + ((h >> 4) & 0x3) * 0.35; // 半径约 2.0 ~ 3.05

                int rCeil = (int)Math.Ceiling(baseRadius) + 1;
                for (int step = 0; step <= EntranceMaxDepth; step++)
                {
                    double fx = ex + driftX * step;
                    double fz = ez + driftZ * step;
                    int fy = startY - step;
                    if (fy <= McChunkBody.MinY + 2)
                    {
                        break;
                    }

                    // 轻微扰动半径，让洞壁不那么规则
                    double warp = perm.Noise3D(fx * 0.14, fy * 0.14, fz * 0.14) * 0.7;
                    double r = Math.Max(1.4, baseRadius + warp);
                    double rSq = r * r;

                    int minX = Math.Max(worldBaseX, (int)Math.Floor(fx) - rCeil);
                    int maxX = Math.Min(worldBaseX + 15, (int)Math.Ceiling(fx) + rCeil);
                    int minZ = Math.Max(worldBaseZ, (int)Math.Floor(fz) - rCeil);
                    int maxZ = Math.Min(worldBaseZ + 15, (int)Math.Ceiling(fz) + rCeil);

                    for (int wz = minZ; wz <= maxZ; wz++)
                    {
                        int lz = wz - worldBaseZ;
                        double dz = wz - fz;
                        for (int wx = minX; wx <= maxX; wx++)
                        {
                            int lx = wx - worldBaseX;
                            int col = lz * 16 + lx;
                            if (isPadding[col] || isLiquid[col])
                            {
                                continue;
                            }
                            if (step <= 4 && !canOpenEntrance[col])
                            {
                                continue;
                            }
                            double dx = wx - fx;
                            if (dx * dx + dz * dz > rSq)
                            {
                                continue;
                            }
                            if (fy <= surfaceY[col])
                            {
                                SetBlock(sections, fy, lx, lz, McChunkBody.Blocks.Air);
                                // 顺带清掉地表上一格的杂草，避免草漂浮在洞口上
                                if (fy == surfaceY[col] && fy + 1 < McChunkBody.MinY + McChunkBody.Height)
                                {
                                    int above = GetBlock(sections, fy + 1, lx, lz);
                                    if (above == McChunkBody.Blocks.ShortGrass)
                                    {
                                        SetBlock(sections, fy + 1, lx, lz, McChunkBody.Blocks.Air);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private static bool HasNearbyProp(int ex, int ez, int mapW, int mapH, int scale, byte[] props)
    {
        if (props == null || mapW <= 0 || mapH <= 0)
        {
            return false;
        }
        int tx = FloorDiv(ex, Math.Max(1, scale));
        int tz = FloorDiv(ez, Math.Max(1, scale));
        for (int dz = -1; dz <= 1; dz++)
        {
            int nz = tz + dz;
            if (nz < 0 || nz >= mapH) continue;
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = tx + dx;
                if (nx < 0 || nx >= mapW) continue;
                if (props[nz * mapW + nx] != 0)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static int GetBlock(McChunkBody.Section[] sections, int y, int lx, int lz)
    {
        int si = (y - McChunkBody.MinY) / 16;
        int ly = (y - McChunkBody.MinY) % 16;
        return sections[si].Blocks[(ly * 16 + lz) * 16 + lx];
    }

    private static void SetBlock(McChunkBody.Section[] sections, int y, int lx, int lz, int block)
    {
        int si = (y - McChunkBody.MinY) / 16;
        int ly = (y - McChunkBody.MinY) % 16;
        sections[si].Blocks[(ly * 16 + lz) * 16 + lx] = (ushort)block;
    }

    private static int FloorDiv(int a, int b)
    {
        int q = a / b;
        if ((a % b != 0) && ((a < 0) != (b < 0))) q--;
        return q;
    }

    private static uint HashCell(int x, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 0x9E3779B1) ^ (uint)(z * 0x85EBCA6B) ^ (uint)seed;
            h ^= h >> 15;
            h *= 0x2545F491;
            h ^= h >> 13;
            return h;
        }
    }

    /// <summary>
    /// 改进版 Ken Perlin 3D 梯度噪声，无外部依赖、线程安全（置换表构建后只读）。
    /// </summary>
    private sealed class PerlinTable
    {
        internal readonly int Seed;
        private readonly byte[] _p = new byte[512];

        internal PerlinTable(int seed)
        {
            Seed = seed;
            var basePerm = new byte[256];
            for (int i = 0; i < 256; i++) basePerm[i] = (byte)i;

            // Fisher-Yates 洗牌（确定性）
            uint state = (uint)(seed ^ 0x6D2B79F5);
            for (int i = 255; i > 0; i--)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                int j = (int)(state % (uint)(i + 1));
                byte tmp = basePerm[i];
                basePerm[i] = basePerm[j];
                basePerm[j] = tmp;
            }
            for (int i = 0; i < 512; i++) _p[i] = basePerm[i & 255];
        }

        internal double Noise3D(double x, double y, double z)
        {
            int xi = (int)Math.Floor(x);
            int yi = (int)Math.Floor(y);
            int zi = (int)Math.Floor(z);

            double xf = x - xi;
            double yf = y - yi;
            double zf = z - zi;

            int X = xi & 255;
            int Y = yi & 255;
            int Z = zi & 255;

            double u = Fade(xf);
            double v = Fade(yf);
            double w = Fade(zf);

            byte[] p = _p;
            int A = p[X] + Y;
            int AA = p[A] + Z;
            int AB = p[A + 1] + Z;
            int B = p[X + 1] + Y;
            int BA = p[B] + Z;
            int BB = p[B + 1] + Z;

            double x1 = Lerp(Grad(p[AA], xf, yf, zf), Grad(p[BA], xf - 1, yf, zf), u);
            double x2 = Lerp(Grad(p[AB], xf, yf - 1, zf), Grad(p[BB], xf - 1, yf - 1, zf), u);
            double y1 = Lerp(x1, x2, v);

            x1 = Lerp(Grad(p[AA + 1], xf, yf, zf - 1), Grad(p[BA + 1], xf - 1, yf, zf - 1), u);
            x2 = Lerp(Grad(p[AB + 1], xf, yf - 1, zf - 1), Grad(p[BB + 1], xf - 1, yf - 1, zf - 1), u);
            double y2 = Lerp(x1, x2, v);

            return Lerp(y1, y2, w);
        }

        private static double Fade(double t)
        {
            return t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
        }

        private static double Lerp(double a, double b, double t)
        {
            return a + t * (b - a);
        }

        private static double Grad(int hash, double x, double y, double z)
        {
            int h = hash & 15;
            double u = h < 8 ? x : y;
            double v = h < 4 ? y : (h == 12 || h == 14 ? x : z);
            return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
        }
    }
}
