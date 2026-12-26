using System;
using System.Collections.Generic;
using UnityEngine;

namespace WbMcBridge.Mc
{
    // MapGenerator.prepare schedules jobs against World.world. Only run its array-based
    // noise stages here. The gradients use local coordinates so other players stay online.
    internal static class DimensionGenerator
    {
        internal const int Size=128, Count=Size*Size;
        internal static SavedMap Create(bool end, byte[] surface)
        {
            string id=end ? "donut" : "box_world";
            var preset=AssetManager.map_gen_templates.get(id);
            var v=preset.values;
            var random=new System.Random(Guid.NewGuid().GetHashCode());
            var grid=new WorldTile[Size,Size];
            for(int y=0;y<Size;y++) for(int x=0;x<Size;x++)
                grid[x,y]=new WorldTile(x,y,y*Size+x);
            if(v.main_perlin_noise_stage) Noise(grid,random,1,v.perlin_scale_stage_1,false);
            for(int y=0;y<Size;y++) for(int x=0;x<Size;x++) {
                var tile=grid[x,y];
                float r=Radius(x,y);
                if(preset.force_height_to>0) tile.Height=preset.force_height_to;
                if(v.add_center_gradient_land && r<.9f) tile.Height+=(int)(150*(.9f-r));
                if(v.add_center_lake && r<.6f) tile.Height=(int)(tile.Height*(r-.2f)/.4f);
            }
            if(v.perlin_noise_stage_2) Noise(grid,random,.2f,4*v.perlin_scale_stage_2,true);
            if(v.perlin_noise_stage_3) Noise(grid,random,.1f,10*v.perlin_scale_stage_3,true);
            if(v.ring_effect) {
                // GeneratorTool.ApplyRingEffect targets the live map. Resolve the
                // same tile thresholds once, then apply them to the detached map.
                var ring=new int[256];
                for(int h=0;h<ring.Length;h++) ring[h]=h;
                foreach(var type in AssetManager.tiles.list) {
                    if(type.additional_height==null) continue;
                    foreach(int delta in type.additional_height) {
                        int h=type.height_min-delta;
                        if(h>=0 && h<256 && ring[h]==h) ring[h]=type.height_min;
                    }
                }
                foreach(var tile in grid) tile.Height=ring[tile.Height];
            }

            var map=new SavedMap {width=Size/64,height=Size/64,saveVersion=Config.WORLD_SAVE_VERSION,
                mapStats=new MapStats {name=end ? "末地" : "下界"},hotkey_tabs_data=new HotkeyTabsData(),
                tileArray=new int[Size][],tileAmounts=new int[Size][]};
            map.init();
            if(!end) map.worldLaws.dict["world_law_forever_lava"].boolVal=true;
            map.mapStats.generateLifeDNA();
            int land=0;
            for(int y=0;y<Size;y++) {
                var types=new List<int>();
                var lengths=new List<int>();
                for(int x=0;x<Size;x++) {
                    int h=grid[x,y].Height;
                    if(v.gradient_round_edges)
                        h=(int)(h*Mathf.Clamp01((.99f-Radius(x,y))/.14f));
                    if(v.add_mountain_edges && (x==0 || y==0 || x==Size-1 || y==Size-1)) h=220;
                    bool dry=h>=TileLibrary.sand.height_min;
                    if(dry) land++;
                    string tile=end ? (dry ? "sand" : "pit_deep_ocean")
                        : !dry ? "lava3" : h>=210 ? "mountains" : h>=128 ? "soil_high:infernal_high" : "soil_low:infernal_low";
                    int code=map.getTileMapID(tile);
                    if(types.Count>0 && types[types.Count-1]==code) lengths[lengths.Count-1]++;
                    else { types.Add(code); lengths.Add(1); }
                    surface[(Size-1-y)*Size+x]=dry ? (byte)h : (byte)0;
                }
                map.tileArray[y]=types.ToArray();
                map.tileAmounts[y]=lengths.ToArray();
            }
            Main.Log("[maps] "+id+" land="+land+" / "+Count);
            return map;
        }
        static float Radius(int x,int y)
        {
            float dx=x-Size/2,dy=y-Size/2;
            return Mathf.Sqrt(dx*dx+dy*dy)/(Size/2);
        }
        static void Noise(WorldTile[,] grid,System.Random rng,float weight,int scale,bool subtract)
        {
            if(scale>0) GeneratorTool.ApplyPerlinNoise(grid,Size,Size,rng.Next(1000000),rng.Next(1000000),weight,scale,subtract);
        }
    }
}
