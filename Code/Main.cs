using System;
using HarmonyLib;
using NeoModLoader.api;
using UnityEngine;
using WbMcBridge.Be;

namespace WbMcBridge
{
    /// <summary>
    /// WorldBox 侧模组入口。
    ///
    /// 职责：把当前 WorldBox 世界采集成一帧（<see cref="WbFrame"/>），
    /// 生存服通过进程内 JVM 取得地形，基岩版继续读取原来的快照。
    ///
    /// 采集分两条互不影响的线，每条自己在 <see cref="WbSnapshot"/> 里卡节拍：
    /// <list type="bullet">
    /// <item>地形是**增量**的：靠 <see cref="DirtyTiles"/> 在 <c>MapBox.setTileDirty</c> 上挂的钩子，
    /// 只重算真正被改过的格子；没有改动时这一帧几乎零开销。</item>
    /// <item>单位和事件不看脏格子，固定 20 Hz。单位走路不写 tile，这两条必须分开跑。</item>
    /// </list>
    /// 所以这里每帧都调 <see cref="WbSnapshot.TickActors"/>，不管地形有没有变。
    /// </summary>
    public class Main : BasicMod<Main>
    {
        /// <summary>
        /// 主循环节拍（50 ms ≈ 20 Hz）。地形增量更新和单位采集都以它为上限，
        /// 各自内部再按自己的间隔卡一次。
        /// </summary>
        public const float FrameInterval = 0.05f;

        private static Mc.EmbeddedMinecraftServer _embeddedMinecraft;
        private static volatile WbFrame _latest;
        private static string _modFolder = ".";
        private static float _nextFrameAt;
        private static float _nextStatAt;
        private static long _seq;

        public static McServer Server { get; private set; }
        private static Harmony _lightHooks;
        private static bool _loading;
        private static string _source;
        internal static bool HasJvm => _embeddedMinecraft != null;
        internal static bool Switching { get; private set; }
        private static bool targetLight, fallbackAttempted;

        internal static string SwitchMode(bool light)
        {
            if (Switching || ServerInstaller.Busy || _loading || _embeddedMinecraft?.Loading==true || SmoothLoader.isLoading()) return "正在加载，请稍后再试";
            if (Server?.HasClients == true || Mc.EmbeddedMinecraftServer.HasPlayers) return "请先退出 MC 服务器";
            if (light && Server==null && (_embeddedMinecraft==null || Mc.EmbeddedMinecraftServer.Failed)) {
                targetLight=true;
                Switching=true;
                return "正在重试轻量服";
            }
            if (light == BridgeSettings.Lightweight && (!light ? !Mc.EmbeddedMinecraftServer.Failed : Server!=null)) return "当前已是该模式";
            if (!light && (!BridgeSettings.Prepared || !ServerInstaller.Accepted)) return "请先在安装页完成安装";
            if (light && _embeddedMinecraft?.CanPause!=true) return "请回到主世界并等服务端就绪";
            if (!light && _embeddedMinecraft != null && Mc.EmbeddedMinecraftServer.Failed) return "JVM 异常，请查看日志并重启";
            fallbackAttempted = false;
            targetLight = light;
            Switching = true;
            if (light) _embeddedMinecraft.Pause();
            else {
                StopLightweight();
                if (_embeddedMinecraft == null) {
                    _embeddedMinecraft = new Mc.EmbeddedMinecraftServer(_modFolder);
                    try { _embeddedMinecraft.Start(_source); }
                    catch(Exception e) {
                        Log("[embedded] start failed: "+e);
                        Switching=false;
                        var broken=_embeddedMinecraft;
                        _embeddedMinecraft=null;
                        try { broken.Stop(); } catch(Exception cleanup) { Log("[embedded] "+cleanup); }
                        try { StartLightweight(); }
                        catch(Exception retry) {
                            StopLightweight();
                            Log("[light] "+retry);
                            return "启动失败，请检查端口后重试";
                        }
                        return "启动失败，已恢复轻量服";
                    }
                } else _embeddedMinecraft.Resume();
                WbSnapshot.ForceRescan();
            }
            return "切换中，请稍候";
        }

