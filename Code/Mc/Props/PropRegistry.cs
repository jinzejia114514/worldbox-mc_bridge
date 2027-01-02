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
        int mapW, int mapH, byte[] props, byte[] tileBiomeIdx, string[] biomeNames, float[] yGrid, int scale,
        ushort[] architecture = null, short[] water = null)
    {
        if (props == null || sections == null || scale < 1)
        {
            return;
        }

        // 从方块端点反推覆盖的 tile。倍率不整除 16、超过 16 或区块坐标为负都适用。
        if (cx < 0 || cz < 0 || cx * 16 >= mapW * scale || cz * 16 >= mapH * scale) return;
        int Pad = Math.Max(5, CivDesign.Padding(scale));
        int t0x = Math.Max(0, cx * 16 / scale - Pad);
        int t1x = Math.Min(mapW - 1, (cx * 16 + 15) / scale + Pad);
        int t0z = Math.Max(0, cz * 16 / scale - Pad);
        int t1z = Math.Min(mapH - 1, (cz * 16 + 15) / scale + Pad);

        var writer = new PropWriter(sections, cx, cz);

        // Buildings clear their interiors after trees and ground cover.
        for (int pass = 0; pass < (architecture == null ? 1 : 2); pass++)
        for (int tz = t0z; tz <= t1z; tz++)
        {
            int row = tz * mapW;
            for (int tx = t0x; tx <= t1x; tx++)
            {
                byte code = props[row + tx];
                ushort design = architecture == null ? (ushort)0 : architecture[row + tx];
                if (design != 0)
                {
                    if (pass == 1) CivDesign.Place(writer, design, tx, tz, scale, mapW, mapH, yGrid, props, water, architecture);
                    continue;
                }
                if (pass != 0 || code == PropIds.None)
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
