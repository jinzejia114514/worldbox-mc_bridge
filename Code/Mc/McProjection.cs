using System;
using System.IO;

/// <summary>一次发布的投影参数。各连接使用同一套坐标，改动只在服务器空闲时生效。</summary>
internal sealed class McProjection
{
    internal const int MinScale = 4, MaxScale = 32, MinBed = 1, MaxLand = 240;
    internal const int WaterLine = 63;
    internal static readonly string[] Names = { "深海", "近海", "浅水", "沙滩", "低地", "高地", "丘陵", "山地", "山峰" };
    internal static readonly McProjection Default = new McProjection(4, new[] { 30, 40, 55, 64, 66, 72, 92, 101, 115 });
    private static volatile McProjection _current = Default;
    internal static McProjection Current { get { return _current; } }
    internal static void Publish(McProjection value) { _current = value ?? Default; }

    internal readonly int Scale;
    internal readonly string CacheKey;
    private readonly int[] _levels;
    private readonly int[] _minY = new int[MaxLand + 1], _maxY = new int[MaxLand + 1];
    internal int DeepBed { get { return _levels[0]; } }
    internal int[] CopyLevels() { return (int[])_levels.Clone(); }
    internal readonly float[] Anchors, Slopes;

    internal static int Minimum(int[] levels, int i)
    {
        return i == 0 ? MinBed : i == 3 ? WaterLine + 1 : levels[i - 1];
    }

    internal static int Maximum(int[] levels, int i)
    {
        return i == 2 ? WaterLine - 1 : i == Names.Length - 1 ? MaxLand : levels[i + 1];
    }

    internal McProjection(int scale, int[] levels)
    {
        if (scale < MinScale || scale > MaxScale) throw new InvalidDataException("边长倍率应为 4–32 的整数。");
        if (levels == null || levels.Length != Names.Length) throw new InvalidDataException("需要九档地形海拔。");
        Scale = scale;
        _levels = (int[])levels.Clone();
        for (int i = 0; i < levels.Length; i++)
        {
            if (levels[i] < Minimum(levels, i) || levels[i] > Maximum(levels, i))
                throw new InvalidDataException(Names[i] + "的海拔越界，请检查海平面及相邻档位。");
        }
        // 海岸两侧分开插值。山峰末端保留原曲线的 13 格起伏，并限制最高地表。
        Anchors = new float[] { levels[0], levels[1], levels[2], WaterLine - 1, levels[3], levels[4],
            levels[5], levels[6], levels[7], levels[8], Math.Min(MaxLand, levels[8] + 13) };
        Slopes = McChunkBody.BuildTangents(Anchors);
        CacheKey = "s" + scale + "_y" + string.Join("_", levels);
        // 平滑后和方块列插值后都钳回当前段。相同起点只共用一个高度，避免低档反超高档。
        for (int i = 0; i < levels.Length; i++)
        {
            int lo = levels[i], hi = Upper(i);
            if (i > 0 && lo == levels[i - 1]) hi = lo;
            for (int y = lo; y <= hi; y++) { _minY[y] = lo; _maxY[y] = hi; }
        }
    }

    private int Upper(int i)
    {
        if (i == 2) return WaterLine - 1;
        if (i == 8) return (int)Anchors[10];
        return Math.Max(_levels[i], _levels[i + 1] - 1);
    }

    internal float ClampTile(int band, float y)
    {
        int lo = _levels[band];
        if (band > 0 && _levels[band - 1] == lo) return lo;
        return Math.Max(lo, Math.Min(Upper(band), y));
    }

    internal int ClampColumn(float tileHeight, int y)
    {
        int i = (int)tileHeight;
        if (i < MinBed || i > MaxLand || _minY[i] == 0) return y;
        return Math.Max(_minY[i], Math.Min(_maxY[i], y));
    }
}

/// <summary>原图固定为 [0, W*S) × [0, H*S)。以原图中心为中心，将短边向两侧等量补海。</summary>
internal struct McWorldBounds
{
    internal readonly int Width, Depth, Side;
    internal readonly int MinChunkX, MaxChunkX, MinChunkZ, MaxChunkZ;
    internal double MinX { get { return (Width - Side) * 0.5; } }
    internal double MinZ { get { return (Depth - Side) * 0.5; } }

    internal McWorldBounds(int w, int h, int scale)
    {
        Width = checked(w * scale);
        Depth = checked(h * scale);
        Side = Math.Max(Width, Depth);
        MinChunkX = (int)Math.Floor((Width - Side) / 32.0);
        MinChunkZ = (int)Math.Floor((Depth - Side) / 32.0);
        MaxChunkX = (int)Math.Ceiling((Width + Side) / 32.0) - 1;
        MaxChunkZ = (int)Math.Ceiling((Depth + Side) / 32.0) - 1;
    }

    internal bool InMap(double x, double z) { return x >= 0 && z >= 0 && x < Width && z < Depth; }
    internal bool InSquare(double x, double z) { return x >= MinX && z >= MinZ && x < MinX + Side && z < MinZ + Side; }
    internal bool IncludesChunk(int cx, int cz)
    {
        return cx >= MinChunkX && cx <= MaxChunkX && cz >= MinChunkZ && cz <= MaxChunkZ;
    }
}
