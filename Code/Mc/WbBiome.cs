/// <summary>
/// WorldBox 群系 → MC 生物群系 / 地表方块 的唯一映射表。
///
/// 单独成一个模块的原因：群系只跟「这一格是什么群系」有关，
/// 跟高度、地物、协议打包都无关。`McChunkBody` 只调这里两个函数，
/// 以后加群系、改颜色、改地面都只动这个文件，不会碰到区块包体。
///
/// 两张表各管一件事：
///   * <see cref="McId"/>：草方块/树叶/水的 tint。选型标准是**颜色对得上**，
///     不是名字对得上（水晶挑冰刺、糖果挑樱花树林、虚空挑 the_void）。
///   * <see cref="Surface"/>：这个群系的地面用什么方块。默认草方块，
///     沙漠/冻土/炼狱/腐化这类特殊群系不铺草。
///
/// 所有查询都带兜底：名字为空、表里没有、下标越界，都退化成按方块材质的默认群系，
/// 不会抛异常，也不会写出越界 id。
/// </summary>
public static class WbBiome
{
    /// <summary>
    /// MC 生物群系 id —— 1.21.1 同步注册表 `minecraft:worldgen/biome` 里的下标，
    /// 从 `Resources/registry_blob.bin` 直接解出来的（注册表共 64 项）。
    /// </summary>
    public static class Mc
    {
        public const int Badlands = 0;
        public const int BasaltDeltas = 2;
        public const int Beach = 3;
        public const int BirchForest = 4;
        public const int CherryGrove = 5;
        public const int DarkForest = 8;
        public const int DeepDark = 10;
        public const int DeepOcean = 13;
        public const int Desert = 14;
        public const int DripstoneCaves = 15;
        public const int FlowerForest = 20;
        public const int FrozenOcean = 22;
        public const int Grove = 25;
        public const int IceSpikes = 26;
        public const int Jungle = 28;
        public const int LushCaves = 30;
        public const int Meadow = 32;
        public const int MushroomFields = 33;
        public const int NetherWastes = 34;
        public const int Ocean = 35;
        public const int OldGrowthPineTaiga = 37;
        public const int Plains = 39;
        public const int Savanna = 41;
        public const int SnowyPlains = 45;
        public const int SoulSandValley = 48;
        public const int StonyPeaks = 50;
        public const int StonyShore = 51;
        public const int SunflowerPlains = 52;
        public const int Swamp = 53;
        public const int TheVoid = 56;

        /// <summary>注册表大小；id 必须落在这个范围内，6 位够用</summary>
        public const int Count = 64;
    }

    /// <summary>WorldBox 群系 id → MC 生物群系 id（表里没有返回 -1）</summary>
    private static int LookupMc(string wbBiome)
    {
        if (string.IsNullOrEmpty(wbBiome))
        {
            return -1;
        }
        switch (wbBiome)
        {
            // ---- 温带 / 普通 ----
            case "biome_grass": return Mc.Plains;
            case "biome_birch": return Mc.BirchForest;
            case "biome_maple": return Mc.Savanna;          // 干热端树叶着色偏橙红，衬枫叶
            case "biome_flower": return Mc.FlowerForest;
            case "biome_clover": return Mc.Meadow;
            case "biome_garlic": return Mc.Plains;
            case "biome_lemon": return Mc.Meadow;
            // ---- 干旱 ----
            case "biome_savanna": return Mc.Savanna;
            case "biome_desert": return Mc.Desert;
            case "biome_wasteland": return Mc.Badlands;
            case "biome_rocklands": return Mc.StonyShore;
            // ---- 潮湿 ----
            case "biome_jungle": return Mc.Jungle;
            case "biome_swamp": return Mc.Swamp;
            case "biome_mushroom": return Mc.MushroomFields;
            // ---- 寒冷 ----
            case "biome_permafrost": return Mc.SnowyPlains;
            case "biome_crystal": return Mc.IceSpikes;
            // ---- 特殊 ----
            case "biome_enchanted": return Mc.LushCaves;
            case "biome_corrupted": return Mc.DarkForest;
            case "biome_infernal": return Mc.NetherWastes;
            case "biome_candy": return Mc.CherryGrove;
            case "biome_celestial": return Mc.Grove;
            case "biome_singularity": return Mc.TheVoid;
            case "biome_paradox": return Mc.DripstoneCaves;
            case "biome_pumpkin": return Mc.SunflowerPlains;
            // ---- 生物污染（creep） ----
            case "biome_biomass": return Mc.MushroomFields;
            case "biome_cybertile": return Mc.DeepDark;
            case "biome_tumor": return Mc.SoulSandValley;
        }
        return -1;
    }

