using System;
using System.Collections.Generic;
using WbMcBridge.Be.RakNet;

namespace WbMcBridge.Be
{
    /// <summary>
    /// 基岩版单位同步：把 <see cref="WbFrame.actors"/> 里的 WorldBox 单位映射成 Bedrock 实体。
    ///
    /// 所有状态只在 RakNet 监听线程上读写（OnMessage 与 Tick 都跑在那条线程）。
    /// 协议布局来自 minecraft-data 1.21.111 protocol.json（844）：
    /// AddActor(0x0D) / MoveActorAbsolute(0x12) / RemoveActor(0x0E) / ActorEvent(0x1B)。
    /// </summary>
    internal static class BeEntities
    {
        private const int MaxEntities = 64;
        private const float SyncRadiusBlocks = 96f;
        private const long UpdateIntervalMs = 50L;
        private const long DeathAnimationMs = 1500L;
        /// <summary>小于这个位移（方块）的抖动不改变朝向，和 Java 侧一致。</summary>
        private const float TurnThreshold = 0.03f;
        /// <summary>每 50 ms 最多转多少度，避免单位转向时头部瞬间甩过去。</summary>
        private const float MaxTurnPerTick = 30f;

        private sealed class Entity
        {
            public long UnitId;
            public long RuntimeId;
            public float X;
            public float Y;
            public float Z;
            public float Yaw;
            public int Hp;
            /// <summary>大于 0 表示已经发过死亡动画，到点后移除。</summary>
            public long RemoveAt;
        }

        private sealed class SessionState
        {
            public readonly Dictionary<long, Entity> ByUnit = new Dictionary<long, Entity>();
            public readonly Dictionary<long, long> UnitByRuntime = new Dictionary<long, long>();
            public readonly HashSet<long> Seen = new HashSet<long>();
            public long LastEventGen;
            public long NextMs;
        }

        private static readonly Dictionary<RakNetSession, SessionState> _states =
            new Dictionary<RakNetSession, SessionState>();

        private static long _nextRuntimeId = 1000000L;

        internal static void Remove(RakNetSession s)
        {
            _states.Remove(s);
        }

        internal static bool TryGetUnit(RakNetSession s, long runtimeId, out long unitId)
        {
            unitId = 0L;
            SessionState st;
            return _states.TryGetValue(s, out st) && st.UnitByRuntime.TryGetValue(runtimeId, out unitId);
        }

