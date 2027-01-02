using System;
using System.Collections.Generic;

namespace WbMcBridge
{
    /// <summary>
    /// LOD 采样用的**只读视图**：只有服务端线程能碰的纯数据
    /// （`WbFrame` 里的那几个 `byte[]`，加上已经算好的 yGrid），不含任何 Unity 对象。
    ///
    /// 地形一变（帧序号 <see cref="Seq"/> 变了）就由 McServer 重建一份；
    /// 采样出的 section 按 (sectionPos, Seq) 缓存，帧没变就直接复用，不会每 tick 重新编码。
    /// </summary>
    internal sealed class DhLodView
    {
        public int W;
        public int H;

        /// <summary>w*h：材质下标（指向 <see cref="Kinds"/>，等于 `WbFrame.tilesBytes`）</summary>
        public byte[] Tiles;

        /// <summary>材质名表（`WbFrame.kinds`）</summary>
        public string[] Kinds;

        /// <summary>w*h：群系下标（指向 <see cref="BiomeNames"/>，等于 `WbFrame.biomesBytes`）</summary>
        public byte[] Biomes;

        /// <summary>群系名表（`WbFrame.biomes`，WorldBox 的 `biome_xxx`）</summary>
        public string[] BiomeNames;

        /// <summary>w*h：平滑后的 MC 地表 y（`McChunkBody.BuildYGrid` 的产物）</summary>
        public float[] YGrid;

        /// <summary>w*h：每个 tile 的水面 y（`McChunkBody.BuildWaterTop` 的产物，0 = 没水）</summary>
        public short[] WaterTop;

        /// <summary>w*h：WorldBox 原始高度，yGrid 缺失时兜底</summary>
        public byte[] Heights;

        /// <summary>帧序号：地形真的变了才变</summary>
        public long Seq;
        internal byte[] Props;
        internal ushort[] Architecture;

        public bool IsReady
        {
            get { return W > 0 && H > 0 && W * H > 0 && Tiles != null && Kinds != null; }
        }
    }

    /// <summary>
    /// WorldBox 世界 → DH section 的采样器。
    ///
    /// 全部输入都是服务端线程能安全读的数组（<see cref="DhLodView"/>），
    /// **不碰 Unity**，也不做任何跨线程共享的可变状态。
    ///
    /// 几何：一个 tile = `BlocksPerTile`(4) 个方块；帧里行号已经是 MC 的 z
    /// （`WbSnapshot.FrameRow(y) = h-1-y`），所以 tile 下标就是 `z * W + x`，这里不用再翻。
    /// detail 6 时一列 = 1 方块、section = 64×64 方块 = 16×16 tile。
    ///
    /// 地表方块口径跟区块包体保持一致（`McChunkBody.BuildSections`）：
    /// `WbSnapshot.Material()` → `McChunkBody.BlockFor()`，再走水/岸带修正和
    /// `WbBiome.Surface()` 的特殊群系覆盖，最后才折算成 mapping 下标。
    /// </summary>
    internal static partial class DhLodSource
    {
        /// <summary>只按原图尺寸及当前倍率取样，不向外扩展近景补海。</summary>
        public static int BlocksPerTile { get { return McProjection.Current.Scale; } }

        /// <summary>
        /// 每个数据点的厚度（方块）。
        ///
        /// 数据点里 `height` 只占一个 varint，**厚度不改变包体大小**（一列仍然只有一个数据点），
        /// 所以这个常数只按观感挑：16 正好是一个 MC section，DH 把它渲染成一整块实心盒，
        /// 远处看斜坡时崖面够高，不会从侧面/下面看穿到天空；8 在陡坡上会露出缝，
        /// 24 只是让 relMinY 的数值更小，没有任何额外收益。
        /// </summary>
        public const int Thickness = 16;

