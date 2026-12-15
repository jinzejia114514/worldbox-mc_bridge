using System;
using WbMcBridge.Be.RakNet;

namespace WbMcBridge.Be
{
    /// <summary>基岩版玩家相关的入站包：移动/视角、飞行能力、攻击、加载屏与初始化。</summary>
    internal static class BePlayerInput
    {
        internal static void ClientCacheStatus(RakNetSession s, BeReader body)
        {
            // 0x81 = ClientCacheStatusPacket（recipient SERVER，Cloudburst
            // codec_Bedrock_v361 里注册在 129）。客户端在说自己支不支持区块缓存。
            // 我们不做 blob 缓存，全量推区块，所以只记一笔。
            bool supported = body.Remaining > 0 && body.Bool();
            BeLog.Info("[be] client cache status support=" + supported + " from " + s.Remote);
        }

        internal static void PlayerAuthInput(RakNetSession s, BeReader body)
        {
            // v844 固定头（minecraft-data 1.21.111 的 protocol.json + protodef 源码）：
            //   pitch f32, yaw f32, position vec3f, move_vector vec2f, head_yaw f32,
            //   input_data = bitflags over **varint128（LEB128 变长整数）**,
            //   input_mode varint, play_mode varint, interaction_model zigzag32,
            //   interact_rotation vec2f, tick varint64, delta vec3f, …
            //
            // 位编号就是 flag 在数组里的下标：start_flying = 42、stop_flying = 43。
            // 它是变长编码，按定长字节读会把分组字节当成位集，后面的字段也跟着错位。
            float pitch = body.F32();
            float yaw = body.F32();
            float x = body.F32();
            float y = body.F32();
            float z = body.F32();
            bool headerOk = body.Ok;
            if (headerOk && body.Remaining >= 12)
            {
                body.F32();     // moveVector.x
                body.F32();     // moveVector.y
                body.F32();     // headYaw
            }
            else
            {
                headerOk = false;
            }
            ulong input = 0UL;
            if (headerOk)
            {
                input = body.VarULong();    // LEB128，bits 0..63 够用
                headerOk = body.Ok;
            }
            if (headerOk && s.StartGameSent)
            {
                bool startBit = (input & (1UL << 42)) != 0;
                bool stopBit = (input & (1UL << 43)) != 0;
                int bits = (startBit ? 1 : 0) | (stopBit ? 2 : 0);
                // 客户端发的是一次性脉冲：只有触发那一包置位，下一包就清掉，
                // 所以只能按 0→1 的边沿判（要求"连续 N 包"永远等不到）。
                bool startEdge = startBit && (s.LastInputFlags & 1) == 0;
                bool stopEdge = stopBit && (s.LastInputFlags & 2) == 0;
                s.LastInputFlags = bits;
                if (!BePackets.AllowFlight)
                {
                    // 飞行被禁用：客户端要是自己切进去了，立刻用能力表按回去。
                    if (s.Flying)
                    {
                        s.Flying = false;
                        SendAbilities(s, false);
                    }
                }
                else if (s.Flying && stopEdge)
                {
                    s.Flying = false;
                    SendAbilities(s, false);
                    BeLog.Info("[be] flight OFF at y=" + s.PlayerY.ToString("0.00"));
                }
                else if (!s.Flying && startEdge)
                {
                    s.Flying = true;
                    SendAbilities(s, true);
                    BeLog.Info("[be] flight ON at y=" + s.PlayerY.ToString("0.00"));
                }
            }
            if (headerOk)
            {
                UpdatePlayerView(s, x, y, z, pitch, yaw);
                BeEntities.Tick(s, RakNetClock.Ms);
            }
        }

        internal static void InventoryTransaction(RakNetSession s, BeReader body)
        {
            // 客户端左键实体走 InventoryTransaction 的 item_use_on_entity(3) / attack(1)
            long runtimeId;
            string diag;
            if (BeEntities.TryReadAttack(body, out runtimeId, out diag))
            {
                long nowAtk = WbMcBridge.WbClock.Ms;
                if (nowAtk - s.LastAttackMs >= McServer.PlayerAttackIntervalMs)
                {
                    s.LastAttackMs = nowAtk;
                    long unitId;
                    if (BeEntities.TryGetUnit(s, runtimeId, out unitId))
                    {
                        BeLog.Info("[be] attack " + diag + " unit=" + unitId);
                        WbMcBridge.McPlayerActor.RequestHit(s.PlayerActorId, unitId, McServer.PlayerAttackDamage);
                    }
                    else
                    {
                        BeLog.Info("[be] attack target not mapped: " + diag);
                    }
                }
            }
            else if (diag != null)
            {
                BeLog.Info("[be] invtx not attack: " + diag);
            }
        }

        internal static void MovePlayer(RakNetSession s, BeReader body)
        {
            ulong runtime = body.VarULong();
            float x = body.F32();
            float y = body.F32();
            float z = body.F32();
            float pitch = body.F32();
            float yaw = body.F32();
            if (body.Ok && runtime == 1)
            {
                UpdatePlayerView(s, x, y, z, pitch, yaw);
            }
        }

        internal static void LoadingScreen(RakNetSession s, BeReader body)
        {
            int phase = body.ZigZag32();
            bool hasScreenId = body.Bool();
            uint screenId = hasScreenId ? body.U32() : 0;
            if (body.Ok && body.Remaining == 0)
            {
                BeLog.Info("[be] loading screen phase=" + phase
                    + (hasScreenId ? " id=" + screenId : "") + " from " + s.Remote);
            }
        }

