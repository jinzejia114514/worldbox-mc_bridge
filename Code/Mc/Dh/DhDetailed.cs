using System;
using System.Collections.Generic;

namespace WbMcBridge
{
    internal static partial class DhLodSource
    {
        // FullDataSourceV2 stores columns top-down, ordered by X then Z.
        // Only hold the four chunks for the current strip, never the entire map.
        internal static byte[] EncodeDetailed(DhLodView v,long pos,long timestamp)
        {
            int originX=(int)DhLodEncoder.OriginBlockX(pos),originZ=(int)DhLodEncoder.OriginBlockZ(pos);
            int scale=BlocksPerTile;
            var ids=new Dictionary<int,int>();
            var mapping=new List<string>();
            int[] offsets=new int[4097];
            var points=new List<DhPoint>(16384);
            var strip=new McChunkBody.Section[4][];
            for(int x=0;x<64;x++)
            {
                int wx=originX+x;
                if((x&15)==0 && wx<v.W*scale)
                {
                    for(int c=0;c<4 && originZ+16*c<v.H*scale;c++)
                        strip[c]=McChunkBody.BuildProjectedSections(wx>>4,(originZ>>4)+c,v.W,v.H,v.Tiles,v.Kinds,
                            v.YGrid,v.Props,v.Biomes,v.BiomeNames,scale,v.WaterTop,v.Architecture);
                }
                for(int z=0;z<64;z++)
                {
                    offsets[x*64+z]=points.Count;
                    if(wx>=v.W*scale || originZ+z>=v.H*scale)continue;
                    var chunk=strip[z>>4];
                    int col=((z&15)<<4)|(x&15);
                    int biome=BiomeSlot(chunk[0].Biome[((z&15)>>2)*4+((x&15)>>2)]);
                    int state=0,top=McChunkBody.Height,sky=15;
                    for(int y=McChunkBody.Height-1;y>=-1;y--)
                    {
                        int next=y<0?0:chunk[y>>4].Blocks[((y&15)<<8)+col];
                        if(next==state) continue;
                        if(state!=0)
                        {
                            int key=(state<<4)|biome;
                            if(!ids.TryGetValue(key,out int id))
                            {
                                id=mapping.Count;
                                ids.Add(key,id);
                                mapping.Add(BiomeStates[biome]+"_DH-BSW_minecraft:"+BlockMaterials.Name(state));
                            }
                            points.Add(new DhPoint { Id=id, Height=top-y-1, RelMinY=y+1,
                                SkyLight=(byte)sky,BlockLight=BlockMaterials.Light(state) });
                            if(sky>0) {
                                string material=BlockMaterials.Name(state);
                                if(material=="water" || material.EndsWith("_leaves",StringComparison.Ordinal))
                                    sky=Math.Max(0,sky-(top-y-1));
                                else if(!material.EndsWith("glass",StringComparison.Ordinal)) sky=0;
                            }
                        }
                        state=next;top=y+1;
                    }
                }
            }
            offsets[4096]=points.Count;
            return DhLodEncoder.EncodeColumns(pos,points,offsets,mapping,timestamp);
        }
    }
}
