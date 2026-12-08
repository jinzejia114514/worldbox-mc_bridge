using System;
using System.Reflection;
using NeoModLoader.api;
using UnityEngine;

namespace WbMcBridge
{
    /// <summary>
    /// WorldBox 侧模组入口。
    ///
    /// 职责：把当前 WorldBox 世界采集成一帧（<see cref="WbFrame"/>），
    /// 供同进程内的 Minecraft 1.21.1 服务端（<see cref="McServer"/>）使用。
    ///
    /// 采集是**增量**的：靠 <see cref="DirtyTiles"/> 在 <c>MapBox.setTileDirty</c> 上挂的钩子，
    /// 只重算真正被改过的格子；没有改动时这一帧几乎零开销。
    /// </summary>
    public class Main : BasicMod<Main>
    {
        /// <summary>采集间隔。脏格子驱动，所以可以设得很短（50 ms ≈ 20 Hz）。</summary>
        public const float FrameInterval = 0.05f;

        private static McServer _mc;
        private static WbFrame _latest;
        private static string _modFolder = ".";
        private static float _nextFrameAt;
        private static float _nextStatAt;
        private static long _seq;

        public static McServer Server { get { return _mc; } }

        /// <summary>当前最新一帧（客户端发区块时用）</summary>
        public static WbFrame LatestFrame { get { return _latest; } }

        /// <summary>模组目录（调试文件写在这里）</summary>
        public static string ModFolder { get { return _modFolder; } }

        protected override void OnModLoad()
        {
            Log("[main] WorldBox MC Bridge loading");
            try
            {
                _modFolder = GetDeclaration().FolderPath;
                // 每次启动重写日志，避免越滚越大
                try
                {
                    string p0 = System.IO.Path.Combine(_modFolder, "mod.log");
                    if (System.IO.File.Exists(p0))
                    {
                        System.IO.File.Delete(p0);
                    }
                }
                catch
                {
                }
            }
            catch (Exception e)
            {
                Log("[main] cannot resolve mod folder, using cwd: " + e.Message);
            }

            try
            {
                var decl = GetDeclaration();
                Log("[main] mod.json: version=" + decl.Version
                    + " uid=" + decl.UID
                    + " repo=" + (string.IsNullOrEmpty(decl.RepoUrl) ? "<空>" : decl.RepoUrl)
                    + " modType=" + decl.ModType);
            }
            catch (Exception e)
            {
                Log("[main] cannot read declaration: " + e.Message);
            }

            DirtyTiles.Install();

            _mc = new McServer(_modFolder);
            bool ok = _mc.Start();
            Log(ok ? "[main] Minecraft server ready on 25565" : "[main] MC server failed to start");
        }

        private void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextFrameAt)
            {
                return;
            }
            _nextFrameAt = now + FrameInterval;

            try
            {
                if (MapBox.instance == null || MapBox.width <= 0)
                {
                    return;
                }

                // 没有客户端就不采单位数据（这块最贵，2000 个单位每帧要造 2000 个对象）
                WbSnapshot.WantActors = _mc != null && _mc.HasClients;

                // MC 玩家在 WorldBox 里的人类化身（主线程）
                McPlayerActor.Tick();

                WbFrame frame = WbSnapshot.Build();
                if (frame != null)
                {
                    frame.seq = ++_seq;
                    _latest = frame;
                }

                // 单位数据是独立刷新的：地形没变时也要让服务端拿到最新的单位列表
                WbFrame cur = _latest;
                if (cur != null)
                {
                    cur.actors = WbSnapshot.LastActors;
                    cur.kingdoms = WbSnapshot.LastKingdoms;
                }

                if (frame == null)
                {
                    return;
                }

                if (now >= _nextStatAt)
                {
                    _nextStatAt = now + 10f;
                    Log(string.Format(
                        "[perf] frames={0} cells={1} verifyFixes={2} build={3:0.00}ms max={4:0.00}ms gc={5}KB seq={6} actors={7}",
                        WbSnapshot.FramesBuilt, WbSnapshot.CellsUpdated, WbSnapshot.VerifyFixes,
                        WbSnapshot.LastBuildMs, WbSnapshot.MaxBuildMs,
                        GC.GetTotalMemory(false) / 1024,
                        frame.seq, frame.actors != null ? frame.actors.Count : 0));
                }
            }
            catch (Exception e)
            {
                // 单帧失败不能让整个模组挂掉
                Log("[main] frame build failed: " + e);
            }
        }

        private static readonly object _logLock = new object();

        public static void Log(string message)
        {
            UnityEngine.Debug.Log("[WbMcBridge] " + message);
            // 同时落盘：Unity 的 Player.log 在这台机器上不刷新，只能自己写
            try
            {
                lock (_logLock)
                {
                    string path = System.IO.Path.Combine(_modFolder, "mod.log");
                    System.IO.File.AppendAllText(path, message + "\n");
                }
            }
            catch
            {
                // 写不了就算了，别让日志害死模组
            }
        }
    }
}
