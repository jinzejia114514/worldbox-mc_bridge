using System;
using System.Collections.Generic;
using System.Threading;

namespace WbMcBridge.Rpg
{
    internal sealed class RpgTownMessage
    {
        internal string Text;
        internal string Command;
        internal string Color;
        internal bool Bold;
        internal bool Underlined;
        internal string Hover;

        internal RpgTownMessage(string text, string command = null, string color = null,
            bool bold = false, bool underlined = false, string hover = null)
        {
            Text = text;
            Command = command;
            Color = color;
            Bold = bold;
            Underlined = underlined;
            Hover = hover;
        }
    }

    internal enum RpgTownTokenKind
    {
        AcceptQuest = 1,
        DeliverQuest = 2,
        BuyOffer = 3,
        SellOffer = 4,
        CraftRecipe = 5
    }

    internal sealed class RpgPendingKillCredit
    {
        internal readonly List<string> QuestInstanceIds = new List<string>();
    }

    internal sealed class RpgTownToken
    {
        internal string Nonce;
        internal RpgTownTokenKind Kind;
        internal string Key;
        internal string QuestInstanceId;
        internal string Role;
        internal long ExpectedActorId;
        internal long ExpiresAtMs;
        internal long MenuRevision;
    }

    /// <summary>
    /// P3 城镇交互：真实城市/居民角色、任务接受/进度/交付、商店与工作台、
    /// 资源点采集与一次性聊天按钮令牌。所有 WorldBox 对象只在主线程读取。
    /// </summary>
    internal static partial class RpgRuntime
    {
        private const long MenuTokenLifetimeMs = 15000L;
        private const float NpcInteractRangeBlocks = 6f;
        private const float NodeInteractRangeBlocks = 6f;
        private const float QuestBanditRadiusTiles = 96f;
        private const long TownRefreshIntervalMs = 500L;

        private sealed class TownRequest
        {
            internal int Kind;                 // 0 NPC, 1 block, 2 command
            internal RpgLease Lease;
            internal long ActorId;
            internal int BlockX;
            internal int BlockY;
            internal int BlockZ;
            internal string CommandText;
            internal readonly ManualResetEvent Done = new ManualResetEvent(false);
            internal bool Processed;
            internal bool Cancelled;
            internal List<RpgTownMessage> Result;
            internal List<RpgTownMessage> SuccessMessages;
            internal RpgProfile CandidateProfile;
            internal RpgInventory CandidateInventory;
            internal bool DeferredBySave;
            internal string NodeCooldownKey;
            internal long NodeCooldownUntil;
        }

        private sealed class TownSaveOutcome
        {
            internal TownRequest Request;
            internal RpgLease Lease;
            internal bool Ok;
            internal string Error;
            internal RpgProfile CandidateProfile;
            internal RpgInventory CandidateInventory;
        }

        private static readonly List<TownRequest> TownRequests = new List<TownRequest>();
        private static readonly List<TownRequest> TownWaiting = new List<TownRequest>();
        private static readonly List<TownSaveOutcome> TownSaveOutcomes = new List<TownSaveOutcome>();
        private static readonly Dictionary<string, long> NodeCooldowns = new Dictionary<string, long>(StringComparer.Ordinal);
        private static readonly Dictionary<string, long> TownRoleBindings = new Dictionary<string, long>(StringComparer.Ordinal);
        private static readonly HashSet<string> PendingClaimPaths = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> PendingNodeClaims = new HashSet<string>(StringComparer.Ordinal);

        internal static bool IsClaimPathPendingLocked(string profilePath)
        {
            return !string.IsNullOrEmpty(profilePath) && PendingClaimPaths.Contains(profilePath);
        }

        internal static void InitializeTownLocked(RpgLease lease)
        {
            if (lease.Profile.Quests == null) lease.Profile.Quests = new List<RpgQuestProgress>();
            lease.Quests = lease.Profile.Quests;
            lease.TownTokens.Clear();
            lease.TownNextCheckMs = 0L;
            lease.TownMenuRevision = 0L;
            lease.TownBusy = false;
            lease.TownBlocked = false;
            lease.TownBlockedReason = null;
            lease.PendingKillCredits.Clear();
            lease.CompassMode = CompassModeCamp;
            lease.CompassModeLabel = "营地";
            lease.CompassHasTarget = false;
            lease.CompassTargetBlockX = 0;
            lease.CompassTargetBlockY = 64;
            lease.CompassTargetBlockZ = 0;
            lease.CompassTargetLabel = "未找到目标";
            lease.StatusCityName = null;
        }

        internal static void ValidateTownProfile(List<RpgQuestProgress> quests, ref bool valid)
        {
            if (!valid || quests == null) return;
            if (quests.Count > 64) { valid = false; return; }
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var templates = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < quests.Count; i++)
            {
                RpgQuestProgress q = quests[i];
                if (q == null || string.IsNullOrWhiteSpace(q.Key) || string.IsNullOrWhiteSpace(q.InstanceId) ||
                    string.IsNullOrWhiteSpace(q.CityId) || q.Required <= 0 || q.Progress < 0 ||
                    q.Progress > q.Required || q.State < 0 || q.State > 5 ||
                    q.RewardMoney < 0 || q.RewardXp < 0 || !ids.Add(q.InstanceId) ||
                    !templates.Add(q.Key) || !RpgTownRules.TryGetQuestTemplate(q.Key, out _))
                {
                    valid = false;
                    return;
                }
                if (string.Equals(q.Key, RpgTownRules.QuestHerbSupply, StringComparison.Ordinal) &&
                    !string.IsNullOrEmpty(q.TurnInItemKey) &&
                    !string.Equals(q.TurnInItemKey, RpgTownRules.ItemHerb, StringComparison.Ordinal))
                {
                    valid = false;
                    return;
                }
            }
        }

        // ------------------------------------------------------------------
        // 连接线程请求入口（阻塞等待主线程一次完成）
        // ------------------------------------------------------------------

        internal static List<RpgTownMessage> RequestTownNpcInteract(RpgLease lease, long actorId, int timeoutMs)
        {
            TownRequest request = new TownRequest { Kind = 0, Lease = lease, ActorId = actorId };
            return WaitTownRequest(request, timeoutMs);
        }

        internal static List<RpgTownMessage> RequestTownBlockInteract(RpgLease lease, int bx, int by, int bz,
            int timeoutMs)
        {
            TownRequest request = new TownRequest { Kind = 1, Lease = lease, BlockX = bx, BlockY = by, BlockZ = bz };
            return WaitTownRequest(request, timeoutMs);
        }

        internal static List<RpgTownMessage> RequestTownCommand(RpgLease lease, string command, int timeoutMs)
        {
            if (command == null) return new List<RpgTownMessage>();
            if (command.Length > 256) command = command.Substring(0, 256);
            TownRequest request = new TownRequest { Kind = 2, Lease = lease, CommandText = command };
            return WaitTownRequest(request, timeoutMs);
        }

        private static List<RpgTownMessage> WaitTownRequest(TownRequest request, int timeoutMs)
        {
            lock (Gate)
            {
                if (!_active || request.Lease == null)
                    return TownFail("RPG 当前未启用");
                TownRequests.Add(request);
            }
            bool signaled = request.Done.WaitOne(timeoutMs);
            lock (Gate)
            {
                if (request.Processed) return request.Result ?? new List<RpgTownMessage>();
                request.Cancelled = true;
                TownRequests.Remove(request);
                TownWaiting.Remove(request);
                return TownFail(signaled ? "城镇请求未能完成，请重试" : "城镇系统正忙，请稍后重试");
            }
        }

        private static List<RpgTownMessage> TownFail(string text)
        {
            var list = new List<RpgTownMessage>(1);
            list.Add(new RpgTownMessage(text, null, "red"));
            return list;
        }

        private static RpgTownMessage Title(string text)
        {
            return new RpgTownMessage(text, null, "gold", true);
        }

        private static RpgTownMessage Note(string text)
        {
            return new RpgTownMessage(text, null, "gray");
        }

        private static RpgTownMessage Good(string text)
        {
            return new RpgTownMessage(text, null, "green");
        }

        private static List<RpgTownMessage> Single(RpgTownMessage message)
        {
            var list = new List<RpgTownMessage>(1);
            if (message != null) list.Add(message);
            return list;
        }

        private static RpgTownMessage Action(string text, string command, string color = "aqua", string hover = null)
        {
            return new RpgTownMessage(text, command, color, false, true,
                string.IsNullOrEmpty(hover) ? "点击执行：" + command : hover);
        }

        // ------------------------------------------------------------------
        // 指南针模式与目标解析（只作用于 RPG 背包中的指南针）
        // ------------------------------------------------------------------

        private const string CompassModeCamp = "camp";
        private const string CompassModeGiver = "giver";
        private const string CompassModeMerchant = "merchant";
        private const string CompassModeTower = "tower";
        private const string CompassModeNode = "node";

        private static readonly string[] CompassModes = new string[]
        {
            CompassModeCamp, CompassModeGiver, CompassModeMerchant, CompassModeTower, CompassModeNode
        };

        private static bool TryNormalizeCompassMode(string raw, out string mode)
        {
            string text = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (text == "营地") text = CompassModeCamp;
            else if (text == "委托人") text = CompassModeGiver;
            else if (text == "商人") text = CompassModeMerchant;
            else if (text == "哨塔") text = CompassModeTower;
            else if (text == "采集点") text = CompassModeNode;
            for (int i = 0; i < CompassModes.Length; i++)
            {
                if (CompassModes[i] == text)
                {
                    mode = text;
                    return true;
                }
            }
            mode = null;
            return false;
        }

        private static string NormalizeCompassMode(string raw)
        {
            string mode;
            return TryNormalizeCompassMode(raw, out mode) ? mode : CompassModeCamp;
        }

