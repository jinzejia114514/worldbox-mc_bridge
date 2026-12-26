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
        readonly TerrainFeed feed=new TerrainFeed();
        readonly EmbeddedPlayers players=new EmbeddedPlayers();
        internal bool ApplyPlayers()
        {
            if (loading || failed || stopping) return false;
            players.Apply();
            return players.Online;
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
            players.RemoveAvatars();
            stopping=true; wake.Set();
            if (worker!=null && worker.IsAlive && !worker.Join(30000)) Main.Log("[embedded] stop timed out");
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
                        try { players.Pulse(jvm,feed.Current); }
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
            var terrain=new TerrainSource(f,scale);
            if (!opened) {
                feed.Reset(terrain);
                jvm.Call(6,terrain.Settings());
                opened=true;
                jvm.Call(1,path);
                var bounds=terrain.Bounds;
                Main.Log("[embedded] ready :25565 map="+bounds.Width+"x"+bounds.Depth+" side="+bounds.Side+" seq="+f.seq);
                return;
            }
            var changed=feed.Update(terrain);
            if (changed.Length!=0) jvm.Call(2,changed);
        }
    }
}
