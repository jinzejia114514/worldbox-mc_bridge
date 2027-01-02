using System;
using System.Collections.Generic;

// Snapshot layout: style+1 (6 bits), plan (5 bits), stage (3 bits), ruin (bit 15).
// The original prop stays available for caves, neighbours and legacy projections.
internal static partial class CivDesign
{
    internal enum Plan { Tent, House, Hall, Mill, Dock, Watch, Temple, Library, Market, Barracks,
        Fire, Statue, Well, Store, Mine, Dummy }
    enum Roof { Gable, Tusks, Spire, Keep, Dome, Hive, Shell, Pagoda, Lodge }
    sealed class Style
    {
        internal readonly string Id;
        internal readonly Roof Shape;
        internal readonly int Wall, Beam, Tile, Jewel;
        internal readonly string Crest;
        internal Style(string id, Roof roof, string wall, string beam, string tile, string jewel, string crest)
        {
            Id=id; Shape=roof; Wall=B(wall); Beam=B(beam); Tile=B(tile); Jewel=B(jewel); Crest=crest;
        }
    }
    static int B(string name) => BlockMaterials.Id(name);
    static readonly Style[] Styles = {
        new Style("human",Roof.Gable,"white_terracotta","spruce_log","bricks","blue_wool","flag"),
        new Style("orc",Roof.Tusks,"mud_bricks","dark_oak_log","red_terracotta","bone_block","fang"),
        new Style("elf",Roof.Spire,"birch_planks","stripped_oak_log","warped_planks","emerald_block","leaf"),
        new Style("dwarf",Roof.Keep,"stone_bricks","polished_basalt","deepslate_tiles","waxed_cut_copper","forge"),
        new Style("civ_necromancer",Roof.Spire,"deepslate_bricks","blackstone","crying_obsidian","sculk","fang"),
        new Style("civ_alien",Roof.Dome,"iron_block","polished_blackstone","cyan_terracotta","sea_lantern","orbit"),
        new Style("civ_druid",Roof.Lodge,"moss_block","oak_log","green_terracotta","ochre_froglight","leaf"),
        new Style("civ_bee",Roof.Hive,"honeycomb_block","dark_oak_log","yellow_terracotta","honey_block","wing"),
        new Style("civ_beetle",Roof.Shell,"blackstone","basalt","blue_terracotta","purple_stained_glass","horn"),
        new Style("civ_seal",Roof.Dome,"snow_block","packed_ice","blue_ice","light_blue_stained_glass","fin"),
        new Style("civ_unicorn",Roof.Spire,"quartz_bricks","purpur_pillar","pink_terracotta","amethyst_block","horn"),
        new Style("civ_ghost",Roof.Dome,"calcite","polished_basalt","white_stained_glass","pearlescent_froglight","orbit"),
        new Style("civ_fairy",Roof.Pagoda,"cherry_planks","cherry_log","pink_wool","pearlescent_froglight","wing"),
        new Style("civ_evil_mage",Roof.Spire,"polished_blackstone_bricks","obsidian","purple_terracotta","redstone_block","orbit"),
        new Style("civ_white_mage",Roof.Spire,"calcite","quartz_pillar","light_blue_terracotta","gold_block","orbit"),
        new Style("civ_bandit",Roof.Lodge,"dark_oak_planks","spruce_log","black_wool","red_wool","flag"),
        new Style("civ_demon",Roof.Tusks,"nether_bricks","basalt","red_nether_bricks","shroomlight","fang"),
        new Style("civ_cold_one",Roof.Spire,"packed_ice","blue_ice","snow_block","sea_lantern","fang"),
        new Style("civ_angle",Roof.Pagoda,"quartz_bricks","quartz_pillar","smooth_quartz","gold_block","wing"),
        new Style("civ_snowman",Roof.Dome,"snow_block","spruce_log","white_wool","orange_terracotta","hat"),
        new Style("civ_garlic_man",Roof.Hive,"white_wool","birch_log","calcite","lime_terracotta","leaf"),
        new Style("civ_lemon_man",Roof.Dome,"yellow_wool","jungle_log","yellow_concrete","green_wool","leaf"),
        new Style("civ_acid_gentleman",Roof.Keep,"waxed_oxidized_copper","blackstone","slime_block","lime_stained_glass","hat"),
        new Style("civ_crystal_golem",Roof.Spire,"amethyst_block","smooth_basalt","purpur_block","cyan_stained_glass","forge"),
        new Style("civ_candy_man",Roof.Hive,"pink_concrete","white_concrete","magenta_wool","red_wool","flag"),
        new Style("civ_liliar",Roof.Pagoda,"pink_terracotta","mangrove_log","purple_wool","pink_stained_glass","leaf"),
        new Style("civ_greg",Roof.Keep,"yellow_concrete","coal_block","gray_concrete","gold_block","hat"),
        new Style("civ_cat",Roof.Pagoda,"white_terracotta","acacia_log","orange_terracotta","black_wool","ears"),
        new Style("civ_dog",Roof.Gable,"oak_planks","dark_oak_log","red_wool","white_wool","ears"),
        new Style("civ_chicken",Roof.Gable,"birch_planks","oak_log","white_wool","red_concrete","fin"),
        new Style("civ_rabbit",Roof.Hive,"smooth_sandstone","oak_log","brown_wool","pink_wool","ears"),
        new Style("civ_monkey",Roof.Pagoda,"bamboo_planks","jungle_log","moss_block","melon","leaf"),
        new Style("civ_fox",Roof.Lodge,"acacia_planks","stripped_dark_oak_log","orange_wool","white_wool","ears"),
        new Style("civ_sheep",Roof.Dome,"white_wool","spruce_log","light_gray_wool","brown_terracotta","ears"),
        new Style("civ_cow",Roof.Gable,"white_wool","dark_oak_log","black_wool","bone_block","fang"),
        new Style("civ_armadillo",Roof.Shell,"mud_bricks","stripped_acacia_log","terracotta","brown_terracotta","fin"),
        new Style("civ_wolf",Roof.Tusks,"gray_terracotta","spruce_log","deepslate_tiles","light_gray_wool","ears"),
        new Style("civ_bear",Roof.Lodge,"spruce_planks","dark_oak_log","brown_terracotta","honeycomb_block","ears"),
        new Style("civ_rhino",Roof.Keep,"tuff_bricks","basalt","polished_tuff","bone_block","horn"),
        new Style("civ_buffalo",Roof.Lodge,"mud_bricks","mangrove_log","packed_mud","bone_block","fang"),
        new Style("civ_hyena",Roof.Tusks,"packed_mud","acacia_log","brown_terracotta","yellow_terracotta","ears"),
        new Style("civ_rat",Roof.Gable,"cobblestone","spruce_log","gray_wool","pink_terracotta","ears"),
        new Style("civ_alpaca",Roof.Pagoda,"smooth_sandstone","oak_log","white_wool","cyan_wool","ears"),
        new Style("civ_capybara",Roof.Lodge,"mud_bricks","jungle_log","mangrove_planks","orange_wool","hat"),
        new Style("civ_goat",Roof.Gable,"diorite","spruce_log","light_gray_wool","brown_wool","fang"),
        new Style("civ_scorpion",Roof.Tusks,"red_sandstone","blackstone","polished_blackstone","red_terracotta","fin"),
        new Style("civ_crab",Roof.Shell,"cut_red_sandstone","mangrove_log","red_concrete","orange_concrete","fang"),
        new Style("civ_penguin",Roof.Dome,"white_concrete","black_concrete","black_wool","orange_concrete","wing"),
        new Style("civ_turtle",Roof.Shell,"green_terracotta","dark_prismarine","moss_block","lime_terracotta","forge"),
        new Style("civ_crocodile",Roof.Lodge,"mossy_stone_bricks","mangrove_log","green_terracotta","lime_wool","fin"),
        new Style("civ_snake",Roof.Pagoda,"cut_sandstone","stripped_jungle_log","green_wool","red_wool","fang"),
        new Style("civ_frog",Roof.Hive,"lime_terracotta","mangrove_log","green_wool","verdant_froglight","ears"),
        new Style("civ_piranha",Roof.Shell,"prismarine","dark_prismarine","prismarine_bricks","red_wool","fin")
    };
    static readonly Dictionary<string,ushort> Assets = new Dictionary<string,ushort>(StringComparer.Ordinal);
    static readonly Dictionary<string,int> Races = new Dictionary<string,int>(StringComparer.Ordinal);
    static readonly Dictionary<ushort,StructDef> Cache = new Dictionary<ushort,StructDef>();
    internal static int Padding(int scale) => (8 + scale - 1) / scale + 1;
    static CivDesign()
    {
        for(int i=0;i<Styles.Length;i++)
        {
            string id=Styles[i].Id;
            Races.Add(id,i);
            Register("tent_"+id,i,Plan.Tent);
            for(int l=0;l<6;l++) Register("house_"+id+"_"+l,i,Plan.House,l);
            for(int l=0;l<3;l++) Register("hall_"+id+"_"+l,i,Plan.Hall,l);
            for(int l=0;l<2;l++) Register("windmill_"+id+"_"+l,i,Plan.Mill,l);
            Register("fishing_docks_"+id,i,Plan.Dock);
            Register("docks_"+id,i,Plan.Dock,1);
            Register("watch_tower_"+id,i,Plan.Watch);
            Register("temple_"+id,i,Plan.Temple);
            Register("library_"+id,i,Plan.Library);
            Register("market_"+id,i,Plan.Market);
            Register("barracks_"+id,i,Plan.Barracks);
        }
        Register("bonfire",0,Plan.Fire);
        Register("statue",0,Plan.Statue);
        Register("well",0,Plan.Well);
        Register("stockpile",0,Plan.Store);
        Register("stockpile_fireproof",0,Plan.Store,1);
        Register("stockpile_acidproof",0,Plan.Store,2);
        Register("mine",0,Plan.Mine);
        Register("training_dummy",0,Plan.Dummy);
    }
    static void Register(string id,int style,Plan p,int stage=0)
    {
        Assets.Add(id,(ushort)((style+1) | ((int)p<<6) | (stage<<11)));
    }
    static Plan Kind(int code) => (Plan)((code>>6)&31);
    internal static bool Shared(string id) => id!=null && Assets.TryGetValue(id,out ushort code) && Kind(code)>=Plan.Fire;
    internal static ushort Resolve(string id,string city,bool ruin)
    {
        if(id==null || !Assets.TryGetValue(id,out ushort code)) return 0;
        if(city!=null && Kind(code)>=Plan.Fire && Races.TryGetValue(city,out int i)) code+=(ushort)i;
        return (ushort)(code | (ruin?32768:0));
    }
    internal static StructDef Model(ushort code)
    {
        lock(Cache)
        {
            if(!Cache.TryGetValue(code,out StructDef def))
            {
                var builder=new Blueprint(Styles[(code&63)-1]);
                def=builder.Make(Kind(code),(code>>11)&7,code>=32768);
                Cache.Add(code,def);
            }
            return def;
        }
    }
    internal static void Place(PropWriter writer,ushort code,int tx,int tz,int scale,int width,int height,
        float[] grid,byte[] props,short[] water,ushort[] designs)
    {
        int x=tx*scale+scale/2,z=tz*scale+scale/2;
        if(!writer.Intersects(x,z,8)) return;
        var context=new PropContext {TileX=tx,TileZ=tz,Scale=scale,MapW=width,MapH=height,
            Props=props,Designs=designs,Code=PropIds.HouseBase,YGrid=grid};
        context.GroundY=context.GroundAt(x,z);
        bool dock=Kind(code)==Plan.Dock;
        int y=context.GroundY;
        if(dock) y=Math.Max(y,water==null?McChunkBody.SeaLevel:water[tz*width+tx]);
        writer.SetOwner(context);
        StructStamp.Centered(writer,context,Model(code),true,true,false,y);
    }
}