        private static string CompassModeDisplay(string mode)
        {
            switch (NormalizeCompassMode(mode))
            {
                case CompassModeGiver: return "委托人";
                case CompassModeMerchant: return "商人";
                case CompassModeTower: return "哨塔";
                case CompassModeNode: return "采集点";
                default: return "营地";
            }
        }

        private static bool TryTileBlockPos(int tileX, int tileY, out int bx, out int by, out int bz)
        {
            bx = 0;
            by = 64;
            bz = 0;
            if (tileX < 0 || tileY < 0 || MapBox.width <= 0 || MapBox.height <= 0) return false;
            bx = tileX * McServer.BlocksPerTile + McServer.BlocksPerTile / 2;
            bz = (MapBox.height - 1 - tileY) * McServer.BlocksPerTile + McServer.BlocksPerTile / 2;
            return true;
        }

        private static bool TryActorBlockPos(Actor actor, out int bx, out int by, out int bz)
        {
            bx = 0;
            by = 64;
            bz = 0;
            if (actor == null || MapBox.height <= 0) return false;
            UnityEngine.Vector2 p = actor.current_position;
            bx = (int)Math.Floor(p.x * McServer.BlocksPerTile);
            bz = (int)Math.Floor((MapBox.height - p.y) * McServer.BlocksPerTile);
            return true;
        }

        private static string CompassTargetText(RpgLease lease)
        {
            if (lease == null) return "未找到目标";
            if (!lease.CompassHasTarget)
                return string.IsNullOrEmpty(lease.CompassTargetLabel) ? "未找到目标" : lease.CompassTargetLabel;
            return (string.IsNullOrEmpty(lease.CompassTargetLabel) ? "目标" : lease.CompassTargetLabel) +
                " (" + lease.CompassTargetBlockX + "," + lease.CompassTargetBlockZ + ")";
        }

        /// <summary>
        /// 在主线程按当前指南针模式解析目标并把目标坐标写进租约；坐标只用于 UI/指南针组件，
        /// 不是移动或交互授权。目标变化时递增库存展示版本，让连接线程重发指南针组件。
        /// </summary>
        private static void UpdateCompassTargetLocked(RpgLease lease, City city)
        {
            if (lease == null) return;
            string mode = NormalizeCompassMode(lease.CompassMode);
            City resolvedCity = city;
            if (resolvedCity == null)
            {
                string ignored;
                TryResolveCityLocked(lease, out resolvedCity, out ignored);
            }

            bool hasTarget = false;
            int bx = 0, by = 64, bz = 0;
            string label = "未找到目标";
            if (resolvedCity != null)
            {
                if (mode == CompassModeCamp)
                {
                    int tx, ty;
                    if (TryGetCityAnchor(resolvedCity, out tx, out ty) &&
                        TryTileBlockPos(tx, ty, out bx, out by, out bz))
                    {
                        hasTarget = true;
                        label = "营地(" + tx + "," + ty + ")";
                    }
                }
                else if (mode == CompassModeGiver)
                {
                    Actor giver = ResolveGiverLocked(resolvedCity);
                    if (TryActorBlockPos(giver, out bx, out by, out bz))
                    {
                        hasTarget = true;
                        label = "委托人";
                    }
                }
                else if (mode == CompassModeMerchant)
                {
                    Actor giver = ResolveGiverLocked(resolvedCity);
                    Actor merchant = ResolveMerchantLocked(resolvedCity, giver);
                    if (TryActorBlockPos(merchant, out bx, out by, out bz))
                    {
                        hasTarget = true;
                        label = "商人";
                    }
                }
                else if (mode == CompassModeTower)
                {
                    int tx, ty;
                    if (RpgTownWorld.TryFindWatchTower(resolvedCity, out tx, out ty, out _) &&
                        TryTileBlockPos(tx, ty, out bx, out by, out bz))
                    {
                        hasTarget = true;
                        label = "哨塔(" + tx + "," + ty + ")";
                    }
                }
                else if (mode == CompassModeNode && _options != null && _options.ResourceNodes != null)
                {
                    for (int i = 0; i < _options.ResourceNodes.Count; i++)
                    {
                        RpgResourceNodeOption node = _options.ResourceNodes[i];
                        if (node == null) continue;
                        Building building;
                        string assetId, error;
                        if (!RpgTownWorld.TryGetResourceBuildingAt(node.TileX, node.TileY,
                                out building, out assetId, out error) ||
                            !string.Equals(assetId, node.AssetId, StringComparison.Ordinal))
                            continue;
                        if (TryTileBlockPos(node.TileX, node.TileY, out bx, out by, out bz))
                        {
                            hasTarget = true;
                            label = "采集点(" + node.NodeId + ")";
                            break;
                        }
                    }
                }
            }

            string modeLabel = CompassModeDisplay(mode);
            bool changed = lease.CompassHasTarget != hasTarget ||
                lease.CompassTargetBlockX != bx || lease.CompassTargetBlockY != by || lease.CompassTargetBlockZ != bz ||
                !string.Equals(lease.CompassMode ?? string.Empty, mode, StringComparison.Ordinal) ||
                !string.Equals(lease.CompassModeLabel ?? string.Empty, modeLabel, StringComparison.Ordinal) ||
                !string.Equals(lease.CompassTargetLabel ?? string.Empty, label, StringComparison.Ordinal);
            lease.CompassMode = mode;
            lease.CompassModeLabel = modeLabel;
            lease.CompassHasTarget = hasTarget;
            lease.CompassTargetBlockX = bx;
            lease.CompassTargetBlockY = by;
            lease.CompassTargetBlockZ = bz;
            lease.CompassTargetLabel = label;
            if (changed) MarkInventoryPresentationChangedLocked(lease);
        }

        private static void SetCompassModeLocked(RpgLease lease, string mode)
        {
            string previous = lease.CompassMode ?? CompassModeCamp;
            lease.CompassMode = mode;
            City city;
            string error;
            bool hasCity = TryResolveCityLocked(lease, out city, out error);
            UpdateCompassTargetLocked(lease, hasCity ? city : null);
            if (!string.Equals(previous, mode, StringComparison.Ordinal))
                MarkInventoryPresentationChangedLocked(lease);
        }

        private static List<RpgTownMessage> CompassMenuLocked(RpgLease lease, string prefix = null)
        {
            var messages = new List<RpgTownMessage>();
            if (!string.IsNullOrEmpty(prefix)) messages.Add(Good(prefix));
            string current = NormalizeCompassMode(lease.CompassMode);
            messages.Add(Title("【冒险指南针】当前：" + CompassModeDisplay(current)));
            messages.Add(Note("目标：" + CompassTargetText(lease)));
            for (int i = 0; i < CompassModes.Length; i++)
            {
                string mode = CompassModes[i];
                bool selected = mode == current;
                string display = CompassModeDisplay(mode);
                string command = "/wbrpg compass " + mode;
                messages.Add(new RpgTownMessage(
                    (selected ? "▶ " : "・") + display + (selected ? "（当前）" : ""),
                    command,
                    selected ? "green" : "aqua",
                    selected,
                    !selected,
                    "点击切换指南针到：" + display));
            }
            messages.Add(Note("也可直接输入 /wbrpg compass camp|giver|merchant|tower|node。"));
            return messages;
        }

        private static List<RpgTownMessage> HandleCompassCommandLocked(RpgLease lease, string[] parts, out bool deferred)
        {
            deferred = false;
            if (parts.Length == 2)
                return CompassMenuLocked(lease);
            if (parts.Length != 3)
                return TownFail("用法：/wbrpg compass [camp|giver|merchant|tower|node]");
            string mode;
            if (!TryNormalizeCompassMode(parts[2], out mode))
                return TownFail("未知指南针模式：" + parts[2] + "（camp / giver / merchant / tower / node）");
            SetCompassModeLocked(lease, mode);
            return CompassMenuLocked(lease, "指南针已切换到：" + CompassModeDisplay(mode));
        }

        // ------------------------------------------------------------------
        // 主线程 Tick
        // ------------------------------------------------------------------

        private static void TickTownMainThreadLocked()
        {
            if (!_active) return;
            ProcessTownSaveOutcomesLocked();
            ProcessTownRequestsLocked();

            long now = WbClock.Ms;
            foreach (RpgLease lease in Leases.Values)
            {
                if (!lease.Started || lease.LifeState != RpgLifeState.Alive || lease.Quests == null) continue;
                if (now < lease.TownNextCheckMs) continue;
                lease.TownNextCheckMs = now + TownRefreshIntervalMs;
                if (!lease.TownBusy && RefreshQuestProgressLocked(lease)) lease.Dirty = true;
                if (!lease.TownBusy)
                {
                    City compassCity;
                    string compassError;
                    bool hasCompassCity = TryResolveCityLocked(lease, out compassCity, out compassError);
                    lease.StatusCityName = hasCompassCity && compassCity != null && compassCity.data != null
                        ? compassCity.data.name : null;
                    UpdateCompassTargetLocked(lease, hasCompassCity ? compassCity : null);
                }
                PruneExpiredTokensLocked(lease, now);
            }
        }

        private static void ProcessTownRequestsLocked()
        {
            while (TownRequests.Count > 0)
            {
                TownRequest request = TownRequests[0];
                TownRequests.RemoveAt(0);
                if (request.Cancelled) continue;

                List<RpgTownMessage> response = null;
                bool deferred = false;
                RpgLease lease = request.Lease;
                if (!IsCurrentLeaseLocked(lease) || !lease.Started || lease.LifeState != RpgLifeState.Alive)
                {
                    response = TownFail("当前会话不能进行城镇交互");
                }
                else if (lease.TownBusy)
                {
                    response = TownFail("上一笔档案正在保存，请稍候");
                }
                else if (lease.TownBlocked)
                {
                    response = TownFail("档案保存失败，交易已暂停：" + (lease.TownBlockedReason ?? "请重启游戏后重试"));
                }
                else
                {
                    if (request.Kind == 0) response = HandleNpcInteractLocked(lease, request.ActorId);
                    else if (request.Kind == 1)
                        response = HandleTownBlockInteractLocked(lease, request.BlockX, request.BlockY,
                            request.BlockZ, request);
                    else if (request.Kind == 2)
                        response = HandleTownCommandLocked(lease, request.CommandText, request, out deferred);
                    else response = TownFail("未知城镇请求");
                    if (request.DeferredBySave) deferred = true;
                }

                if (deferred)
                {
                    TownWaiting.Add(request);
                    continue;
                }
                request.Result = response ?? new List<RpgTownMessage>();
                request.Processed = true;
                request.Done.Set();
            }
        }