        // ------------------------------------------------------------------
        // mapping 表（固定一份，id = 材质 * 群系槽位数 + 群系槽位）
        //
        // 每一项是 `<群系>_DH-BSW_<方块状态>`（PROTOCOL-DH §10），**只用原版方块名**，
        // 客户端解析不出来就退化成空气。
        //
        // v1 的取舍：群系只挑 14 个常见 MC 群系做 tint 槽位（DH 只用它给草/水/树叶取色），
        // 表里没有的 mc 群系 id 一律落到 `minecraft:plains`。这样 mapping 表是**固定**的、
        // id 稳定、每张 section 再多 ~10 KB；真要 64 个群系全覆盖也只是把槽位表加长，
        // 但每个 section 的 mapping 会涨到 ~40 KB，远景的收益抵不上带宽。
        // ------------------------------------------------------------------

        private const int MatGrass = 0;
        private const int MatDirt = 1;
        private const int MatCoarseDirt = 2;
        private const int MatClay = 3;
        private const int MatStone = 4;
        private const int MatDeepslate = 5;
        private const int MatGravel = 6;
        private const int MatSand = 7;
        private const int MatSnow = 8;
        private const int MatIce = 9;
        private const int MatWater = 10;
        private const int MatLava = 11;
        private const int MatNetherrack = 12;
        private const int MatBasalt = 13;
        private const int MatMoss = 14;
        private const int MatDirtPath = 15;
        private const int MatAmethyst = 16;
        private const int MatDiamond = 17;
        private const int MatPinkWool = 18;

        /// <summary>方块状态字符串，顺序就是材质下标（`McChunkBody.BlockFor` 的产出全都能落进来）</summary>
        private static readonly string[] MaterialStates =
        {
            "minecraft:grass_block",    //  0 草方块
            "minecraft:dirt",           //  1 泥土
            "minecraft:coarse_dirt",    //  2 粗土（wasteland / tumor / pumpkin）
            "minecraft:clay",           //  3 黏土
            "minecraft:stone",          //  4 石头（山体 / 岩地 / 未知道材质的兜底）
            "minecraft:deepslate",      //  5 深板岩（summit / corrupted / paradox）
            "minecraft:gravel",         //  6 砂砾（采集端目前不会产出，槽位先留着）
            "minecraft:sand",           //  7 沙
            "minecraft:snow_block",     //  8 雪
            "minecraft:ice",            //  9 冰
            "minecraft:water",          // 10 水
            "minecraft:lava",           // 11 岩浆
            "minecraft:netherrack",     // 12 下界岩
            "minecraft:basalt",         // 13 玄武岩（火山 / 岩浆底）
            "minecraft:moss_block",     // 14 苔藓（goo / mushroom / enchanted）
            "minecraft:dirt_path",      // 15 土径（道路）
            "minecraft:amethyst_block", // 16 紫水晶（天堂 / crystal 树冠）
            "minecraft:diamond_block",  // 17 钻石块（结晶群系地面）
            "minecraft:pink_wool",      // 18 粉色羊毛（糖果群系地面）
        };

        /// <summary>群系槽位（DH 只用它取 tint，所以挑的是颜色有区别的那几个）</summary>
        private static readonly string[] BiomeStates =
        {
            "minecraft:plains",         // 0
            "minecraft:snowy_plains",   // 1
            "minecraft:desert",         // 2
            "minecraft:beach",          // 3
            "minecraft:ocean",          // 4
            "minecraft:frozen_ocean",   // 5
            "minecraft:stony_peaks",    // 6
            "minecraft:nether_wastes",  // 7
            "minecraft:dark_forest",    // 8
            "minecraft:swamp",          // 9
            "minecraft:jungle",         // 10
            "minecraft:badlands",       // 11
            "minecraft:mushroom_fields",// 12
            "minecraft:cherry_grove",   // 13
        };

        private const int BiomeCount = 14;

        /// <summary>交给 <see cref="DhLodEncoder.Encode"/> 的 mapping（长度 = 材质数 × 群系槽位数）</summary>
        public static readonly IReadOnlyList<string> Mapping = BuildMapping();

        private static IReadOnlyList<string> BuildMapping()
        {
            var list = new string[MaterialStates.Length * BiomeCount];
            for (int m = 0; m < MaterialStates.Length; m++)
            {
                for (int b = 0; b < BiomeCount; b++)
                {
                    // 群系在前、方块在后，分隔符是 DH 的常量 _DH-BSW_
                    list[(m * BiomeCount) + b] = BiomeStates[b] + "_DH-BSW_" + MaterialStates[m];
                }
            }

            return list;
        }

