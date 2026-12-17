using System;

/// <summary>
/// WorldBox 单位资产 id → Minecraft 实体 的对照表。
///
/// **所有「什么单位变成什么东西」的判断都只在这里**，<see cref="McEntitySync"/> 只负责
/// 调 <see cref="For"/> 拿结果、<see cref="McEntityBody"/> 只负责拼包。
/// 以后要换映射、加种族，改这一个文件就够。
///
/// 判据来源（本地反编译源码）：
///   * 实体 id = <c>EntityType.java</c> 里 `Registry.register` 的注册顺序
///   * 村民 biome = <c>VillagerType.java</c> 的注册顺序（**plains 是 2，不是 0**）
///   * 谁的文明 = <c>ActorAsset.civ</c>，它不在单条里写，是从模板继承的：
///     `$civ_advanced_unit$`（human / elf / orc / dwarf）和 `$animal_civ$`（35 个 civ_*）。
///     其余 `initMobsOther` / `initCreepMobs` 里的单位都是 mob，不是文明种族。
/// </summary>
public struct EntityLook
{
    /// <summary>MC 实体类型 id（spawn_entity 包里那个 varint）</summary>
    public int TypeId;

    /// <summary>村民 biome 变体（<see cref="EntityMap.BiomePlains"/> 等）；-1 = 不是村民，不发这条数据</summary>
    public int VillagerType;

    /// <summary>是否按幼年体生成（矮人就是小一号）</summary>
    public bool Baby;
}

public static class EntityMap
{
    // ------------------------------------------------------------------
    // MC 实体 id（1.21.1 / 协议 767，EntityType 注册顺序）
    // ------------------------------------------------------------------

    public const int Allay = 0;
    public const int Armadillo = 2;
    public const int Axolotl = 5;
    public const int Bat = 6;
    public const int Bee = 7;
    public const int Blaze = 8;
    public const int Cat = 15;
    public const int Chicken = 19;
    public const int Cow = 22;
    public const int Dolphin = 24;
    public const int Enderman = 33;
    public const int Endermite = 34;
    public const int Evoker = 35;
    public const int Fox = 42;
    public const int Frog = 43;
    public const int Goat = 49;
    public const int Horse = 53;
    public const int IronGolem = 57;
    public const int Llama = 65;
    public const int Mooshroom = 70;
    public const int Pig = 77;
    public const int PiglinBrute = 79;
    public const int Pillager = 80;
    public const int PolarBear = 81;
    public const int Pufferfish = 83;
    public const int Rabbit = 84;
    public const int Ravager = 85;
    public const int Silverfish = 90;
    public const int Skeleton = 91;
    public const int Slime = 93;
    public const int SnowGolem = 96;
    public const int Sheep = 87;
    public const int Spider = 100;
    public const int Stray = 102;
    public const int Turtle = 111;
    public const int Vex = 112;
    public const int Villager = 113;
    public const int Vindicator = 114;
    public const int Witch = 118;
    public const int WitherSkeleton = 120;
    public const int Wolf = 122;
    public const int Zoglin = 123;
    public const int Zombie = 124;

    // ------------------------------------------------------------------
    // 村民 biome 变体（VillagerType 注册顺序）
    // ------------------------------------------------------------------

    public const int BiomeDesert = 0;
    public const int BiomeJungle = 1;
    public const int BiomePlains = 2;
    public const int BiomeSavanna = 3;
    public const int BiomeSnow = 4;
    public const int BiomeSwamp = 5;
    public const int BiomeTaiga = 6;

    private const int NoVillager = -1;

    // ------------------------------------------------------------------
    // 村民职业（1.21.1 / 协议 767，VILLAGER_PROFESSION 注册顺序）
    // 与 ../_projects/ferrumc/assets/data/registries.json 的 protocol_id 一致。
    // 职业只影响外观，不参与 WorldBox RPG 的委托/交易资格判断。
    // ------------------------------------------------------------------

    /// <summary>村民职业：无业（绿袍）</summary>
    public const int ProfessionNone = 0;
    public const int ProfessionArmorer = 1;
    public const int ProfessionButcher = 2;
    public const int ProfessionCartographer = 3;
    public const int ProfessionCleric = 4;
    public const int ProfessionFarmer = 5;
    public const int ProfessionFisherman = 6;
    public const int ProfessionFletcher = 7;
    public const int ProfessionLeatherworker = 8;
    public const int ProfessionLibrarian = 9;
    public const int ProfessionMason = 10;
    public const int ProfessionShepherd = 12;
    public const int ProfessionToolsmith = 13;
    public const int ProfessionWeaponsmith = 14;

