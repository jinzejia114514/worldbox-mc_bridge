using System;
using System.Collections.Generic;
using System.Threading;

namespace WbMcBridge.Mc
{
    // Only store a snapshot and the hashes of chunks actually requested, not a world of 384-high arrays.
    internal sealed class TerrainSource
    {
        readonly WbFrame f;
        readonly int scale;
        readonly string[] kinds, biomes;
        readonly float[] grid;
        readonly short[] water;
        internal readonly McWorldBounds Bounds;
        internal readonly DhLodView Lod;
        internal TerrainSource(WbFrame frame,int scale)
        {
            f=frame; this.scale=scale; Bounds=new McWorldBounds(f.w,f.h,scale);
            kinds=f.kinds.ToArray(); biomes=f.biomes.ToArray();
            grid=McChunkBody.BuildTerrainGrid(f.heightsBytes,f.basesBytes,f.w,f.h,null,f.tilesBytes,kinds);
            water=McChunkBody.BuildWaterTop(f.tilesBytes,kinds,grid,f.w,f.h,null,scale);
            Lod=DhLodSource.MakeView(f.w,f.h,f.tilesBytes,kinds,f.biomesBytes,biomes,f.heightsBytes,grid,water,f.seq);
            Lod.Props=f.propsBytes; Lod.Architecture=f.architecture;
        }
        internal EmbeddedPlayers.Position Player(int id,string name,double x,double z)
        {
            return new EmbeddedPlayers.Position {Id=id,Name=name,
                X=Math.Max(0,Math.Min(f.w-1,(int)Math.Floor(x/scale))),
                Z=Math.Max(0,Math.Min(f.h-1,f.h-1-(int)Math.Floor(z/scale)))};
        }
        internal void Entities(McEntitySync view,System.IO.Stream output,WbFrame frame,double x,double y,double z)
        {
            view.Update(output,frame,x,y,z,grid,f.w,f.h,scale,McServer.EntityRadiusBlocks,
                McServer.EntityMaxCount,McPlayerActor.AvatarIdOf(view.Viewer),water);
        }
        internal static WbFrame Copy(WbFrame f)
        {
            // WbSnapshot reuses these arrays after three frames. Materialize on the Unity thread.
            return new WbFrame { w=f.w,h=f.h,seq=f.seq,kinds=new List<string>(f.kinds),biomes=new List<string>(f.biomes),
                tilesBytes=(byte[])f.tilesBytes.Clone(), heightsBytes=(byte[])f.heightsBytes.Clone(),
                basesBytes=(byte[])f.basesBytes.Clone(),propsBytes=(byte[])f.propsBytes.Clone(),
                architecture=(ushort[])f.architecture?.Clone(),biomesBytes=(byte[])f.biomesBytes.Clone() };
        }
        internal byte[] PlayChunk(int x,int z)
        {
            return McChunkBody.Build(x,z,f.w,f.h,f.tilesBytes,kinds,grid,f.propsBytes,f.biomesBytes,biomes,scale,water,f.architecture);
        }
        internal long Hash(int x,int z)
        {
            return McChunkBody.ChunkContentHash(x,z,f.w,f.h,f.tilesBytes,f.basesBytes,f.propsBytes,f.biomesBytes,grid,water,scale,8,f.architecture);
        }
        internal int Ground(int x,int z)
        {
            return Math.Max(McChunkBody.ColumnWaterTop(water,f.w,f.h,x,z,scale),
                McChunkBody.SurfaceAt(grid,f.w,f.h,x,z,scale,water))+1;
        }
        internal void Spawn(out int sx,out int sy,out int sz)
        {
            sx=Bounds.Width/2; sz=Bounds.Depth/2; int best=int.MaxValue;
            for (int z=1;z<f.h-1;z++) for (int x=1;x<f.w-1;x++) {
                int distance=Math.Abs(x-f.w/2)+Math.Abs(z-f.h/2),i=z*f.w+x;
                if (distance>=best || grid[i]<64 || grid[i]>150 || water[i]!=McChunkBody.NoWater) continue;
                string kind=kinds[f.tilesBytes[i]];
                if (kind=="lava" || kind=="water" || kind=="volcano" || f.propsBytes[i]!=0) continue;
                best=distance; sx=x*scale+scale/2; sz=z*scale+scale/2;
            }
            sy=Math.Max(McChunkBody.SeaLevel+1,Ground(sx,sz));
        }
        internal byte[] Settings()
        {
            Spawn(out int sx,out int sy,out int sz);
            byte[] registration=McServer.ChannelRegistration();
            byte[] bytes=new byte[20+registration.Length];
            Buffer.BlockCopy(new[]{Bounds.Width,Bounds.Depth,sx,sy,sz},0,bytes,0,20);
            Buffer.BlockCopy(registration,0,bytes,20,registration.Length);
            return bytes;
        }
        internal long Hash(int key)
        {
            return Hash((key>>15)-16384,(key&32767)-16384);
        }
        internal byte[] Chunk(int key)
        {
            int x=(key>>15)-16384,z=(key&32767)-16384;
            var sections=McChunkBody.BuildProjectedSections(x,z,f.w,f.h,f.tilesBytes,kinds,grid,f.propsBytes,f.biomesBytes,biomes,scale,water,f.architecture);
            var bytes=new byte[McChunkBody.SectionCount*8192];
            for (int i=0;i<sections.Length;i++) Buffer.BlockCopy(sections[i].Blocks,0,bytes,i*8192,8192);
            return bytes;
        }
    }

    internal sealed class TerrainFeed
    {
        readonly Dictionary<int,long> hashes=new Dictionary<int,long>();
        volatile TerrainSource current;
        internal TerrainSource Current { get { return current; } }
        volatile bool done;
        Thread thread;
        internal void Start(EmbeddedJvm vm)
        {
            thread=new Thread(()=>Serve(vm),4*1024*1024){Name="WBMC terrain",IsBackground=true};
            thread.Start();
        }
        void Serve(EmbeddedJvm vm)
        {
            try {
                using (var worker=vm.AttachTerrainThread()) {
                    var empty=new byte[0]; byte[] answer=empty;
                    while (!done) {
                        int key=worker.Call(5,answer); answer=empty;
                        if (key==0) continue;
                        try {
                            bool watch=(key & (1<<30))!=0;
                            key &= (1<<30)-1;
                            TerrainSource source;
                            lock(hashes) { source=current; hashes[key]=source.Hash(key); }
                            answer=watch ? new byte[1] : source.Chunk(key);
                        } catch (Exception e) { Main.Log("[terrain] build failed: "+e); }
                    }
                }
            } catch (Exception e) { Main.Log("[terrain] thread failed: "+e); }
        }
        internal void Stop() { done=true; if (thread!=null) thread.Join(2000); }
        internal void Reset(TerrainSource source) { lock(hashes) { current=source; hashes.Clear(); } }
        internal byte[] Update(TerrainSource source)
        {
            int[] keys;
            lock(hashes) { current=source; keys=new int[hashes.Count]; hashes.Keys.CopyTo(keys,0); }
            var changed=new List<int>();
            foreach (int key in keys) {
                long hash=source.Hash(key);
                lock (hashes) {
                    if (hashes[key]==hash) continue;
                    hashes[key]=hash; changed.Add(key);
                }
            }
            byte[] bytes=new byte[changed.Count*4];
            Buffer.BlockCopy(changed.ToArray(),0,bytes,0,bytes.Length);
            return bytes;
        }
    }
}