    /// <summary>
    /// 这一格的 MC 群系。`surface` 是已经算好的地表方块，用来在没有群系标记时兜底
    /// （海水、岩浆、山体、沙滩这些格子没有 BiomeAsset）。
    /// </summary>
    public static int McId(string wbBiome, int surface)
    {
        int id = LookupMc(wbBiome);
        if (id < 0)
        {
            id = ByBlock(surface);
        }
        if (id < 0 || id >= Mc.Count)
        {
            id = Mc.Plains;
        }
        return id;
    }

    /// <summary>没有群系标记时按方块材质给群系</summary>
    public static int ByBlock(int block)
    {
        switch (block)
        {
            case McChunkBody.Blocks.Water: return Mc.Ocean;
            case McChunkBody.Blocks.Ice: return Mc.FrozenOcean;
            case McChunkBody.Blocks.Snow: return Mc.SnowyPlains;
            case McChunkBody.Blocks.Lava: return Mc.BasaltDeltas;
            case McChunkBody.Blocks.Magma: return Mc.BasaltDeltas;
            case McChunkBody.Blocks.Sand: return Mc.Beach;
            case McChunkBody.Blocks.Clay: return Mc.Beach;
        }
        if (McChunkBody.IsRock(block))
        {
            return Mc.StonyPeaks;
        }
        return Mc.Plains;
    }

    /// <summary>
    /// 这个群系的地面方块；表里没有就原样返回 <paramref name="current"/>。
    /// 只用来替换「本来是草方块」的地面 —— 水、岩浆、沙、雪、岩石、道路都有各自的语义，
    /// 被群系覆盖掉反而会出错（沙滩断崖、海底变草之类）。
    /// </summary>
    public static int Surface(string wbBiome, int current)
    {
        if (current != McChunkBody.Blocks.Grass)
        {
            return current;
        }
        if (string.IsNullOrEmpty(wbBiome))
        {
            // 没有生物群系的裸地铺泥土：草皮是「这里有群系」的标志，
            // 无群系还长草等于凭空塞了一片草地。
            // 走到这里 current 必然是草，沙地 / 岩石 / 雪 / 水早在上面的判断原样返回了。
            return McChunkBody.Blocks.Dirt;
        }
        switch (wbBiome)
        {
            // 冻土：整片雪，草方块在这里是错的
            case "biome_permafrost": return McChunkBody.Blocks.Snow;
            // 天堂：紫水晶
            case "biome_celestial": return McChunkBody.Blocks.AmethystBlock;
            // 沙漠 / 岩地：直接沙与石
            case "biome_desert": return McChunkBody.Blocks.Sand;
            case "biome_rocklands": return McChunkBody.Blocks.Stone;
            // 焦土
            case "biome_wasteland": return McChunkBody.Blocks.CoarseDirt;
            case "biome_tumor": return McChunkBody.Blocks.CoarseDirt;
            case "biome_infernal": return McChunkBody.Blocks.Netherrack;
            case "biome_corrupted": return McChunkBody.Blocks.Deepslate;
            case "biome_paradox": return McChunkBody.Blocks.Deepslate;
            case "biome_singularity": return McChunkBody.Blocks.Blackstone;
            // 结晶 / 糖果 / 赛博：硬质地面
            case "biome_crystal": return McChunkBody.Blocks.DiamondBlock;
            case "biome_candy": return McChunkBody.Blocks.PinkWool;
            case "biome_cybertile": return McChunkBody.Blocks.SmoothBasalt;
            case "biome_pumpkin": return McChunkBody.Blocks.CoarseDirt;
            // 苔藓覆盖的
            case "biome_mushroom": return McChunkBody.Blocks.Moss;
            case "biome_enchanted": return McChunkBody.Blocks.Moss;
            case "biome_biomass": return McChunkBody.Blocks.Moss;
        }
        return current;
    }

    /// <summary>这个群系的地面是不是不长草（决定要不要撒草簇）</summary>
    public static bool GreenGround(int block)
    {
        return block == McChunkBody.Blocks.Grass || block == McChunkBody.Blocks.Moss;
    }
}