    private const int VillagerLevel = 1;

    /// <summary>没有可用 WorldBox 职业时按单位 id 稳定挑选的可见职业（不含无业/傻子）。</summary>
    private static readonly int[] StableProfessions =
    {
        ProfessionArmorer, ProfessionButcher, ProfessionCartographer, ProfessionCleric,
        ProfessionFarmer, ProfessionFisherman, ProfessionFletcher, ProfessionLeatherworker,
        ProfessionLibrarian, ProfessionMason, ProfessionShepherd, ProfessionToolsmith,
        ProfessionWeaponsmith,
    };

    // ------------------------------------------------------------------

    /// <summary>
    /// 把一个 WorldBox 资产 id（`actor.asset.id`）翻成 MC 实体。
    /// 认不出来的走 <see cref="Fallback"/>，不会抛异常。
    /// </summary>
    public static EntityLook For(string assetId)
    {
        if (string.IsNullOrEmpty(assetId))
        {
            return Fallback();
        }

        string id = assetId.ToLowerInvariant();

        // ---- 文明种族：civ_* 一律走村民；四个经典族各有专属外观 ----
        string baseId = id.StartsWith("civ_", StringComparison.Ordinal) ? id.Substring(4) : id;

        switch (baseId)
        {
            case "human": return VillagerOf(BiomePlains);
            case "elf": return VillagerOf(BiomeSwamp);
            // 矮人：高寒配色 + 幼年体（个头小）
            case "dwarf":
                EntityLook dwarf = VillagerOf(BiomeSnow);
                dwarf.Baby = true;
                return dwarf;
            case "orc": return Look(PiglinBrute);
            // 酸性绅士：西装史莱姆
            case "acid_gentleman": return Look(Slime);
        }

        if (id.StartsWith("civ_", StringComparison.Ordinal))
        {
            return VillagerOf(BiomePlains);
        }

        // ---- 野生生物 / 野怪 ----
        switch (id)
        {
            // 牲畜与常见动物
            case "cow": return Look(Cow);
            case "buffalo": return Look(Cow);
            case "sheep": return Look(Sheep);
            case "goat": return Look(Goat);
            case "alpaca": return Look(Llama);
            case "armadillo": return Look(Armadillo);
            case "chicken": return Look(Chicken);
            case "ostrich": return Look(Chicken);
            case "penguin": return Look(Chicken);
            case "rabbit": return Look(Rabbit);
            case "fox": return Look(Fox);
            case "raccoon": return Look(Fox);
            case "monkey": return Look(Cat);
            case "cat": return Look(Cat);
            case "wolf": return Look(Wolf);
            case "dog": return Look(Wolf);
            case "hyena": return Look(Wolf);
            case "bear": return Look(PolarBear);
            case "turtle": return Look(Turtle);
            case "seal": return Look(Turtle);
            case "crocodile": return Look(Turtle);
            case "frog": return Look(Frog);
            case "piranha": return Look(Pufferfish);
            case "capybara": return Look(Pig);
            case "rhino": return Look(Cow);
            case "unicorn": return Look(Horse);
            case "sand_spider": return Look(Spider);
            case "crab": return Look(Spider);
            case "crabzilla": return Look(Ravager);
            case "dragon": return Look(Ravager);
            case "zombie_dragon": return Look(Ravager);

            // 虫
            case "bee": return Look(Bee);
            case "butterfly": return Look(Bat);
            case "scorpion": return Look(Endermite);
            case "rat":
            case "snake":
            case "worm":
            case "beetle":
            case "fly":
            case "grasshopper":
                return Look(Silverfish);
            case "ant_black":
            case "ant_blue":
            case "ant_green":
            case "ant_red":
                return Look(Silverfish);

            // 类人 / 怪物
            case "bandit": return Look(Pillager);
            case "druid": return Look(Witch);
            case "plague_doctor": return Look(Witch);
            case "evil_mage": return Look(Evoker);
            case "white_mage": return Look(Evoker);
            case "necromancer": return Look(WitherSkeleton);
            case "ghost": return Look(Vex);
            case "fairy": return Look(Allay);
            case "angle": return Look(Allay);
            case "cold_one": return Look(Stray);
            case "snowman": return Look(SnowGolem);
            case "skeleton": return Look(Skeleton);
            case "zombie": return Look(Zombie);
            case "demon": return Look(Zoglin);
            case "crystal_golem": return Look(IronGolem);
            case "mush_unit": return Look(Mooshroom);
            case "mush_animal": return Look(Mooshroom);
            case "alien": return Look(Enderman);
            case "UFO": return Look(Vex);
            case "greg": return Look(Slime);
            case "assimilator": return Look(Slime);
            case "bioblob": return Look(Slime);
            case "acid_blob": return Look(Slime);
            case "tumor_monster_unit": return Look(Slime);
            case "tumor_monster_animal": return Look(Slime);
            case "smore": return Look(Slime);
            case "lemon_snail": return Look(Slime);
            case "garl": return Look(Slime);
            case "lil_pumpkin": return Look(Slime);
            case "fire_elemental":
            case "fire_elemental_horse":
            case "fire_elemental_slug":
            case "fire_elemental_snake":
                return Look(Blaze);
            case "fire_skull":
            case "jumpy_skull":
                return Look(Vex);
        }

        return Fallback();
    }

