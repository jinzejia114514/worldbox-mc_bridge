using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEngine;

namespace WbMcBridge.Rpg
{
    internal enum RpgWorldOrigin
    {
        Unbound = 0,
        Saved = 1,
        Generated = 2,
        Cleared = 3
    }

    /// <summary>一次 RPG 登录的租约。连接线程用它确认世界代次、会话代次和所有权；字段只读。</summary>
    internal sealed partial class RpgLease
    {
        internal string PlayerKey;
        internal string Username;
        internal string ProfilePath;
        internal long WorldEpoch;
        internal long SessionEpoch;
        internal long ConnId;
        internal RpgProfile Profile;
        internal bool Dirty;
        internal bool Closed;
        internal string SaveError;

        // P1 运行态（只在主线程 Gate 内修改；连接线程经 TryGetLeaseView 取快照）
        internal RpgAvatar Avatar;
        internal RpgLifeState LifeState;
        internal bool Started;
        internal long LifeId;
        internal int Hp;
        internal int MaxHp;
        internal long DeathSerial;
        internal bool HasPose;
        internal double McX;
        internal double McY;
        internal double McZ;
        internal long PoseSeq;
        internal long AppliedPoseSeq;
        internal int SpawnTileX = -1;
        internal int SpawnTileY = -1;
        internal long LastAttackMs;
        internal readonly List<long> AttackTargets = new List<long>();
        internal long KillCount;
        internal long LastKilledActorId;

        // P2 权威库存/光标/待领物（只在主线程 Gate 内修改；连接线程经快照接口读取）
        internal RpgInventory Inventory;
        internal int InventoryStateId;
        internal long InventoryRevision;
        internal List<RpgStack> PendingRewards;
        internal int SelectedHotbar;
        internal long LastItemUseMs;
        internal int PendingUseItemIntents;
        internal RpgPlayerView VisibilityView;

        // P3 城镇菜单令牌、任务与交易串行状态（主线程）
        internal List<RpgQuestProgress> Quests;
        internal readonly Dictionary<string, RpgTownToken> TownTokens = new Dictionary<string, RpgTownToken>(StringComparer.Ordinal);
        internal long TownNextCheckMs;
        internal long TownMenuRevision;
        internal bool TownBusy;
        internal bool TownBlocked;
        internal string TownBlockedReason;
        internal RpgTownMessage TownNotice;
        internal readonly List<RpgPendingKillCredit> PendingKillCredits = new List<RpgPendingKillCredit>();

        // 指南针展示状态（只在主线程更新；连接线程经 RpgLeaseView 读取）
        internal string CompassMode = "camp";
        internal string CompassModeLabel = "营地";
        internal bool CompassHasTarget;
        internal int CompassTargetBlockX;
        internal int CompassTargetBlockY = 64;
        internal int CompassTargetBlockZ;
        internal string CompassTargetLabel = "未找到目标";
        internal string StatusCityName;
    }

    internal struct RpgLeaseView
    {
        internal bool Valid;
        internal bool Dead;
        internal int Hp;
        internal int MaxHp;
        internal int Food;
        internal int Experience;
        internal long LifeId;
        internal long DeathSerial;
        internal long AvatarId;
        internal RpgPlayerView Visibility;
        internal int Gold;
        internal int OpenQuests;
        internal string CityName;
        internal string CompassModeLabel;
        internal string CompassTargetLabel;
        internal bool CompassHasTarget;
    }

    internal sealed class RpgJoinResult
    {
        internal bool Enabled;
        internal bool Allowed;
        internal string Message;
        internal string Username;
        internal int SpawnHintX = -1;
        internal int SpawnHintY = -1;
        internal RpgLease Lease;

        internal static RpgJoinResult Legacy()
        {
            return new RpgJoinResult { Enabled = false, Allowed = true };
        }
    }

    /// <summary>
    /// RPG 的世界/会话/档案租约状态机。世界、档案与存档线程的共享状态都经过 Gate；
    /// 所有 Unity 对象访问只在 TickMainThread/Settle/Join 主线程路径内发生。
    /// </summary>
    internal static partial class RpgRuntime
    {
        private const int MaxPendingJoins = 16;
        private const long PeriodicSaveMs = 15000L;