        private static void PollMode()
        {
            if (!Switching) return;
            bool failed = _embeddedMinecraft!=null && Mc.EmbeddedMinecraftServer.Failed;
            if (failed && _embeddedMinecraft.ReleasingPort) return;
            if (failed) fallbackAttempted=true;
            if (targetLight && _embeddedMinecraft!=null && !_embeddedMinecraft.Paused && !failed) {
                if (_embeddedMinecraft.PauseFailed) {
                    Switching = false;
                    WorldTip.showNow("暂存失败，保留完整模式",false,"top");
                }
                return;
            }
            if (!targetLight && !failed && !Mc.EmbeddedMinecraftServer.Ready) return;
            Switching = false;
            if (targetLight || failed) {
                try { StartLightweight(); }
                catch (Exception e) {
                    StopLightweight();
                    if (!failed) _embeddedMinecraft?.Resume();
                    Log("[light] switch failed: " + e);
                    WorldTip.showNow("轻量服启动失败，请检查端口",false,"top");
                    return;
                }
            }
            BridgeSettings.Lightweight = Server != null;
            try { BridgeSettings.SaveServer(BridgeSettings.Lightweight, BridgeSettings.LightView); }
            catch(Exception ex) {
                Log("[settings] mode save failed: "+ex);
                WorldTip.showNow("已切换，但未能保存启动模式",false,"top");
                return;
            }
            WorldTip.showNow(failed ? "完整模式失败，已回退轻量服" : "服务端切换完成，可以连接",false,"top");
        }

        /// <summary>当前最新一帧（客户端发区块时用）</summary>
        public static WbFrame LatestFrame { get { return _latest; } }

        /// <summary>模组目录（调试文件写在这里）</summary>
        public static string ModFolder { get { return _modFolder; } }

        public override void PostInit()
        {
            base.PostInit();
            try { BridgeSettingsWindow.Install(); }
            catch (Exception e) { Log("[settings] 底栏初始化失败：" + e); }
        }

        protected override void OnModLoad()
        {
            try
            {
                _modFolder = GetDeclaration().FolderPath;
            }
            catch (Exception e)
            {
                _modFolder = ".";
                Log("[main] cannot resolve mod folder, using cwd: " + e.Message);
            }

            RotateLog();
            Log("[main] WorldBox MC Bridge loading");
            // 基岩版日志统一交给 Main.Log 落盘，不再走独立的控制台通道
            BeLog.Sink = Log;

            try
            {
                BridgeSettings.Load();
                DirtyTiles.Install();
                WbProjectileEvents.Install();
                WbCreatureSounds.Install();
                LiveView.Install();
                CreativePlayerProtection.Install();

                // 临时手段：把 WorldBox 的单位速度压下来（一格 = MC 四格，原速在 MC 里就是闪现）。
                // 只在有 Java 客户端在线时生效，没人连的时候单位保持原速。
                WbSpeedCap.Install();

                StructLibrary.Init(_modFolder);
                Log("[main] Java mode = " + (BridgeSettings.Lightweight ? "Lightweight" : "NeoForge"));
                if (BridgeSettings.Lightweight || !BridgeSettings.Prepared || !ServerInstaller.Accepted)
                {
                    BridgeSettings.Lightweight = true;
                    try { StartLightweight(); }
                    catch (Exception e)
                    {
                        Log("[light] startup failed: " + e);
                        StopLightweight();
                    }
                }
                else
                {
                    _embeddedMinecraft = new Mc.EmbeddedMinecraftServer(_modFolder);
                    _embeddedMinecraft.Start();
                }

                // 基岩版：UDP 19132，独立线程与会话表。
                bool beOk = BeServer.Start(BeServer.DefaultPort, null);
                Log(beOk
                    ? "[main] bedrock server ready on " + BeServer.Port
                    : "[main] bedrock server failed to start");
            }
            catch (Exception e)
            {
                Log("[main] startup failed, rolling back: " + e);
                Rollback();
            }
        }

        // Only observe primary map changes in lightweight mode. Never touch the survival sidecars.
        private static void StartLightweight()
        {
            Server = new McServer(_modFolder);
            if (_embeddedMinecraft != null) {
                Application.quitting += StopLightweight;
                Server.Start();
                return;
            }
            _lightHooks = new Harmony("yg.worldbox.mcbridge.light");
            _lightHooks.Patch(AccessTools.Method(typeof(SaveManager), "loadData", new[] { typeof(SavedMap), typeof(string) }),
                prefix: new HarmonyMethod(typeof(Main), nameof(LoadingMap)));
            _lightHooks.Patch(AccessTools.Method(typeof(MapBox), "generateNewMap", Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(Main), nameof(ChangingMap)));
            _lightHooks.Patch(AccessTools.Method(typeof(MapBox), "finishingUpLoading", Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(Main), nameof(MapReady)));
            _lightHooks.Patch(AccessTools.Method(typeof(SavedMap), "create", Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(Mc.EmbeddedMinecraftServer), nameof(Mc.EmbeddedMinecraftServer.FilterSave)));
            Application.quitting += StopLightweight;
            Server.Start();
        }

