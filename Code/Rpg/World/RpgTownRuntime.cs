using System;
using System.Collections.Generic;
using System.Reflection;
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
        CraftRecipe = 5,
        OpenQuestMenu = 6,
        OpenShopMenu = 7
    }

    internal sealed partial class RpgLease
    {
        // 只保留这次生命、这份委托的上一采样点。档案只保存完成的整格数。
        internal RpgWalkMeter Walk;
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
        internal Actor ExpectedActor;
        internal ActorData ExpectedActorData;
        internal long ExpectedCityId;
        internal long ExpectedWorldEpoch;
        internal long ExpectedSessionEpoch;
        internal long ExpectedLeaseLifeId;
        internal long ExpiresAtMs;
        internal long MenuRevision;
    }

    /// <summary>
    /// P3 城镇交互：真实城市/居民角色、任务接受/进度/交付、商店与工作台、
    /// 资源点采集与一次性聊天按钮令牌。所有 WorldBox 对象只在主线程读取。
    /// </summary>
    internal static partial class RpgRuntime
    {
        private const long MenuTokenLifetimeMs = 30000L;
        private const float NpcInteractRangeBlocks = 6f;
        private const float NpcTokenRangeBlocks = 8f;
        private const float NodeInteractRangeBlocks = 6f;
        private const float QuestBanditRadiusTiles = 96f;
        private const long TownRefreshIntervalMs = 500L;
        // City.kingdom 是本体 internal 字段，和 RpgTownWorld 的 Building.asset 一样只读反射缓存。
        private static readonly FieldInfo CityKingdomField =
            typeof(City).GetField("kingdom", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private sealed class TownRequest
        {
            internal int Kind;                 // 0 NPC, 1 block, 2 command, 3 砍采/挖矿, 4 开关门
            internal RpgLease Lease;
            internal long ActorId;
            internal int BlockX;
            internal int BlockY;
            internal int BlockZ;
            internal int WorldAction;
            internal int BlockId;
            internal int BarterIndex;
            internal string CommandText;
            internal readonly ManualResetEvent Done = new ManualResetEvent(false);
            internal bool Processed;
            internal bool Cancelled;
            internal List<RpgTownMessage> Result;
            internal List<RpgTownMessage> SuccessMessages;
            internal RpgProfile CandidateProfile;
            internal RpgInventory CandidateInventory;
            internal bool DeferredBySave;
            internal RpgCityTrade CityTrade;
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
                RpgTownRules.QuestDefinition questTemplate;
                if (RpgTownRules.TryGetQuestTemplate(q.Key, out questTemplate) &&
                    questTemplate.Kind == RpgTownRules.QuestKind.Gather &&
                    !string.Equals(q.TurnInItemKey, questTemplate.TurnInItemKey, StringComparison.Ordinal))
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

        internal static List<RpgTownMessage> RequestWorldAction(RpgLease lease, int action, int bx, int by, int bz,
            int blockId, int timeoutMs)
        {
            TownRequest request = new TownRequest
            {
                Kind = 3, Lease = lease, WorldAction = action,
                BlockX = bx, BlockY = by, BlockZ = bz, BlockId = blockId
            };
            return WaitTownRequest(request, timeoutMs);
        }

        internal static List<RpgTownMessage> RequestBarter(RpgLease lease, int offerIndex, long actorId, int timeoutMs)
        {
            return WaitTownRequest(new TownRequest
            {
                Kind = 4, Lease = lease, BarterIndex = offerIndex, ActorId = actorId
            }, timeoutMs);
        }

        internal static void RequestNpcPause(RpgLease lease, long actorId)
        {
            if (lease == null || actorId <= 0L) return;
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease)) return;
                TownRequests.Add(new TownRequest { Kind = 5, Lease = lease, ActorId = actorId });
            }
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
                else if (mode == CompassModeGiver || mode == CompassModeMerchant)
                {
                    // 委托人与商人不再是两个互斥角色：两种模式都指向离玩家最近的合格居民。
                    Actor resident = FindNearestInteractableResidentLocked(lease);
                    if (TryActorBlockPos(resident, out bx, out by, out bz))
                    {
                        hasTarget = true;
                        label = "居民";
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
            LeaseCityOrFallbackLocked(lease, out city, out error);
            UpdateCompassTargetLocked(lease, city);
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
            messages.Add(Note("委托人与商人不再互斥：两种居民模式都指向最近的合格城镇成年居民。"));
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
                // 采样跟随已接受的移动，保留转弯和折返，城镇查询仍按原有的低频节拍。
                if (!lease.TownBusy && !lease.TownBlocked && lease.HasPose)
                    TickTownWalkLocked(lease, now);
                if (now < lease.TownNextCheckMs) continue;
                lease.TownNextCheckMs = now + TownRefreshIntervalMs;
                if (!lease.TownBusy && RefreshQuestProgressLocked(lease)) lease.Dirty = true;
                if (!lease.TownBusy)
                {
                    City compassCity;
                    string compassError;
                    LeaseCityOrFallbackLocked(lease, out compassCity, out compassError);
                    lease.StatusCityName = compassCity != null && compassCity.data != null
                        ? compassCity.data.name : null;
                    UpdateCompassTargetLocked(lease, compassCity);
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
                if (request.Kind == 5)
                {
                    if (IsCurrentLeaseLocked(lease) && lease.Started && lease.LifeState == RpgLifeState.Alive &&
                        MapBox.instance != null && MapBox.instance.units != null)
                    {
                        Actor keep = MapBox.instance.units.get(request.ActorId);
                        if (keep != null && keep.isAlive()) keep.makeWait(30f);
                    }
                    continue;
                }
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
                    else if (request.Kind == 3)
                        response = HandleWorldHarvestLocked(lease, request, out deferred);
                    else if (request.Kind == 4)
                        response = HandleBarterLocked(lease, request, out deferred);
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
                RpgCityTrade trade = outcome.Request?.CityTrade;
                bool stockChanged = false;
                if (lease != null)
                {
                    // 先确认档案写入，再在同一个主线程回合核对并交换商品。多人抢最后一件时
                    // 只有一个人会成功，落空者保留原背包并通过既有串行队列覆盖候选档案。
                    if (actualOk && trade != null && !trade.TrySettle(out error))
                    {
                        actualOk = false;
                        stockChanged = true;
                        lease.Dirty = true;
                        lease.Profile.Revision = Math.Max(lease.Profile.Revision, outcome.CandidateProfile.Revision);
                    }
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
                    lease.TownBlocked = !actualOk && !stockChanged;
                    lease.TownBlockedReason = lease.TownBlocked ? error : null;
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
                    request.Result = request.SuccessMessages ?? Single(Good("已保存"));
                }
                else if (stockChanged)
                {
                    request.Result = TownFail(error ?? "城仓库存已变化，交易已取消。");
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

        private static bool IsOriginalCityLocked(City city)
        {
            if (city == null || city.data == null || city.data.id <= 0 || _options == null) return false;
            if (_options.CityId > 0) return city.data.id == _options.CityId;
            return _autoCityId > 0 && city.data.id == _autoCityId;
        }

        private static bool TryGetCityAnchor(City city, out int tx, out int ty)
        {
            tx = -1;
            ty = -1;
            // 配置营地只属于原始出生城；玩家走到别的城时，营地锚点必须跟着那座真实城市走。
            if (IsOriginalCityLocked(city) && _options.CampX >= 0 && _options.CampY >= 0 &&
                RpgTownWorld.TryValidateCampTile(_options.CampX, _options.CampY, out _))
            {
                tx = _options.CampX;
                ty = _options.CampY;
                return true;
            }
            // 配置营地不存在/不匹配当前城镇时退回该城的真实锚格。
            return RpgTownWorld.TryGetCityTile(city, out tx, out ty);
        }

        private static bool TryGetWorkbenchAnchor(City city, out int tx, out int ty)
        {
            if (IsOriginalCityLocked(city) && _options != null &&
                _options.WorkbenchX >= 0 && _options.WorkbenchY >= 0)
            {
                Building building;
                string assetId, error;
                // 配置工作台锚点同样只属于原始城镇；其他城镇使用自身锚格。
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

        /// <summary>玩家脚下的真实城镇；不在任何城镇内或临时不可读时回退到原始配置/自动选城。</summary>
        private static bool LeaseCityOrFallbackLocked(RpgLease lease, out City city, out string error)
        {
            city = null;
            error = null;
            if (lease != null && lease.Started)
            {
                int tileX = (int)Math.Floor(lease.McX / McServer.BlocksPerTile);
                int row = (int)Math.Floor(lease.McZ / McServer.BlocksPerTile);
                int tileY = MapBox.height - 1 - row;
                if (MapBox.instance != null && MapBox.width > 0 && MapBox.height > 0 &&
                    tileX >= 0 && tileX < MapBox.width && tileY >= 0 && tileY < MapBox.height)
                {
                    WorldTile tile = MapBox.instance.GetTile(tileX, tileY);
                    City atPlayer = tile != null && tile.zone != null ? tile.zone.city : null;
                    City verified;
                    if (atPlayer != null && atPlayer.data != null &&
                        RpgTownWorld.TryGetCity(atPlayer.data.id, out verified, out _) &&
                        ReferenceEquals(atPlayer, verified))
                    {
                        city = verified;
                        return true;
                    }
                }
            }
            return TryResolveCityLocked(lease, out city, out error);
        }

        private static bool IsInteractableResidentLocked(Actor actor, City expectedCity)
        {
            if (actor == null || RpgAvatar.TryGetAlive(actor, out _)) return false;
            City city = expectedCity ?? actor.city;
            if (city == null || !RpgTownWorld.IsAliveCitizen(actor, city)) return false;
            // 不做“玩家化身的自动王国 vs 居民王国”的敌我比较（化身会被 WorldBox 自动分配阵营）。
            // 只要求居民仍与自己城镇的王国一致，避免敌对占城单位或已变节单位继续接单。
            try
            {
                Kingdom cityKingdom = CityKingdomField != null ? CityKingdomField.GetValue(city) as Kingdom : null;
                return actor.kingdom != null && cityKingdom != null &&
                    ReferenceEquals(actor.kingdom, cityKingdom);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>离玩家最近的、任一座真实城镇里的非敌对成年文明居民；不按角色/城市/四族筛选。</summary>
        private static Actor FindNearestInteractableResidentLocked(RpgLease lease)
        {
            MapBox world = MapBox.instance;
            if (lease == null || world == null || world.units == null ||
                world.units.units_only_alive == null) return null;
            Actor best = null;
            double bestDistance = double.MaxValue;
            long bestId = long.MaxValue;
            List<Actor> live = world.units.units_only_alive;
            for (int i = 0; i < live.Count; i++)
            {
                Actor candidate = live[i];
                if (candidate == null || !candidate.isAlive() || candidate.current_tile == null) continue;
                UnityEngine.Vector2 p = candidate.current_position;
                double bx = p.x * McServer.BlocksPerTile;
                double bz = (MapBox.height - p.y) * McServer.BlocksPerTile;
                double dx = bx - lease.McX;
                double dz = bz - lease.McZ;
                double distance = dx * dx + dz * dz;
                long id = ActorIdOf(candidate);
                if (best != null && (distance > bestDistance ||
                    (distance == bestDistance && id >= bestId))) continue;
                if (!IsInteractableResidentLocked(candidate, null)) continue;
                best = candidate;
                bestDistance = distance;
                bestId = id;
            }
            return best;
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
            double bx = tileX * McServer.BlocksPerTile + McServer.BlocksPerTile * 0.5;
            double bz = (MapBox.height - 1 - tileY) * McServer.BlocksPerTile + McServer.BlocksPerTile * 0.5;
            double dx = bx - lease.McX;
            double dz = bz - lease.McZ;
            return dx * dx + dz * dz <= maxBlocks * maxBlocks;
        }

        private static bool BlockNearTile(int blockX, int blockZ, int tileX, int tileY, float maxBlocks)
        {
            double bx = tileX * McServer.BlocksPerTile + McServer.BlocksPerTile * 0.5;
            double bz = (MapBox.height - 1 - tileY) * McServer.BlocksPerTile + McServer.BlocksPerTile * 0.5;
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

        private static void TickTownWalkLocked(RpgLease lease, long now)
        {
            for (int i = 0; i < lease.Quests.Count; i++)
            {
                RpgQuestProgress q = lease.Quests[i];
                if (q == null || q.Key != RpgTownRules.QuestTownWalk || q.State != RpgTownRules.StateActive)
                    continue;
                int blocks = lease.Walk.Sample(q.InstanceId, lease.LifeId, now, lease.McX, lease.McZ);
                if (blocks == 0 || lease.McX < 0 || lease.McZ < 0 ||
                    lease.McX >= MapBox.width * McServer.BlocksPerTile ||
                    lease.McZ >= MapBox.height * McServer.BlocksPerTile) return;
                // 途中可离开城界，仍须回发布城市交付。没有建筑的村庄也能完成。
                if (!RpgTownRules.RecordTownWalk(q, blocks)) return;
                lease.Dirty = true;
                if (q.State == RpgTownRules.StateReadyToReport)
                {
                    lease.TownNotice = Action("巡街完成！回「" + QuestTownName(q) +
                        "」找任意成年居民或到营地交付。", "/wbrpg journal", "green", "查看任务日志");
                }
                return;
            }
        }

        private static string QuestTownName(RpgQuestProgress q)
        {
            long id;
            City city;
            if (long.TryParse(q.CityId, out id) && RpgTownWorld.TryGetCity(id, out city, out _) &&
                !string.IsNullOrWhiteSpace(city.data.name)) return city.data.name;
            return "城镇 #" + q.CityId;
        }

        private static bool RefreshQuestProgressLocked(RpgLease lease)
        {
            if (lease == null || lease.Quests == null) return false;
            bool dirty = false;
            // 每条委托只跟自己的 q.CityId。玩家跨城、当前城临时读不到都不会影响别的城里的委托；
            // 只有该城明确 city_not_found / city_dead 时才确认失效。
            for (int i = 0; i < lease.Quests.Count; i++)
            {
                RpgQuestProgress q = lease.Quests[i];
                if (q == null || !RpgTownRules.IsOpenState(q.State)) continue;
                long cityId;
                if (!long.TryParse(q.CityId, out cityId) || cityId <= 0)
                {
                    if (RpgTownRules.ExpireQuest(q, "city_lost", out _)) dirty = true;
                    continue;
                }
                City city;
                string cityError;
                if (!RpgTownWorld.TryGetCity(cityId, out city, out cityError))
                {
                    bool confirmedLost = string.Equals(cityError, "city_not_found", StringComparison.Ordinal) ||
                        string.Equals(cityError, "city_dead", StringComparison.Ordinal);
                    if (confirmedLost && RpgTownRules.ExpireQuest(q, "city_lost", out _)) dirty = true;
                    continue;
                }
                RpgTownRules.QuestDefinition questTemplate;
                if (RpgTownRules.TryGetQuestTemplate(q.Key, out questTemplate) &&
                    questTemplate.Kind == RpgTownRules.QuestKind.Gather)
                {
                    int count = lease.Inventory != null
                        ? lease.Inventory.Count(q.TurnInItemKey ?? questTemplate.TurnInItemKey) : 0;
                    if (RpgTownRules.RefreshSupplyProgress(q, count)) dirty = true;
                }
                else if (q.Key == RpgTownRules.QuestTowerErrand && q.State == RpgTownRules.StateActive)
                {
                    int towerX, towerY;
                    string towerError;
                    bool hasTower = RpgTownWorld.TryFindWatchTower(city, out towerX, out towerY, out towerError);
                    bool towerConfirmedMissing = string.Equals(towerError, "watch_tower_not_found",
                        StringComparison.Ordinal);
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
            if (templateId == RpgTownRules.QuestTownWalk)
            {
                // 巡街没有外部前置目标；进度由接取后的步行采样推进。
                return true;
            }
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
            RpgTownRules.QuestDefinition template;
            if (RpgTownRules.TryGetQuestTemplate(templateId, out template) &&
                template.Kind == RpgTownRules.QuestKind.Gather)
            {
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
            string questInstanceId, string role, City city, Actor actor)
        {
            string nonce = Guid.NewGuid().ToString("N").Substring(0, 16);
            lease.TownTokens[nonce] = new RpgTownToken
            {
                Nonce = nonce,
                Kind = kind,
                Key = key,
                QuestInstanceId = questInstanceId,
                Role = role,
                ExpectedActorId = ActorIdOf(actor),
                ExpectedActor = actor,
                ExpectedActorData = actor != null ? WbAccess.Data(actor) : null,
                ExpectedCityId = city != null && city.data != null ? city.data.id : 0L,
                ExpectedWorldEpoch = lease.WorldEpoch,
                ExpectedSessionEpoch = lease.SessionEpoch,
                ExpectedLeaseLifeId = lease.LifeId,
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

        private static bool QuestBelongsToCity(RpgQuestProgress q, City city)
        {
            if (q == null || city == null || city.data == null) return false;
            return string.Equals(q.CityId, city.data.id.ToString(), StringComparison.Ordinal);
        }

        private static int QuestTurnInCountLocked(RpgLease lease, RpgQuestProgress q)
        {
            if (lease == null || lease.Inventory == null || q == null) return 0;
            RpgTownRules.QuestDefinition template;
            if (!RpgTownRules.TryGetQuestTemplate(q.Key, out template) ||
                template.Kind != RpgTownRules.QuestKind.Gather) return 0;
            return lease.Inventory.Count(q.TurnInItemKey ?? template.TurnInItemKey);
        }

        private static List<RpgTownMessage> OpenGiverMenuLocked(RpgLease lease, City city, Actor giver)
        {
            List<RpgTownMessage> messages = new List<RpgTownMessage>();
            if (city == null || city.data == null) return TownFail("城镇不可用。");
            RefreshQuestProgressLocked(lease);
            string role = giver != null ? "giver" : "board";
            string cityName = city.data.name;
            messages.Add(Title("【" + cityName + "】" + (giver != null ? "委托与交付" : "告示板与任务")));
            bool atLimit = RpgTownRules.CountOpenQuests(lease.Quests) >= RpgTownRules.MaxOpenQuests;
            if (atLimit)
                messages.Add(new RpgTownMessage("同时最多三条未领取委托；请先交付或放弃。", null, "yellow"));
            int shown = 0;
            for (int i = 0; i < RpgTownRules.QuestTemplates.Count; i++)
            {
                RpgTownRules.QuestDefinition template = RpgTownRules.QuestTemplates[i];
                RpgQuestProgress existing = null;
                for (int j = 0; j < lease.Quests.Count; j++)
                {
                    RpgQuestProgress q = lease.Quests[j];
                    if (q != null && RpgTownRules.IsOpenState(q.State) &&
                        string.Equals(q.Key, template.TemplateId, StringComparison.Ordinal))
                    {
                        existing = q;
                        break;
                    }
                }
                if (existing != null)
                {
                    if (!QuestBelongsToCity(existing, city))
                    {
                        messages.Add(Note(QuestStatusText(existing) + " · 交付城市：" + QuestTownName(existing)));
                        shown++;
                        continue;
                    }
                    if (RpgTownRules.IsDeliverable(existing, QuestTurnInCountLocked(lease, existing)))
                    {
                        string cmd = AddTokenLocked(lease, RpgTownTokenKind.DeliverQuest, template.TemplateId,
                            existing.InstanceId, role, city, giver);
                        messages.Add(Action("【交付】" + template.DisplayName + "（" +
                            existing.Progress + "/" + existing.Required + "）", cmd, "green", "点击交付并领取奖励"));
                    }
                    else
                    {
                        messages.Add(Note(QuestStatusText(existing)));
                    }
                    shown++;
                    continue;
                }
                // 已领取/失败/放弃/失效的终态记录不占模板位；菜单重新显示该模板的新接取入口。
                if (atLimit) continue;
                string readyError;
                if (!CheckQuestTargetReadyLocked(lease, city, template.TemplateId, out readyError)) continue;
                string acceptCmd = AddTokenLocked(lease, RpgTownTokenKind.AcceptQuest, template.TemplateId, null,
                    role, city, giver);
                string objective = template.TemplateId == RpgTownRules.QuestTownWalk
                    ? " · 走满 " + template.RequiredCount + " 格再回来"
                    : (template.Kind == RpgTownRules.QuestKind.Gather
                        ? " · 收集 " + template.TurnInItemKey + " ×" + template.RequiredCount
                        : "");
                messages.Add(Action("【接取】" + template.DisplayName + objective + "（" +
                    template.RewardMoney + " 金 / " + template.RewardXp + " XP）", acceptCmd, "aqua", "点击接取，回本城找任意居民交付"));
                shown++;
            }
            if (shown == 0 && !atLimit) messages.Add(Note("当前没有可接委托。"));
            messages.Add(Action("任务日志 / 待领物：/wbrpg journal", "/wbrpg journal", "yellow", "点击打开任务日志"));
            if (lease.PendingRewards != null && lease.PendingRewards.Count > 0)
                messages.Add(Action("领取待领物 ×" + lease.PendingRewards.Count, "/wbrpg claim", "green", "点击领取待领物"));
            return messages;
        }

        private static List<RpgTownMessage> OpenDialogueRootLocked(RpgLease lease, City city, Actor citizen)
        {
            List<RpgTownMessage> messages = new List<RpgTownMessage>();
            if (city == null || city.data == null || citizen == null) return TownFail("对方现在无法交谈。");
            RefreshQuestProgressLocked(lease);
            string cityName = city.data.name;
            messages.Add(Title("【" + cityName + "】居民交谈"));
            string questCmd = AddTokenLocked(lease, RpgTownTokenKind.OpenQuestMenu, "", null, "talk", city, citizen);
            messages.Add(Action("【委托】接取与查看", questCmd, "aqua", "查看可接委托、当前进度与交付"));
            messages.Add(Action("【买卖】打开原版交易框（以物易物）", "/wbrpg trade", "yellow",
                "小麦换面包；木头和石头/矿石换木、石、铁质工具"));
            messages.Add(Action("【委托】重新打开委托菜单", "/wbrpg quests", "aqua", "接取、查看和交付委托"));

            bool hasOpenHere = false;
            int deliverable = 0;
            for (int i = 0; i < lease.Quests.Count; i++)
            {
                RpgQuestProgress q = lease.Quests[i];
                if (q == null || !RpgTownRules.IsOpenState(q.State) || !QuestBelongsToCity(q, city)) continue;
                hasOpenHere = true;
                if (!RpgTownRules.IsDeliverable(q, QuestTurnInCountLocked(lease, q))) continue;
                string cmd = AddTokenLocked(lease, RpgTownTokenKind.DeliverQuest, q.Key,
                    q.InstanceId, "giver", city, citizen);
                messages.Add(Action("【交付】" + QuestName(q.Key) + "（" + q.Progress + "/" + q.Required + "）",
                    cmd, "green", "点击交付并领取奖励"));
                deliverable++;
            }
            if (hasOpenHere && deliverable == 0)
            {
                string progressCmd = AddTokenLocked(lease, RpgTownTokenKind.OpenQuestMenu, "", null,
                    "talk", city, citizen);
                messages.Add(Action("【交付】查看本城委托进度", progressCmd, "aqua", "查看尚未满足的交付条件"));
            }
            messages.Add(Action("任务日志：/wbrpg journal", "/wbrpg journal", "yellow", "点击打开任务日志"));
            return messages;
        }

        private static List<RpgTownMessage> OpenMerchantMenuLocked(RpgLease lease, City city, Actor merchant)
        {
            List<RpgTownMessage> messages = new List<RpgTownMessage>();
            messages.Add(Title("【" + city.data.name + " · 买卖】持有 " + lease.Profile.Gold + " 金"));
            for (int i = 0; i < RpgTownRules.ShopOffers.Count; i++)
            {
                RpgTownRules.ShopOffer offer = RpgTownRules.ShopOffers[i];
                if (!RpgTownRules.TryGetItem(offer.ItemKey, out var item)) continue;
                if (!offer.MerchantSells && lease.Inventory.Count(offer.ItemKey) == 0) continue;
                if (!RpgCityTrade.Quote(city, offer, out _, out string hint)) continue;
                RpgTownTokenKind kind = offer.MerchantSells ? RpgTownTokenKind.BuyOffer : RpgTownTokenKind.SellOffer;
                string cmd = AddTokenLocked(lease, kind, offer.Key, null, "merchant", city, merchant);
                string label = (offer.MerchantSells ? "【购买】" : "【出售】") + item.DisplayName +
                    " ×1  " + (offer.MerchantSells ? "-" : "+") + offer.UnitPrice + " 金 · " + hint;
                messages.Add(Action(label, cmd, offer.MerchantSells ? "green" : "yellow",
                    offer.MerchantSells ? "点击购买" : "点击出售"));
            }
            string quests = AddTokenLocked(lease, RpgTownTokenKind.OpenQuestMenu, "", null, "talk", city, merchant);
            messages.Add(Action("【委托】接取、交付或赚取金币", quests, "aqua"));
            return messages;
        }

        private static List<RpgTownMessage> OpenCampMenuLocked(RpgLease lease, City city)
        {
            List<RpgTownMessage> messages = new List<RpgTownMessage>();
            messages.Add(Title("【营地工作台】指南针模式：" + CompassModeDisplay(lease.CompassMode)));
            for (int i = 0; i < RpgTownRules.Recipes.Count; i++)
            {
                RpgTownRules.Recipe recipe = RpgTownRules.Recipes[i];
                string cmd = AddTokenLocked(lease, RpgTownTokenKind.CraftRecipe, recipe.Key, null,
                    "camp", city, null);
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
            MapBox world = MapBox.instance;
            Actor target = world != null && world.units != null ? world.units.get(actorId) : null;
            if (target == null || !target.isAlive()) return TownFail("对方已经不在了。");
            if (RpgAvatar.TryGetAlive(target, out _)) return TownFail("不能与玩家化身交谈。");
            if (!PlayerNearActorLocked(lease, target, NpcInteractRangeBlocks))
                return TownFail("离得太远，靠近对方再交互。");
            City targetCity = target.city;
            City city;
            string error;
            if (targetCity == null || targetCity.data == null ||
                !RpgTownWorld.TryGetCity(targetCity.data.id, out city, out error) ||
                !ReferenceEquals(targetCity, city) || !IsInteractableResidentLocked(target, city))
                return TownFail("对方不是可交谈的成年城镇文明居民。");
            // 玩家交谈/交易期间让该居民原地等待 30 秒，避免窗口还开着人已经走掉。
            target.makeWait(30f);
            ClearTokensLocked(lease);
            return OpenDialogueRootLocked(lease, city, target);
        }

        private static List<RpgTownMessage> HandleTownBlockInteractLocked(RpgLease lease, int bx, int by, int bz,
            TownRequest request)
        {
            if (IsHeldConsumableLocked(lease)) return new List<RpgTownMessage>();
            if (!PlayerNearBlockLocked(lease, bx, bz, NpcInteractRangeBlocks)) return TownFail("离得太远。");
            City city;
            string error;
            if (!LeaseCityOrFallbackLocked(lease, out city, out error))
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
                // 告示板常驻：即使城里有居民，也能从营地查看/接取/交付本城委托。
                menu.AddRange(OpenGiverMenuLocked(lease, city, null));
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
            list.Add(Note("右键附近任意成年城镇文明居民打开【委托】【买卖】；右键城镇营地或工作台打开制作与常驻告示板。"));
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
                    string town = RpgTownRules.IsOpenState(quest.State) ? "【" + QuestTownName(quest) + "】" : "";
                    list.Add(new RpgTownMessage(town + QuestStatusText(quest), null, color));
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

        private static bool TryValidateTokenSessionLocked(RpgLease lease, RpgTownToken token)
        {
            return IsCurrentLeaseLocked(lease) && lease.Started &&
                lease.LifeState == RpgLifeState.Alive && lease.Inventory != null &&
                token.ExpectedLeaseLifeId == lease.LifeId &&
                token.ExpectedSessionEpoch == lease.SessionEpoch &&
                token.ExpectedWorldEpoch == lease.WorldEpoch &&
                token.MenuRevision == lease.TownMenuRevision &&
                token.ExpiresAtMs >= WbClock.Ms;
        }

        private static bool TryResolveTokenCityLocked(RpgLease lease, RpgTownToken token, out City city)
        {
            city = null;
            if (token.ExpectedCityId <= 0) return false;
            string error;
            if (!RpgTownWorld.TryGetCity(token.ExpectedCityId, out city, out error) || city == null) return false;
            return IsCurrentLeaseLocked(lease) && token.ExpectedWorldEpoch == lease.WorldEpoch &&
                token.ExpectedSessionEpoch == lease.SessionEpoch && token.ExpectedLeaseLifeId == lease.LifeId;
        }

        private static bool TryVerifyCitizenTokenLocked(RpgLease lease, RpgTownToken token, City city,
            out Actor actor)
        {
            actor = null;
            if (token.ExpectedActor == null || token.ExpectedActorData == null || token.ExpectedActorId <= 0)
                return false;
            MapBox world = MapBox.instance;
            Actor live = world != null && world.units != null ? world.units.get(token.ExpectedActorId) : null;
            // 同时复核对象引用、ActorData 引用和 id：单位死亡后即使 id 被回收，也不能沿用旧令牌。
            if (live == null || !ReferenceEquals(live, token.ExpectedActor) ||
                !ReferenceEquals(WbAccess.Data(live), token.ExpectedActorData) ||
                ActorIdOf(live) != token.ExpectedActorId) return false;
            if (!ReferenceEquals(live.city, city) || !IsInteractableResidentLocked(live, city)) return false;
            if (!PlayerNearActorLocked(lease, live, NpcTokenRangeBlocks)) return false;
            actor = live;
            return true;
        }

        private static bool IsBoardTokenNearbyLocked(RpgLease lease, RpgTownToken token, City city,
            string tooFarMessage, out string error)
        {
            error = null;
            if (token.ExpectedActorId != 0 || token.ExpectedActor != null) return false;
            if (!PlayerNearTownAnchorLocked(lease, city, NpcInteractRangeBlocks))
            {
                error = tooFarMessage;
                return false;
            }
            return true;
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
            if (!TryValidateTokenSessionLocked(lease, token))
                return TownFail("角色会话已经变化，请重新打开菜单。");
            if (token.Role != "talk" && token.Role != "giver" && token.Role != "merchant" &&
                token.Role != "camp" && token.Role != "board")
                return TownFail("按钮来源无效。");
            City city;
            if (!TryResolveTokenCityLocked(lease, token, out city))
                return TownFail("城镇已经变化，请重新打开菜单。");

            if (token.Role == "giver" || token.Role == "talk" || token.Role == "merchant")
            {
                Actor actor;
                if (!TryVerifyCitizenTokenLocked(lease, token, city, out actor))
                    return TownFail("交谈的居民已经离开、失效或太远，请重新打开菜单。");
                if (token.Role == "talk")
                {
                    if (token.Kind == RpgTownTokenKind.OpenQuestMenu)
                    {
                        ClearTokensLocked(lease);
                        return OpenGiverMenuLocked(lease, city, actor);
                    }
                    if (token.Kind == RpgTownTokenKind.OpenShopMenu)
                    {
                        ClearTokensLocked(lease);
                        return OpenMerchantMenuLocked(lease, city, actor);
                    }
                    return TownFail("按钮无效。");
                }
                if (token.Role == "giver")
                {
                    if (token.Kind == RpgTownTokenKind.AcceptQuest)
                        return AcceptQuestLocked(lease, city, actor, token.Key, request, out deferred);
                    if (token.Kind == RpgTownTokenKind.DeliverQuest)
                        return DeliverQuestLocked(lease, city, actor, token.QuestInstanceId, request, out deferred);
                    return TownFail("按钮无效。");
                }
                if (token.Kind == RpgTownTokenKind.BuyOffer || token.Kind == RpgTownTokenKind.SellOffer)
                    return ApplyShopTokenLocked(lease, city, token, request, out deferred);
                return TownFail("按钮无效。");
            }
            if (token.Role == "board")
            {
                string anchorError;
                if (!IsBoardTokenNearbyLocked(lease, token, city, "离告示板太远了。", out anchorError))
                    return TownFail(anchorError ?? "告示板令牌无效。");
                if (token.Kind == RpgTownTokenKind.AcceptQuest)
                    return AcceptQuestLocked(lease, city, null, token.Key, request, out deferred);
                if (token.Kind == RpgTownTokenKind.DeliverQuest)
                    return DeliverQuestLocked(lease, city, null, token.QuestInstanceId, request, out deferred);
                return TownFail("按钮无效。");
            }
            if (token.Role == "camp")
            {
                string anchorError;
                if (!IsBoardTokenNearbyLocked(lease, token, city, "离营地工作台太远了。", out anchorError))
                    return TownFail(anchorError ?? "营地令牌无效。");
                if (token.Kind == RpgTownTokenKind.CraftRecipe)
                    return ApplyCraftTokenLocked(lease, token, request, out deferred);
                return TownFail("按钮无效。");
            }
            return TownFail("按钮无效。");
        }

        private static List<RpgTownMessage> AcceptQuestLocked(RpgLease lease, City city, Actor giver,
            string templateId, TownRequest request, out bool deferred)
        {
            deferred = false;
            string error;
            if (city == null || city.data == null) return TownFail("城镇不可用。");
            if (giver != null && !IsInteractableResidentLocked(giver, city))
                return TownFail("这名居民已经不适合发布委托。");
            bool targetReady = CheckQuestTargetReadyLocked(lease, city, templateId, out error);
            if (!targetReady)
                return TownFail("暂不可接： " + error);

            RpgProfile candidate;
            try { candidate = RpgProfileStore.Clone(lease.Profile); }
            catch (Exception e) { return TownFail("无法建立存档候选副本：" + e.Message); }
            if (candidate == null || candidate.Quests == null || lease.Inventory == null)
                return TownFail("无法建立存档候选副本。");
            candidate.SelectedHotbar = lease.SelectedHotbar;
            RpgQuestProgress accepted;
            string cityKey = city.data.id.ToString();
            // 交谈令牌已经验过居民身份和距离，告示板仍须在营地旁。
            bool qualifiedSource = giver != null || PlayerNearTownAnchorLocked(lease, city, NpcInteractRangeBlocks);
            if (!RpgTownRules.TryAccept(candidate.Quests, templateId, cityKey, qualifiedSource,
                city.isAlive(), targetReady, null, out accepted, out error) || accepted == null)
                return TownFail(error == "too_many_open_quests" ? "委托已满，请先交付一项。" :
                    error == "template_already_taken" ? "已有这项委托，打开任务日志查看进度。" : "接取失败，请重新交谈。");
            // 一个模板只保留最新实例。只替换候选副本里的终态，旧按钮仍绑定旧实例。
            candidate.Quests.RemoveAll(q => q.Key == templateId && RpgTownRules.IsTerminalState(q.State));
            candidate.Quests.Add(accepted);
            RpgTownRules.QuestDefinition acceptedTemplate;
            RpgTownRules.TryGetQuestTemplate(accepted.Key, out acceptedTemplate);
            string goal;
            if (acceptedTemplate.Kind == RpgTownRules.QuestKind.Gather)
            {
                RpgTownRules.ItemDefinition item;
                RpgTownRules.TryGetItem(acceptedTemplate.TurnInItemKey, out item);
                string itemName = item != null ? item.DisplayName : acceptedTemplate.TurnInItemKey;
                goal = "左键砍树、采小麦或挖石头/矿石，收集 " + itemName + " ×" + accepted.Required +
                    " 会自动进背包；凑齐后回「" + city.data.name + "」右键任意居民交付。";
            }
            else if (acceptedTemplate.Kind == RpgTownRules.QuestKind.TownWalk)
                goal = "累计走满 " + accepted.Required + " 格，再回「" + city.data.name + "」右键任意居民交付。";
            else if (acceptedTemplate.Kind == RpgTownRules.QuestKind.TowerErrand)
                goal = "前往本城哨塔（可按 /wbrpg compass tower 切换指南针），到达后回城交付。";
            else
                goal = "在「" + city.data.name + "」附近击杀盗匪，再回城找任意居民交付。";
            List<RpgTownMessage> success = Single(Good("已接取「" + QuestName(accepted.Key) + "」。" + goal));
            if (!TryDeferTownSaveLocked(lease, request, candidate, lease.Inventory, success, out error))
                return TownFail("保存准备失败：" + error);
            deferred = true;
            return null;
        }

        private static List<RpgTownMessage> DeliverQuestLocked(RpgLease lease, City city, Actor giver,
            string instanceId, TownRequest request, out bool deferred)
        {
            deferred = false;
            if (city == null || city.data == null) return TownFail("城镇不可用。");
            if (giver != null && !IsInteractableResidentLocked(giver, city))
                return TownFail("这名居民已经不适合接收交付。");
            RpgQuestProgress quest = null;
            int questIndex = -1;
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
            int turnInCount = QuestTurnInCountLocked(lease, quest);
            if (!RpgTownRules.IsDeliverable(quest, turnInCount))
                return TownFail("还不能交付：所需物品或任务进度尚未满足。");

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
            if (!RpgTownRules.TryClaim(candidate, turnInCount, out plan, out error) || plan == null)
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

        private static List<RpgTownMessage> ApplyShopTokenLocked(RpgLease lease, City city, RpgTownToken token,
            TownRequest request, out bool deferred)
        {
            deferred = false;
            if (city == null || city.data == null) return TownFail("城镇不可用。");
            if (lease.Inventory == null) return TownFail("背包不可用。");
            if (!RpgTownRules.TryGetShopOffer(token.Key, out var offer) ||
                offer.MerchantSells != (token.Kind == RpgTownTokenKind.BuyOffer))
                return TownFail("报价已变，请重新交谈。");
            Dictionary<string, int> counts = ItemCountsLocked(lease);
            RpgTownRules.ItemPlan plan;
            string error;
            if (!RpgTownRules.TryPlanShopOffer(token.Key, 1, lease.Profile.Gold, counts, out plan, out error) ||
                plan == null)
                return TownFail(error == "not_enough_gold" ? "金币不足。可接取巡街委托，完成一次得 5 金。" :
                    error == "not_enough_items" ? "背包里没有这件商品。" : "报价已变，请重新交谈。");
            if (!RpgCityTrade.Quote(city, offer, out request.CityTrade, out string hint)) return TownFail(hint);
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
                    for (int i = 0; i < candidate.Quests.Count; i++)
                    {
                        RpgQuestProgress q = candidate.Quests[i];
                        RpgTownRules.QuestDefinition template;
                        if (q != null && RpgTownRules.TryGetQuestTemplate(q.Key, out template) &&
                            template.Kind == RpgTownRules.QuestKind.Gather)
                        {
                            RpgTownRules.RefreshSupplyProgress(q,
                                trial.Count(q.TurnInItemKey ?? template.TurnInItemKey));
                        }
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

        private static bool InQuestCityBanditRegionLocked(RpgQuestProgress q, float targetX, float targetY)
        {
            if (q == null) return false;
            long cityId;
            if (!long.TryParse(q.CityId, out cityId) || cityId <= 0) return false;
            City city;
            string error;
            if (!RpgTownWorld.TryGetCity(cityId, out city, out error) || city == null) return false;
            int ax, ay;
            // 巡路区域始终跟随该委托自己城市的真实锚格，不随玩家当前所在城或配置营地移动。
            if (!RpgTownWorld.TryGetCityTile(city, out ax, out ay)) return false;
            float dx = targetX - (ax + 0.5f);
            float dy = targetY - (ay + 0.5f);
            return dx * dx + dy * dy <= QuestBanditRadiusTiles * QuestBanditRadiusTiles;
        }

        /// <summary>P1 击杀归属确认后调用：按每条巡路委托自己的 q.CityId 判断区域。</summary>
        private static void OnRpgKillCreditedLocked(RpgLease lease, string targetAssetId, float targetX, float targetY)
        {
            if (lease == null || lease.Quests == null || !RpgTownRules.IsBanditTargetAsset(targetAssetId))
                return;
            RpgPendingKillCredit credit = null;
            for (int i = 0; i < lease.Quests.Count; i++)
            {
                RpgQuestProgress q = lease.Quests[i];
                if (q == null || q.Key != RpgTownRules.QuestBanditPatrol ||
                    q.State != RpgTownRules.StateActive || q.InstanceId == null ||
                    q.Required <= 0 || q.Progress < 0 || q.Progress >= q.Required) continue;
                if (!InQuestCityBanditRegionLocked(q, targetX, targetY)) continue;
                if (lease.TownBusy)
                {
                    // 只记录击杀发生时已经存在且符合区域的任务实例；写盘提交后不覆盖、不转赠给后来接取的委托。
                    if (credit == null) credit = new RpgPendingKillCredit();
                    credit.QuestInstanceIds.Add(q.InstanceId);
                }
                else if (RpgTownRules.RecordBanditKill(q, targetAssetId, true, true))
                {
                    lease.Dirty = true;
                }
            }
            if (credit != null) lease.PendingKillCredits.Add(credit);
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