        private sealed class JoinRequest
        {
            internal string RawName;
            internal long ConnId;
            internal bool Loopback;
            internal readonly ManualResetEvent Done = new ManualResetEvent(false);
            internal RpgJoinResult Result;
            internal bool Cancelled;
        }

        private static readonly object Gate = new object();
        private static readonly List<JoinRequest> JoinRequests = new List<JoinRequest>();
        private static readonly List<RpgLease> ReleaseRequests = new List<RpgLease>();
        private static readonly Dictionary<string, RpgLease> Leases =
            new Dictionary<string, RpgLease>(StringComparer.Ordinal);

        private static bool _installed;
        private static bool _active;
        private static RpgOptions _options;

        private static bool _loading;
        private static bool _ready;
        private static bool _awaitingPipeline;
        private static bool _sawClearWorld;
        private static bool _sawFinishing;
        private static bool _rpgOn;
        private static bool _temporary;
        private static string _worldKey;
        private static long _autoCityId;
        private static long _epoch;
        private static RpgWorldOrigin _pendingOrigin = RpgWorldOrigin.Unbound;
        private static string _pendingPath;
        private static string _settledSource;
        private static int _lastMapBoxInstanceId;
        private static long _nextSessionEpoch;
        private static long _nextPeriodicSaveMs;

        internal static bool Active
        {
            get { lock (Gate) return _active; }
        }

        internal static bool WorldLoading
        {
            get { lock (Gate) return _loading; }
        }

        internal static bool WorldReady
        {
            get { lock (Gate) return _ready; }
        }

        internal static long CurrentWorldEpoch
        {
            get { lock (Gate) return _epoch; }
        }

        internal static bool Installed
        {
            get { lock (Gate) return _installed; }
        }

        internal static bool CanReconfigure
        {
            get
            {
                lock (Gate) return Leases.Count == 0 && JoinRequests.Count == 0 && ReleaseRequests.Count == 0 &&
                    TownWaiting.Count == 0 && TownSaveOutcomes.Count == 0 && PendingClaimPaths.Count == 0 && !_loading;
            }
        }

        internal static string ConfigError { get; private set; }

        internal static void Install(string modFolder)
        {
            lock (Gate)
            {
                if (_installed) return;
                _installed = true;
                ConfigError = null;
                _options = null;
                _autoCityId = 0;
                _epoch = NextEpochLocked();
                _loading = true;
                _ready = false;
                _awaitingPipeline = false;
                _sawClearWorld = false;
                _sawFinishing = false;
                _pendingOrigin = RpgWorldOrigin.Unbound;
                _pendingPath = null;
            }

            RpgOptions options = null;
            try
            {
                options = RpgOptions.Read(modFolder);
            }
            catch (Exception e)
            {
                ConfigError = e.Message;
                Main.Log("[rpg] rpg.json rejected, RPG stays off: " + e.Message);
            }

            if (options == null)
            {
                lock (Gate)
                {
                    _active = false;
                    _loading = false;
                    _ready = false;
                }
                if (ConfigError == null) Main.Log("[rpg] disabled (no enabled rpg.json)");
                return;
            }

            lock (Gate)
            {
                _options = options;
                _active = true;
            }
            WbSnapshot.ResetForWorldChange();
            bool hooked = RpgWorldHooks.Install();
            InstallPlaySupport();
            Main.Log("[rpg] enabled world=" + (options.TemporaryWorld ? "<temporary>" : options.WorldKey)
                + " source=" + (options.TemporaryWorld ? "temporary" : options.SaveDirectory)
                + " city=" + options.CityId + " hooks=" + hooked + " remote=" + options.AllowRemote);
        }

