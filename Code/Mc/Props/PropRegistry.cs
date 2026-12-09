using System;
using System.Collections.Generic;

/// <summary>
/// 地物铺设入口：把本区块范围内的地物交给对应的 <see cref="IPropBuilder"/>。
/// 编号 → 生成器的映射在 <see cref="PropCatalog"/> 里，这里只管遍历和上下文。
/// </summary>
internal static class PropRegistry
{
    /// <summary>
    /// 砌出落在这个区块里的所有地物。每格地物只调用一次，跨出区块的方块由
    /// PropWriter 裁掉，所以同一格不会被相邻区块重复生成。
    /// </summary>
    public static void StampChunk(McChunkBody.Section[] sections, int cx, int cz,
        int mapW, int mapH, byte[] props, float[] yGrid, int scale)
    {
        StampChunk(sections, cx, cz, mapW, mapH, props, null, null, yGrid, scale);
    }

    public static void StampChunk(McChunkBody.Section[] sections, int cx, int cz,
        int mapW, int mapH, byte[] props, byte[] tileBiomeIdx, string[] biomeNames, float[] yGrid, int scale)
    {
        if (props == null || sections == null || scale < 1)
        {
            return;
        }

        int span = Math.Max(1, 16 / scale);

        // 结构最大 17 格（房子），一格 scale 个方块，所以按 ±5 格扫，保证跨区块的
        // 房子 / 街道在相邻区块里也能被完整砌一遍（SetWorld 自己裁掉区块外的方块）。
        const int Pad = 5;
        int t0x = Math.Max(0, cx * span - Pad);
        int t1x = Math.Min(mapW - 1, cx * span + span + Pad);
        int t0z = Math.Max(0, cz * span - Pad);
        int t1z = Math.Min(mapH - 1, cz * span + span + Pad);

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
                PropCatalog.Entry e;
                if (!PropCatalog.TryGet(code, out e))
                {
                    continue;          // 未登记的编号直接忽略，不影响地形
                }

                string biome = null;
                if (tileBiomeIdx != null && biomeNames != null)
                {
                    int bi = tileBiomeIdx[row + tx];
                    if (bi >= 0 && bi < biomeNames.Length)
                    {
                        biome = biomeNames[bi];
                    }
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
                    Tree = e.Tree,
                    Biome = biome,
                    Code = code,
                    Props = props,
                };
                writer.SetOwner(c);
                e.Builder.Build(writer, c);
            }
        }
    }
}