        private static void LoadingMap(string __1) { ChangingMap(); _source = __1; }
        private static void ChangingMap()
        {
            _source = null;
            _loading = true;
            Server.ResetWorld();
            _latest = null;
            WbSnapshot.ResetForWorldChange();
        }

        private static void MapReady()
        {
            _loading = false;
            DirtyTiles.MarkAll();
        }

        private static void StopLightweight()
        {
            Application.quitting -= StopLightweight;
            _lightHooks?.UnpatchSelf();
            _lightHooks = null;
            Server?.Stop();
            Server = null;
        }

        /// <summary>启动中途失败：停掉已经起来的服务、撤掉已经装上的补丁，别留半截状态。</summary>
        private static void Rollback()
        {
            try
            {
                StopLightweight();
                if (_embeddedMinecraft != null) _embeddedMinecraft.Stop();
                _embeddedMinecraft = null;
            }
            catch (Exception e)
            {
                Log("[main] rollback embedded Minecraft: " + e.Message);
            }
            try
            {
                BeServer.Stop();
            }
            catch (Exception e)
            {
                Log("[main] rollback bedrock: " + e.Message);
            }
            try
            {
                WbSpeedCap.Uninstall();
            }
            catch (Exception e)
            {
                Log("[main] rollback speed cap: " + e.Message);
            }
            try
            {
                DirtyTiles.Uninstall();
            }
            catch (Exception e)
            {
                Log("[main] rollback dirty hook: " + e.Message);
            }
            try
            {
                WbProjectileEvents.Uninstall();
            }
            catch (Exception e)
            {
                Log("[main] rollback projectile observer: " + e.Message);
            }
            try
            {
                WbCreatureSounds.Uninstall();
            }
            catch (Exception e)
            {
                Log("[main] rollback creature sound observer: " + e.Message);
            }
            try
            {
                LiveView.Uninstall();
            }
            catch (Exception e)
            {
                Log("[main] rollback live view: " + e.Message);
            }
            try
            {
                CreativePlayerProtection.Uninstall();
            }
            catch (Exception e)
            {
                Log("[main] rollback creative avatar filter: " + e.Message);
            }
            _latest = null;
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
                if(!Switching && !fallbackAttempted && Server==null && _embeddedMinecraft!=null && Mc.EmbeddedMinecraftServer.Failed && !BridgeSettings.Lightweight) {
                    targetLight=true;
                    Switching=true;
                }
                PollMode();
                BridgeSettingsWindow.Tick(now);
                if (Server != null && (_loading || _embeddedMinecraft?.Loading==true || SmoothLoader.isLoading())) return;
                if (Server == null && _embeddedMinecraft != null && _embeddedMinecraft.TickMaps(now)) return;
                // Unity 主线程：消费客户端回传的玩家 32×32 贴图，再构建本帧的可见单位。
                LiveView.Tick();
                // 从 FMOD 混音线程的环形缓冲取 PCM，发布成 wbmc:sound 数据包。
                WbAudioStreams.Pump();

                if (MapBox.instance == null || MapBox.width <= 0)
                {
                    return;
                }

                // 内嵌服务端快照只含值；玩家化身和单位采集留在 Unity 主线程。
                bool javaOnline = Server != null ? Server.ApplyPlayers() : _embeddedMinecraft?.ApplyPlayers() == true;
                WbSnapshot.WantActors = javaOnline || BeServer.PlayersInGame > 0;
                WbSpeedCap.Enabled = WbSnapshot.WantActors;

                // MC 玩家在 WorldBox 里的人类化身（主线程）
                McPlayerActor.Tick();

                // 单位这一条线自己卡 20 Hz 节拍，和地形有没有变化无关。
                // 单位走路不写 tile、不会产生脏格子，所以独立于 Build() 单独采集。
                WbSnapshot.TickActors();

                WbFrame frame = WbSnapshot.Build();
                if (frame != null)
                {
                    frame.seq = ++_seq;
                }
                else
                {
                    // 地形没变：沿用上一帧的地形数组，只把单位/国家/事件换成当前这份。
                    // 新建一个帧对象整体替换引用，已经发布出去的帧不再被原地修改。
                    WbFrame prev = _latest;
                    if (prev == null)
                    {
                        return;
                    }
                    frame = new WbFrame
                    {
                        v = prev.v,
                        tick = prev.tick,
                        seq = prev.seq,
                        w = prev.w,
                        h = prev.h,
                        paused = prev.paused,
                        kinds = prev.kinds,
                        biomes = prev.biomes,
                        tilesBytes = prev.tilesBytes,
                        heightsBytes = prev.heightsBytes,
                        basesBytes = prev.basesBytes,
                        propsBytes = prev.propsBytes,
                        architecture = prev.architecture,
                        biomesBytes = prev.biomesBytes,
                    };
                }

                frame.actors = WbSnapshot.LastActors;
                frame.kingdoms = WbSnapshot.LastKingdoms;
                frame.events = WbSnapshot.LastEvents;
                frame.shots = WbSnapshot.LastShots;
                frame.blasts = WbSnapshot.LastBlasts;
                frame.tornadoes = WbSnapshot.LastTornadoes;
                frame.fireworks = WbSnapshot.LastFireworks;
                frame.sounds = WbSnapshot.LastSounds;
                _latest = frame;
                Server?.Publish(frame, now);
                if (Server == null) _embeddedMinecraft?.Publish(frame, now);

                // 统计不看地形有没有变：actorSamples 和 seq 的涨速对比，
                // 就是「两条采集线是不是真的分开了」最直接的证据
                if (now >= _nextStatAt)
                {
                    _nextStatAt = now + 10f;
                    LogStat();
                }
            }
            catch (Exception e)
            {
                // 单帧失败不能让整个模组挂掉
                Log("[main] frame build failed: " + e);
            }
        }