        internal static void Uninstall()
        {
            lock (Gate)
            {
                if (!_installed) return;
                OnWorldEndLocked("uninstall");
                SealAllLocked("uninstall");
                FailPlayRequestsLocked("RPG 已关闭");
                _active = false;
                _loading = false;
                _ready = false;
                _rpgOn = false;
                JoinRequest[] pending = JoinRequests.ToArray();
                JoinRequests.Clear();
                for (int i = 0; i < pending.Length; i++)
                {
                    pending[i].Result = new RpgJoinResult { Enabled = true, Allowed = false, Message = "RPG 已关闭" };
                    pending[i].Done.Set();
                }
                ReleaseRequests.Clear();
            }
            RpgWorldHooks.Uninstall();
            UninstallPlaySupport();
            lock (Gate) _installed = false;
            Main.Log("[rpg] runtime uninstalled");
        }

        // ------------------------------------------------------------------
        // 连接线程入口
        // ------------------------------------------------------------------

        /// <summary>
        /// 阻塞等待主线程在一致的世界代次下装载档案并签发租约。超时返回拒绝；
        /// 已签发的租约不会被超时逻辑回收，调用方必须 RequestRelease。
        /// </summary>
        internal static RpgJoinResult RequestJoin(string rawName, long connId, bool loopback, int timeoutMs)
        {
            JoinRequest request = new JoinRequest { RawName = rawName, ConnId = connId, Loopback = loopback };
            lock (Gate)
            {
                if (!_active) return RpgJoinResult.Legacy();
                if (JoinRequests.Count >= MaxPendingJoins)
                    return new RpgJoinResult { Enabled = true, Allowed = false, Message = "登录请求过多，请稍后重试" };
                JoinRequests.Add(request);
            }

            bool signaled = request.Done.WaitOne(timeoutMs);
            lock (Gate)
            {
                if (request.Result != null) return request.Result;
                if (!signaled)
                {
                    request.Cancelled = true;
                    JoinRequests.Remove(request);
                }
                return new RpgJoinResult { Enabled = true, Allowed = false, Message = "服务器正忙，请稍后重连" };
            }
        }

        internal static void RequestRelease(RpgLease lease, string reason)
        {
            if (lease == null) return;
            lock (Gate)
            {
                if (!_active) return;
                if (ReleaseRequests.Count < 4096) ReleaseRequests.Add(lease);
            }
        }

        internal static bool IsLeaseValid(RpgLease lease)
        {
            lock (Gate)
            {
                RpgLease current;
                return lease != null && _active && _ready && _rpgOn && !lease.Closed &&
                    lease.WorldEpoch == _epoch && Leases.TryGetValue(lease.PlayerKey, out current) &&
                    ReferenceEquals(current, lease);
            }
        }

