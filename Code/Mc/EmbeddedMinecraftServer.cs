using System;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace WbMcBridge.Mc
{
    // The only Java listener is vanilla. The queue contains owned copies, never Unity objects.
    internal sealed class EmbeddedMinecraftServer
    {
        readonly string root;
        readonly Harmony hooks = new Harmony("yg.worldbox.mcbridge.embedded");
        readonly Queue<Action> jobs = new Queue<Action>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly EmbeddedJvm jvm = new EmbeddedJvm();
        static EmbeddedMinecraftServer active;
        Thread worker;
        volatile bool stopping, failed, saved;
        volatile int epoch;
        string source;
        long sent = -1;
        float next;
        bool loading, warned;
        // Below are worker-only, including the immutable copy currently being processed.
        bool opened;
        int originX, originZ;
        float[] grid;
        short[] water;
        int pending;

        internal EmbeddedMinecraftServer(string mod) { root=Path.GetFullPath(Path.Combine(mod,"Server")); }
        internal void Start()
        {
            active=this;
            hooks.Patch(AccessTools.Method(typeof(SaveManager),"loadData",new[]{typeof(SavedMap),typeof(string)}),
                prefix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(Load)));
            hooks.Patch(AccessTools.Method(typeof(MapBox),"generateNewMap",Type.EmptyTypes),
                prefix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(Generate)));
            hooks.Patch(AccessTools.Method(typeof(MapBox),"finishingUpLoading",Type.EmptyTypes),
                postfix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(Finish)));
            hooks.Patch(AccessTools.Method(typeof(Toolbox),"MoveSafely",new[]{typeof(string),typeof(string)}),
                postfix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(Moved)));
            Application.quitting+=Stop;
            Application.wantsToQuit+=ConfirmQuit;
            worker=new Thread(Run,4*1024*1024){IsBackground=true,Name="WBMC embedded"};
            worker.Start();
        }
        static void Load(string __1) { active.Switch(__1); }
        static void Generate() { active.Switch(null); }
        static void Finish() { active.loading=false; DirtyTiles.MarkAll(); }
        void Switch(string path)
        {
            epoch++; loading=true; source=path; saved=!string.IsNullOrEmpty(path); warned=false;
            sent=-1; next=0;
            Enqueue(Close);
        }
        static void Moved(string __1,bool __result)
        {
            if (!__result || string.IsNullOrEmpty(__1)) return;
            string name=Path.GetFileName(__1);
            if (name!="map.wbox" && name!="map.wbax") return;
            string folder=Path.GetDirectoryName(Path.GetFullPath(__1));
            if (folder.IndexOf("workshop_upload",StringComparison.OrdinalIgnoreCase)>=0) return;
            if (active==null || active.loading || active.stopping || active.failed) return;
            active.Save(folder);
        }
        void Save(string folder)
        {
            int generation=epoch;
            // Queue behind the last terrain operation; don't block Unity during disk I/O.
            Enqueue(()=> {
                if (!opened) { Main.Log("[embedded] no MC session to save yet"); return; }
                try {
                    jvm.Call(3,folder);
                    if (generation==epoch && folder.IndexOf("autosaves",StringComparison.OrdinalIgnoreCase)<0) saved=true;
                    Main.Log("[embedded] snapshot saved: "+folder);
                } catch (Exception e) { Main.Log("[embedded] snapshot failed: "+e); }
            });
        }
        bool ConfirmQuit()
        {
            if (saved || warned || failed || sent<0) return true;
            warned=true;
            WorldTip.showNow("世界未保存，Minecraft 进度也会丢失。再次退出将放弃进度。",false,"top");
            return false;
        }
        internal void Stop()
        {
            if (stopping) return;
            Application.quitting-=Stop; Application.wantsToQuit-=ConfirmQuit;
            hooks.UnpatchSelf(); active=null;
            stopping=true; wake.Set();
            if (worker!=null && worker.IsAlive && !worker.Join(30000)) Main.Log("[embedded] stop timed out");
        }
        void Enqueue(Action job) { lock(jobs) jobs.Enqueue(job); wake.Set(); }
        void Close()
        {
            if (!opened) return;
            jvm.Call(4,""); opened=false; Main.Log("[embedded] session closed");
        }
        void Run()
        {
            try {
                jvm.Load(root);
                Main.Log("[embedded] JVM loaded, PID="+System.Diagnostics.Process.GetCurrentProcess().Id);
                while (true) {
                    Action job;
                    lock (jobs) job=jobs.Count==0 ? null : jobs.Dequeue();
                    if (job!=null) job();
                    else if (stopping) break;
                    else wake.WaitOne();
                }
            } catch (Exception e) { failed=true; Main.Log("[embedded] failed: "+e); }
            finally {
                try { Close(); } catch (Exception e) { Main.Log("[embedded] stop failed: "+e); }
                jvm.Dispose();
            }
        }
        internal void Publish(WbFrame f,float now)
        {
            if (failed || stopping || loading || SmoothLoader.isLoading() || f.seq==sent || now<next ||
                Interlocked.CompareExchange(ref pending,1,0)!=0) return;
            int generation=epoch, scale=McProjection.Current.Scale;
            string path=source;
            // WbSnapshot reuses these arrays after three frames. Materialize on the Unity thread.
            var frame=new WbFrame { w=f.w,h=f.h,seq=f.seq,kinds=new List<string>(f.kinds),biomes=new List<string>(f.biomes),
                tilesBytes=(byte[])f.tilesBytes.Clone(), heightsBytes=(byte[])f.heightsBytes.Clone(),
                basesBytes=(byte[])f.basesBytes.Clone(),propsBytes=(byte[])f.propsBytes.Clone(),biomesBytes=(byte[])f.biomesBytes.Clone() };
            sent=f.seq; next=now+1f;
            Enqueue(()=> {
                try { if (generation==epoch && !stopping) Sync(frame,scale,path); }
                finally { Interlocked.Exchange(ref pending,0); }
            });
        }
        void Sync(WbFrame f,int scale,string path)
        {
            int w=f.w,h=f.h;
            var kinds=f.kinds.ToArray(); var biomes=f.biomes.ToArray();
            grid=McChunkBody.BuildYGrid(f.heightsBytes,f.basesBytes,w,h,grid);
            water=McChunkBody.BuildWaterTop(f.tilesBytes,kinds,grid,w,h,water,scale);
            bool first=!opened;
            if (first) {
                opened=true;
                int restored=jvm.Call(1,path);
                if (restored!=0) { originX=(restored-1)>>16; originZ=(restored-1)&65535; }
                else {
                    int best=int.MaxValue;
                    originX=Math.Max(0,w*scale/32-1); originZ=Math.Max(0,h*scale/32-1);
                    for (int z=1;z<h-1;z++) for (int x=1;x<w-1;x++) {
                        int distance=Math.Abs(x-w/2)+Math.Abs(z-h/2);
                        if (distance>=best || grid[z*w+x]<64 || grid[z*w+x]>150) continue;
                        int cx=(x*scale+8)/16-1,cz=(z*scale+8)/16-1;
                        if (cx<0 || cz<0 || (cx+2)*16>w*scale || (cz+2)*16>h*scale) continue;
                        best=distance; originX=cx; originZ=cz;
                    }
                }
            }
            int sx=originX*16+16, sz=originZ*16+16;
            int sy=McChunkBody.SurfaceAt(grid,w,h,sx,sz,scale)+1;
            int writes=0;
            var bytes=new byte[20+McChunkBody.SectionCount*8192];
            for (int z=originZ;z<originZ+2;z++) for (int x=originX;x<originX+2;x++) {
                var sections=McChunkBody.BuildSections(x,z,w,h,f.tilesBytes,kinds,grid,f.propsBytes,f.biomesBytes,biomes,scale,water);
                Buffer.BlockCopy(new[]{x,z,sx,sy,sz},0,bytes,0,20);
                for (int i=0;i<sections.Length;i++) Buffer.BlockCopy(sections[i].Blocks,0,bytes,20+i*8192,8192);
                writes+=jvm.Call(2,bytes);
            }
            if (first || writes!=0) Main.Log("[embedded] "+(first?"ready :25565 ":"")+"seq="+f.seq+" spawn="+sx+","+sy+","+sz+" changed="+writes);
        }
    }
}
