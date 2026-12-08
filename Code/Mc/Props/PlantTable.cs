using System;

/// <summary>
/// 小植物（花、草、蘑菇、枯枝）按群系挑品种。一格 WorldBox 只放一格植物，
/// 所以这里只决定「放什么、放不放」，位置由 <see cref="PlantPropBuilder"/> 定。
///
/// 方块 id 是 1.21.1 注册表 default state（minecraft-data 核过）。
/// 挑品种的原则是「像这个群系」，不是「名字对得上」：
/// 炼狱的火焰花给火把花，荒野给枯枝，蘑菇/腐化给蘑菇。
/// </summary>
internal static class PlantTable
{
    private struct Candidate
    {
        public int Block;
        public int Weight;

        public Candidate(int block, int weight)
        {
            Block = block;
            Weight = weight;
        }
    }

    private static readonly Candidate[] Meadow =
    {
        new Candidate(McChunkBody.Blocks.ShortGrass, 55),
        new Candidate(McChunkBody.Blocks.Dandelion, 12),
        new Candidate(McChunkBody.Blocks.Poppy, 10),
        new Candidate(McChunkBody.Blocks.Cornflower, 8),
        new Candidate(McChunkBody.Blocks.OxeyeDaisy, 8),
        new Candidate(McChunkBody.Blocks.AzureBluet, 7),
    };

    private static readonly Candidate[] FlowerBed =
    {
        new Candidate(McChunkBody.Blocks.Poppy, 16),
        new Candidate(McChunkBody.Blocks.Dandelion, 16),
        new Candidate(McChunkBody.Blocks.Allium, 12),
        new Candidate(McChunkBody.Blocks.AzureBluet, 12),
        new Candidate(McChunkBody.Blocks.Cornflower, 12),
        new Candidate(McChunkBody.Blocks.OxeyeDaisy, 10),
        new Candidate(McChunkBody.Blocks.LilyOfTheValley, 8),
        new Candidate(McChunkBody.Blocks.ShortGrass, 14),
    };

    private static readonly Candidate[] Jungle =
    {
        new Candidate(McChunkBody.Blocks.Fern, 40),
        new Candidate(McChunkBody.Blocks.ShortGrass, 30),
        new Candidate(McChunkBody.Blocks.Allium, 10),
        new Candidate(McChunkBody.Blocks.Poppy, 10),
    };

    private static readonly Candidate[] Dry =
    {
        new Candidate(McChunkBody.Blocks.DeadBush, 55),
        new Candidate(McChunkBody.Blocks.ShortGrass, 25),
        new Candidate(McChunkBody.Blocks.Dandelion, 8),
    };

    private static readonly Candidate[] Wet =
    {
        new Candidate(McChunkBody.Blocks.BlueOrchid, 30),
        new Candidate(McChunkBody.Blocks.LilyOfTheValley, 20),
        new Candidate(McChunkBody.Blocks.ShortGrass, 30),
        new Candidate(McChunkBody.Blocks.Fern, 20),
    };

    private static readonly Candidate[] Cold =
    {
        new Candidate(McChunkBody.Blocks.ShortGrass, 60),
        new Candidate(McChunkBody.Blocks.Fern, 20),
    };

    private static readonly Candidate[] Fungal =
    {
        new Candidate(McChunkBody.Blocks.RedMushroom, 25),
        new Candidate(McChunkBody.Blocks.BrownMushroom, 25),
        new Candidate(McChunkBody.Blocks.ShortGrass, 20),
    };

    private static readonly Candidate[] Scorched =
    {
        new Candidate(McChunkBody.Blocks.Torchflower, 35),
        new Candidate(McChunkBody.Blocks.DeadBush, 30),
        new Candidate(McChunkBody.Blocks.BrownMushroom, 10),
    };

    private static readonly Candidate[] Arcane =
    {
        new Candidate(McChunkBody.Blocks.AzureBluet, 30),
        new Candidate(McChunkBody.Blocks.Allium, 25),
        new Candidate(McChunkBody.Blocks.ShortGrass, 20),
    };

    /// <summary>群系名 → 候选表。表里没有的按温带草地处理</summary>
    private static Candidate[] TableFor(string biome)
    {
        if (string.IsNullOrEmpty(biome))
        {
            return Meadow;
        }
        switch (biome)
        {
            case "biome_flower": return FlowerBed;
            case "biome_jungle": return Jungle;
            case "biome_savanna":
            case "biome_desert":
            case "biome_rocklands":
            case "biome_wasteland": return Dry;
            case "biome_swamp":
            case "biome_mangrove":
            case "biome_singularity": return Wet;
            case "biome_permafrost":
            case "biome_celestial": return Cold;
            case "biome_mushroom":
            case "biome_corrupted":
            case "biome_biomass": return Fungal;
            case "biome_infernal":
            case "biome_candy":
            case "biome_tumor": return Scorched;
            case "biome_enchanted":
            case "biome_crystal":
            case "biome_paradox": return Arcane;
        }
        return Meadow;
    }

    /// <summary>按群系 + 种子挑一个方块；0 表示这一格什么都不长</summary>
    public static int Pick(string biome, uint seed)
    {
        Candidate[] list = TableFor(biome);
        int total = 0;
        for (int i = 0; i < list.Length; i++)
        {
            total += list[i].Weight;
        }
        if (total <= 0)
        {
            return 0;
        }
        int roll = (int)(Mix(seed, 0x51ED) % (uint)total);
        for (int i = 0; i < list.Length; i++)
        {
            roll -= list[i].Weight;
            if (roll < 0)
            {
                return list[i].Block;
            }
        }
        return list[list.Length - 1].Block;
    }

    /// <summary>这一格要不要留空（不然整片格子都被植株铺满，太密）</summary>
    public static bool Skip(uint seed, string biome)
    {
        // 花群系密一点，荒野/雪原稀一点
        uint keepPercent = 62;
        if (biome == "biome_flower")
        {
            keepPercent = 82;
        }
        else if (biome == "biome_desert" || biome == "biome_wasteland" || biome == "biome_permafrost")
        {
            keepPercent = 40;
        }
        return Mix(seed, 0x2F1) % 100u >= keepPercent;
    }

    private static uint Mix(uint seed, uint salt)
    {
        unchecked
        {
            uint x = seed ^ (salt * 2654435761u);
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return x;
        }
    }
}
