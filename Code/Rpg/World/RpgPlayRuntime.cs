using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using UnityEngine;

namespace WbMcBridge.Rpg
{
    internal enum RpgLifeState
    {
        Alive = 1,
        Dead = 2
    }

    /// <summary>P1 玩家生命周期：自有化身、已校验位置、近战归属、本体确认的死亡与重生。</summary>
    internal static partial class RpgRuntime
    {
        private const long AttackCooldownMs = 650L;
        private const float UnarmedDamage = 12f;
        private const int MaxAttackIntents = 32;
        private static readonly List<RpgViewRequest> ViewRequests = new List<RpgViewRequest>();
        private static readonly List<RpgLease> ViewLeases = new List<RpgLease>();

        internal sealed class PlayRequest
        {
            internal bool Respawn;
            internal RpgLease Lease;
            internal int TileX;
            internal int TileY;
            internal readonly ManualResetEvent Done = new ManualResetEvent(false);
            internal bool Processed;
            internal bool Cancelled;
            internal bool Ok;
            internal bool Dead;
            internal string Error;
            internal long WorldEpoch;
            internal long SessionEpoch;
            internal long DeathSerial;
            internal long LifeId;
            internal long DeadlineMs;
        }

        private sealed class AttackCandidate
        {
            internal long WorldEpoch;
            internal long TargetId;
            internal Actor Target;
            internal ActorData Data;
            internal RpgLease Attacker;
            internal long AttackerLifeId;
            internal int HpAfter;
            internal string TargetAssetId;
            internal string TargetName;
            internal float TargetX;
            internal float TargetY;
        }