        private static void ProcessTownSaveOutcomesLocked()
        {
            if (TownSaveOutcomes.Count == 0) return;
            TownSaveOutcome[] outcomes = TownSaveOutcomes.ToArray();
            TownSaveOutcomes.Clear();
            for (int i = 0; i < outcomes.Length; i++)
            {
                TownSaveOutcome outcome = outcomes[i];
                RpgLease lease = outcome.Lease;
                bool actualOk = outcome.Ok;
                string error = outcome.Error;
                if (lease != null)
                {
                    if (actualOk)
                    {
                        if (outcome.CandidateProfile == null || outcome.CandidateInventory == null)
                        {
                            actualOk = false;
                            error = "claim_candidate_missing";
                        }
                        else if (!CommitClaimCandidateLocked(lease, outcome))
                        {
                            actualOk = false;
                            error = "claim_commit_failed";
                        }
                    }
                    lease.TownBusy = false;
                    lease.TownBlocked = !actualOk;
                    lease.TownBlockedReason = actualOk ? null : error;
                    if (actualOk) lease.SaveError = null;

                    // 写盘期间确认的击杀按原任务 InstanceId 记账；成功提交候选或失败保留原状态后
                    // 都只应用一次，不会被候选快照冲掉，也不会转给后来接取的委托。
                    ApplyPendingKillCreditsLocked(lease);

                    // 候选写盘期间发生的死亡/关闭/换图：先确定候选是否成功，再按确定后的状态
                    // 做光标归位/死亡收尾，并排定后续快照覆盖已提交版本。
                    bool lifecycleDeferred = lease.Closed || lease.LifeState == RpgLifeState.Dead;
                    if (lifecycleDeferred)
                    {
                        ReturnCursorOnLifecycleLocked(lease);
                        lease.Dirty = true;
                    }
                    if (lease.Dirty && !string.IsNullOrEmpty(lease.ProfilePath))
                        FlushLeaseLocked(lease, lifecycleDeferred ? "post-claim lifecycle" : "post-claim follow-up");
                    if (!string.IsNullOrEmpty(lease.ProfilePath))
                        PendingClaimPaths.Remove(lease.ProfilePath);
                }
                TownRequest request = outcome.Request;
                if (request == null) continue;
                TownWaiting.Remove(request);
                if (!string.IsNullOrEmpty(request.NodeCooldownKey))
                {
                    PendingNodeClaims.Remove(request.NodeCooldownKey);
                    if (actualOk && request.NodeCooldownUntil > 0L)
                        NodeCooldowns[request.NodeCooldownKey] = request.NodeCooldownUntil;
                }
                if (request.Cancelled || request.Processed) continue;
                if (actualOk)
                {
                    request.Result = request.SuccessMessages ?? TownFail("已保存");
                }
                else
                {
                    request.Result = TownFail("保存确认失败，奖励未提交；交易已暂停：" + (error ?? "unknown"));
                }
                request.Processed = true;
                request.Done.Set();
            }
        }

        /// <summary>
        /// 交付奖励先写候选副本，保存成功前绝不改运行中的库存/任务/金币。确认成功后才在主线程提交；
        /// 失败则候选作废、内存状态保持原样并暂停后续交易。
        /// </summary>
        private static bool DeferClaimCandidateSaveLocked(RpgLease lease, TownRequest request,
            RpgProfile candidateProfile, RpgInventory candidateInventory, List<RpgTownMessage> successMessages,
            out string error)
        {
            error = null;
            lease.TownBusy = true;
            if (!string.IsNullOrEmpty(lease.ProfilePath)) PendingClaimPaths.Add(lease.ProfilePath);
            request.SuccessMessages = successMessages;
            request.CandidateProfile = candidateProfile;
            request.CandidateInventory = candidateInventory;
            string snapshot;
            try
            {
                if (candidateProfile.Revision < long.MaxValue) candidateProfile.Revision++;
                snapshot = RpgProfileStore.Freeze(candidateProfile);
            }
            catch (Exception e)
            {
                lease.TownBusy = false;
                if (!string.IsNullOrEmpty(lease.ProfilePath)) PendingClaimPaths.Remove(lease.ProfilePath);
                error = e.Message;
                return false;
            }

            Action<bool, string> completed = delegate(bool ok, string saveError)
            {
                lock (Gate)
                {
                    if (ok)
                    {
                        TownSaveOutcomes.Add(new TownSaveOutcome
                        {
                            Request = request, Lease = lease, Ok = true,
                            CandidateProfile = candidateProfile, CandidateInventory = candidateInventory
                        });
                    }
                    else
                    {
                        lease.SaveError = saveError;
                        TownSaveOutcomes.Add(new TownSaveOutcome
                        {
                            Request = request, Lease = lease, Ok = false, Error = saveError
                        });
                    }
                }
            };

            if (lease.ProfilePath == null)
            {
                completed(true, null);
                return true;
            }
            try
            {
                RpgSaveWorkers.Enqueue(lease.ProfilePath, snapshot, completed);
                return true;
            }
            catch (Exception e)
            {
                lease.TownBusy = false;
                if (!string.IsNullOrEmpty(lease.ProfilePath)) PendingClaimPaths.Remove(lease.ProfilePath);
                lease.SaveError = e.Message;
                error = e.Message;
                return false;
            }
        }

        private static bool CommitClaimCandidateLocked(RpgLease lease, TownSaveOutcome outcome)
        {
            try
            {
                RpgProfile live = lease.Profile;
                RpgProfile candidate = outcome.CandidateProfile;
                // 保存期间可能变化的非交易字段以主线程实时值为准；若有变化，
                // 已落盘候选快照落后于当前内存状态，必须再排一笔后续保存覆盖，不能清 Dirty 吞掉。
                bool nonInventoryChanged = candidate.Food != live.Food ||
                    Math.Abs(candidate.HealthRatio - live.HealthRatio) > 1e-6 ||
                    candidate.Dead != live.Dead ||
                    candidate.SelectedHotbar != lease.SelectedHotbar;
                candidate.Food = live.Food;
                candidate.HealthRatio = live.HealthRatio;
                candidate.Dead = live.Dead;
                candidate.SelectedHotbar = lease.SelectedHotbar;
                lease.Profile = candidate;
                lease.Quests = candidate.Quests ?? new List<RpgQuestProgress>();
                lease.Inventory = outcome.CandidateInventory;
                lease.PendingRewards = candidate.PendingRewards ?? new List<RpgStack>();
                lease.SelectedHotbar = candidate.SelectedHotbar;
                lease.InventoryStateId = lease.InventoryStateId == int.MaxValue ? 0 : lease.InventoryStateId + 1;
                lease.InventoryRevision++;
                SyncProfileInventoryLocked(lease);
                lease.Dirty = nonInventoryChanged;
                Main.Log("[rpg] claim confirmed and committed player=" + lease.PlayerKey + " revision=" + candidate.Revision);
                return true;
            }
            catch (Exception e)
            {
                Main.Log("[rpg] claim candidate commit failed: " + e.Message);
                return false;
            }
        }

        // ------------------------------------------------------------------
        // 真实城镇/角色读取
        // ------------------------------------------------------------------

        private static bool TryResolveCityLocked(RpgLease lease, out City city, out string error)
        {
            city = null;
            error = null;
            if (_options == null)
            {
                error = "RPG 当前未启用";
                return false;
            }
            if (_options.CityId > 0)
            {
                return RpgTownWorld.TryGetCity(_options.CityId, out city, out error);
            }
            city = EnsureAutoCityLocked(out error);
            if (city == null)
            {
                if (string.IsNullOrEmpty(error)) error = "当前世界还没有可用城市";
                return false;
            }
            return true;
        }

        /// <summary>
        /// 未配置固定 CityId 时，随机选一座当前世界里的有效城市并绑定到本世界代次。
        /// 选中的城市消失/覆灭后下一次解析再随机重选；世界重载时清空绑定。
        /// 进游戏时还没有城市则不阻止登录，之后城市出现会自动绑定。
        /// </summary>
        private static City EnsureAutoCityLocked(out string error)
        {
            error = null;
            if (_autoCityId > 0)
            {
                City cached;
                string cachedError;
                if (RpgTownWorld.TryGetCity(_autoCityId, out cached, out cachedError) && cached != null)
                {
                    return cached;
                }
                _autoCityId = 0;
            }
            City picked;
            long id;
            string pickError;
            if (!RpgTownWorld.TryPickRandomCity(out picked, out id, out pickError) || picked == null)
            {
                error = string.IsNullOrEmpty(pickError) ? "当前世界还没有可用城市" : pickError;
                return null;
            }
            _autoCityId = id;
            string name = picked.data != null ? picked.data.name : "";
            Main.Log("[rpg] auto city selected id=" + id +
                (string.IsNullOrEmpty(name) ? "" : " name=" + name));
            return picked;
        }

        private static bool TryGetCityAnchor(City city, out int tx, out int ty)
        {
            tx = -1;
            ty = -1;
            if (_options != null && _options.CampX >= 0 && _options.CampY >= 0 &&
                RpgTownWorld.TryValidateCampTile(_options.CampX, _options.CampY, out _))
            {
                tx = _options.CampX;
                ty = _options.CampY;
                return true;
            }
            // 配置营地被占/失效时退回当前真实城镇锚格。
            return RpgTownWorld.TryGetCityTile(city, out tx, out ty);
        }

