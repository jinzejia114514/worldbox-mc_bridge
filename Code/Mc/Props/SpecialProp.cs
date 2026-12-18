using System;

// 程序化生成的零碎特殊建筑。只保留本仓库还没有独立 NBT 件的资产；
// 金脑子、火塔、冰塔和矿物堆继续使用 resources/structures 下更完整的结构。
internal sealed class SpecialProp : IPropBuilder
{
    internal const byte Base = 115;
    internal static readonly SpecialProp[] All =
    {
        new SpecialProp("poop", 9368, 24903), // brown_terracotta, mud
        new SpecialProp("training_dummy", 10726, 19381), // hay_block, target
        new SpecialProp("waypoint_alien_mold", 5950, 10364), // lime_stained_glass, slime_block
        new SpecialProp("waypoint_computer", 2092, 7665), // iron_block, emerald_block
        new SpecialProp("waypoint_golden_egg", 9360, 2091), // yellow_terracotta, gold_block
        new SpecialProp("waypoint_harp", 17, 2091), // birch_planks, gold_block
        new SpecialProp("corrupted_brain", 18603, 18610), // crimson_hyphae, shroomlight
        new SpecialProp("monolith", 19871, 19449), // polished_blackstone, crying_obsidian
        new SpecialProp("beehive", 19397, 19446), // bee_nest, honeycomb_block
        new SpecialProp("geyser", 21081, 80), // tuff, water
        new SpecialProp("geyser_acid", 22316, 10364), // calcite, slime_block
        new SpecialProp("angle_tower", 20724, 2091), // quartz_bricks, gold_block
        new SpecialProp("tumor", 12544, 18610), // nether_wart_block, shroomlight
        new SpecialProp("biomass", 24843, 10364), // moss_block, slime_block
        new SpecialProp("super_pumpkin", 6811, 5870), // pumpkin, jack_o_lantern
        new SpecialProp("cybercore", 23307, 10724), // waxed_cut_copper, sea_lantern
        new SpecialProp("library", 15, 2096), // oak_planks, bookshelf
        new SpecialProp("barracks", 6537, 12742), // stone_bricks, red_concrete
        new SpecialProp("stockpile", 16, 18409), // spruce_planks, barrel
        new SpecialProp("stockpile_fireproof", 2093, 2092), // bricks, iron_block
        new SpecialProp("stockpile_acidproof", 22941, 7665), // oxidized_copper, emerald_block
        new SpecialProp("flame_flower", 18597, 18610), // crimson_stem, shroomlight
    };

    private readonly string name;
    private readonly int shell, detail;

    private SpecialProp(string id, int material, int accent)
    {
        name = id;
        shell = material;
        detail = accent;
    }