    /// <summary>
    /// 是否严格对应人类：<c>human</c> 或明确带文明前缀的 <c>civ_human</c>。
    /// 不把其他种族或未知 <c>civ_*</c> 混入人类村民外观。
    /// </summary>
    public static bool IsHuman(string assetId)
    {
        if (string.IsNullOrEmpty(assetId))
        {
            return false;
        }
        string id = assetId.Trim().ToLowerInvariant();
        if (id.StartsWith("civ_", StringComparison.Ordinal))
        {
            id = id.Substring(4);
        }
        return id == "human";
    }

    /// <summary>
    /// WorldBox 实际公民职业（<c>Actor.citizen_job.id</c>）→ MC 1.21.1 村民职业。
    /// 未登记或空职业用单位 id 的稳定混合结果，同一单位重连/跨帧都保持同一外观。
    /// </summary>
    public static int VillagerProfessionFor(long unitId, string jobId)
    {
        string job = string.IsNullOrEmpty(jobId) ? "" : jobId.Trim().ToLowerInvariant();
        switch (job)
        {
            case "builder": return ProfessionMason;
            case "gatherer_bushes": return ProfessionShepherd;
            case "gatherer_herbs": return ProfessionCleric;
            case "gatherer_honey":
            case "farmer": return ProfessionFarmer;
            case "hunter": return ProfessionButcher;
            case "woodcutter": return ProfessionToolsmith;
            case "miner": return ProfessionArmorer;
            case "miner_deposit":
            case "attacker": return ProfessionWeaponsmith;
            case "road_builder": return ProfessionCartographer;
            case "cleaner": return ProfessionFisherman;
            case "manure_cleaner": return ProfessionLeatherworker;
            default: return StableProfession(unitId);
        }
    }

    private static int StableProfession(long unitId)
    {
        // SplitMix64 只用于把稳定单位 id 均匀散到可见职业；不涉及随机数状态。
        unchecked
        {
            ulong z = (ulong)unitId + 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return StableProfessions[(int)(z % (ulong)StableProfessions.Length)];
        }
    }

    /// <summary>认不出来的：按平原村民处理（WorldBox 里绝大多数单位是人形）</summary>
    private static EntityLook Fallback()
    {
        return VillagerOf(BiomePlains);
    }

    private static EntityLook Look(int typeId)
    {
        EntityLook look;
        look.TypeId = typeId;
        look.VillagerType = NoVillager;
        look.Baby = false;
        return look;
    }

    private static EntityLook VillagerOf(int biome)
    {
        EntityLook look;
        look.TypeId = Villager;
        look.VillagerType = biome;
        look.Baby = false;
        return look;
    }


    /// <summary>村民数据里「职业」那一段用的无业 id</summary>
    public static int VillagerProfessionNone { get { return ProfessionNone; } }

    /// <summary>村民数据里「等级」那一段</summary>
    public static int DefaultVillagerLevel { get { return VillagerLevel; } }
}