        private static void LogStat()
        {
            Log(string.Format(
                "[perf] frames={0} cells={1} verifyFixes={2} build={3:0.00}ms max={4:0.00}ms "
                + "actorSamples={5} actor={6:0.00}ms max={7:0.00}ms gc={8}KB seq={9} actors={10} bedrock=[{11}]",
                WbSnapshot.FramesBuilt, WbSnapshot.CellsUpdated, WbSnapshot.VerifyFixes,
                WbSnapshot.LastBuildMs, WbSnapshot.MaxBuildMs,
                WbSnapshot.ActorSamples, WbSnapshot.LastActorMs, WbSnapshot.MaxActorMs,
                GC.GetTotalMemory(false) / 1024,
                _latest != null ? _latest.seq : 0,
                WbSnapshot.LastActors != null ? WbSnapshot.LastActors.Count : 0,
                BeServer.Describe()));
        }

        /// <summary>上一次的 mod.log 留作 mod.log.1，避免重启就丢掉上一局的日志。</summary>
        private static void RotateLog()
        {
            try
            {
                string path = System.IO.Path.Combine(_modFolder, "mod.log");
                string old = path + ".1";
                if (System.IO.File.Exists(path))
                {
                    if (System.IO.File.Exists(old))
                    {
                        System.IO.File.Delete(old);
                    }
                    System.IO.File.Move(path, old);
                }
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning("[WbMcBridge] rotate log failed: " + e.Message);
            }
        }

        private static readonly object _logLock = new object();
        private static System.IO.StreamWriter _logWriter;

        public static void Log(string message)
        {
            UnityEngine.Debug.Log("[WbMcBridge] " + message);
            // 同时落盘：Unity 的 Player.log 在这台机器上不刷新，只能自己写。
            // 常驻一个 StreamWriter，省掉每条日志开关一次文件的成本。
            lock (_logLock)
            {
                try
                {
                    if (_logWriter == null)
                    {
                        string dir = string.IsNullOrEmpty(_modFolder) ? "." : _modFolder;
                        _logWriter = new System.IO.StreamWriter(
                            System.IO.Path.Combine(dir, "mod.log"), true, new System.Text.UTF8Encoding(false))
                        {
                            AutoFlush = true,
                        };
                    }
                    _logWriter.WriteLine(message);
                }
                catch
                {
                    // 写不了就算了，别让日志害死模组
                    try
                    {
                        if (_logWriter != null)
                        {
                            _logWriter.Dispose();
                        }
                    }
                    catch (Exception)
                    {
                        // 连关闭都失败，只能丢掉这个写入器
                    }
                    _logWriter = null;
                }
            }
        }
    }
}