        // ------------------------------------------------------------------
        // 视图
        // ------------------------------------------------------------------

        /// <summary>从 WbFrame 的那几个字节数组造一份视图（帧本身是只读快照，这里不拷贝）</summary>
        public static DhLodView MakeView(
            int w, int h, byte[] tiles, string[] kinds, byte[] biomes, string[] biomeNames,
            byte[] heights, float[] yGrid, short[] waterTop, long seq)
        {
            return new DhLodView
            {
                W = w,
                H = h,
                Tiles = tiles,
                Kinds = kinds,
                Biomes = biomes,
                BiomeNames = biomeNames,
                Heights = heights,
                YGrid = yGrid,
                WaterTop = waterTop,
                Seq = seq,
            };
        }

        // ------------------------------------------------------------------
        // 采样
        // ------------------------------------------------------------------

        internal static bool IntersectsMap(DhLodView view, long sectionPos)
        {
            int detail = DhLodEncoder.Detail(sectionPos);
            if (view == null || detail < 6 || detail > 30) return false;
            long x = DhLodEncoder.OriginBlockX(sectionPos), z = DhLodEncoder.OriginBlockZ(sectionPos);
            return x >= 0 && z >= 0 && x < (long)view.W * BlocksPerTile && z < (long)view.H * BlocksPerTile;
        }

        /// <summary>给某个 section 造一个采样器（relX/relZ 是 section 内 0~63，x 外层、z 内层）</summary>
        public static DhSampler Sampler(DhLodView view, long sectionPos)
        {
            // Each encoder walks its sampler sequentially. Reuse the five samples for all 4096 columns.
            var scratch=BridgeSettings.DetailedLod && DhLodEncoder.Detail(sectionPos)>6 ? new DhPoint[5] : null;
            return (int relX, int relZ, out DhPoint point) => {
                if(!Sample(view, sectionPos, relX, relZ, scratch, out point)) return false;
                // Coarse sections meet the upper face of the real detail-6 blocks.
                // The legacy surface sampler uses the coordinate of the top block itself.
                if(scratch!=null) point.RelMinY++;
                return true;
            };
        }

        /// <summary>
        /// 采样 section 内第 (relX, relZ) 列。
        ///
        /// 一列覆盖 `1 &lt;&lt; (detail-6)` 个方块：
        ///   * detail 6（远景最细）：一列 = 1 方块，逐方块精确采样；
        ///   * 粗层在精细模式取五点中值，快速模式取西北角，越界再试中心。
        /// </summary>
        private static bool Sample(DhLodView view, long sectionPos, int relX, int relZ, DhPoint[] candidates, out DhPoint point)
        {
            point = default(DhPoint);
            if (!view.IsReady)
            {
                return false;
            }

            int detail = DhLodEncoder.Detail(sectionPos);
            if (detail < 6)
            {
                return false;                       // 协议里不存在比 6 更细的 section
            }

            int step = DhLodEncoder.BlocksPerColumn(detail);
            long bx = DhLodEncoder.OriginBlockX(sectionPos) + ((long)relX * step);
            long bz = DhLodEncoder.OriginBlockZ(sectionPos) + ((long)relZ * step);

            if (step == 1)
            {
                return TryColumn(view, bx, bz, out point);
            }

            if (candidates!=null)
            {
                // Median of centre and four quadrants avoids a fixed north-west sampling bias.
                int q=step/4;
                int edge=step-1-q;
                int n=0;
                for(int i=0;i<5;i++)
                {
                    int dx=i==4?step/2:((i&1)==0?q:edge);
                    int dz=i==4?step/2:((i&2)==0?q:edge);
                    if(!TryColumn(view,bx+dx,bz+dz,out DhPoint item)) continue;
                    int j=n++;
                    while(j>0 && candidates[j-1].RelMinY>item.RelMinY)
                    { candidates[j]=candidates[j-1]; j--; }
                    candidates[j]=item;
                }
                if(n>0) { point=candidates[n/2]; return true; }
            }
            if (TryColumn(view, bx, bz, out point))
            {
                return true;
            }

            int half = step >> 1;
            return TryColumn(view, bx + half, bz + half, out point);
        }