        /// <summary>每个玩家包驱动一次；内部按 50 ms 节流。</summary>
        internal static void Tick(RakNetSession s, long now)
        {
            if (!s.StartGameSent || !s.PlayerInitialized || s.Terrain == null)
            {
                return;
            }
            SessionState st;
            if (!_states.TryGetValue(s, out st))
            {
                st = new SessionState();
                _states[s] = st;
            }
            if (now < st.NextMs)
            {
                return;
            }
            st.NextMs = now + UpdateIntervalMs;

            WbFrame frame = WbMcBridge.Main.LatestFrame;
            if (frame == null)
            {
                return;
            }

            HandleEvents(s, st, frame, now);

            BeWorld.Terrain terrain = s.Terrain;
            int mapH = terrain.Depth;
            float px = s.PlayerX;
            float pz = s.PlayerZ;
            float radius2 = SyncRadiusBlocks * SyncRadiusBlocks;

            st.Seen.Clear();
            // 玩家自己在 WorldBox 里的化身不发给本人（和 Java 侧 AvatarIdOf 的规则一致）
            long selfUnitId = WbMcBridge.McPlayerActor.AvatarIdOf(s.PlayerActorId);
            int count = 0;
            if (frame.actors != null)
            {
                for (int i = 0; i < frame.actors.Count && count < MaxEntities; i++)
                {
                    WbActor a = frame.actors[i];
                    if (a == null || a.id == selfUnitId)
                    {
                        continue;
                    }
                    float bx = a.x * BeWorld.Scale;
                    float bz = (mapH - a.y) * BeWorld.Scale;
                    float dx = bx - px;
                    float dz = bz - pz;
                    if (dx * dx + dz * dz > radius2)
                    {
                        continue;
                    }
                    count++;
                    st.Seen.Add(a.id);

                    float by = terrain.SurfaceAt((int)Math.Floor(bx), (int)Math.Floor(bz)) + 1f;
                    Entity e;
                    if (!st.ByUnit.TryGetValue(a.id, out e))
                    {
                        long rid = _nextRuntimeId++;
                        e = new Entity
                        {
                            UnitId = a.id,
                            RuntimeId = rid,
                            X = bx,
                            Y = by,
                            Z = bz,
                            Yaw = 0f,
                            Hp = a.hp,
                        };
                        st.ByUnit[a.id] = e;
                        st.UnitByRuntime[rid] = a.id;
                        BeOutbound.Send(s, BePackets.AddActorPacket(rid, rid, IdentifierOf(a.race), bx, by, bz, 0f, 0f, 0f));
                        continue;
                    }
                    if (e.RemoveAt > 0)
                    {
                        continue;
                    }
                    e.Hp = a.hp;
                    float mx = bx - e.X;
                    float mz = bz - e.Z;
                    float moved2 = mx * mx + mz * mz;
                    float yaw = e.Yaw;
                    if (moved2 >= TurnThreshold * TurnThreshold)
                    {
                        float want = WrapDegrees((float)(Math.Atan2(mz, mx) * 180.0 / Math.PI) - 90f);
                        float turn = WrapDegrees(want - e.Yaw);
                        if (turn > MaxTurnPerTick)
                        {
                            turn = MaxTurnPerTick;
                        }
                        else if (turn < -MaxTurnPerTick)
                        {
                            turn = -MaxTurnPerTick;
                        }
                        yaw = WrapDegrees(e.Yaw + turn);
                    }
                    bool moved = moved2 > 0.02f || Math.Abs(by - e.Y) > 0.01f;
                    bool turned = Math.Abs(WrapDegrees(yaw - e.Yaw)) > 0.05f;
                    if (moved || turned)
                    {
                        byte flags = moved2 > 64f ? (byte)0x02 : (byte)0x01;
                        e.X = bx;
                        e.Y = by;
                        e.Z = bz;
                        e.Yaw = yaw;
                        BeOutbound.Send(s, BePackets.MoveActorAbsolutePacket(e.RuntimeId, bx, by, bz, 0f, yaw, yaw, flags));
                    }
                }
            }

            // 不再出现在视野内（或者死亡动画放完）的实体去掉
            List<Entity> gone = null;
            foreach (KeyValuePair<long, Entity> kv in st.ByUnit)
            {
                Entity e = kv.Value;
                bool expired = e.RemoveAt > 0 && now >= e.RemoveAt;
                bool vanished = e.RemoveAt == 0 && !st.Seen.Contains(e.UnitId);
                if (expired || vanished)
                {
                    if (gone == null)
                    {
                        gone = new List<Entity>();
                    }
                    gone.Add(e);
                }
            }
            if (gone != null)
            {
                for (int i = 0; i < gone.Count; i++)
                {
                    Entity e = gone[i];
                    BeOutbound.Send(s, BePackets.RemoveActorPacket(e.RuntimeId));
                    st.ByUnit.Remove(e.UnitId);
                    st.UnitByRuntime.Remove(e.RuntimeId);
                }
            }
        }

        private static float WrapDegrees(float degrees)
        {
            degrees %= 360f;
            if (degrees >= 180f)
            {
                degrees -= 360f;
            }
            else if (degrees < -180f)
            {
                degrees += 360f;
            }
            return degrees;
        }

        private static void HandleEvents(RakNetSession s, SessionState st, WbFrame frame, long now)
        {
            if (frame.events == null || frame.events.Count == 0)
            {
                return;
            }
            long prevGen = st.LastEventGen;
            long maxGen = prevGen;
            for (int i = 0; i < frame.events.Count; i++)
            {
                WbEvent ev = frame.events[i];
                if (ev.gen > maxGen)
                {
                    maxGen = ev.gen;
                }
                if (ev.gen <= prevGen)
                {
                    continue;
                }
                Entity e;
                if (!st.ByUnit.TryGetValue(ev.id, out e) || e.RemoveAt > 0)
                {
                    continue;
                }
                if (ev.kind == 2)
                {
                    // death_animation；先留着实体，等动画放完再 RemoveActor
                    BeOutbound.Send(s, BePackets.ActorEventPacket(e.RuntimeId, 3, 0));
                    e.RemoveAt = now + DeathAnimationMs;
                    st.UnitByRuntime.Remove(e.RuntimeId);
                }
                else if (ev.kind == 1)
                {
                    BeOutbound.Send(s, BePackets.ActorEventPacket(e.RuntimeId, 2, 0));
                }
            }
            st.LastEventGen = maxGen;
        }

