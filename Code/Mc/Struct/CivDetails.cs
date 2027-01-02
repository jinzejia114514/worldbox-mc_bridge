using System;

internal static partial class CivDesign
{
    sealed partial class Blueprint
    {
        // Java 1.21.1 block-state order. B() returns the dry, default state.
        enum Facing { North, South, West, East }
        static int Stair(int block,Facing facing,bool inverted=false)
            => block+20*(int)facing-(inverted?10:0);

        readonly int roofStair, cap, rail, wall, woodStair, shelf;
        readonly string wood;
        internal Blueprint(Style style)
        {
            s=style;
            wood=Joinery();
            string roof=RoofMaterial();
            roofStair=B(roof+"_stairs");
            cap=B(roof+"_slab");
            rail=B(wood+"_fence");
            woodStair=B(wood+"_stairs");
            shelf=B(wood+"_slab")-2; // upper half, flush with the floor above
            wall=B(s.Shape==Roof.Keep?"deepslate_tile_wall":
                s.Shape==Roof.Tusks?"mud_brick_wall":"stone_brick_wall");
        }

        string Joinery()
        {
            switch(s.Shape)
            {
                case Roof.Spire: return "birch";
                case Roof.Pagoda: return s.Id=="civ_monkey"?"bamboo":"cherry";
                case Roof.Tusks: return s.Id=="civ_demon"?"crimson":"dark_oak";
                case Roof.Lodge: case Roof.Keep: return "dark_oak";
                case Roof.Hive: return "jungle";
                case Roof.Dome: return "warped";
                case Roof.Shell: return "mangrove";
                default: return "spruce";
            }
        }

        // Wool, ice and terracotta have no stair variants. Match their colour
        // on the slope and keep the original tiles in the gable and ridge.
        string RoofMaterial()
        {
            switch(BlockMaterials.Name(s.Tile))
            {
                case "bricks": return "brick";
                case "red_terracotta": case "red_nether_bricks": return "red_nether_brick";
                case "warped_planks": case "cyan_terracotta": return "warped";
                case "deepslate_tiles": return "deepslate_tile";
                case "crying_obsidian": case "black_wool": return "polished_blackstone_brick";
                case "green_terracotta": case "moss_block": case "green_wool": return "dark_prismarine";
                case "yellow_terracotta": case "yellow_concrete": return "bamboo";
                case "blue_terracotta": return "prismarine";
                case "prismarine_bricks": return "prismarine_brick";
                case "pink_terracotta": case "pink_wool": return "cherry";
                case "purple_terracotta": case "purple_wool": case "magenta_wool": case "purpur_block": return "purpur";
                case "slime_block": case "blue_ice": case "light_blue_terracotta": return "waxed_oxidized_cut_copper";
                case "gray_concrete": case "gray_wool": return "stone_brick";
                case "light_gray_wool": return "polished_andesite";
                case "polished_tuff": return "polished_tuff";
                case "polished_blackstone": return "polished_blackstone";
                case "orange_terracotta": case "orange_wool": return "acacia";
                case "red_wool": case "red_concrete": case "mangrove_planks": return "mangrove";
                case "brown_wool": case "packed_mud": case "terracotta": case "brown_terracotta": return "mud_brick";
                default: return "smooth_quartz";
            }
        }

        // A floor of crenellations with low parapets between the merlons.
        void Battlements(int r,int t,int y)
        {
            for(int z=-t;z<=t;z++) for(int x=-r;x<=r;x++)
            {
                if(Math.Abs(x)!=r && Math.Abs(z)!=t)continue;
                bool tower=(Math.Abs(x)==r && Math.Abs(z)==t) || ((x+z+r+t)&1)==0;
                Put(x,y,z,tower?s.Beam:wall);
                if(tower)Put(x,y+1,z,cap);
            }
        }

        enum Link { None, Pane, Rail, Wall }
        static Link Kind(string name)
        {
            if(name.EndsWith("_pane",StringComparison.Ordinal))return Link.Pane;
            if(name.EndsWith("_fence",StringComparison.Ordinal))return Link.Rail;
            if(name.EndsWith("_wall",StringComparison.Ordinal))return Link.Wall;
            return Link.None;
        }

        bool Connects(int key,Link kind,Facing toward)
        {
            if(!voxels.TryGetValue(key,out int block) || block==0)return false;
            string name=BlockMaterials.Name(block);
            Link other=Kind(name);
            if(other!=Link.None)return kind==other || (kind==Link.Pane && other==Link.Wall);
            if(name.EndsWith("_stairs",StringComparison.Ordinal))
            {
                int state=block-B(name)+11;
                return state/20==(int)toward && state%10==1;
            }
            if(name.EndsWith("_slab",StringComparison.Ordinal) || name.EndsWith("_door",StringComparison.Ordinal))return false;
            switch(name)
            {
                case "ladder": case "rail": case "chain": case "water": case "lantern":
                case "anvil": case "lectern": case "campfire": case "enchanting_table": return false;
                default: return true;
            }
        }

        // Compute from the finished local blueprint (including ruin damage), before
        // slicing it across chunks. No order-dependent neighbour updates required.
        int ConnectedState(int key,int block)
        {
            if(block!=glass && block!=rail && block!=wall && block!=stained)return block;
            Link kind=Kind(BlockMaterials.Name(block));
            bool e=Connects(key+1,kind,Facing.West), n=Connects(key-32,kind,Facing.South);
            bool s=Connects(key+32,kind,Facing.North), w=Connects(key-1,kind,Facing.East);
            if(kind!=Link.Wall)return block-(e?16:0)-(n?8:0)-(s?4:0)-(w?1:0);
            bool covered=voxels.TryGetValue(key+1024,out int above) && above!=0;
            bool straight=(n && s && !e && !w) || (e && w && !n && !s);
            int arms=(e?108:0)+(n?36:0)+(s?12:0)+(w?1:0);
            return block+arms*(covered?2:1)+(straight && !covered?6:0);
        }
    }
}
