using System;
using System.Collections.Generic;

/// <summary>
/// 地物注册表：编号 → 生成器。新增一种地物只需
///   1) 在 PropIds 里加常量
///   2) 写一个 IPropBuilder
///   3) 在 _map 里加一行
/// </summary>
internal static class PropRegistry
{
    private sealed class Entry
    {
        public IPropBuilder Builder;
        public bool Exotic;          // 用深板岩 / 苔藓这类异化材质
    }

    private static readonly Dictionary<byte, Entry> _map = new Dictionary<byte, Entry>
    {
        { PropIds.Oak,     new Entry { Builder = new OakPropBuilder() } },
        { PropIds.Pine,    new Entry { Builder = new OakPropBuilder() } },
        { PropIds.Palm,    new Entry { Builder = new OakPropBuilder() } },
        { PropIds.Exotic,  new Entry { Builder = new OakPropBuilder(), Exotic = true } },
        { PropIds.Volcano, new Entry { Builder = new VolcanoPropBuilder() } },
    };

    public static bool IsProp(byte code)
    {
        return _map.ContainsKey(code);
    }

    /// <summary>
    /// 砌出落在本区块里的所有地物。每棵树只调用一次，跨出区块的方块由 PropWriter 裁掉，
    /// 所以一格地物不会被相邻区块重复生成。
    /// </summary>
    public static void StampChunk(McChunkBody.Section[] sections, int cx, int cz,
        int mapW, int mapH, byte[] props, float[] yGrid, int scale)
    {
        if (props == null || sections == null || scale < 1)
        {
            return;
        }

        int span = Math.Max(1, 16 / scale);
        int t0x = Math.Max(0, cx * span - 3);
        int t1x = Math.Min(mapW - 1, cx * span + span + 3);
        int t0z = Math.Max(0, cz * span - 3);
        int t1z = Math.Min(mapH - 1, cz * span + span + 3);

        var writer = new PropWriter(sections, cx, cz);

        for (int tz = t0z; tz <= t1z; tz++)
        {
            int row = tz * mapW;
            for (int tx = t0x; tx <= t1x; tx++)
            {
                byte code = props[row + tx];
                if (code == PropIds.None)
                {
                    continue;
                }
                Entry e;
                if (!_map.TryGetValue(code, out e))
                {
                    continue;          // 未注册的编号直接忽略，不影响地形
                }

                int centerX = tx * scale + scale / 2;
                int centerZ = tz * scale + scale / 2;
                var c = new PropContext
                {
                    TileX = tx,
                    TileZ = tz,
                    Scale = scale,
                    MapW = mapW,
                    MapH = mapH,
                    Seed = ((uint)(McChunkBody.Hash(tx, tz) & 0x7FFFFFFF)) | 1u,
                    GroundY = McChunkBody.SurfaceAt(yGrid, mapW, mapH, centerX, centerZ, scale),
                    YGrid = yGrid,
                    LogBlock = e.Exotic ? McChunkBody.Blocks.Deepslate : McChunkBody.Blocks.OakLog,
                    LeafBlock = e.Exotic ? McChunkBody.Blocks.Moss : McChunkBody.Blocks.OakLeaves,
                };
                e.Builder.Build(writer, c);
            }
        }
    }
}