        /// <summary>WorldBox 单位种族 id → Bedrock 实体 identifier（表里必须存在）。</summary>
        internal static string IdentifierOf(string race)
        {
            if (string.IsNullOrEmpty(race))
            {
                return "minecraft:villager_v2";
            }
            if (race.StartsWith("civ_", StringComparison.Ordinal))
            {
                race = race.Substring(4);
            }
            switch (race)
            {
                case "human":
                case "elf":
                case "dwarf":
                    return "minecraft:villager_v2";
                case "orc":
                    return "minecraft:piglin_brute";
                case "acid_gentleman":
                    return "minecraft:slime";
                case "cow":
                case "buffalo":
                case "rhino":
                    return "minecraft:cow";
                case "sheep":
                    return "minecraft:sheep";
                case "goat":
                    return "minecraft:goat";
                case "alpaca":
                    return "minecraft:llama";
                case "armadillo":
                    return "minecraft:armadillo";
                case "chicken":
                case "ostrich":
                case "penguin":
                    return "minecraft:chicken";
                case "rabbit":
                    return "minecraft:rabbit";
                case "fox":
                case "raccoon":
                    return "minecraft:fox";
                case "monkey":
                case "cat":
                    return "minecraft:cat";
                case "wolf":
                case "dog":
                case "hyena":
                    return "minecraft:wolf";
                case "bear":
                    return "minecraft:polar_bear";
                case "turtle":
                case "seal":
                case "crocodile":
                    return "minecraft:turtle";
                case "frog":
                    return "minecraft:frog";
                case "piranha":
                    return "minecraft:pufferfish";
                case "capybara":
                    return "minecraft:pig";
                case "unicorn":
                    return "minecraft:horse";
                case "sand_spider":
                case "crab":
                    return "minecraft:spider";
                case "crabzilla":
                case "dragon":
                case "zombie_dragon":
                    return "minecraft:ravager";
                case "bee":
                    return "minecraft:bee";
                case "butterfly":
                    return "minecraft:bat";
                case "scorpion":
                    return "minecraft:endermite";
                case "rat":
                case "snake":
                case "worm":
                case "beetle":
                case "fly":
                case "grasshopper":
                case "ant_black":
                case "ant_blue":
                case "ant_green":
                case "ant_red":
                    return "minecraft:silverfish";
                case "bandit":
                    return "minecraft:pillager";
                case "druid":
                    return "minecraft:witch";
                default:
                    return "minecraft:villager_v2";
            }
        }

        /// <summary>
        /// 从 InventoryTransaction(0x1E) 包里找出“攻击实体”的 runtime id。
        /// 布局：Transaction = legacy + transaction_type + actions + data；
        /// transaction_type = 3(item_use_on_entity) 时 data 以 entity_runtime_id、action_type(1=attack) 开头。
        /// </summary>
        internal static bool TryReadAttack(BeReader r, out long runtimeId, out string diag)
        {
            runtimeId = 0L;
            diag = null;

            int legacyRequestId = r.ZigZag32();
            if (legacyRequestId != 0)
            {
                uint legacy = r.VarUInt();
                if (!r.Ok || legacy > 512u)
                {
                    diag = "bad legacy count " + legacy + " ok=" + r.Ok;
                    return false;
                }
                for (uint i = 0; i < legacy; i++)
                {
                    r.U8();
                    uint slots = r.VarUInt();
                    if (!r.Ok || slots > 128u)
                    {
                        return false;
                    }
                    for (uint k = 0; k < slots; k++)
                    {
                        r.U8();
                    }
                }
            }

            uint txType = r.VarUInt();
            uint actions = r.VarUInt();
            if (!r.Ok || actions > 512u)
            {
                diag = "bad tx header type=" + txType + " actions=" + actions + " ok=" + r.Ok;
                return false;
            }
            for (uint i = 0; i < actions; i++)
            {
                uint sourceType = r.VarUInt();
                switch (sourceType)
                {
                    case 0u: r.ZigZag32(); break;    // container: window id
                    case 2u: r.VarUInt(); break;     // world_interaction: flags
                    case 100u: r.VarUInt(); break;   // craft_slot: action
                    case 99999u: r.VarUInt(); break; // craft: action
                    case 3u: break;                  // creative
                }
                r.VarUInt();                        // slot
                SkipItem(r);
                SkipItem(r);
                if (!r.Ok)
                {
                    diag = "action parse failed at " + i + "/" + actions + " type=" + txType;
                    return false;
                }
            }

            if (txType != 3u)
            {
                return false;
            }
            runtimeId = (long)r.VarULong();
            uint actionType = r.VarUInt();
            diag = "type=" + txType + " runtime=" + runtimeId + " action=" + actionType
                + " ok=" + r.Ok + " remaining=" + r.Remaining;
            return r.Ok && actionType == 1u;
        }

        private static void SkipItem(BeReader r)
        {
            int networkId = r.ZigZag32();
            if (networkId == 0 || !r.Ok)
            {
                return;
            }
            r.U16();                        // count
            r.VarUInt();                    // metadata
            uint hasStackId = r.U8();
            if (hasStackId != 0)
            {
                r.ZigZag32();               // stack id
            }
            r.ZigZag32();                   // block runtime id
            uint extra = r.VarUInt();
            if (!r.Ok || extra > (uint)r.Remaining)
            {
                return;
            }
            if (extra > 0)
            {
                r.Raw((int)extra);
            }
        }
    }
}