        private static bool TryGetWorkbenchAnchor(City city, out int tx, out int ty)
        {
            if (_options != null && _options.WorkbenchX >= 0 && _options.WorkbenchY >= 0)
            {
                Building building;
                string assetId, error;
                // 配置工作台锚点必须落在当前可用建筑的真实占地上；被毁或填错时退回城镇锚格。
                if (RpgTownWorld.TryGetResourceBuildingAt(_options.WorkbenchX, _options.WorkbenchY,
                        out building, out assetId, out error))
                {
                    tx = _options.WorkbenchX;
                    ty = _options.WorkbenchY;
                    return true;
                }
            }
            return RpgTownWorld.TryGetCityTile(city, out tx, out ty);
        }

        private static string RoleKey(City city, string role)
        {
            long cityId = city != null && city.data != null ? city.data.id : (_options != null ? _options.CityId : 0L);
            return _epoch + "|" + cityId + "|" + role;
        }

        private static Actor FindGenericGiverLocked(City city)
        {
            if (city == null || city.units == null) return null;
            int ax, ay;
            bool hasAnchor = RpgTownWorld.TryGetCityTile(city, out ax, out ay);
            int budget = Math.Min(city.units.Count, RpgTownWorld.ResidentCandidateBudget);
            Actor best = null;
            long bestDistance = long.MaxValue;
            long bestId = long.MaxValue;
            for (int i = 0; i < budget; i++)
            {
                Actor a = city.units[i];
                if (!RpgTownWorld.IsAliveCitizen(a, city)) continue;
                if (a.asset == null || !RpgTownRules.IsTownSpecies(a.asset.id)) continue;
                long distance = 0L;
                if (hasAnchor && a.current_tile != null)
                {
                    long dx = (long)a.current_tile.x - ax;
                    long dy = (long)a.current_tile.y - ay;
                    distance = dx * dx + dy * dy;
                }
                long id = ActorIdOf(a);
                if (best == null || distance < bestDistance || (distance == bestDistance && id < bestId))
                {
                    best = a;
                    bestDistance = distance;
                    bestId = id;
                }
            }
            return best;
        }

        private static Actor ResolveGiverLocked(City city)
        {
            string key = RoleKey(city, "giver");
            long boundId;
            Actor actor = null;
            if (TownRoleBindings.TryGetValue(key, out boundId))
            {
                actor = MapBox.instance.units.get(boundId);
                if (actor == null || !RpgTownWorld.IsAliveCitizen(actor, city) ||
                    actor.asset == null || !RpgTownRules.IsTownSpecies(actor.asset.id))
                    actor = null;
            }
            if (actor == null)
            {
                actor = FindGenericGiverLocked(city);
                if (actor != null) TownRoleBindings[key] = ActorIdOf(actor);
                else TownRoleBindings.Remove(key);
            }
            return actor;
        }

        private static Actor ResolveMerchantLocked(City city, Actor giver)
        {
            string key = RoleKey(city, "merchant");
            long boundId;
            Actor actor = null;
            if (TownRoleBindings.TryGetValue(key, out boundId))
            {
                actor = MapBox.instance.units.get(boundId);
                if (actor == null || ReferenceEquals(actor, giver) || !RpgTownWorld.IsAliveMerchant(actor, city))
                    actor = null;
            }
            if (actor == null)
            {
                string error;
                if (RpgTownWorld.FindMerchant(city, giver, out actor, out error) && actor != null)
                    TownRoleBindings[key] = ActorIdOf(actor);
                else
                {
                    TownRoleBindings.Remove(key);
                    actor = null;
                }
            }
            return actor;
        }

        private static bool TryResolveRoles(City city, out Actor giver, out Actor merchant)
        {
            giver = ResolveGiverLocked(city);
            merchant = ResolveMerchantLocked(city, giver);
            return giver != null;
        }

        private static bool TryGetCityGiverSpecies(City city, string templateId, out string species)
        {
            species = null;
            if (city == null || city.units == null || string.IsNullOrEmpty(templateId)) return false;
            int budget = Math.Min(city.units.Count, RpgTownWorld.ResidentCandidateBudget);
            for (int i = 0; i < budget; i++)
            {
                Actor a = city.units[i];
                if (a == null || !a.isAlive() || a.asset == null || string.IsNullOrEmpty(a.asset.id)) continue;
                if (!RpgTownRules.IsTownSpecies(a.asset.id) ||
                    !RpgTownRules.IsGiverSpeciesAllowed(templateId, a.asset.id)) continue;
                species = a.asset.id;
                return true;
            }
            return false;
        }

        private static long ActorIdOf(Actor actor)
        {
            ActorData data = actor != null ? WbAccess.Data(actor) : null;
            return data != null ? data.id : 0L;
        }

        private static bool PlayerNearActorLocked(RpgLease lease, Actor actor, float maxBlocks)
        {
            if (actor == null) return false;
            UnityEngine.Vector2 p = actor.current_position;
            int mapH = MapBox.height;
            double bx = p.x * McServer.BlocksPerTile;
            double bz = (mapH - p.y) * McServer.BlocksPerTile;
            double dx = bx - lease.McX;
            double dz = bz - lease.McZ;
            return dx * dx + dz * dz <= maxBlocks * maxBlocks;
        }

        private static bool PlayerNearTileLocked(RpgLease lease, int tileX, int tileY, float maxBlocks)
        {
            double bx = tileX * McServer.BlocksPerTile + 2.0;
            double bz = (MapBox.height - 1 - tileY) * McServer.BlocksPerTile + 2.0;
            double dx = bx - lease.McX;
            double dz = bz - lease.McZ;
            return dx * dx + dz * dz <= maxBlocks * maxBlocks;
        }

        private static bool BlockNearTile(int blockX, int blockZ, int tileX, int tileY, float maxBlocks)
        {
            double bx = tileX * McServer.BlocksPerTile + 2.0;
            double bz = (MapBox.height - 1 - tileY) * McServer.BlocksPerTile + 2.0;
            double dx = (blockX + 0.5) - bx;
            double dz = (blockZ + 0.5) - bz;
            return dx * dx + dz * dz <= maxBlocks * maxBlocks;
        }

        private static bool PlayerNearBlockLocked(RpgLease lease, int blockX, int blockZ, float maxBlocks)
        {
            double dx = (blockX + 0.5) - lease.McX;
            double dz = (blockZ + 0.5) - lease.McZ;
            return dx * dx + dz * dz <= maxBlocks * maxBlocks;
        }

        private static bool PlayerNearTownAnchorLocked(RpgLease lease, City city, float maxBlocks)
        {
            int tx, ty;
            if (TryGetCityAnchor(city, out tx, out ty) && PlayerNearTileLocked(lease, tx, ty, maxBlocks))
                return true;
            if (TryGetWorkbenchAnchor(city, out tx, out ty) && PlayerNearTileLocked(lease, tx, ty, maxBlocks))
                return true;
            return false;
        }

        // ------------------------------------------------------------------
        // 任务进度/菜单
        // ------------------------------------------------------------------

        private static bool RefreshQuestProgressLocked(RpgLease lease)
        {
            if (lease == null || lease.Quests == null) return false;
            City city;
            string cityError;
            bool cityOk = TryResolveCityLocked(lease, out city, out cityError);
            bool dirty = false;
            if (!cityOk)
            {
                // city_not_found/city_dead 才代表可确认的城镇消失；world_loading、world_unavailable、
                // world_adapter_error、city_empty 等都可能是瞬时装载/适配状态，不能永久判任务失败。
                bool confirmedLost = string.Equals(cityError, "city_not_found", StringComparison.Ordinal) ||
                    string.Equals(cityError, "city_dead", StringComparison.Ordinal);
                if (confirmedLost)
                {
                    for (int i = 0; i < lease.Quests.Count; i++)
                    {
                        RpgQuestProgress q = lease.Quests[i];
                        if (q != null && RpgTownRules.IsOpenState(q.State) &&
                            RpgTownRules.ExpireQuest(q, "city_lost", out _))
                            dirty = true;
                    }
                }
                return dirty;
            }

            int herbCount = lease.Inventory != null ? lease.Inventory.Count(RpgTownRules.ItemHerb) : 0;
            string cityKey = city.data != null ? city.data.id.ToString() : "";
            int towerX, towerY;
            string towerError;
            bool hasTower = RpgTownWorld.TryFindWatchTower(city, out towerX, out towerY, out towerError);
            bool towerConfirmedMissing = string.Equals(towerError, "watch_tower_not_found",
                StringComparison.Ordinal);
            for (int i = 0; i < lease.Quests.Count; i++)
            {
                RpgQuestProgress q = lease.Quests[i];
                if (q == null || !RpgTownRules.IsOpenState(q.State)) continue;
                if (!string.Equals(q.CityId, cityKey, StringComparison.Ordinal))
                {
                    if (RpgTownRules.ExpireQuest(q, "city_lost", out _)) dirty = true;
                    continue;
                }
                if (q.Key == RpgTownRules.QuestHerbSupply)
                {
                    if (RpgTownRules.RefreshSupplyProgress(q, herbCount)) dirty = true;
                }
                else if (q.Key == RpgTownRules.QuestTowerErrand && q.State == RpgTownRules.StateActive)
                {
                    if (!hasTower)
                    {
                        if (towerConfirmedMissing &&
                            RpgTownRules.ExpireQuest(q, "destination_lost", out _)) dirty = true;
                    }
                    else if (PlayerNearTileLocked(lease, towerX, towerY,
                        RpgTownRules.WatchTowerArrivalRadiusBlocks))
                    {
                        if (RpgTownRules.RecordTowerArrival(q, true, true)) dirty = true;
                    }
                }
            }
            if (dirty) lease.Dirty = true;
            return dirty;
        }