        private static readonly List<PlayRequest> PlayRequests = new List<PlayRequest>();
        private static readonly Dictionary<long, AttackCandidate> KillCandidates = new Dictionary<long, AttackCandidate>();
        private static readonly FieldInfo AttackedByField = typeof(Actor).GetField("attackedBy",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static bool _avatarSaveFilterReady;
        private static long _nextDeathSerial;

        internal static void InstallPlaySupport()
        {
            bool ok = false;
            try { ok = RpgAvatarSaveFilter.Install(); }
            catch (Exception e) { Main.Log("[rpg] avatar save filter install failed: " + e); }
            lock (Gate) _avatarSaveFilterReady = ok;
            if (!ok) Main.Log("[rpg] avatar protection unavailable; RPG logins will be rejected");
        }

        internal static void UninstallPlaySupport()
        {
            try { RpgAvatarSaveFilter.Uninstall(); }
            catch (Exception e) { Main.Log("[rpg] avatar save filter uninstall failed: " + e.Message); }
            lock (Gate)
            {
                _avatarSaveFilterReady = false;
                KillCandidates.Clear();
            }
        }

        internal static void InitializePlayLeaseLocked(RpgLease lease)
        {
            lease.Avatar = null;
            lease.Started = false;
            lease.LifeState = lease.Profile != null && lease.Profile.Dead ? RpgLifeState.Dead : RpgLifeState.Alive;
            lease.LifeId = 0L;
            lease.Hp = 0;
            lease.MaxHp = 0;
            lease.DeathSerial = 0L;
            lease.HasPose = false;
            lease.McX = lease.McY = lease.McZ = 0.0;
            lease.PoseSeq = lease.AppliedPoseSeq = 0L;
            lease.SpawnTileX = lease.SpawnTileY = -1;
            lease.LastAttackMs = 0L;
            lease.AttackTargets.Clear();
            lease.KillCount = 0L;
            lease.LastKilledActorId = 0L;
            lease.VisibilityView = null;
            InitializeInventoryLocked(lease);
            InitializeTownLocked(lease);
        }

        internal static bool RequestStartLease(RpgLease lease, int tileX, int tileY, int timeoutMs,
            out bool dead, out string error)
        {
            dead = false;
            error = null;
            PlayRequest request = new PlayRequest { Respawn = false, Lease = lease, TileX = tileX, TileY = tileY };
            lock (Gate)
            {
                if (!_active || lease == null)
                {
                    error = "RPG 已关闭";
                    return false;
                }
                PlayRequests.Add(request);
            }
            return WaitPlayRequest(request, timeoutMs, out dead, out error);
        }

        internal static bool QueueRespawn(RpgLease lease, int tileX, int tileY, int timeoutMs,
            out PlayRequest request, out string error)
        {
            request = null;
            error = null;
            lock (Gate)
            {
                if (!_active || lease == null)
                {
                    error = "RPG 已关闭";
                    return false;
                }
                request = NewRespawnRequestLocked(lease, tileX, tileY, timeoutMs);
                PlayRequests.Add(request);
                return true;
            }
        }

        private static PlayRequest NewRespawnRequestLocked(RpgLease lease, int tileX, int tileY, int timeoutMs)
        {
            long now = WbClock.Ms;
            long deadline;
            if (timeoutMs < 0) deadline = long.MaxValue;
            else if (timeoutMs > 0 && now > long.MaxValue - timeoutMs) deadline = long.MaxValue;
            else deadline = now + Math.Max(0, timeoutMs);
            return new PlayRequest
            {
                Respawn = true,
                Lease = lease,
                TileX = tileX,
                TileY = tileY,
                WorldEpoch = _epoch,
                SessionEpoch = lease != null ? lease.SessionEpoch : 0L,
                DeathSerial = lease != null ? lease.DeathSerial : 0L,
                LifeId = lease != null ? lease.LifeId : 0L,
                DeadlineMs = deadline
            };
        }

        internal static bool RequestRespawn(RpgLease lease, int tileX, int tileY, int timeoutMs, out string error)
        {
            error = null;
            PlayRequest request;
            string queueError;
            if (!QueueRespawn(lease, tileX, tileY, timeoutMs, out request, out queueError))
            {
                error = queueError;
                return false;
            }
            bool dead;
            return WaitPlayRequest(request, timeoutMs, out dead, out error);
        }

        internal static bool TryGetPlayRequestResult(PlayRequest request,
            out bool processed, out bool ok, out string error)
        {
            lock (Gate)
            {
                processed = request != null && request.Processed;
                ok = processed && request.Ok;
                error = processed ? request.Error : null;
                return processed;
            }
        }

        internal static void CancelPlayRequest(PlayRequest request)
        {
            if (request == null) return;
            lock (Gate)
            {
                if (request.Processed) return;
                request.Cancelled = true;
                CompletePlayRequestLocked(request, false, "连接已关闭");
                PlayRequests.Remove(request);
            }
        }

        internal static string RespawnFailureFeedback(string error)
        {
            if (string.IsNullOrWhiteSpace(error))
                return "重生未完成，请再次点击重生重试。";
            if (error.IndexOf("重新连接", StringComparison.Ordinal) >= 0)
                return "重生未完成：" + error;
            return "重生未完成：" + error + "；请再次点击重生重试。";
        }

        private static bool WaitPlayRequest(PlayRequest request, int timeoutMs, out bool dead, out string error)
        {
            bool signaled = request.Done.WaitOne(timeoutMs);
            lock (Gate)
            {
                if (request.Processed)
                {
                    dead = request.Dead;
                    error = request.Error;
                    return request.Ok;
                }
                request.Cancelled = true;
                PlayRequests.Remove(request);
                dead = false;
                error = signaled ? "请求未能处理" : "主线程未及时响应，请稍后重试";
                return false;
            }
        }

        internal static void SubmitPose(RpgLease lease, double x, double y, double z)
        {
            if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y) ||
                double.IsNaN(z) || double.IsInfinity(z))
                return;
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || !lease.Started || lease.LifeState != RpgLifeState.Alive) return;
                lease.McX = x;
                lease.McY = y;
                lease.McZ = z;
                lease.HasPose = true;
                lease.PoseSeq++;
            }
        }

        internal static void RequestAttack(RpgLease lease, long targetActorId)
        {
            if (targetActorId <= 0L) return;
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || !lease.Started || lease.LifeState != RpgLifeState.Alive) return;
                if (lease.AttackTargets.Count >= MaxAttackIntents)
                    lease.AttackTargets.RemoveAt(0);
                lease.AttackTargets.Add(targetActorId);
            }
        }

        internal static bool IsLeaseAlive(RpgLease lease)
        {
            lock (Gate)
            {
                RpgLease current;
                return lease != null && !lease.Closed && _active && _ready && _rpgOn &&
                    lease.WorldEpoch == _epoch && Leases.TryGetValue(lease.PlayerKey, out current) &&
                    ReferenceEquals(current, lease) && lease.Started && lease.LifeState == RpgLifeState.Alive;
            }
        }

        internal static bool IsLeaseDead(RpgLease lease)
        {
            lock (Gate)
            {
                RpgLease current;
                return lease != null && !lease.Closed && _active && _ready && _rpgOn &&
                    lease.WorldEpoch == _epoch && Leases.TryGetValue(lease.PlayerKey, out current) &&
                    ReferenceEquals(current, lease) && lease.Started && lease.LifeState == RpgLifeState.Dead;
            }
        }

        internal static long CurrentAvatarId(RpgLease lease)
        {
            lock (Gate)
            {
                RpgLease current;
                if (lease == null || lease.Closed || !Leases.TryGetValue(lease.PlayerKey, out current) ||
                    !ReferenceEquals(current, lease) || lease.Avatar == null)
                    return -1L;
                return lease.Avatar.ActorId;
            }
        }

        internal static bool TryGetLeaseView(RpgLease lease, out RpgLeaseView view)
        {
            view = new RpgLeaseView();
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || !lease.Started) return false;
                view.Valid = true;
                view.Dead = lease.LifeState == RpgLifeState.Dead;
                view.Hp = view.Dead ? 0 : lease.Hp;
                view.MaxHp = lease.MaxHp;
                view.Food = lease.Profile != null ? lease.Profile.Food : 20;
                view.Experience = lease.Profile != null ? lease.Profile.Experience : 0;
                view.Gold = lease.Profile != null ? lease.Profile.Gold : 0;
                view.OpenQuests = lease.Quests != null ? RpgTownRules.CountOpenQuests(lease.Quests) : 0;
                view.CityName = lease.StatusCityName ?? "";
                view.CompassModeLabel = lease.CompassModeLabel ?? "营地";
                view.CompassTargetLabel = lease.CompassTargetLabel ?? "未找到目标";
                view.CompassHasTarget = lease.CompassHasTarget;
                view.LifeId = lease.LifeId;
                view.DeathSerial = lease.DeathSerial;
                view.AvatarId = lease.Avatar != null ? lease.Avatar.ActorId : -1L;
                view.Visibility = view.Dead ? null : lease.VisibilityView;
                return true;
            }
        }

        private static bool IsCurrentLeaseLocked(RpgLease lease)
        {
            RpgLease current;
            return lease != null && !lease.Closed && _active && _ready && _rpgOn &&
                lease.WorldEpoch == _epoch && Leases.TryGetValue(lease.PlayerKey, out current) &&
                ReferenceEquals(current, lease);
        }

        private static void ProcessPlayRequestsLocked()
        {
            long now = WbClock.Ms;
            for (int i = 0; i < PlayRequests.Count; )
            {
                PlayRequest request = PlayRequests[i];
                if (request.Cancelled)
                {
                    PlayRequests.RemoveAt(i);
                    continue;
                }

                if (request.Respawn && request.DeadlineMs != long.MaxValue && now >= request.DeadlineMs)
                {
                    PlayRequests.RemoveAt(i);
                    CompletePlayRequestLocked(request, false, "重生请求已超时");
                    continue;
                }

                string error = null;
                bool ok = false;
                if (!IsCurrentLeaseLocked(request.Lease))
                {
                    error = request.Respawn ? "会话已失效，请重新连接" : "会话已失效";
                }
                else if (request.Respawn)
                {
                    RpgLease lease = request.Lease;
                    if (request.WorldEpoch != _epoch || lease.WorldEpoch != request.WorldEpoch ||
                        request.SessionEpoch != lease.SessionEpoch || request.DeathSerial != lease.DeathSerial ||
                        request.LifeId != lease.LifeId)
                    {
                        error = "重生请求已失效";
                    }
                    else if (lease.LifeState != RpgLifeState.Dead)
                    {
                        error = "当前不是死亡状态";
                    }
                    else if (lease.TownBusy)
                    {
                        // 候选写盘、光标归还/死亡收尾与后续保存排定都在主线程 Tick 内按序完成；
                        // 这里只保留请求，后续 Tick 在 TownBusy 解除后再校验并尝试一次。
                        i++;
                        continue;
                    }
                    else
                    {
                        ok = SpawnAvatarLocked(lease, request.TileX, request.TileY, false, out error);
                    }
                }
                else if (request.Lease.Started)
                {
                    error = "化身已经启动";
                }
                else
                {
                    ok = StartLeaseLocked(request.Lease, request.TileX, request.TileY, out error);
                }

                PlayRequests.RemoveAt(i);
                CompletePlayRequestLocked(request, ok, error);
            }
        }

        private static void CompletePlayRequestLocked(PlayRequest request, bool ok, string error)
        {
            request.Ok = ok;
            request.Error = error;
            request.Dead = request.Lease != null && request.Lease.LifeState == RpgLifeState.Dead;
            request.Processed = true;
            request.Done.Set();
        }

        private static bool StartLeaseLocked(RpgLease lease, int tileX, int tileY, out string error)
        {
            error = null;
            lease.SpawnTileX = tileX;
            lease.SpawnTileY = tileY;
            lease.Started = true;

            if (lease.Profile.Dead)
            {
                lease.LifeState = RpgLifeState.Dead;
                lease.DeathSerial = NextDeathSerialLocked();
                lease.Hp = 0;
                lease.Avatar = null;
                lease.LifeId = 0L;
                return true;
            }

            if (!SpawnAvatarLocked(lease, tileX, tileY, true, out error))
            {
                lease.Started = false;
                return false;
            }
            return true;
        }

        private static bool SpawnAvatarLocked(RpgLease lease, int tileX, int tileY, bool restoreSavedHealth,
            out string error)
        {
            error = null;
            if (!_ready || !_rpgOn || _loading)
            {
                error = "世界尚未就绪";
                return false;
            }
            string spawnError;
            RpgAvatar avatar = RpgAvatar.Spawn(lease.Username, tileX, tileY, out spawnError);
            if (avatar == null)
            {
                error = spawnError ?? "创建 RPG 化身失败";
                return false;
            }
            // 把会话号绑定给 WorldBox 化身，LiveView 客户端回传皮肤后即可按人显示。
            WbMcBridge.LiveView.BindPlayerActor((int)(lease.ConnId & 0x7FFFFFFF), avatar.Actor);

            if (restoreSavedHealth && lease.Profile.HealthRatio > 0.0 && lease.Profile.HealthRatio < 1.0 &&
                avatar.MaxHp > 0)
            {
                int target = Math.Max(1, (int)Math.Ceiling(avatar.MaxHp * lease.Profile.HealthRatio));
                int delta = target - avatar.Hp;
                if (delta != 0) avatar.Actor.changeHealth(delta);
            }

            lease.Avatar = avatar;
            lease.LifeId = avatar.LifeId;
            lease.LifeState = RpgLifeState.Alive;
            lease.Hp = avatar.Hp;
            lease.MaxHp = avatar.MaxHp;
            lease.Profile.Dead = false;
            lease.Profile.HealthRatio = avatar.HealthRatio;
            lease.SpawnTileX = tileX;
            lease.SpawnTileY = tileY;
            lease.McX = tileX * McServer.BlocksPerTile + McServer.BlocksPerTile / 2;
            lease.McY = 0.0;
            lease.McZ = (MapBox.height - 1 - tileY) * McServer.BlocksPerTile + McServer.BlocksPerTile / 2;
            lease.HasPose = true;
            lease.PoseSeq = lease.AppliedPoseSeq = 1L;
            lease.LastAttackMs = 0L;
            lease.AttackTargets.Clear();
            lease.VisibilityView = null;
            lease.Dirty = true;
            Main.Log("[rpg] avatar spawned player=" + lease.PlayerKey + " actor=" + avatar.ActorId
                + " life=" + avatar.LifeId + " tile=" + tileX + "," + tileY + " hp=" + avatar.Hp + "/" + avatar.MaxHp);
            return true;
        }

        private static void TickPlayLocked()
        {
            if (!_active) return;
            FlushAttackRejectsLocked();
            foreach (RpgLease lease in Leases.Values)
            {
                if (!lease.Started) continue;
                if (lease.LifeState == RpgLifeState.Dead)
                {
                    lease.Hp = 0;
                    continue;
                }
                RpgAvatar avatar = lease.Avatar;
                if (avatar == null) continue;
                if (!avatar.IsAlive)
                {
                    MarkAvatarDeadLocked(lease);
                    continue;
                }

                if (lease.HasPose)
                {
                    int mapH = MapBox.height;
                    // 补海没有对应的 WorldTile，和创造、基岩一样只把化身投到最近的本体边缘。
                    int tileX = Math.Max(0, Math.Min(MapBox.width - 1, (int)Math.Floor(lease.McX / McServer.BlocksPerTile)));
                    int tileY = Math.Max(0, Math.Min(mapH - 1, mapH - 1 - (int)Math.Floor(lease.McZ / McServer.BlocksPerTile)));
                    if ((tileX != avatar.TileX || tileY != avatar.TileY) &&
                        tileX >= 0 && tileY >= 0 && tileX < MapBox.width && tileY < mapH)
                    {
                        lease.AppliedPoseSeq = lease.PoseSeq;
                        avatar.PlaceAt(tileX, tileY);
                    }
                }

                SyncCombatPoseLocked(lease);
                TickInventoryUseLocked(lease);
                ApplyPendingAttacksLocked(lease);

                if (!avatar.IsAlive)
                {
                    MarkAvatarDeadLocked(lease);
                    continue;
                }
                lease.Hp = avatar.Hp;
                lease.MaxHp = avatar.MaxHp;
                lease.Profile.Dead = false;
                float ratio = avatar.HealthRatio;
                if (Math.Abs(lease.Profile.HealthRatio - ratio) > 1e-6)
                {
                    lease.Profile.HealthRatio = ratio;
                    lease.Dirty = true;
                }
            }
            UpdateKillCandidatesLocked();
            RebuildVisibilityLocked();
        }

        private static void ApplyPendingAttacksLocked(RpgLease lease)
        {
            if (lease.AttackTargets.Count == 0 || lease.Avatar == null) return;
            long now = WbClock.Ms;
            if (lease.LastAttackMs > 0L && now - lease.LastAttackMs < AttackCooldownMs)
            {
                lease.AttackTargets.Clear();
                PublishCombatFeedbackLocked(lease, DescribeAttackReject("cooldown"));
                return;
            }
            MapBox world = MapBox.instance;
            if (world == null || world.units == null)
            {
                lease.AttackTargets.Clear();
                return;
            }

            while (lease.AttackTargets.Count > 0)
            {
                long targetId = lease.AttackTargets[0];
                lease.AttackTargets.RemoveAt(0);
                Actor target = world.units.get(targetId);
                if (target == null || !target.isAlive())
                {
                    PublishCombatFeedbackLocked(lease, DescribeAttackReject("target_gone"));
                    continue;
                }

                ActorData targetData = WbAccess.Data(target);
                if (targetData == null || targetData.health <= 0)
                {
                    PublishCombatFeedbackLocked(lease, DescribeAttackReject("target_gone"));
                    continue;
                }

                // PvP 与自身保护都在本体引用层判定，不按名字/阵营猜测。
                if (ReferenceEquals(target, lease.Avatar.Actor) || RpgAvatar.TryGetAlive(target, out _))
                {
                    PublishCombatFeedbackLocked(lease, DescribeAttackReject("protected_player"));
                    continue;
                }
                if (!IsTargetInLeaseVisibilityLocked(lease, targetId))
                {
                    PublishCombatFeedbackLocked(lease, DescribeAttackReject("target_not_in_player_view"));
                    continue;
                }

                // 玩家在 1 个 WorldBox 格内也能移动。以最后接受的 MC 位置复核，避免高倍率下
                // 用格心代替手持武器的位置，导致明明就在眼前却打不中。
                Vector2 theirs;
                if (!lease.HasPose || !UnitPosition(target, out theirs)) continue;
                double dx = lease.McX - theirs.x * McServer.BlocksPerTile;
                double dz = lease.McZ - (MapBox.height - theirs.y) * McServer.BlocksPerTile;
                if (dx * dx + dz * dz > McServer.RpgMeleeReachBlocks * McServer.RpgMeleeReachBlocks)
                {
                    PublishCombatFeedbackLocked(lease, DescribeAttackReject("out_of_reach"));
                    continue;
                }

                float hpBefore;
                bool confirmedKilled;
                float damage = HeldWeaponDamageLocked(lease);
                if (!lease.Avatar.ApplyHit(lease.Avatar, target, damage, out hpBefore, out confirmedKilled))
                {
                    PublishCombatFeedbackLocked(lease, DescribeAttackReject("hit_rejected"));
                    continue;
                }

                lease.LastAttackMs = now;
                string targetName = ActorDisplayName(target, targetData);
                int hpAfter = Math.Max(0, target.getHealth());
                int dealt = Math.Max(0, (int)Math.Round(hpBefore) - hpAfter);
                PublishCombatFeedbackLocked(lease,
                    "命中 " + targetName + " -" + dealt + " HP（" + hpAfter + "/" + target.getMaxHealth() + "）");

                Vector2 killedAt;
                UnitPosition(target, out killedAt);
                KillCandidates[targetId] = new AttackCandidate
                {
                    WorldEpoch = _epoch,
                    TargetId = targetId,
                    Target = target,
                    Data = targetData,
                    Attacker = lease,
                    AttackerLifeId = lease.LifeId,
                    HpAfter = target.getHealth(),
                    TargetAssetId = target.asset != null ? target.asset.id : null,
                    TargetName = targetName,
                    TargetX = killedAt.x,
                    TargetY = killedAt.y
                };
                Main.Log("[rpg] player hit player=" + lease.PlayerKey + " target=" + targetId
                    + " damage=" + damage + " hp=" + hpBefore + "->" + target.getHealth());
                break;
            }
        }

        private static bool IsTargetInLeaseVisibilityLocked(RpgLease lease, long targetId)
        {
            if (lease == null || targetId <= 0L) return false;
            RpgPlayerView view = lease.VisibilityView;
            if (view == null || !view.IsValid || view.WorldEpoch != _epoch) return false;
            IReadOnlyList<WbActor> actors = view.Actors;
            if (actors == null) return false;
            for (int i = 0; i < actors.Count; i++)
            {
                WbActor actor = actors[i];
                if (actor != null && actor.id == targetId && actor.alive && actor.hp > 0)
                    return true;
            }
            return false;
        }

        private static string ActorDisplayName(Actor actor, ActorData data)
        {
            string name = data != null ? data.name : null;
            if (string.IsNullOrEmpty(name) && actor != null && actor.asset != null)
                name = actor.asset.id;
            if (string.IsNullOrEmpty(name)) name = "单位";
            return name.Length > 36 ? name.Substring(0, 36) : name;
        }

        private static void UpdateKillCandidatesLocked()
        {
            if (KillCandidates.Count == 0) return;
            List<long> done = null;
            foreach (KeyValuePair<long, AttackCandidate> pair in KillCandidates)
            {
                AttackCandidate c = pair.Value;
                bool remove = false;
                if (c.WorldEpoch != _epoch || c.Attacker == null || !c.Attacker.Started ||
                    c.Attacker.LifeState != RpgLifeState.Alive || c.Attacker.Avatar == null ||
                    c.Attacker.LifeId != c.AttackerLifeId)
                {
                    remove = true;
                }
                else
                {
                    Actor target = c.Target;
                    ActorData data = target != null ? WbAccess.Data(target) : null;
                    if (target == null || data == null || !ReferenceEquals(data, c.Data) || data.id != c.TargetId)
                    {
                        remove = true;
                    }
                    else if (!target.isAlive())
                    {
                        BaseSimObject last = AttackedByField != null
                            ? AttackedByField.GetValue(target) as BaseSimObject : null;
                        if (ReferenceEquals(last, c.Attacker.Avatar.Actor))
                        {
                            c.Attacker.KillCount++;
                            c.Attacker.LastKilledActorId = c.TargetId;
                            OnRpgKillCreditedLocked(c.Attacker, c.TargetAssetId, c.TargetX, c.TargetY);
                            PublishCombatFeedbackLocked(c.Attacker,
                                "击杀 " + (string.IsNullOrEmpty(c.TargetName) ? "目标" : c.TargetName));
                            Main.Log("[rpg] confirmed kill by player=" + c.Attacker.PlayerKey
                                + " target=" + c.TargetId + " life=" + c.Attacker.LifeId);
                        }
                        remove = true;
                    }
                    else if (target.getHealth() > c.HpAfter)
                    {
                        remove = true;       // 恢复/被治疗后，旧击杀候选作废
                    }
                }
                if (remove)
                {
                    if (done == null) done = new List<long>();
                    done.Add(pair.Key);
                }
            }
            if (done != null)
            {
                for (int i = 0; i < done.Count; i++) KillCandidates.Remove(done[i]);
            }
        }

        /// <summary>
        /// 主线程每次 Tick 为每个存活 RPG 玩家独立选可见单位（96 方块/64 个）。
        /// 不写全局 WbSnapshot.Focus；连接线程只拿不可变的 RpgPlayerView。
        /// </summary>
        private static void RebuildVisibilityLocked()
        {
            ViewRequests.Clear();
            ViewLeases.Clear();
            foreach (RpgLease lease in Leases.Values)
            {
                lease.VisibilityView = null;
                if (!lease.Started || lease.LifeState != RpgLifeState.Alive || lease.Avatar == null)
                    continue;
                float vx, vy;
                RpgVisibility.FromBlockPosition(lease.McX, lease.McZ, MapBox.height, out vx, out vy);
                ViewRequests.Add(new RpgViewRequest
                {
                    PlayerKey = lease.PlayerKey,
                    X = vx,
                    Y = vy,
                    RadiusBlocks = RpgVisibility.DefaultRadiusBlocks,
                    MaxUnits = RpgVisibility.DefaultMaxUnits,
                    MapW = MapBox.width,
                    MapH = MapBox.height,
                    WorldEpoch = _epoch
                });
                ViewLeases.Add(lease);
            }
            if (ViewRequests.Count == 0 || MapBox.instance == null) return;
            try
            {
                List<RpgPlayerView> views = RpgVisibility.Build(MapBox.instance, ViewRequests);
                for (int i = 0; i < ViewLeases.Count && i < views.Count; i++)
                {
                    RpgPlayerView view = views[i];
                    if (view != null && view.IsValid && view.WorldEpoch == _epoch)
                        ViewLeases[i].VisibilityView = view;
                }
            }
            catch (Exception e)
            {
                Main.Log("[rpg] per-player visibility build failed: " + e.Message);
            }
        }

        private static bool UnitPosition(Actor actor, out Vector2 pos)
        {
            pos = default(Vector2);
            if (actor == null) return false;
            Vector2 p = actor.current_position;
            int w = MapBox.width;
            int h = MapBox.height;
            if (p.x >= -1f && p.y >= -1f && p.x <= w + 1f && p.y <= h + 1f)
            {
                pos = p;
                return true;
            }
            WorldTile tile = actor.current_tile;
            if (tile == null) return false;
            pos = new Vector2(tile.x + 0.5f, tile.y + 0.5f);
            return true;
        }

        private static void MarkAvatarDeadLocked(RpgLease lease)
        {
            if (lease.LifeState == RpgLifeState.Dead) return;
            lease.LifeState = RpgLifeState.Dead;
            lease.DeathSerial = NextDeathSerialLocked();
            lease.Avatar = null;
            lease.Hp = 0;
            lease.HasPose = false;
            lease.VisibilityView = null;
            lease.AttackTargets.Clear();
            ClearCombatStateLocked(lease);
            if (!lease.TownBusy) ReturnCursorOnLifecycleLocked(lease);
            lease.Profile.Dead = true;
            lease.Profile.HealthRatio = 0;
            lease.Dirty = true;
            Main.Log("[rpg] avatar confirmed dead player=" + lease.PlayerKey + " life=" + lease.LifeId);
            if (!lease.TownBusy) FlushLeaseLocked(lease, "death");
        }

        private static long NextDeathSerialLocked()
        {
            if (_nextDeathSerial == long.MaxValue) _nextDeathSerial = 0L;
            return ++_nextDeathSerial;
        }

        private static void OnLeaseReleaseLocked(RpgLease lease)
        {
            if (lease == null) return;
            ClearCombatStateLocked(lease);
            if (!lease.TownBusy) ReturnCursorOnLifecycleLocked(lease);
            if (lease.Started && lease.LifeState == RpgLifeState.Alive && lease.Avatar != null &&
                Config.game_loaded && !SmoothLoader.isLoading() && MapBox.instance != null && MapBox.width > 0)
            {
                if (!lease.Avatar.IsAlive)
                {
                    lease.LifeState = RpgLifeState.Dead;
                    lease.Profile.Dead = true;
                    lease.Profile.HealthRatio = 0;
                }
                else
                {
                    lease.Profile.HealthRatio = lease.Avatar.HealthRatio;
                }
            }
            if (lease.Avatar != null)
            {
                lease.Avatar.DespawnCleanup();
                lease.Avatar = null;
            }
            if (lease.Started)
            {
                if (lease.LifeState == RpgLifeState.Dead)
                {
                    lease.Profile.Dead = true;
                    lease.Profile.HealthRatio = 0;
                }
                else
                {
                    lease.Profile.Dead = false;
                }
                lease.Dirty = true;
            }
            lease.HasPose = false;
            lease.AttackTargets.Clear();
            lease.VisibilityView = null;
            lease.TownTokens.Clear();
        }

        private static void OnWorldEndLocked(string reason)
        {
            if (Leases.Count > 0)
            {
                foreach (RpgLease lease in Leases.Values) OnLeaseReleaseLocked(lease);
            }
            KillCandidates.Clear();
            ClearAllCombatStateLocked();
            RpgVisibility.ResetForWorldChange();
            ResetTownRuntimeLocked();
        }

        private static void FailPlayRequestsLocked(string message)
        {
            for (int i = 0; i < PlayRequests.Count; i++)
            {
                PlayRequest req = PlayRequests[i];
                req.Ok = false;
                req.Error = message;
                req.Processed = true;
                req.Done.Set();
            }
            PlayRequests.Clear();
        }
    }
}
