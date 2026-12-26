using System;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace WbMcBridge.Mc
{
    // NeoForge owns the Java listener. The queue contains owned copies, never Unity objects.
    internal sealed class EmbeddedMinecraftServer
    {
        readonly string root;
        readonly Harmony hooks = new Harmony("yg.worldbox.mcbridge.embedded");
        readonly Queue<Action> jobs = new Queue<Action>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly EmbeddedJvm jvm = new EmbeddedJvm();
        static EmbeddedMinecraftServer active;
        DimensionMaps maps;
        volatile bool away;
        volatile bool ready;
        volatile int viewDistance=5;
        string viewResult;
        internal static bool HasPlayers { get { return active?.players.Online == true; } }
        internal static int ViewDistance { get { return active==null ? 5 : active.viewDistance; } }
        internal static bool SetViewDistance(int chunks)
        {
            var a=active;
            if(a==null || !a.ready || a.failed || a.stopping || chunks<2 || chunks>32) return false;
            int generation=a.epoch;
            a.Enqueue(()=> {
                if(generation!=a.epoch || !a.opened) return;
                try {
                    a.viewDistance=a.jvm.Call(10,new[]{(byte)chunks});
                    Interlocked.Exchange(ref a.viewResult,"服务端视距已设为 "+a.viewDistance+" 区块");
                    Main.Log("[embedded] view-distance="+a.viewDistance);
                } catch(Exception e) {
                    Main.Log("[embedded] view distance failed: "+e);
                    Interlocked.Exchange(ref a.viewResult,"视距更新失败，详见 mod.log");
                }
            });
            return true;
        }
        float nextMap;
        Thread worker;
        volatile bool stopping, failed, saved;
        volatile int epoch;
        string source;
        long sent = -1;
        float next;
        bool loading, warned;
        // Below are worker-only, including the immutable copy currently being processed.
        bool opened;
        readonly TerrainFeed feed=new TerrainFeed();
        readonly EmbeddedPlayers players=new EmbeddedPlayers();
        internal bool ApplyPlayers()
        {
            if (loading || failed || stopping) return false;
            return players.Apply(maps.Current);
        }
        static void FilterSave(SavedMap __instance)
        {
            if (__instance.actors_data!=null) __instance.actors_data.RemoveAll(a=>a!=null && McPlayerActor.IsAvatar(a.id));
        }
        int pending;

        internal EmbeddedMinecraftServer(string mod) { root=Path.GetFullPath(Path.Combine(mod,"Server")); }
        internal void Start()
        {
            active=this;
            EndSky.Install(hooks);
            hooks.Patch(AccessTools.Method(typeof(SaveManager),"loadData",new[]{typeof(SavedMap),typeof(string)}),
                prefix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(Load)));
            hooks.Patch(AccessTools.Method(typeof(MapBox),"generateNewMap",Type.EmptyTypes),
                prefix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(Generate)));
            hooks.Patch(AccessTools.Method(typeof(MapBox),"finishingUpLoading",Type.EmptyTypes),
                postfix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(Finish)));
            hooks.Patch(AccessTools.Method(typeof(Toolbox),"MoveSafely",new[]{typeof(string),typeof(string)}),
                postfix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(Moved)));
            hooks.Patch(AccessTools.Method(typeof(SavedMap),"create",Type.EmptyTypes),
                postfix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(FilterSave)));
            hooks.Patch(AccessTools.Method(typeof(SaveManager),"saveMapData",new[]{typeof(string),typeof(bool)}),
                prefix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(Saving)));
            hooks.Patch(AccessTools.Method(typeof(WorldBehaviourOcean),"updateOcean"),
                prefix:new HarmonyMethod(typeof(EmbeddedMinecraftServer),nameof(AllowOcean)));
            Application.quitting+=Stop;
            Application.wantsToQuit+=ConfirmQuit;
            worker=new Thread(Run,4*1024*1024){IsBackground=true,Name="WBMC embedded"};
            worker.Start();
        }
        internal static bool InEnd { get { return active!=null && active.maps!=null && active.maps.IsEnd; } }
        static bool AllowOcean() { return !InEnd; }
        static bool Saving(string __0,bool __1,ref SavedMap __result)
        {
            var maps=active.maps;
            if (maps==null || maps.Internal || maps.Current==0) return true;
            __result=maps.SaveAway(__0,__1);
            return false;
        }
        internal static void Travel(int index)
        {
            var a=active;
            if(a==null || !a.ready || a.loading || a.maps==null || SmoothLoader.isLoading()) {
                WorldTip.showNow("请等待 MC 桥接地图加载完成",false,"top"); return;
            }
            if(a.maps.Current==index) return;
            try {
                a.away=true;
                a.players.RemoveAvatars();
                a.maps.Travel(index);
                if(!InEnd) EndSky.Restore();
                a.SendMaps();
            } catch(Exception e) {
                a.away=a.maps.Current!=0;
                Main.Log("[maps] switch failed: "+e);
                WorldTip.showNow("地图切换失败，详见 mod.log",false,"top");
            }
        }
        internal bool TickMaps(float now)
        {
            string result=Interlocked.Exchange(ref viewResult,null);
            if(result!=null) WorldTip.showNow(result,false,"top");
            if(loading || SmoothLoader.isLoading() || MapBox.instance==null || MapBox.width<=0) return true;
            if(maps==null) {
                maps=new DimensionMaps(root);
                try { maps.Open(source); }
                catch(Exception e) { Main.Log("[maps] open failed: "+e); WorldTip.showNow("副地图读取失败，详见 mod.log",false,"top"); }
            }
            if(!maps.Ready) return true;
            if(!away) return false;
            // Only the overworld publishes WbFrames. Side maps still need the
            // Unity-thread avatar, skin and disconnect updates each frame.
            LiveView.Tick();
            ApplyPlayers();
            McPlayerActor.Tick();
            if(now>=nextMap) {
                nextMap=now+1;
                if(maps.Sample()) SendMaps();
            }
            return true;
        }
        void SendMaps()
        {
            var snapshot=maps.Snapshot();
            Enqueue(()=> { if(opened) jvm.Call(9,snapshot); });
        }
        static void Load(string __1)
        {
            if(active.maps!=null && active.maps.Transition) { active.loading=true; return; }
            active.Switch(__1);
        }
        static void Generate() { active.Switch(null); }
        static void Finish()
        {
            if(active.maps!=null && active.maps.Transition) {
                active.maps.Finish();
                active.away=active.maps.Current!=0;
                active.next=0;
            }
            active.loading=false;
            DirtyTiles.MarkAll();
        }
        void Switch(string path)
        {
            EndSky.Restore();
            ready=false;
            if(maps!=null) { maps.Dispose(); maps=null; }
            away=false;
            players.RemoveAvatars();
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
            if (active==null || active.loading || active.stopping) return;
            if(active.maps!=null && active.maps.Internal) { active.maps.Moved(folder); return; }
            if(active.maps==null || !active.maps.Ready) return;
            try {
                active.maps.SaveSides(folder);
                if(active.failed) throw new IOException("Minecraft unavailable");
                if(active.away) active.SendMaps();
                active.Save(folder);
            } catch(Exception e) {
                Main.Log("[maps] save failed: "+e);
                WorldTip.showNow("三图存档未完整保存，请查看 mod.log",false,"top");
            }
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
            EndSky.Restore();
            players.RemoveAvatars();
            stopping=true; wake.Set();
            if (worker!=null && worker.IsAlive && !worker.Join(30000)) Main.Log("[embedded] stop timed out");
            if(maps!=null) maps.Dispose();
        }
        void Enqueue(Action job) { lock(jobs) jobs.Enqueue(job); wake.Set(); }
        void Close()
        {
            players.Close();
            if (!opened) return;
            jvm.Call(4,""); opened=false; Main.Log("[embedded] session closed");
        }
        void Run()
        {
            try {
                jvm.Load(root);
                feed.Start(jvm);
                Main.Log("[embedded] JVM loaded, PID="+System.Diagnostics.Process.GetCurrentProcess().Id);
                while (true) {
                    Action job;
                    lock (jobs) job=jobs.Count==0 ? null : jobs.Dequeue();
                    if (job!=null) job();
                    else if (stopping) break;
                    else if (!opened) wake.WaitOne();
                    else if (!wake.WaitOne(players.Online ? McServer.EntityTickMs : 150)) {
                        try { players.Pulse(jvm,feed.Current,away); }
                        catch (Exception e) { Main.Log("[embedded] entity sync failed: "+e); players.Close(); }
                    }
                }
            } catch (Exception e) { failed=true; Main.Log("[embedded] failed: "+e); }
            finally {
                try { Close(); } catch (Exception e) { Main.Log("[embedded] stop failed: "+e); }
                feed.Stop();
                jvm.Dispose();
            }
        }
        internal void Publish(WbFrame f,float now)
        {
            if (failed || stopping || loading || SmoothLoader.isLoading() || f.seq==sent || now<next ||
                Interlocked.CompareExchange(ref pending,1,0)!=0) return;
            int generation=epoch, scale=McProjection.Current.Scale;
            string path=source;
            var dimensions=sent<0 ? maps.Snapshot() : null;
            // WbSnapshot reuses these arrays after three frames. Materialize on the Unity thread.
            var frame=new WbFrame { w=f.w,h=f.h,seq=f.seq,kinds=new List<string>(f.kinds),biomes=new List<string>(f.biomes),
                tilesBytes=(byte[])f.tilesBytes.Clone(), heightsBytes=(byte[])f.heightsBytes.Clone(),
                basesBytes=(byte[])f.basesBytes.Clone(),propsBytes=(byte[])f.propsBytes.Clone(),biomesBytes=(byte[])f.biomesBytes.Clone() };
            sent=f.seq; next=now+1f;
            Enqueue(()=> {
                try { if (generation==epoch && !stopping) Sync(frame,scale,path,dimensions,generation); }
                finally { Interlocked.Exchange(ref pending,0); }
            });
        }
        void Sync(WbFrame f,int scale,string path,byte[] dimensions,int generation)
        {
            var terrain=new TerrainSource(f,scale);
            if (!opened) {
                feed.Reset(terrain);
                jvm.Call(6,terrain.Settings());
                jvm.Call(9,dimensions);
                opened=true;
                viewDistance=jvm.Call(1,path);
                ready=generation==epoch;
                var bounds=terrain.Bounds;
                Main.Log("[embedded] ready :25565 map="+bounds.Width+"x"+bounds.Depth+" side="+bounds.Side+" seq="+f.seq+" view-distance="+viewDistance);
                return;
            }
            var changed=feed.Update(terrain);
            if (changed.Length!=0) jvm.Call(2,changed);
        }
    }
}