        private static bool CheckQuestTargetReadyLocked(RpgLease lease, City city, string templateId,
            out string error)
        {
            error = null;
            if (templateId == RpgTownRules.QuestBanditPatrol)
            {
                int ax, ay;
                if (!RpgTownWorld.TryGetCityTile(city, out ax, out ay))
                {
                    error = "city_anchor_missing";
                    return false;
                }
                Actor bandit;
                if (!RpgTownWorld.FindNearbyBandit(ax, ay, QuestBanditRadiusTiles, out bandit, out error) ||
                    bandit == null)
                {
                    error = "附近没有可巡路的盗匪";
                    return false;
                }
                return true;
            }
            if (templateId == RpgTownRules.QuestHerbSupply)
            {
                if (!HasValidNodeForLocked(RpgTownRules.ItemHerb))
                {
                    error = "尚未配置可用的草药采集点";
                    return false;
                }
                return true;
            }
            if (templateId == RpgTownRules.QuestTowerErrand)
            {
                int tx, ty;
                if (!RpgTownWorld.TryFindWatchTower(city, out tx, out ty, out error))
                {
                    error = "本城没有可用的哨塔";
                    return false;
                }
                return true;
            }
            error = "unknown_template";
            return false;
        }

        private static bool HasValidNodeForLocked(string itemKey)
        {
            if (_options == null || _options.ResourceNodes == null) return false;
            for (int i = 0; i < _options.ResourceNodes.Count; i++)
            {
                RpgResourceNodeOption node = _options.ResourceNodes[i];
                if (node == null || !string.Equals(node.ItemKey, itemKey, StringComparison.Ordinal)) continue;
                Building b;
                string assetId, error;
                if (RpgTownWorld.TryGetResourceBuildingAt(node.TileX, node.TileY, out b, out assetId, out error) &&
                    string.Equals(assetId, node.AssetId, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static void ClearTokensLocked(RpgLease lease)
        {
            lease.TownTokens.Clear();
            lease.TownMenuRevision++;
        }

        private static string AddTokenLocked(RpgLease lease, RpgTownTokenKind kind, string key,
            string questInstanceId, string role, long actorId)
        {
            string nonce = Guid.NewGuid().ToString("N").Substring(0, 16);
            lease.TownTokens[nonce] = new RpgTownToken
            {
                Nonce = nonce,
                Kind = kind,
                Key = key,
                QuestInstanceId = questInstanceId,
                Role = role,
                ExpectedActorId = actorId,
                ExpiresAtMs = WbClock.Ms + MenuTokenLifetimeMs,
                MenuRevision = lease.TownMenuRevision
            };
            return "/wbrpg choose " + nonce;
        }

        private static void PruneExpiredTokensLocked(RpgLease lease, long now)
        {
            if (lease.TownTokens.Count == 0) return;
            List<string> expired = null;
            foreach (KeyValuePair<string, RpgTownToken> kv in lease.TownTokens)
            {
                if (kv.Value == null || kv.Value.ExpiresAtMs < now)
                {
                    if (expired == null) expired = new List<string>();
                    expired.Add(kv.Key);
                }
            }
            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++) lease.TownTokens.Remove(expired[i]);
            }
        }

        private static string QuestName(string key)
        {
            RpgTownRules.QuestDefinition def;
            return RpgTownRules.TryGetQuestTemplate(key, out def) ? def.DisplayName : key;
        }

        private static string QuestStatusText(RpgQuestProgress q)
        {
            if (q == null) return "";
            string name = QuestName(q.Key);
            if (q.State == RpgTownRules.StateClaimed) return name + "：已领取";
            if (q.State == RpgTownRules.StateFailed) return name + "：失败（" + q.Reason + "）";
            if (q.State == RpgTownRules.StateAbandoned) return name + "：已放弃";
            if (q.State == RpgTownRules.StateExpired) return name + "：已失效";
            return name + " " + q.Progress + "/" + q.Required + (q.State == RpgTownRules.StateReadyToReport ? "（可回城交付）" : "");
        }

        private static List<RpgTownMessage> OpenGiverMenuLocked(RpgLease lease, City city, Actor giver)
        {
            List<RpgTownMessage> messages = new List<RpgTownMessage>();
            RefreshQuestProgressLocked(lease);
            string role = giver != null ? "giver" : "board";
            long actorId = giver != null ? ActorIdOf(giver) : 0L;
            string cityName = city != null && city.data != null ? city.data.name : "城镇";
            messages.Add(Title("【" + cityName + "】" + (giver != null ? "委托人与任务" : "告示板与任务")));
            if (RpgTownRules.CountOpenQuests(lease.Quests) >= RpgTownRules.MaxOpenQuests)
                messages.Add(new RpgTownMessage("同时最多三条未领取委托；请先交付或放弃。", null, "yellow"));
            int herbCount = lease.Inventory != null ? lease.Inventory.Count(RpgTownRules.ItemHerb) : 0;
            for (int i = 0; i < RpgTownRules.QuestTemplates.Count; i++)
            {
                RpgTownRules.QuestDefinition template = RpgTownRules.QuestTemplates[i];
                RpgQuestProgress existing = null;
                for (int j = 0; j < lease.Quests.Count; j++)
                {
                    if (lease.Quests[j] != null &&
                        string.Equals(lease.Quests[j].Key, template.TemplateId, StringComparison.Ordinal))
                    {
                        existing = lease.Quests[j];
                        break;
                    }
                }
                if (existing != null)
                {
                    if (RpgTownRules.IsDeliverable(existing, herbCount))
                    {
                        string cmd = AddTokenLocked(lease, RpgTownTokenKind.DeliverQuest, template.TemplateId,
                            existing.InstanceId, role, actorId);
                        messages.Add(Action("交付：" + template.DisplayName + "（" +
                            existing.Progress + "/" + existing.Required + "）", cmd, "green", "点击交付并领取奖励"));
                    }
                    else
                    {
                        messages.Add(Note(QuestStatusText(existing)));
                    }
                    continue;
                }
                if (RpgTownRules.CountOpenQuests(lease.Quests) >= RpgTownRules.MaxOpenQuests) continue;
                if (giver == null && !TryGetCityGiverSpecies(city, template.TemplateId, out _))
                {
                    messages.Add(Note("暂不可接：" + template.DisplayName + "（本城没有对应居民物种）"));
                    continue;
                }
                string readyError;
                if (!CheckQuestTargetReadyLocked(lease, city, template.TemplateId, out readyError))
                {
                    messages.Add(Note("暂不可接：" + template.DisplayName + "（" + readyError + "）"));
                    continue;
                }
                string acceptCmd = AddTokenLocked(lease, RpgTownTokenKind.AcceptQuest, template.TemplateId, null,
                    role, actorId);
                messages.Add(Action("接取：" + template.DisplayName + "（奖励 " +
                    template.RewardMoney + " 金 / " + template.RewardXp + " XP）", acceptCmd, "aqua", "点击接取委托"));
            }
            messages.Add(Action("任务日志 / 待领物：/wbrpg journal", "/wbrpg journal", "yellow", "点击打开任务日志"));
            if (lease.PendingRewards != null && lease.PendingRewards.Count > 0)
                messages.Add(Action("领取待领物 ×" + lease.PendingRewards.Count, "/wbrpg claim", "green", "点击领取待领物"));
            return messages;
        }

        private static List<RpgTownMessage> OpenMerchantMenuLocked(RpgLease lease, City city, Actor merchant)
        {
            List<RpgTownMessage> messages = new List<RpgTownMessage>();
            messages.Add(Title("【商人】金币：" + lease.Profile.Gold));
            for (int i = 0; i < RpgTownRules.ShopOffers.Count; i++)
            {
                RpgTownRules.ShopOffer offer = RpgTownRules.ShopOffers[i];
                RpgTownRules.ItemDefinition item;
                if (!RpgTownRules.TryGetItem(offer.ItemKey, out item)) continue;
                RpgTownTokenKind kind = offer.MerchantSells ? RpgTownTokenKind.BuyOffer : RpgTownTokenKind.SellOffer;
                string cmd = AddTokenLocked(lease, kind, offer.Key, null, "merchant", ActorIdOf(merchant));
                string label = offer.MerchantSells
                    ? "购买：" + item.DisplayName + " ×1（" + offer.UnitPrice + " 金）"
                    : "出售：" + item.DisplayName + " ×1（+" + offer.UnitPrice + " 金）";
                messages.Add(Action(label, cmd, offer.MerchantSells ? "green" : "yellow",
                    offer.MerchantSells ? "点击购买" : "点击出售"));
            }
            messages.Add(Action("任务日志：/wbrpg journal", "/wbrpg journal", "yellow", "点击打开任务日志"));
            return messages;
        }

        private static List<RpgTownMessage> OpenCampMenuLocked(RpgLease lease, City city)
        {
            List<RpgTownMessage> messages = new List<RpgTownMessage>();
            messages.Add(Title("【营地工作台】指南针模式：" + CompassModeDisplay(lease.CompassMode)));
            for (int i = 0; i < RpgTownRules.Recipes.Count; i++)
            {
                RpgTownRules.Recipe recipe = RpgTownRules.Recipes[i];
                string cmd = AddTokenLocked(lease, RpgTownTokenKind.CraftRecipe, recipe.Key, null, "camp", 0L);
                messages.Add(Action("制作：" + recipe.DisplayName, cmd, "aqua", "点击制作"));
            }
            messages.Add(Action("任务日志：/wbrpg journal", "/wbrpg journal", "yellow", "点击打开任务日志"));
            messages.Add(Action("切换指南针：/wbrpg compass", "/wbrpg compass", "light_purple", "点击打开指南针菜单"));
            if (lease.PendingRewards != null && lease.PendingRewards.Count > 0)
                messages.Add(Action("领取待领物 ×" + lease.PendingRewards.Count, "/wbrpg claim", "green", "点击领取待领物"));
            return messages;
        }

        // ------------------------------------------------------------------
        // NPC / 方块交互
        // ------------------------------------------------------------------

        private static bool IsHeldConsumableLocked(RpgLease lease)
        {
            if (lease == null || lease.Inventory == null) return false;
            RpgStack held = lease.Inventory.GetSlot(RpgInventory.MainSlotCount + lease.SelectedHotbar);
            RpgTownRules.ItemDefinition def;
            return held != null && RpgTownRules.TryGetItem(held.Key, out def) &&
                (def.Category == RpgTownRules.ItemCategory.Food || def.Category == RpgTownRules.ItemCategory.Medical);
        }

        private static List<RpgTownMessage> HandleNpcInteractLocked(RpgLease lease, long actorId)
        {
            if (IsHeldConsumableLocked(lease)) return new List<RpgTownMessage>();
            MapBox world = MapBox.instance;
            Actor target = world != null && world.units != null ? world.units.get(actorId) : null;
            if (target == null || !target.isAlive()) return TownFail("对方已经不在了。");
            City city;
            string error;
            if (!TryResolveCityLocked(lease, out city, out error)) return TownFail("城镇不可用：" + error);
            if (!PlayerNearActorLocked(lease, target, NpcInteractRangeBlocks))
                return TownFail("离得太远，靠近对方再交互。");
            Actor giver, merchant;
            TryResolveRoles(city, out giver, out merchant);
            if (giver != null && ReferenceEquals(target, giver))
            {
                ClearTokensLocked(lease);
                return OpenGiverMenuLocked(lease, city, giver);
            }
            if (merchant != null && ReferenceEquals(target, merchant))
            {
                ClearTokensLocked(lease);
                return OpenMerchantMenuLocked(lease, city, merchant);
            }
            return TownFail("对方现在没有委托或商店。");
        }

        private static List<RpgTownMessage> HandleTownBlockInteractLocked(RpgLease lease, int bx, int by, int bz,
            TownRequest request)
        {
            if (IsHeldConsumableLocked(lease)) return new List<RpgTownMessage>();
            if (!PlayerNearBlockLocked(lease, bx, bz, NpcInteractRangeBlocks)) return TownFail("离得太远。");
            City city;
            string error;
            if (!TryResolveCityLocked(lease, out city, out error))
            {
                RefreshQuestProgressLocked(lease);
                return TownFail("城镇不可用：" + error);
            }

            if (_options.ResourceNodes != null)
            {
                int hitTileX = (int)Math.Floor(bx / (double)McServer.BlocksPerTile);
                int hitTileY = MapBox.height - 1 - (int)Math.Floor(bz / (double)McServer.BlocksPerTile);
                if (hitTileX >= 0 && hitTileY >= 0 && hitTileX < MapBox.width && hitTileY < MapBox.height)
                {
                    for (int i = 0; i < _options.ResourceNodes.Count; i++)
                    {
                        RpgResourceNodeOption node = _options.ResourceNodes[i];
                        if (node == null) continue;
                        Building anchorBuilding, hitBuilding;
                        string anchorAsset, hitAsset, anchorError, hitError;
                        if (!RpgTownWorld.TryGetResourceBuildingAt(node.TileX, node.TileY,
                                out anchorBuilding, out anchorAsset, out anchorError) ||
                            !string.Equals(anchorAsset, node.AssetId, StringComparison.Ordinal))
                            continue;
                        if (!RpgTownWorld.TryGetResourceBuildingAt(hitTileX, hitTileY,
                                out hitBuilding, out hitAsset, out hitError) ||
                            !string.Equals(hitAsset, node.AssetId, StringComparison.Ordinal) ||
                            !ReferenceEquals(anchorBuilding, hitBuilding))
                            continue;
                        // 命中格必须属于配置的真实建筑的占地（含跨格建筑的边角格），
                        // 不能靠点中旁边的装饰/地面或仅凭锚点附近距离产出。
                        return GatherNodeLocked(lease, node, request);
                    }
                }
            }

            int campX, campY, wbX, wbY;
            bool nearCampClick = TryGetCityAnchor(city, out campX, out campY) &&
                BlockNearTile(bx, bz, campX, campY, NpcInteractRangeBlocks);
            bool nearBenchClick = TryGetWorkbenchAnchor(city, out wbX, out wbY) &&
                BlockNearTile(bx, bz, wbX, wbY, NpcInteractRangeBlocks);
            // 实际点击仍要落在锚格周围（server 已做投影/射线限制），并与选项执行共用 6 格玩家-锚点判定。
            if ((nearCampClick || nearBenchClick) &&
                PlayerNearTownAnchorLocked(lease, city, NpcInteractRangeBlocks))
            {
                ClearTokensLocked(lease);
                List<RpgTownMessage> menu = OpenCampMenuLocked(lease, city);
                Actor giver, merchant;
                TryResolveRoles(city, out giver, out merchant);
                if (giver == null)
                {
                    // 城里没有合适居民时，由营地/告示板锚点接管委托与交付。
                    menu.AddRange(OpenGiverMenuLocked(lease, city, null));
                }
                return menu;
            }
            return new List<RpgTownMessage>();
        }

        private static List<RpgTownMessage> GatherNodeLocked(RpgLease lease, RpgResourceNodeOption node,
            TownRequest request)
        {
            Building building;
            string assetId, error;
            if (!RpgTownWorld.TryGetResourceBuildingAt(node.TileX, node.TileY, out building, out assetId, out error) ||
                !string.Equals(assetId, node.AssetId, StringComparison.Ordinal))
                return TownFail("这个采集点对应的本体资源当前不可用。");
            RpgTownRules.ItemDefinition item;
            if (!RpgTownRules.TryGetItem(node.ItemKey, out item) || node.Count <= 0)
                return TownFail("采集点配置无效。");
            long now = WbClock.Ms;
            string cooldownKey = _epoch + "|" + node.NodeId;
            long readyAt;
            if ((NodeCooldowns.TryGetValue(cooldownKey, out readyAt) && now < readyAt) ||
                PendingNodeClaims.Contains(cooldownKey))
            {
                long left = readyAt > now ? (readyAt - now + 999) / 1000 : 1L;
                return TownFail("该采集点正在结算或恢复，约 " + left + " 秒后可再采集。");
            }
            if (lease.Inventory == null) return TownFail("背包不可用。");
            RpgInventory trial = lease.Inventory.Clone();
            if (!trial.TryAdd(item.Key, node.Count))
                return TownFail("背包已满，无法采集 " + item.DisplayName + "。");
            RpgProfile candidate;
            string buildError;
            if (!TryBuildInventoryCandidateLocked(lease, trial, out candidate, out buildError))
                return TownFail("保存准备失败：" + buildError);
            PendingNodeClaims.Add(cooldownKey);
            request.NodeCooldownKey = cooldownKey;
            request.NodeCooldownUntil = now + 30000L;
            List<RpgTownMessage> success = Single(Good("采集到 " + item.DisplayName + " ×" + node.Count + "。"));
            if (!TryDeferTownSaveLocked(lease, request, candidate, trial, success, out error))
                return TownFail("保存准备失败：" + error);
            return null;
        }

        // ------------------------------------------------------------------
        // 命令与菜单令牌
        // ------------------------------------------------------------------

        private static List<RpgTownMessage> HandleTownCommandLocked(RpgLease lease, string raw,
            TownRequest request, out bool deferred)
        {
            deferred = false;
            string text = (raw ?? string.Empty).Trim();
            if (text.StartsWith("/", StringComparison.Ordinal)) text = text.Substring(1);
            string[] parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || !string.Equals(parts[0], "wbrpg", StringComparison.OrdinalIgnoreCase))
                return new List<RpgTownMessage>();
            if (parts.Length == 1) return TownHelp(lease);
            string sub = parts[1].ToLowerInvariant();
            if (sub == "journal") return TownJournalLocked(lease);
            if (sub == "claim") return ClaimPendingLocked(lease, request, out deferred);
            if (sub == "compass") return HandleCompassCommandLocked(lease, parts, out deferred);
            if (sub == "choose" && parts.Length == 3)
                return ChooseTokenLocked(lease, parts[2], request, out deferred);
            return TownHelp(lease);
        }

        private static List<RpgTownMessage> TownHelp(RpgLease lease)
        {
            var list = new List<RpgTownMessage>();
            list.Add(Title("【WorldBox RPG】可用操作（点击执行，也可手动输入）"));
            list.Add(Action("任务日志  /wbrpg journal", "/wbrpg journal", "yellow"));
            list.Add(Action("领取待领物  /wbrpg claim", "/wbrpg claim", "green"));
            list.Add(Action("指南针菜单  /wbrpg compass", "/wbrpg compass", "aqua"));
            list.Add(Note("右键委托人、商人或营地也能打开可点击菜单。"));
            list.Add(new RpgTownMessage("当前指南针模式：" + CompassModeDisplay(lease != null ? lease.CompassMode : CompassModeCamp) +
                "，目标：" + CompassTargetText(lease), null, "light_purple"));
            return list;
        }

        private static List<RpgTownMessage> TownJournalLocked(RpgLease lease)
        {
            var list = new List<RpgTownMessage>();
            list.Add(Title("【任务日志】金币 " + lease.Profile.Gold + "，经验 " + lease.Profile.Experience));
            if (lease.Quests == null || lease.Quests.Count == 0)
            {
                list.Add(Note("还没有委托。"));
            }
            else
            {
                for (int i = 0; i < lease.Quests.Count; i++)
                {
                    RpgQuestProgress quest = lease.Quests[i];
                    if (quest == null) continue;
                    string color = quest.State == RpgTownRules.StateActive ? "yellow" :
                        quest.State == RpgTownRules.StateReadyToReport ? "green" : "gray";
                    list.Add(new RpgTownMessage(QuestStatusText(quest), null, color));
                }
            }
            if (lease.PendingRewards != null && lease.PendingRewards.Count > 0)
            {
                list.Add(Action("领取待领物 ×" + lease.PendingRewards.Count + "（/wbrpg claim）", "/wbrpg claim", "green"));
            }
            list.Add(Action("指南针切换（/wbrpg compass）", "/wbrpg compass", "aqua"));
            return list;
        }

        private static List<RpgTownMessage> ClaimPendingLocked(RpgLease lease, TownRequest request,
            out bool deferred)
        {
            deferred = false;
            if (lease.PendingRewards == null || lease.PendingRewards.Count == 0)
                return TownFail("没有待领物。");
            if (lease.Inventory == null) return TownFail("背包不可用。");
            RpgInventory trial = lease.Inventory.Clone();
            var remaining = new List<RpgStack>();
            int moved = 0;
            for (int i = 0; i < lease.PendingRewards.Count; i++)
            {
                RpgStack stack = lease.PendingRewards[i];
                if (stack == null) continue;
                if (trial.TryAdd(stack.Key, stack.Count))
                {
                    moved++;
                }
                else
                {
                    remaining.Add(new RpgStack(stack.Key, stack.Count));
                }
            }
            if (moved == 0)
                return TownFail("背包空间不足，待领物仍保留。");

            RpgProfile candidate;
            string error;
            if (!TryBuildInventoryCandidateLocked(lease, trial, out candidate, out error))
                return TownFail("保存准备失败：" + error);
            candidate.PendingRewards = remaining;
            List<RpgTownMessage> success = Single(Good("已领取 " + moved + " 件待领物。"));
            if (!TryDeferTownSaveLocked(lease, request, candidate, trial, success, out error))
                return TownFail("保存准备失败：" + error);
            deferred = true;
            return null;
        }

        private static List<RpgTownMessage> ChooseTokenLocked(RpgLease lease, string nonce, TownRequest request,
            out bool deferred)
        {
            deferred = false;
            RpgTownToken token;
            if (!lease.TownTokens.TryGetValue(nonce, out token))
                return TownFail("按钮已失效或已经使用，请重新打开菜单。");
            lease.TownTokens.Remove(nonce);
            if (token == null || token.ExpiresAtMs < WbClock.Ms)
                return TownFail("按钮已过期，请重新打开菜单。");
            if (token.MenuRevision != lease.TownMenuRevision)
                return TownFail("菜单已经变化，请重新打开菜单。");
            if (token.Role != "giver" && token.Role != "merchant" && token.Role != "camp" &&
                token.Role != "board")
                return TownFail("按钮来源无效。");

            if (token.Role == "giver")
            {
                City city;
                string error;
                if (!TryResolveCityLocked(lease, out city, out error)) return TownFail("城镇不可用：" + error);
                Actor giver, merchant;
                if (!TryResolveRoles(city, out giver, out merchant) || giver == null ||
                    ActorIdOf(giver) != token.ExpectedActorId)
                    return TownFail("委托人已经变化，请重新打开菜单。");
                if (!PlayerNearActorLocked(lease, giver, NpcInteractRangeBlocks))
                    return TownFail("离委托人太远了。");
                if (token.Kind == RpgTownTokenKind.AcceptQuest)
                    return AcceptQuestLocked(lease, city, giver, token.Key, request, out deferred);
                if (token.Kind == RpgTownTokenKind.DeliverQuest)
                    return DeliverQuestLocked(lease, city, giver, token.QuestInstanceId, request, out deferred);
            }
            else if (token.Role == "board")
            {
                City city;
                string error;
                if (!TryResolveCityLocked(lease, out city, out error)) return TownFail("城镇不可用：" + error);
                if (!PlayerNearTownAnchorLocked(lease, city, NpcInteractRangeBlocks))
                    return TownFail("离告示板太远了。");
                if (token.Kind == RpgTownTokenKind.AcceptQuest)
                    return AcceptQuestLocked(lease, city, null, token.Key, request, out deferred);
                if (token.Kind == RpgTownTokenKind.DeliverQuest)
                    return DeliverQuestLocked(lease, city, null, token.QuestInstanceId, request, out deferred);
            }
            else if (token.Role == "merchant")
            {
                City city;
                string error;
                if (!TryResolveCityLocked(lease, out city, out error)) return TownFail("城镇不可用：" + error);
                Actor giver, merchant;
                if (!TryResolveRoles(city, out giver, out merchant) || merchant == null ||
                    ActorIdOf(merchant) != token.ExpectedActorId)
                    return TownFail("商人已经变化，请重新打开菜单。");
                if (!PlayerNearActorLocked(lease, merchant, NpcInteractRangeBlocks))
                    return TownFail("离商人太远了。");
                return ApplyShopTokenLocked(lease, token, request, out deferred);
            }
            else if (token.Role == "camp")
            {
                City city;
                string error;
                if (!TryResolveCityLocked(lease, out city, out error)) return TownFail("城镇不可用：" + error);
                if (!PlayerNearTownAnchorLocked(lease, city, NpcInteractRangeBlocks))
                    return TownFail("离营地工作台太远了。");
                return ApplyCraftTokenLocked(lease, token, request, out deferred);
            }
            return TownFail("按钮无效。");
        }

        private static List<RpgTownMessage> AcceptQuestLocked(RpgLease lease, City city, Actor giver,
            string templateId, TownRequest request, out bool deferred)
        {
            deferred = false;
            string error;
            bool targetReady = CheckQuestTargetReadyLocked(lease, city, templateId, out error);
            if (!targetReady)
                return TownFail("暂不可接： " + error);
            string giverSpecies = giver != null && giver.asset != null ? giver.asset.id : null;
            if (string.IsNullOrEmpty(giverSpecies) &&
                !TryGetCityGiverSpecies(city, templateId, out giverSpecies))
                return TownFail("城镇里没有真实存在的、能发布该委托的居民物种。");

            RpgProfile candidate;
            try { candidate = RpgProfileStore.Clone(lease.Profile); }
            catch (Exception e) { return TownFail("无法建立存档候选副本：" + e.Message); }
            if (candidate == null || candidate.Quests == null || lease.Inventory == null)
                return TownFail("无法建立存档候选副本。");
            candidate.SelectedHotbar = lease.SelectedHotbar;
            RpgQuestProgress accepted;
            string cityKey = city != null && city.data != null ? city.data.id.ToString() : "0";
            if (!RpgTownRules.TryAccept(candidate.Quests, templateId, cityKey,
                giverSpecies, city != null && city.isAlive(), targetReady, null, out accepted, out error) ||
                accepted == null)
                return TownFail("无法接取委托：" + error);
            candidate.Quests.Add(accepted);
            List<RpgTownMessage> success = Single(Good("已接取委托：" + QuestName(accepted.Key) + "。"));
            if (!TryDeferTownSaveLocked(lease, request, candidate, lease.Inventory, success, out error))
                return TownFail("保存准备失败：" + error);
            deferred = true;
            return null;
        }

        private static List<RpgTownMessage> DeliverQuestLocked(RpgLease lease, City city, Actor giver,
            string instanceId, TownRequest request, out bool deferred)
        {
            deferred = false;
            RpgQuestProgress quest = null;
            int questIndex = -1;
            int herbCount = lease.Inventory != null ? lease.Inventory.Count(RpgTownRules.ItemHerb) : 0;
            for (int i = 0; i < lease.Quests.Count; i++)
            {
                RpgQuestProgress q = lease.Quests[i];
                if (q != null && q.InstanceId == instanceId)
                {
                    quest = q;
                    questIndex = i;
                    break;
                }
            }
            if (quest == null) return TownFail("任务实例不存在。");
            string cityKey = city != null && city.data != null ? city.data.id.ToString() : "0";
            if (!string.Equals(quest.CityId, cityKey, StringComparison.Ordinal))
                return TownFail("任务不属于当前城镇。");
            if (!RpgTownRules.IsDeliverable(quest, herbCount))
                return TownFail("还不能交付：物品或进度尚未满足。");

            RpgProfile candidateProfile;
            try { candidateProfile = RpgProfileStore.Clone(lease.Profile); }
            catch (Exception e) { return TownFail("无法建立存档候选副本：" + e.Message); }
            if (candidateProfile == null || candidateProfile.Quests == null)
                return TownFail("无法建立存档候选副本。");
            int candidateIndex = -1;
            for (int i = 0; i < candidateProfile.Quests.Count; i++)
            {
                if (candidateProfile.Quests[i] != null &&
                    candidateProfile.Quests[i].InstanceId == instanceId)
                {
                    candidateIndex = i;
                    break;
                }
            }
            if (candidateIndex < 0) return TownFail("任务实例不存在。");

            RpgQuestProgress candidate = candidateProfile.Quests[candidateIndex];
            RpgTownRules.ItemPlan plan;
            string error = null;
            if (!RpgTownRules.TryClaim(candidate, herbCount, out plan, out error) || plan == null)
                return TownFail("还不能交付：" + error);

            RpgInventory trial;
            string applyError;
            if (!TryApplyItemPlanLocked(lease.Inventory, plan, out trial, out applyError))
                return TownFail("背包无法完成交付：" + applyError);
            long newGold = (long)candidateProfile.Gold + plan.GoldDelta;
            long newXp = (long)candidateProfile.Experience + plan.XpDelta;
            if (newGold < 0 || newGold > int.MaxValue || newXp < 0 || newXp > int.MaxValue)
                return TownFail("奖励数值越界。");

            // 只修改候选副本和 trial 库存；保存确认成功前运行态保持原样。
            candidateProfile.Inventory = new List<RpgStack>(trial.SnapshotSlots());
            candidateProfile.Cursor = trial.Cursor;
            candidateProfile.Gold = (int)newGold;
            candidateProfile.Experience = (int)newXp;
            string msg = "交付 " + QuestName(candidate.Key) + "：获得 " + plan.GoldDelta + " 金币、" +
                plan.XpDelta + " 经验。";
            List<RpgTownMessage> success = Single(Good(msg));
            string saveError;
            if (!DeferClaimCandidateSaveLocked(lease, request, candidateProfile, trial, success, out saveError))
                return TownFail("保存准备失败：" + saveError);
            deferred = true;
            return null;
        }

        private static List<RpgTownMessage> ApplyShopTokenLocked(RpgLease lease, RpgTownToken token,
            TownRequest request, out bool deferred)
        {
            deferred = false;
            if (lease.Inventory == null) return TownFail("背包不可用。");
            Dictionary<string, int> counts = ItemCountsLocked(lease);
            RpgTownRules.ItemPlan plan;
            string error;
            if (!RpgTownRules.TryPlanShopOffer(token.Key, 1, lease.Profile.Gold, counts, out plan, out error) ||
                plan == null)
                return TownFail("交易失败：" + error);
            RpgInventory trial;
            string applyError;
            if (!TryApplyItemPlanLocked(lease.Inventory, plan, out trial, out applyError))
                return TownFail("交易失败：" + applyError);
            long newGold = (long)lease.Profile.Gold + plan.GoldDelta;
            if (newGold < 0 || newGold > int.MaxValue) return TownFail("金币不足或数值异常。");
            RpgProfile candidate;
            if (!TryBuildInventoryCandidateLocked(lease, trial, out candidate, out error))
                return TownFail("保存准备失败：" + error);
            candidate.Gold = (int)newGold;
            List<RpgTownMessage> success = Single(Good("交易完成，金币：" + newGold + "。"));
            if (!TryDeferTownSaveLocked(lease, request, candidate, trial, success, out error))
                return TownFail("保存准备失败：" + error);
            deferred = true;
            return null;
        }

        private static List<RpgTownMessage> ApplyCraftTokenLocked(RpgLease lease, RpgTownToken token,
            TownRequest request, out bool deferred)
        {
            deferred = false;
            if (lease.Inventory == null) return TownFail("背包不可用。");
            Dictionary<string, int> counts = ItemCountsLocked(lease);
            RpgTownRules.ItemPlan plan;
            string error;
            if (!RpgTownRules.TryApplyRecipe(token.Key, counts, out plan, out error) || plan == null)
                return TownFail("制作失败：" + error);
            RpgInventory trial;
            string applyError;
            if (!TryApplyItemPlanLocked(lease.Inventory, plan, out trial, out applyError))
                return TownFail("制作失败：" + applyError);
            RpgProfile candidate;
            if (!TryBuildInventoryCandidateLocked(lease, trial, out candidate, out error))
                return TownFail("保存准备失败：" + error);
            List<RpgTownMessage> success = Single(Good("制作完成。"));
            if (!TryDeferTownSaveLocked(lease, request, candidate, trial, success, out error))
                return TownFail("保存准备失败：" + error);
            deferred = true;
            return null;
        }

        private static Dictionary<string, int> ItemCountsLocked(RpgLease lease)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < RpgTownRules.Items.Count; i++)
            {
                string key = RpgTownRules.Items[i].Key;
                counts[key] = lease.Inventory.Count(key);
            }
            return counts;
        }

        private static bool TryBuildInventoryCandidateLocked(RpgLease lease, RpgInventory trial,
            out RpgProfile candidate, out string error)
        {
            candidate = null;
            error = null;
            try
            {
                candidate = RpgProfileStore.Clone(lease.Profile);
                if (candidate == null) { error = "profile_clone_failed"; return false; }
                candidate.Inventory = new List<RpgStack>(trial.SnapshotSlots());
                candidate.Cursor = trial.Cursor;
                candidate.SelectedHotbar = lease.SelectedHotbar;
                if (candidate.Quests != null)
                {
                    int herbCount = trial.Count(RpgTownRules.ItemHerb);
                    for (int i = 0; i < candidate.Quests.Count; i++)
                    {
                        RpgQuestProgress q = candidate.Quests[i];
                        if (q != null && q.Key == RpgTownRules.QuestHerbSupply)
                            RpgTownRules.RefreshSupplyProgress(q, herbCount);
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        private static bool TryDeferTownSaveLocked(RpgLease lease, TownRequest request, RpgProfile candidate,
            RpgInventory trial, List<RpgTownMessage> successMessages, out string error)
        {
            if (DeferClaimCandidateSaveLocked(lease, request, candidate, trial, successMessages, out error))
            {
                request.DeferredBySave = true;
                return true;
            }
            if (!string.IsNullOrEmpty(request.NodeCooldownKey))
                PendingNodeClaims.Remove(request.NodeCooldownKey);
            return false;
        }

        private static bool TryApplyItemPlanLocked(RpgInventory source, RpgTownRules.ItemPlan plan,
            out RpgInventory updated, out string error)
        {
            updated = null;
            error = null;
            if (source == null || plan == null)
            {
                error = "missing_plan";
                return false;
            }
            RpgInventory trial = source.Clone();
            for (int i = 0; i < plan.ItemDeltas.Length; i++)
            {
                RpgTownRules.ItemDelta delta = plan.ItemDeltas[i];
                if (delta == null || delta.Count == 0) continue;
                if (delta.Count < 0)
                {
                    if (!trial.TryRemove(delta.Key, -delta.Count))
                    {
                        error = "missing_" + delta.Key;
                        return false;
                    }
                }
                else if (!trial.TryAdd(delta.Key, delta.Count))
                {
                    error = "inventory_full";
                    return false;
                }
            }
            updated = trial;
            return true;
        }

        /// <summary>P1 击杀归属确认后调用：只对本人已确认且位于本城区域的 bandit 推进巡路任务。</summary>
        private static void OnRpgKillCreditedLocked(RpgLease lease, string targetAssetId, float targetX, float targetY)
        {
            if (lease == null || lease.Quests == null || !RpgTownRules.IsBanditTargetAsset(targetAssetId))
                return;
            City city;
            string error;
            if (!TryResolveCityLocked(lease, out city, out error)) return;
            int ax, ay;
            // 巡路区域始终跟随真实城镇锚格，不随可配置营地坐标移动。
            if (!RpgTownWorld.TryGetCityTile(city, out ax, out ay)) return;
            float dx = targetX - (ax + 0.5f);
            float dy = targetY - (ay + 0.5f);
            bool inRegion = dx * dx + dy * dy <= QuestBanditRadiusTiles * QuestBanditRadiusTiles;
            if (!inRegion) return;
            if (lease.TownBusy)
            {
                // 只记录击杀发生时已经存在且符合条件的任务实例；候选提交后不覆盖、不转赠给后来接取的委托。
                RpgPendingKillCredit credit = null;
                for (int i = 0; i < lease.Quests.Count; i++)
                {
                    RpgQuestProgress q = lease.Quests[i];
                    if (q == null || q.InstanceId == null) continue;
                    if (q.Key == RpgTownRules.QuestBanditPatrol && q.State == RpgTownRules.StateActive &&
                        q.Required > 0 && q.Progress >= 0 && q.Progress < q.Required)
                    {
                        if (credit == null) credit = new RpgPendingKillCredit();
                        credit.QuestInstanceIds.Add(q.InstanceId);
                    }
                }
                if (credit != null) lease.PendingKillCredits.Add(credit);
                return;
            }
            for (int i = 0; i < lease.Quests.Count; i++)
            {
                if (RpgTownRules.RecordBanditKill(lease.Quests[i], targetAssetId, true, inRegion))
                {
                    lease.Dirty = true;
                    break;
                }
            }
        }

        private static bool ApplyPendingKillCreditsLocked(RpgLease lease)
        {
            if (lease == null || lease.PendingKillCredits.Count == 0) return false;
            bool changed = false;
            for (int c = 0; c < lease.PendingKillCredits.Count; c++)
            {
                RpgPendingKillCredit credit = lease.PendingKillCredits[c];
                if (credit == null) continue;
                for (int k = 0; k < credit.QuestInstanceIds.Count; k++)
                {
                    string instanceId = credit.QuestInstanceIds[k];
                    if (lease.Quests == null) continue;
                    for (int q = 0; q < lease.Quests.Count; q++)
                    {
                        RpgQuestProgress quest = lease.Quests[q];
                        if (quest != null && quest.InstanceId == instanceId &&
                            RpgTownRules.RecordBanditKill(quest, RpgTownRules.TargetBandit, true, true))
                        {
                            changed = true;
                            break;
                        }
                    }
                }
            }
            lease.PendingKillCredits.Clear();
            if (changed) lease.Dirty = true;
            return changed;
        }

        internal static void ResetTownRuntimeLocked()
        {
            NodeCooldowns.Clear();
            PendingNodeClaims.Clear();
            TownRoleBindings.Clear();
            foreach (RpgLease lease in Leases.Values)
            {
                lease.TownTokens.Clear();
                if (!lease.TownBusy)
                {
                    lease.TownBlocked = false;
                    lease.TownBlockedReason = null;
                }
            }
            // 关闭/换图时所有等待中的请求立即失败返回，避免连接线程挂到超时。
            for (int i = 0; i < TownRequests.Count; i++)
            {
                TownRequest req = TownRequests[i];
                if (req.Cancelled || req.Processed) continue;
                req.Result = TownFail("世界已切换，城镇会话已结束");
                req.Processed = true;
                req.Done.Set();
            }
            TownRequests.Clear();
            for (int i = 0; i < TownWaiting.Count; i++)
            {
                TownRequest req = TownWaiting[i];
                if (req.Cancelled || req.Processed) continue;
                req.Result = TownFail("世界已切换，城镇会话已结束");
                req.Processed = true;
                req.Done.Set();
            }
            TownWaiting.Clear();
            // 候选写盘的最终结果仍必须经 ProcessTownSaveOutcomes 处理，才能完成后续生命周期快照。
        }
    }
}