        /// <summary>世界方块坐标 → 地表 y / 材质 / 群系 → 一个 DhPoint；地图外返回 false（空列）</summary>
        private static bool TryColumn(DhLodView view, long bx, long bz, out DhPoint point)
        {
            point = default(DhPoint);

            long mapBlocksX = (long)view.W * BlocksPerTile;
            long mapBlocksZ = (long)view.H * BlocksPerTile;
            if (bx < 0 || bz < 0 || bx >= mapBlocksX || bz >= mapBlocksZ)
            {
                return false;                       // 地图外 / 没有数据的列
            }

            int wx = (int)bx;
            int wz = (int)bz;
            int tx = wx / BlocksPerTile;
            int tz = wz / BlocksPerTile;
            int cell = (tz * view.W) + tx;           // 行号 = MC 的 z，WbSnapshot.FrameRow 已经翻过
            if (cell < 0 || cell >= view.Tiles.Length)
            {
                return false;
            }

            string kind = KindOf(view, cell);
            string biome = BiomeOf(view, cell);

            // 地表方块：先按材质，再按水/岸带修正（和 McChunkBody.BuildSections 完全同口径）
            int surfaceY = SurfaceYAt(view, wx, wz);
            int block = McChunkBody.BlockFor(kind);
            // 与近景共用水面表和逐列修正后的河床。
            int waterTop = McChunkBody.ColumnWaterTop(view.WaterTop, view.W, view.H, wx, wz, BlocksPerTile);
            bool liquid = waterTop != McChunkBody.NoWater && waterTop > surfaceY;
            if (liquid)
            {
                if (block != McChunkBody.Blocks.Lava)
                {
                    block = McChunkBody.Blocks.Water;
                }
            }
            else if (block == McChunkBody.Blocks.Water)
            {
                block = McChunkBody.Blocks.Sand;
            }
            else if (block != McChunkBody.Blocks.Lava
                     && surfaceY <= McChunkBody.SeaLevel + 2
                     && !McChunkBody.IsRock(block)
                     && block != McChunkBody.Blocks.Snow
                     && block != McChunkBody.Blocks.Ice)
            {
                block = McChunkBody.Blocks.Sand;     // 海岸沙滩带
            }

            // 特殊群系的地表覆盖（permafrost→雪、infernal→下界岩…），只改本来是草的格子
            int biomeId = WbBiome.McId(biome, block);
            block = WbBiome.Surface(biome, block);

            // 水：区块包体是「湖底 + 一层石头 + 水柱到水面」，LOD 一列只有一个盒子，
            // 所以把盒子顶部抬到水面 —— 否则远海会比原版水面低十几格，接缝处一个台阶。
            int topY = liquid ? waterTop : surfaceY;

            point.Id = (MaterialOf(block, kind) * BiomeCount) + BiomeSlot(biomeId);
            point.Height = Thickness;
            // 数据点顶部 = 地表方块 y（水面就取海平面）：relMinY + height = 顶部 y（PROTOCOL-DH §6），
            // 盒子从顶部往下铺 Thickness 格
            point.RelMinY = (topY - Thickness) - DhLodEncoder.WorldMinY;

            point.SkyLight = 15;                     // 远景当露天处理，免得远处一片黑
            point.BlockLight = 0;
            return true;
        }

        private static string KindOf(DhLodView view, int cell)
        {
            byte idx = view.Tiles[cell];
            return (view.Kinds != null && idx < view.Kinds.Length) ? view.Kinds[idx] : null;
        }

        private static string BiomeOf(DhLodView view, int cell)
        {
            if (view.Biomes == null || view.BiomeNames == null || cell >= view.Biomes.Length)
            {
                return null;
            }

            byte idx = view.Biomes[cell];
            return idx < view.BiomeNames.Length ? view.BiomeNames[idx] : null;
        }