        // gophertunnel v1.50.0 (844): type, severity, packet ID, context string.
        internal static void PacketViolation(RakNetSession s, BeReader body)
        {
            int type = body.ZigZag32();
            int severity = body.ZigZag32();
            int rejectedId = body.ZigZag32();
            uint contextLength = body.VarUInt();
            if (body.Ok && contextLength == (uint)body.Remaining)
            {
                string context = System.Text.Encoding.UTF8.GetString(body.Raw((int)Math.Min(contextLength, 256u)));
                BeLog.Info("[be] client packet violation: type=" + type + " severity=" + severity
                    + " packet=0x" + rejectedId.ToString("x") + " context="
                    + context.Replace('\r', ' ').Replace('\n', ' ') + " from " + s.Remote);
            }
            else
            {
                BeLog.Info("[be] malformed client packet violation report from " + s.Remote);
            }
        }

        internal static void RequestAbility(RakNetSession s, BeReader body)
        {
            // 客户端请求改某项能力。字段（1.21.111 protocol.json 的 packet_request_ability）：
            //   ability zigzag32（9 = flying）、value_type u8（1 = bool、2 = float）、
            //   bool_value、float_val。
            // 双击切换飞行有两种上报方式：PlayerAuthInput 的 start/stop_flying 位，
            // 或者这个包。两条都收着，哪条客户端用都能跟上。
            int ability = body.ZigZag32();
            uint valueType = body.U8();
            bool boolValue = body.Bool();
            if (body.Remaining >= 4)
            {
                body.F32();     // float_val，bool 请求时无意义
            }
            if (body.Ok && s.StartGameSent && BePackets.AllowFlight
                && ability == 9 && valueType == 1 && boolValue != s.Flying)
            {
                s.Flying = boolValue;
                SendAbilities(s, s.Flying);
                BeLog.Info("[be] flight " + (boolValue ? "ON" : "OFF")
                    + " (request_ability) y=" + s.PlayerY.ToString("0.00"));
            }
        }

        internal static void LocalPlayerInitialized(RakNetSession s, BeReader body)
        {
            ulong runtimeId = body.VarULong();
            if (body.Ok && body.Remaining == 0 && runtimeId == 1 && s.PlayerSpawnSent && !s.PlayerInitialized)
            {
                s.PlayerInitialized = true;
                BeServer.PlayersInGame++;
                BeLog.Info("[be] local player initialized, " + s.Remote);
            }
            else if (!s.PlayerInitialized)
            {
                BeLog.Info("[be] 0x71 not accepted: runtimeId=" + runtimeId + " decoded=" + body.Ok
                    + " remaining=" + body.Remaining + " spawnSent=" + s.PlayerSpawnSent + " from " + s.Remote);
            }
        }

        internal static void UpdatePlayerView(RakNetSession session, float x, float y, float z, float pitch, float yaw)
        {
            if (!session.StartGameSent || session.Terrain == null
                || !Finite(x) || !Finite(y) || !Finite(z) || !Finite(pitch) || !Finite(yaw)
                || Math.Abs(x) > 30000000 || Math.Abs(z) > 30000000 || y < -1024 || y > 4096) return;
            session.PlayerX = x;
            session.PlayerY = y;
            session.PlayerZ = z;
            session.Pitch = pitch;
            session.Yaw = yaw;
            // 同一套坐标换算：一 WorldBox 格 = 4 方块，帧行号就是 MC 的 +z，
            // WorldBox 的 tile y 与它反向，所以 z 要翻回去（和 Java 侧一致）。
            int tileX = (int)Math.Floor(x / BeWorld.Scale);
            int tileZ = session.Terrain.Depth - 1 - (int)Math.Floor(z / BeWorld.Scale);
            if (tileX < 0) tileX = 0;
            if (tileZ < 0) tileZ = 0;
            if (tileX >= session.Terrain.Width) tileX = session.Terrain.Width - 1;
            if (tileZ >= session.Terrain.Depth) tileZ = session.Terrain.Depth - 1;
            if (session.PlayerActorId != 0)
            {
                WbMcBridge.McPlayerActor.Set(session.PlayerActorId, session.PlayerName, tileX, tileZ, true);
            }
            // 没有 Java 客户端时，单位采集以基岩玩家的位置为焦点
            if (WbMcBridge.Main.Server == null || !WbMcBridge.Main.Server.HasClients)
            {
                WbSnapshot.FocusTileX = tileX;
                WbSnapshot.FocusTileZ = tileZ;
            }
            BeChunkPush.RefreshTerrain(session);
            int cx = (int)Math.Floor(x / 16);
            int cz = (int)Math.Floor(z / 16);
            if (session.ChunkRadius > 0 && (cx != session.CenterChunkX || cz != session.CenterChunkZ))
            {
                BeChunkPush.StartChunkPush(session, session.ChunkRadius);
            }
        }

        private static bool Finite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        /// <summary>
        /// 切飞行时按 Dragonfly 的 `SendGameMode` 顺序发：
        /// 先 SetPlayerGameType（让客户端重新应用移动模式），再发能力表。
        ///
        /// 只发这两条：Dragonfly 和 PocketMine 都不发 ClientCheatAbility(197)，
        /// 它可能让客户端进入增强移动的路径（地面速度飞快、FOV 跟着变宽）。
        /// </summary>
        internal static void SendAbilities(RakNetSession s, bool flying)
        {
            BeOutbound.Send(s, BePackets.SetPlayerGameTypePacket(1));      // 1 = creative
            BeOutbound.Send(s, BePackets.UpdateAbilitiesPacket(flying));
        }
    }
}