        // 由本人的 Java 连接单独消费一次。读取状态或实体视野快照时不消费聊天提示。
        internal static RpgTownMessage TakeTownNotice(RpgLease lease)
        {
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || !lease.Started || lease.LifeState != RpgLifeState.Alive)
                    return null;
                RpgTownMessage message = lease.TownNotice;
                lease.TownNotice = null;
                return message;
            }
        }

        internal static bool IsFrameValidForLease(RpgLease lease, long frameEpoch)
        {
            lock (Gate)
            {
                RpgLease current;
                return lease != null && _active && _ready && _rpgOn && !lease.Closed &&
                    lease.WorldEpoch == _epoch && frameEpoch == lease.WorldEpoch &&
                    Leases.TryGetValue(lease.PlayerKey, out current) && ReferenceEquals(current, lease);
            }
        }

        /// <summary>连接线程只读地取得当前帧代次，用于在封包前丢弃旧世界回执。</summary>
        internal static long CurrentEpochForServer()
        {
            lock (Gate) return _epoch;
        }

        internal static bool MarkLeaseDirty(RpgLease lease)
        {
            lock (Gate)
            {
                RpgLease current;
                if (lease == null || lease.Closed || !Leases.TryGetValue(lease.PlayerKey, out current) ||
                    !ReferenceEquals(current, lease))
                    return false;
                lease.Dirty = true;
                return true;
            }
        }

        internal static bool TryGetLeaseProfile(RpgLease lease, out RpgProfile profile)
        {
            lock (Gate)
            {
                RpgLease current;
                if (lease == null || lease.Closed || !Leases.TryGetValue(lease.PlayerKey, out current) ||
                    !ReferenceEquals(current, lease))
                {
                    profile = null;
                    return false;
                }
                profile = lease.Profile;
                return profile != null;
            }
        }

        // ------------------------------------------------------------------
        // 世界生命周期：由 Harmony 前缀/后缀与主线程轮询调用
        // ------------------------------------------------------------------

        internal static void OnLoadWorldStart(string path)
        {
            lock (Gate)
            {
                if (!_active) return;
                string normalized = NormalizePath(path);
                if (!_loading) StartEpochLocked(RpgWorldOrigin.Saved, normalized, "loadWorld");
                else
                {
                    _pendingOrigin = RpgWorldOrigin.Saved;
                    _pendingPath = normalized;
                }
                BeginPipelineLocked();
            }
        }

        internal static void OnLoadDataStart(string path)
        {
            lock (Gate)
            {
                if (!_active) return;
                string normalized = NormalizePath(path);
                if (!_loading)
                {
                    StartEpochLocked(normalized != null ? RpgWorldOrigin.Saved : RpgWorldOrigin.Unbound,
                        normalized, "loadData");
                }
                else if (normalized != null)
                {
                    _pendingOrigin = RpgWorldOrigin.Saved;
                    _pendingPath = normalized;
                }
                BeginPipelineLocked();
            }
        }

        internal static void OnGenerateNewMapStart()
        {
            lock (Gate)
            {
                if (!_active) return;
                if (!_loading) StartEpochLocked(RpgWorldOrigin.Generated, null, "generateNewMap");
                else
                {
                    _pendingOrigin = RpgWorldOrigin.Generated;
                    _pendingPath = null;
                }
                BeginPipelineLocked();
            }
        }

        internal static void OnClearWorldStart()
        {
            lock (Gate)
            {
                if (!_active) return;
                if (!_loading)
                {
                    StartEpochLocked(RpgWorldOrigin.Cleared, null, "clearWorld");
                    _awaitingPipeline = true;
                    _sawFinishing = false;
                }
                _sawClearWorld = true;
            }
        }

        internal static void OnFinishingUpLoading()
        {
            lock (Gate)
            {
                if (_active && _loading) _sawFinishing = true;
            }
        }

        private static void BeginPipelineLocked()
        {
            _awaitingPipeline = true;
            _sawClearWorld = false;
            _sawFinishing = false;
        }

        private static void StartEpochLocked(RpgWorldOrigin origin, string path, string reason)
        {
            _epoch = NextEpochLocked();
            _loading = true;
            _ready = false;
            _rpgOn = false;
            _temporary = false;
            _worldKey = null;
            _autoCityId = 0;
            _pendingOrigin = origin;
            _pendingPath = path;
            _awaitingPipeline = false;
            _sawClearWorld = false;
            _sawFinishing = false;
            _lastMapBoxInstanceId = 0;
            OnWorldEndLocked("world epoch " + _epoch + " (" + reason + ")");
            SealAllLocked("world epoch " + _epoch + " (" + reason + ")");
            WbSnapshot.ResetForWorldChange();
            Main.Log("[rpg] world load started epoch=" + _epoch + " reason=" + reason
                + " source=" + (path ?? origin.ToString()));
        }

        private static long NextEpochLocked()
        {
            if (_epoch == long.MaxValue) return _epoch = 1L;
            return ++_epoch;
        }

        /// <summary>每个 Update 在构建帧之前调用：判定加载完成、处理退出/周期保存/阻塞的登录。</summary>
        internal static void TickMainThread()
        {
            if (!Active) return;

            MapBox world = MapBox.instance;
            bool hasWorld = Config.game_loaded && world != null && MapBox.width > 0 && MapBox.height > 0;
            bool smoothLoading = SmoothLoader.isLoading();

            lock (Gate)
            {
                if (!_active) return;

                if (_loading)
                {
                    if (!smoothLoading && hasWorld)
                    {
                        if (!_awaitingPipeline || (_sawClearWorld && _sawFinishing))
                            SettleLoadLocked();
                    }
                }
                else if (smoothLoading)
                {
                    StartEpochLocked(RpgWorldOrigin.Unbound, null, "SmoothLoader");
                    BeginPipelineLocked();
                }
                else if (hasWorld)
                {
                    int id = world.GetInstanceID();
                    if (_lastMapBoxInstanceId != 0 && id != _lastMapBoxInstanceId)
                    {
                        StartEpochLocked(RpgWorldOrigin.Unbound, null, "MapBox instance changed");
                    }
                    _lastMapBoxInstanceId = id;
                }
                else if (_ready)
                {
                    StartEpochLocked(RpgWorldOrigin.Unbound, null, "MapBox unavailable");
                }

                ProcessReleasesLocked();
                ProcessJoinsLocked();
                ProcessPlayRequestsLocked();
                TickPlayLocked();
                TickTownMainThreadLocked();
                FlushDirtyLeasesLocked();
            }
        }

        private static void SettleLoadLocked()
        {
            _loading = false;
            _ready = false;
            _awaitingPipeline = false;
            _lastMapBoxInstanceId = MapBox.instance != null ? MapBox.instance.GetInstanceID() : 0;

            if (_options.TemporaryWorld)
            {
                _rpgOn = true;
                _temporary = true;
                _worldKey = "temp-" + Guid.NewGuid().ToString("N");
                _settledSource = "temporary";
            }
            else if (_pendingOrigin == RpgWorldOrigin.Saved && _pendingPath != null &&
                RpgProfileStore.SameDirectory(_pendingPath, _options.SaveDirectory))
            {
                _rpgOn = true;
                _temporary = false;
                _worldKey = _options.WorldKey;
                _settledSource = "bound:" + _pendingPath;
            }
            else
            {
                _rpgOn = false;
                _temporary = false;
                _worldKey = null;
                _settledSource = "unmatched:" + (_pendingPath ?? _pendingOrigin.ToString());
            }
            Main.Log("[rpg] load settled epoch=" + _epoch + " rpg=" + _rpgOn + " source=" + _settledSource);
        }

        /// <summary>Main 发布一帧后调用；只有新世界 settle 后生成的首帧才开放登录。</summary>
        internal static void OnFramePublished(long frameEpoch)
        {
            lock (Gate)
            {
                if (!_active || _loading || _ready || frameEpoch != _epoch) return;
                _ready = true;
                Main.Log("[rpg] world ready epoch=" + _epoch + " rpg=" + _rpgOn
                    + " key=" + (_worldKey ?? "<none>"));
            }
        }

        internal static void RequestFullRescanForCurrentWorld()
        {
            // 供 P1/P3 在受控修复后使用；不改变 epoch。
            WbSnapshot.ForceRescan();
        }

        // ------------------------------------------------------------------
        // 租约、档案和队伍
        // ------------------------------------------------------------------

        private static void ProcessReleasesLocked()
        {
            for (int i = 0; i < ReleaseRequests.Count; i++)
            {
                RpgLease lease = ReleaseRequests[i];
                if (lease == null) continue;
                RpgLease current;
                if (!Leases.TryGetValue(lease.PlayerKey, out current) || !ReferenceEquals(current, lease)) continue;
                OnLeaseReleaseLocked(lease);
                Leases.Remove(lease.PlayerKey);
                lease.Closed = true;
                if (lease.Dirty && !lease.TownBusy) FlushLeaseLocked(lease, "disconnect");
            }
            ReleaseRequests.Clear();
        }

        private static void ProcessJoinsLocked()
        {
            while (JoinRequests.Count > 0)
            {
                JoinRequest request = JoinRequests[0];
                JoinRequests.RemoveAt(0);
                if (request.Cancelled) continue;
                request.Result = JoinLocked(request);
                request.Done.Set();
            }
        }

        private static RpgJoinResult JoinLocked(JoinRequest request)
        {
            if (!_active)
                return new RpgJoinResult { Enabled = false, Allowed = true };
            if (!_rpgOn && !_loading)
                return RpgJoinResult.Legacy();
            if (_loading || !_ready)
                return Reject("世界仍在加载或初始化，请稍后重连");
            if (!request.Loopback && !_options.AllowRemote)
                return Reject("RPG 档案默认只允许本机连接");
            if (!IsValidJavaName(request.RawName))
                return Reject("RPG 角色名必须是 1-16 位字母、数字或下划线");
            if (!_rpgOn)
                return RpgJoinResult.Legacy();

            string lower = request.RawName.ToLowerInvariant();
            string playerKey = "java-offline:" + lower;
            if (Leases.ContainsKey(playerKey))
                return Reject("该角色已有在线会话，请等原连接退出后再重连");
            if (!_avatarSaveFilterReady)
                return Reject("RPG 化身存档保护未就绪，已停止登录");

            string profilePath = null;
            if (!_temporary)
            {
                try
                {
                    profilePath = RpgProfileStore.ProfilePath(_options.SaveDirectory, _worldKey, playerKey);
                }
                catch (Exception e)
                {
                    return Reject("档案路径无效：" + e.Message);
                }
                if (RpgSaveWorkers.IsBusy(profilePath) || IsClaimPathPendingLocked(profilePath))
                    return Reject("上一会话的档案仍在保存，请稍后重连");
                string previousError = RpgSaveWorkers.LastError(profilePath);
                if (previousError != null)
                    return Reject("档案上次保存失败，已暂停新会话：" + previousError);
            }

            RpgProfile profile;
            bool recovered = false;
            try
            {
                profile = RpgProfileStore.Load(profilePath, out recovered);
            }
            catch (Exception e)
            {
                Main.Log("[rpg] profile rejected for " + playerKey + ": " + e.Message);
                return Reject("档案损坏且备份不可用，已保留原文件并停止加载");
            }
            if (recovered)
            {
                try
                {
                    string preserved = RpgProfileStore.PreserveBrokenPrimary(profilePath);
                    Main.Log("[rpg] recovered profile from backup for " + playerKey
                        + (preserved != null ? ", preserved broken primary as " + Path.GetFileName(preserved) : ""));
                }
                catch (Exception e)
                {
                    return Reject("档案已从备份恢复，但坏文件无法保留，已停止加载：" + e.Message);
                }
            }

            var lease = new RpgLease
            {
                PlayerKey = playerKey,
                Username = request.RawName,
                ProfilePath = profilePath,
                WorldEpoch = _epoch,
                SessionEpoch = NextSessionEpochLocked(),
                ConnId = request.ConnId,
                Profile = profile,
                Dirty = profilePath != null && !File.Exists(profilePath),
            };
            InitializePlayLeaseLocked(lease);
            Leases.Add(playerKey, lease);

            int hintX, hintY;
            ChooseSpawnHintLocked(out hintX, out hintY);
            if (lease.Dirty) FlushLeaseLocked(lease, recovered ? "recovered" : "new");
            Main.Log("[rpg] session granted player=" + playerKey + " epoch=" + lease.WorldEpoch
                + " session=" + lease.SessionEpoch + " conn=" + lease.ConnId
                + " temp=" + _temporary + " spawnHint=" + hintX + "," + hintY);

            return new RpgJoinResult
            {
                Enabled = true,
                Allowed = true,
                Username = request.RawName,
                SpawnHintX = hintX,
                SpawnHintY = hintY,
                Lease = lease,
            };
        }

        private static long NextSessionEpochLocked()
        {
            if (_nextSessionEpoch == long.MaxValue) _nextSessionEpoch = 0L;
            return ++_nextSessionEpoch;
        }

        private static RpgJoinResult Reject(string message)
        {
            return new RpgJoinResult { Enabled = true, Allowed = false, Message = message };
        }

        private static bool IsValidJavaName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 16) return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                      (c >= '0' && c <= '9') || c == '_'))
                    return false;
            }
            return true;
        }

        private static void ChooseSpawnHintLocked(out int tileX, out int tileY)
        {
            tileX = -1;
            tileY = -1;
            if (_options == null) return;
            bool hasCamp = _options.CampX >= 0 && _options.CampY >= 0;
            if (hasCamp && RpgTownWorld.TryValidateCampTile(_options.CampX, _options.CampY, out _))
            {
                tileX = _options.CampX;
                tileY = _options.CampY;
                return;
            }
            City city = null;
            if (_options.CityId > 0)
            {
                try
                {
                    MapBox world = World.world;
                    city = world != null && world.cities != null ? world.cities.get(_options.CityId) : null;
                    if (city != null && !city.isAlive()) city = null;
                }
                catch (Exception e)
                {
                    Main.Log("[rpg] city spawn hint failed: " + e.Message);
                }
            }
            else
            {
                // 未配置固定城市时，随机绑定当前世界的一座真实城市；出生点也取该城锚格。
                city = EnsureAutoCityLocked(out _);
            }
            if (city != null)
            {
                int sx, sy;
                if (RpgTownWorld.TryGetCityTile(city, out sx, out sy))
                {
                    tileX = sx;
                    tileY = sy;
                    return;
                }
            }
            // 城镇不可查时仍把配置营地交给服务端投影安全扫描；最终仍会校验脚下支撑与头顶空间。
            if (hasCamp)
            {
                tileX = _options.CampX;
                tileY = _options.CampY;
            }
        }

        private static void FlushDirtyLeasesLocked()
        {
            long now = WbClock.Ms;
            if (now < _nextPeriodicSaveMs) return;
            _nextPeriodicSaveMs = now + PeriodicSaveMs;
            foreach (RpgLease lease in Leases.Values)
            {
                if (lease.Dirty && !lease.Closed && !lease.TownBusy) FlushLeaseLocked(lease, "periodic");
            }
        }

        private static void FlushLeaseLocked(RpgLease lease, string reason)
        {
            FlushLeaseWithCompletionLocked(lease, reason, null);
        }

        /// <summary>冻结并写入；completion 在写入成功/失败后回调（磁盘线程或当前冻结失败路径）。</summary>
        private static void FlushLeaseWithCompletionLocked(RpgLease lease, string reason,
            Action<bool, string> completion)
        {
            if (lease == null || lease.Profile == null)
            {
                if (completion != null) completion(false, "档案不存在");
                return;
            }
            if (lease.ProfilePath == null)
            {
                lease.Dirty = false;
                if (completion != null) completion(true, null);
                return;
            }
            try
            {
                if (lease.Profile.Revision < long.MaxValue) lease.Profile.Revision++;
                string snapshot = RpgProfileStore.Freeze(lease.Profile);
                RpgLease captured = lease;
                RpgSaveWorkers.Enqueue(lease.ProfilePath, snapshot, delegate(bool ok, string error)
                {
                    lock (Gate)
                    {
                        if (captured.SaveError == null || ok) captured.SaveError = ok ? null : error;
                    }
                    if (!ok) Main.Log("[rpg] profile save failed (" + reason + "): " + error);
                    if (completion != null) completion(ok, error);
                });
                lease.Dirty = false;
            }
            catch (Exception e)
            {
                lease.SaveError = e.Message;
                Main.Log("[rpg] profile freeze failed (" + reason + "): " + e.Message);
                if (completion != null) completion(false, e.Message);
            }
        }

        private static void SealAllLocked(string reason)
        {
            if (Leases.Count == 0) return;
            var old = new List<RpgLease>(Leases.Values);
            Leases.Clear();
            for (int i = 0; i < old.Count; i++)
            {
                RpgLease lease = old[i];
                lease.Closed = true;
                if (lease.Dirty && !lease.TownBusy) FlushLeaseLocked(lease, reason);
            }
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try { return RpgOptions.NormalizeDirectory(path); }
            catch { return path; }
        }

        // ------------------------------------------------------------------
        // 离线测试入口：只在主线程或无 Unity 的检测进程中使用
        // ------------------------------------------------------------------

        internal static RpgLease DebugPeekLease(string playerKey)
        {
            lock (Gate)
            {
                RpgLease lease;
                return Leases.TryGetValue(playerKey, out lease) ? lease : null;
            }
        }

        internal static bool DebugSettlePipelineForTests(RpgOptions options, RpgWorldOrigin origin, string path)
        {
            lock (Gate)
            {
                if (!_installed) return false;
                _options = options;
                _active = true;
                StartEpochLocked(origin, path, "test");
                _sawClearWorld = true;
                _sawFinishing = true;
                _epoch = _options != null ? _epoch : _epoch;
                SettleLoadLocked();
                return true;
            }
        }
    }
}