        /// <summary>
        /// 世界方块坐标的地表 y。优先用已经平滑过的 yGrid（和区块包体同一份高度），
        /// yGrid 没准备好才退回 WorldBox 原始高度。
        /// </summary>
        private static int SurfaceYAt(DhLodView view, int wx, int wz)
        {
            if (view.YGrid != null && view.YGrid.Length >= view.W * view.H)
            {
                return McChunkBody.SurfaceAt(view.YGrid, view.W, view.H, wx, wz, BlocksPerTile, view.WaterTop);
            }

            return McChunkBody.SurfaceAt(wx, wz, view.W, view.H, view.Heights, BlocksPerTile);
        }

        /// <summary>MC 方块 state id → mapping 里的材质下标（BlockFor 的产出全都在表内）</summary>
        private static int MaterialOf(int block, string kind)
        {
            // BlockFor 把 gravel 兜成石头（远景里砂砾和石岸颜色差很多，这里单独给一档）。
            // 采集端目前不会产出这个材质，槽位先留着。
            if (!string.IsNullOrEmpty(kind) && kind.IndexOf("gravel", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return MatGravel;
            }

            switch (block)
            {
                case McChunkBody.Blocks.Grass: return MatGrass;
                case McChunkBody.Blocks.Dirt: return MatDirt;
                case McChunkBody.Blocks.CoarseDirt: return MatCoarseDirt;
                case McChunkBody.Blocks.Clay: return MatClay;
                case McChunkBody.Blocks.Sand: return MatSand;
                case McChunkBody.Blocks.Snow: return MatSnow;
                case McChunkBody.Blocks.Ice: return MatIce;
                case McChunkBody.Blocks.Water: return MatWater;
                case McChunkBody.Blocks.Lava: return MatLava;
                case McChunkBody.Blocks.Magma: return MatLava;
                case McChunkBody.Blocks.Netherrack: return MatNetherrack;
                case McChunkBody.Blocks.Basalt: return MatBasalt;
                case McChunkBody.Blocks.SmoothBasalt: return MatBasalt;
                case McChunkBody.Blocks.Moss: return MatMoss;
                case McChunkBody.Blocks.DirtPath: return MatDirtPath;
                case McChunkBody.Blocks.Deepslate: return MatDeepslate;
                case McChunkBody.Blocks.AmethystBlock: return MatAmethyst;
                case McChunkBody.Blocks.DiamondBlock: return MatDiamond;
                case McChunkBody.Blocks.PinkWool: return MatPinkWool;
                case McChunkBody.Blocks.Stone: return MatStone;
                default: return MatStone;            // 黑石/方解石/未知材质：按石头画，总比空气强
            }
        }

        /// <summary>McChunkBody 的 mc 群系 id → mapping 的群系槽位（表里没有就是 plains）</summary>
        private static int BiomeSlot(int mcBiomeId)
        {
            switch (mcBiomeId)
            {
                case WbBiome.Mc.SnowyPlains: return 1;
                case WbBiome.Mc.IceSpikes: return 1;
                case WbBiome.Mc.Grove: return 1;
                case WbBiome.Mc.Desert: return 2;
                case WbBiome.Mc.Beach: return 3;
                case WbBiome.Mc.StonyShore: return 3;
                case WbBiome.Mc.Ocean: return 4;
                case WbBiome.Mc.FrozenOcean: return 5;
                case WbBiome.Mc.StonyPeaks: return 6;
                case WbBiome.Mc.BasaltDeltas: return 6;
                case WbBiome.Mc.NetherWastes: return 7;
                case WbBiome.Mc.SoulSandValley: return 7;
                case WbBiome.Mc.DarkForest: return 8;
                case WbBiome.Mc.DeepDark: return 8;
                case WbBiome.Mc.Swamp: return 9;
                case WbBiome.Mc.Jungle: return 10;
                case WbBiome.Mc.Badlands: return 11;
                case WbBiome.Mc.Savanna: return 11;
                case WbBiome.Mc.MushroomFields: return 12;
                case WbBiome.Mc.CherryGrove: return 13;
                default: return 0;                   // plains：v1 的统一兜底
            }
        }
    }
}
