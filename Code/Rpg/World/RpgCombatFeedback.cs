using System;
using System.Collections.Generic;
using UnityEngine;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// RPG 近战主线程辅助：保存本体化身位置快照与待发送的短反馈。
    /// 反馈消息只由主线程生成并写入邮箱；连接线程只取走已生成的纯字符串再发包。
    /// </summary>
    internal static partial class RpgRuntime
    {
        private const int MaxCombatRejectIntents = 32;
        private const long CombatFeedbackRepeatSuppressMs = 800L;

        private struct CombatPose
        {
            internal bool Valid;
            internal long WorldEpoch;
            internal long SessionEpoch;
            internal long LifeId;
            internal double BlockX;
            internal double BlockZ;
        }

        private sealed class CombatRejectIntent
        {
            internal RpgLease Lease;
            internal string Code;
            internal long WorldEpoch;
            internal long SessionEpoch;
            internal long LifeId;
        }

        private sealed class CombatMailbox
        {
            internal string Pending;
            internal string Last;
            internal long LastAtMs;
        }

        private static readonly Dictionary<RpgLease, CombatPose> CombatPoses =
            new Dictionary<RpgLease, CombatPose>();
        private static readonly List<CombatRejectIntent> CombatRejectIntents =
            new List<CombatRejectIntent>();
        private static readonly object CombatFeedbackGate = new object();
        private static readonly Dictionary<RpgLease, CombatMailbox> CombatMailboxes =
            new Dictionary<RpgLease, CombatMailbox>();

        /// <summary>主线程 Tick 在落位后刷新本体化身的世界坐标，供连接线程校验攻击距离。</summary>
        private static void SyncCombatPoseLocked(RpgLease lease)
        {
            if (lease == null || lease.Avatar == null || lease.LifeState != RpgLifeState.Alive)
            {
                if (lease != null) CombatPoses.Remove(lease);
                return;
            }
            Vector2 pos;
            if (!UnitPosition(lease.Avatar.Actor, out pos))
            {
                CombatPoses.Remove(lease);
                return;
            }
            int mapH = MapBox.height;
            CombatPoses[lease] = new CombatPose
            {
                Valid = true,
                WorldEpoch = _epoch,
                SessionEpoch = lease.SessionEpoch,
                LifeId = lease.LifeId,
                BlockX = pos.x * McServer.BlocksPerTile,
                BlockZ = (mapH - pos.y) * McServer.BlocksPerTile
            };
        }

        private static void ClearCombatStateLocked(RpgLease lease)
        {
            if (lease == null) return;
            CombatPoses.Remove(lease);
            lock (CombatFeedbackGate)
            {
                CombatMailboxes.Remove(lease);
            }
        }

        private static void ClearAllCombatStateLocked()
        {
            CombatPoses.Clear();
            CombatRejectIntents.Clear();
            lock (CombatFeedbackGate)
            {
                CombatMailboxes.Clear();
            }
        }

        /// <summary>连接线程查询：只读主线程写入的纯数据位置，不触碰 Unity 对象。</summary>
        internal static bool TryGetRpgMeleeOrigin(RpgLease lease, long frameEpoch,
            out double blockX, out double blockZ, out long lifeId)
        {
            blockX = 0.0;
            blockZ = 0.0;
            lifeId = 0L;
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || !lease.Started ||
                    lease.LifeState != RpgLifeState.Alive || lease.Avatar == null)
                    return false;
                CombatPose pose;
                if (!CombatPoses.TryGetValue(lease, out pose) || !pose.Valid ||
                    pose.WorldEpoch != _epoch || pose.WorldEpoch != frameEpoch ||
                    pose.SessionEpoch != lease.SessionEpoch || pose.LifeId != lease.LifeId)
                    return false;
                blockX = pose.BlockX;
                blockZ = pose.BlockZ;
                lifeId = pose.LifeId;
                return true;
            }
        }

        /// <summary>连接线程登记一次前置几何/视野拒绝，主线程 Tick 再生成并保存反馈。</summary>
        internal static void RequestAttackRejected(RpgLease lease, string code)
        {
            if (lease == null || string.IsNullOrEmpty(code)) return;
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || !lease.Started ||
                    lease.LifeState != RpgLifeState.Alive || lease.Avatar == null)
                    return;
                if (CombatRejectIntents.Count >= MaxCombatRejectIntents)
                    CombatRejectIntents.RemoveAt(0);
                CombatRejectIntents.Add(new CombatRejectIntent
                {
                    Lease = lease,
                    Code = code,
                    WorldEpoch = _epoch,
                    SessionEpoch = lease.SessionEpoch,
                    LifeId = lease.LifeId
                });
            }
        }

        private static void FlushAttackRejectsLocked()
        {
            if (CombatRejectIntents.Count == 0) return;
            for (int i = 0; i < CombatRejectIntents.Count; i++)
            {
                CombatRejectIntent intent = CombatRejectIntents[i];
                if (intent == null || intent.Lease == null) continue;
                RpgLease lease = intent.Lease;
                if (intent.WorldEpoch != _epoch || intent.SessionEpoch != lease.SessionEpoch ||
                    intent.LifeId != lease.LifeId || !IsCurrentLeaseLocked(lease) ||
                    !lease.Started || lease.LifeState != RpgLifeState.Alive || lease.Avatar == null)
                    continue;
                PublishCombatFeedbackLocked(lease, DescribeAttackReject(intent.Code));
            }
            CombatRejectIntents.Clear();
        }

        private static string DescribeAttackReject(string code)
        {
            switch (code)
            {
                case "cooldown": return "攻击冷却中";
                case "out_of_reach": return "距离太远，靠近目标再攻击";
                case "blocked": return "视线被阻挡";
                case "target_not_in_player_view": return "目标不在你的同步视野内";
                case "target_gone": return "目标已不在";
                case "protected_player": return "不能攻击玩家化身或自己";
                case "hit_rejected": return "目标未受到伤害";
                case "world_frame_not_current": return "世界状态尚未同步，请稍候再试";
                case "avatar_pose_unavailable":
                case "avatar_pose_stale": return "化身位置尚未同步，请稍候再试";
                default: return "攻击未生效";
            }
        }

        /// <summary>主线程写入最近一条反馈；相同拒绝短时间重复只保留一条，避免动作栏刷屏。</summary>
        private static void PublishCombatFeedbackLocked(RpgLease lease, string message)
        {
            if (lease == null || string.IsNullOrEmpty(message)) return;
            long now = WbClock.Ms;
            lock (CombatFeedbackGate)
            {
                CombatMailbox mailbox;
                if (!CombatMailboxes.TryGetValue(lease, out mailbox))
                {
                    mailbox = new CombatMailbox();
                    CombatMailboxes[lease] = mailbox;
                }
                if (string.Equals(mailbox.Last, message, StringComparison.Ordinal) &&
                    now - mailbox.LastAtMs < CombatFeedbackRepeatSuppressMs)
                    return;
                mailbox.Pending = message;
                mailbox.Last = message;
                mailbox.LastAtMs = now;
            }
        }

        /// <summary>连接线程：取走主线程已写入的最近一条反馈。</summary>
        internal static bool TryTakeRpgCombatFeedback(RpgLease lease, out string message)
        {
            message = null;
            if (lease == null) return false;
            lock (CombatFeedbackGate)
            {
                CombatMailbox mailbox;
                if (!CombatMailboxes.TryGetValue(lease, out mailbox) ||
                    string.IsNullOrEmpty(mailbox.Pending))
                    return false;
                message = mailbox.Pending;
                mailbox.Pending = null;
                return true;
            }
        }
    }
}