    internal static byte CodeOf(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return 0;
        }
        if (id.StartsWith("library_", StringComparison.Ordinal))
        {
            id = "library";
        }
        if (id.StartsWith("barracks_", StringComparison.Ordinal))
        {
            id = "barracks";
        }
        for (int i = 0; i < All.Length; i++)
        {
            if (All[i].name == id)
            {
                return (byte)(Base + i);
            }
        }
        return 0;
    }

    public void Build(PropWriter w, PropContext c)
    {
        int bx = c.TileX * c.Scale + c.Scale / 2;
        int bz = c.TileZ * c.Scale + c.Scale / 2;
        Action<int, int, int, int> put = (x, y, z, state) => w.Add(bx + x, c.GroundY + y, bz + z, state);
        const int glow = 5863, trim = 19872, light = 10724;

        if (name == "monolith")
        {
            for (int x = -2; x <= 2; x++)
                for (int z = -2; z <= 2; z++)
                    if (Math.Abs(x * z) < 4)
                        put(x, 1, z, trim);
            for (int y = 2; y <= 10; y++)
                for (int x = -1; x <= 1; x++)
                    for (int z = -1; z <= 1; z++)
                        put(x, y, z, y == 8 && Math.Abs(x) + Math.Abs(z) == 1 ? detail : shell);
            put(0, 11, 0, detail);
        }
        else if (name.EndsWith("_tower", StringComparison.Ordinal))
        {
            for (int y = 1; y <= 10; y++)
            {
                int rad = y == 1 || y == 8 ? 2 : 1;
                for (int x = -rad; x <= rad; x++)
                    for (int z = -rad; z <= rad; z++)
                    {
                        if (x * x + z * z > rad * rad + 1)
                        {
                            continue;
                        }
                        if (y >= 9 && (x == 0 || z == 0))
                        {
                            continue;
                        }
                        if (y > 1 && y < 8 && x == 0 && z == 0)
                        {
                            continue;
                        }
                        if (y < 5 && z == 1 && x == 0 && y > 1)
                        {
                            continue;
                        }
                        put(x, y, z, y == 4 || y == 8 || y == 10 ? detail : shell);
                    }
            }
            put(0, 9, 0, light);
            put(0, 10, 0, detail);
            put(0, 11, 0, name == "flame_tower" ? glow : light);
        }
        else if (name == "library" || name == "barracks")
        {
            for (int x = -3; x <= 3; x++)
                for (int z = -3; z <= 3; z++)
                {
                    put(x, 1, z, shell);
                    if (Math.Abs(x) == 3 || Math.Abs(z) == 3)
                    {
                        for (int y = 2; y < 6; y++)
                        {
                            if (x == 0 && z == 3 && y <= 3)
                            {
                                continue;
                            }
                            put(x, y, z, y == 3 && (Math.Abs(x) == 1 || Math.Abs(z) == 1) ? 519 : shell);
                        }
                    }
                    else if (Math.Abs(x) == 2)
                    {
                        put(x, 2, z, detail);
                    }
                    put(x, 6 + 3 - Math.Abs(x), z, Math.Abs(x) == 3 ? trim : detail);
                }
            put(0, 5, 3, light);
        }
        else if (name.StartsWith("waypoint_", StringComparison.Ordinal))
        {
            for (int x = -2; x <= 2; x++)
                for (int z = -2; z <= 2; z++)
                    if (x * x + z * z <= 5)
                        put(x, 1, z, Math.Abs(x) + Math.Abs(z) == 2 ? detail : trim);
            for (int y = 2; y <= 6; y++)
                for (int x = -2; x <= 2; x++)
                {
                    int h = Math.Abs(x) + (y == 2 || y == 6 ? 1 : 0);
                    if (h == 2)
                    {
                        put(x, y, 0, shell);
                    }
                    else if (h < 2 && (y == 2 || y == 6))
                    {
                        put(x, y, 0, detail);
                    }
                }
            put(0, 4, 0, light);
        }
        else if (name == "geyser" || name == "geyser_acid")
        {
            for (int x = -2; x <= 2; x++)
                for (int z = -2; z <= 2; z++)
                    if (x * x + z * z <= 4)
                        put(x, 1, z, shell);
            for (int y = 1; y <= 5; y++)
            {
                put(0, y, 0, detail);
            }
            put(-1, 5, 0, detail);
            put(1, 5, 0, detail);
        }
        else if (name == "training_dummy" || name == "flame_flower")
        {
            for (int y = 1; y <= 4; y++)
            {
                put(0, y, 0, shell);
            }
            put(0, 5, 0, detail);
            put(-1, 3, 0, shell);
            put(1, 3, 0, shell);
        }
        else if (name.StartsWith("stockpile", StringComparison.Ordinal))
        {
            for (int x = -2; x <= 2; x++)
                for (int z = -2; z <= 2; z++)
                {
                    put(x, 1, z, shell);
                    if (Math.Abs(x * z) == 4)
                    {
                        put(x, 2, z, shell);
                    }
                    if (Math.Abs(x) + Math.Abs(z) <= 2)
                    {
                        put(x, 2, z, detail);
                    }
                }
            put(0, 3, 0, detail);
        }
        else if (name.StartsWith("mineral_", StringComparison.Ordinal) || name == "poop" || name == "beehive")
        {
            put(0, 1, 0, shell);
            put(-1, 1, 0, shell);
            put(1, 1, 0, detail);
            put(0, 1, 1, shell);
            put(0, 2, 0, detail);
        }
        else
        {
            for (int x = -2; x <= 2; x++)
                for (int z = -2; z <= 2; z++)
                    for (int y = 1; y <= 5; y++)
                    {
                        int r = x * x + z * z + (y - 3) * (y - 3);
                        if (name != "cybercore" && r > 6)
                        {
                            continue;
                        }
                        bool lit = name == "cybercore" ? (x == 0 || z == 0 || y == 3) :
                            name == "super_pumpkin" ? (z == 2 && y == 3) : (x * x + y * y + z * z) % 4 == 0;
                        put(x, y, z, lit ? detail : shell);
                    }
            if (name == "super_pumpkin")
            {
                put(0, 6, 0, 131);
            }
            if (name == "golden_brain" || name == "corrupted_brain")
            {
                for (int z = -1; z <= 1; z++)
                {
                    put(0, 5, z, detail);
                }
            }
        }
    }
}
