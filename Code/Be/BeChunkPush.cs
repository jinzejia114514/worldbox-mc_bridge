using System;
using System.Collections.Generic;
using WbMcBridge.Be.RakNet;

namespace WbMcBridge.Be
{
    /// <summary>
    /// 基岩版地形与区块推送：开局包（StartGame 及其随附包）、视距授予、区块队列和地形增量。
    /// 所有方法都在 RakNet 监听线程上执行。
    /// </summary>
    internal static class BeChunkPush
    {
        internal static byte[] ItemRegistry844;
        /// <summary>WorldBox 化身连接 id 分配器（负数，和 Java 侧的 SelfId 错开）</summary>
        private static int _nextPlayerActorId = -1;

        internal static void OnLeave(RakNetSession s)
        {
            _pushes.Remove(s);
        }
        /// <summary>
        /// 授予的视距下限/上限。上限就是我们推的区块半径。
        ///
        /// **这里必须和实际推的窗口一致。** 窗口就是授予半径，`(2r+1)^2` 个区块，不再多推邻圈。
        /// 超出渲染距离的区块在客户端是"加载了但看不见"：能碰撞、不显示。
        /// 基岩版一格 WorldBox = 4 方块，8 个区块 = 128 方块已经能看很远，再大只是拖慢首屏。
        /// </summary>
        public const int MinGrantedRadius = 2;
        public const int MaxGrantedRadius = 8;

        internal static void SendStartGame(RakNetSession s)
        {
            try
            {
                s.Terrain = new BeWorld.Terrain(WbMcBridge.Main.LatestFrame);
            }
            catch (Exception e)
            {
                // 世界还没采到第一帧时不要发半成品开局包：StartGame 一发，
                // 客户端就会按我们给的高度建 Level，之后改不回来。
                BeLog.Info("[be] 地形快照不可用，本次开局放弃: " + e.Message);
                return;
            }
            s.Terrain.FindSpawn(out int spawnX, out int spawnY, out int spawnZ);
            s.PlayerX = spawnX + 0.5f;
            s.PlayerY = spawnY + BeWorld.EyeHeight;
            s.PlayerZ = spawnZ + 0.5f;
            // WorldBox 化身用负数连接 id，避开 Java 侧的正数 SelfId。
            if (s.PlayerActorId == 0)
            {
                s.PlayerActorId = _nextPlayerActorId--;
            }

            BeOutbound.Send(s, BePackets.StartGamePacket(
                1L, 1L, s.PlayerX, s.PlayerY, s.PlayerZ,
                s.Protocol > 0 ? s.Protocol : BeServer.AdvertisedProtocol,
                "WorldBox", spawnX, spawnY, spawnZ));
            // 能力表要在开局包之后立刻发：创造模式没有它，客户端拿不到 may_fly 和纵向飞行速度，
            // 前后左右能走、上下完全不动。
            // 但**先发玩家实体元数据**：flags 里没有 affected_by_gravity 的话客户端根本没有重力，
            // 人停在空中一直悬浮/上飘，能力表再怎么改都没用。
            BeOutbound.Send(s, BePackets.SetDefaultGameTypePacket(1));   // 1 = creative
            BeOutbound.Send(s, BePackets.PlayerEntityDataPacket(1UL));
            // Geyser 的 resetAttributes 会单独发 movement speed（0.1），不发的话地面速度偏快。
            BeOutbound.Send(s, BePackets.MovementAttributePacket(1UL, 0.1f));
            BePlayerInput.SendAbilities(s, s.Flying);
            BeOutbound.Send(s, BePackets.SetTimePacket(6000L));
            BeOutbound.Send(s, BePackets.SetSpawnPositionPacket(spawnX, spawnY, spawnZ));
            BeOutbound.Send(s, BePackets.SetDifficultyPacket(1));
            BeOutbound.Send(s, BePackets.SetCommandsEnabledPacket(false));
            // 844 里 GameRulesChanged 的二进制格式被重做了（客户端源码里写着
            // "should NOT use legacy read/write anymore"），我们手写的 varuint 计数会被拒，
            // 直接不发。它只是同步游戏规则，缺了不影响进服和铺地形。
            //
            // AvailableActorIdentifiers 的根 compound 里带 idlist，
            // 每个元素有 id / is_spawnable / is_summonable / runtime_identifier；
            // 空 compound 会踩客户端的 assert（"Tag missing idlist"）。
            BeOutbound.Send(s, BePackets.AvailableActorIdentifiersPacket());
            // 结构已按 Cloudburst v844 逐字段核对：数量 → [字符串下标 + 定义(short LE id)
            // + 5 float + 颜色 + rain + tags? + chunkGen?] → 字符串表
            BeOutbound.Send(s, BePackets.BiomeDefinitionListPacket());
            if (s.Protocol == 844 && ItemRegistry844 != null)
            {
                BeOutbound.Send(s, ItemRegistry844);
            }
            // CreativeContent（104）暂不发送，创造物品栏保持原样；
            // 这个包的内容和顺序还没有对着客户端核对过。

            // 这里**不**发 ChunkRadiusUpdated，也不推区块。
            //
            // 客户端会自己发 RequestChunkRadius(0x45)，我们在那条分支里才回 0x46 + NCU + 区块。
            // 提前推 0x46 会在客户端 Level 还没建好时去改半径，直接崩在空指针上
            // （它拿半径去取 Level，取到 null 还无条件往下写）。
            BeLog.Info("[be] 开局包发完，等客户端 RequestChunkRadius");
        }

        /// <summary>客户端请求视距之后才开始推区块。</summary>
        internal static void StartChunkPush(RakNetSession s, int radius)
        {
            if (s.Terrain == null)
            {
                return;
            }

            s.ChunkRadius = radius;
            s.CenterChunkX = (int)Math.Floor(s.PlayerX / 16);
            s.CenterChunkZ = (int)Math.Floor(s.PlayerZ / 16);
            PublishView(s);
            RebuildQueue(s, RakNetClock.Ms);
            BeLog.Info("[be] view center=" + s.CenterChunkX + "," + s.CenterChunkZ
                + " radius=" + radius + " queued=" + QueueLength(s) + " including lighting neighbours");
        }

        /// <summary>
        /// 重排当前视野窗口的推送队列：没发过的、以及 WorldBox 改过地形导致指纹变化的区块都要发。
        ///
        /// **窗口就是授予半径，不多推一圈。** 那一圈是 Java 那边为了光照传播才需要的；
        /// 基岩这版客户端自己算光照，而它只渲染自己的渲染距离内的区块。
        /// 多推的那一圈会变成"已加载但不在渲染距离内"——能碰撞、看不见、改方块也不显示。
        /// </summary>
        private static void RebuildQueue(RakNetSession s, long now)
        {
            int loadedRadius = s.ChunkRadius;
            s.SentChunks.RemoveWhere(key => Math.Abs((int)(key >> 32) - s.CenterChunkX) > loadedRadius
                || Math.Abs((int)key - s.CenterChunkZ) > loadedRadius);
            if (s.ChunkHashes.Count > 0)
            {
                var stale = new List<long>();
                foreach (KeyValuePair<long, long> kv in s.ChunkHashes)
                {
                    if (Math.Abs((int)(kv.Key >> 32) - s.CenterChunkX) > loadedRadius
                        || Math.Abs((int)kv.Key - s.CenterChunkZ) > loadedRadius)
                    {
                        stale.Add(kv.Key);
                    }
                }
                for (int i = 0; i < stale.Count; i++)
                {
                    s.ChunkHashes.Remove(stale[i]);
                }
            }
            var order = new List<int[]>();
            for (int dz = -loadedRadius; dz <= loadedRadius; dz++)
            {
                for (int dx = -loadedRadius; dx <= loadedRadius; dx++)
                {
                    int x = s.CenterChunkX + dx;
                    int z = s.CenterChunkZ + dz;
                    if (!s.Terrain.Bounds.IncludesChunk(x, z)) continue;
                    long key = ChunkKey(x, z);
                    long have = 0;
                    bool sent = s.SentChunks.Contains(key) && s.ChunkHashes.TryGetValue(key, out have);
                    if (!sent || have != s.Terrain.ContentHash(x, z))
                    {
                        order.Add(new int[] { x, z, dx * dx + dz * dz });
                    }
                }
            }
            order.Sort((a, b) => a[2].CompareTo(b[2]));
            _pushes[s] = new ChunkPush { Chunks = order, NextMs = now };
        }

        private static int QueueLength(RakNetSession s)
        {
            ChunkPush p;
            return _pushes.TryGetValue(s, out p) ? p.Chunks.Count : 0;
        }

        /// <summary>
        /// WorldBox 那边地形/地物变了（帧序号变化）时重建快照，并只重发指纹变了的区块。
        /// 节流到 500ms：WorldBox 在编辑时可能每帧都发布新帧，而重建 YGrid 要扫全图。
        /// </summary>
        internal static void RefreshTerrain(RakNetSession s)
        {
            long now = RakNetClock.Ms;
            if (now < s.NextTerrainRefreshMs)
            {
                return;
            }
            s.NextTerrainRefreshMs = now + 500L;
            WbFrame frame = WbMcBridge.Main.LatestFrame;
            if (frame == null || s.Terrain == null || frame.seq == s.Terrain.Sequence)
            {
                return;
            }
            BeWorld.Terrain fresh;
            try
            {
                fresh = new BeWorld.Terrain(frame);
            }
            catch (Exception e)
            {
                BeLog.Info("[be] 地形刷新失败: " + e.Message);
                return;
            }
            if (fresh.Width != s.Terrain.Width || fresh.Depth != s.Terrain.Depth)
            {
                s.SentChunks.Clear();
                s.ChunkHashes.Clear();
            }
            BeWorld.Terrain previous = s.Terrain;
            s.Terrain = fresh;
            if (s.ChunkRadius <= 0)
            {
                return;
            }
            // 先尽量用"方块补丁"更新：客户端只重建受影响的子区块，不会整列拆掉重来。
            SendTerrainDelta(s, previous);
            // 剩下没被补丁覆盖的（新块、改动过大）走整列重发。
            RebuildQueue(s, now);
        }

        /// <summary>一次地形刷新里最多推多少条方块更新；超过就让整列重发兜底。</summary>
        private const int MaxBlockUpdatesPerRefresh = 4096;

        /// <summary>
        /// 把 WorldBox 的地形改动以"方块补丁"的形式推下去。
        ///
        /// 只发变化的方块（UpdateBlock），客户端只重建真正变化的子区块。
        /// 整列 LevelChunk 会让客户端把 24 个子区块的网格全部丢掉重建，改地形时会闪一下。
        ///
        /// 区块没发过、改动数量超过预算、地图尺寸变化时都直接跳过，
        /// 把哈希留旧，交给 RebuildQueue 走整列重发——行为和现在一致，不会漏内容。
        /// </summary>
        private static void SendTerrainDelta(RakNetSession s, BeWorld.Terrain previous)
        {
            if (previous == null || s.Terrain == null || s.ChunkRadius <= 0)
            {
                return;
            }
            if (previous.Width != s.Terrain.Width || previous.Depth != s.Terrain.Depth)
            {
                return;
            }
            int loadedRadius = s.ChunkRadius;
            var packets = new List<byte[]>();
            int budget = MaxBlockUpdatesPerRefresh;
            int chunks = 0;
            int total = 0;
            for (int dz = -loadedRadius; dz <= loadedRadius && budget > 0; dz++)
            {
                for (int dx = -loadedRadius; dx <= loadedRadius && budget > 0; dx++)
                {
                    int x = s.CenterChunkX + dx;
                    int z = s.CenterChunkZ + dz;
                    if (!s.Terrain.Bounds.IncludesChunk(x, z)) continue;
                    long key = ChunkKey(x, z);
                    long have;
                    if (!s.SentChunks.Contains(key) || !s.ChunkHashes.TryGetValue(key, out have))
                    {
                        continue;       // 没发过，交给整列首发
                    }
                    long want = s.Terrain.ContentHash(x, z);
                    if (have == want)
                    {
                        continue;
                    }
                    // 补丁是"上次快照 → 本次快照"的差分，只有当客户端手里正好是上次快照那一版时才成立。
                    // 队列限速 80/s，两次刷新之间可能有区块还没发出去：这时客户端手里是更旧的一版，
                    // 按上次快照算差异会把中间那段改动整个漏掉（而且哈希会被更新，之后就再也不会重发，
                    // 表现就是"有的方块不更新、残留"）。落在这种情况一律交给整列重发。
                    if (have != previous.ContentHash(x, z))
                    {
                        continue;
                    }
                    packets.Clear();
                    int changed = BeWorld.CollectBlockUpdates(
                        previous.Sections(x, z), s.Terrain.Sections(x, z), x, z, packets, budget);
                    if (changed == 0)
                    {
                        s.ChunkHashes[key] = want;
                        continue;
                    }
                    if (changed > budget)
                    {
                        continue;       // 改动太大，留给整列重发
                    }
                    BeOutbound.SendMany(s, packets);
                    budget -= changed;
                    chunks++;
                    total += changed;
                    s.ChunkHashes[key] = want;
                }
            }
            if (total > 0)
            {
                BeLog.Info("[be] terrain delta: " + total + " blocks / " + chunks + " chunks");
            }
        }

        private static long ChunkKey(int x, int z)
        {
            return ((long)x << 32) | (uint)z;
        }

        private static void PublishView(RakNetSession session)
        {
            // 保留正方形窗口及其光照邻圈的最远角，视距由 ChunkRadiusUpdated 控制。
            int radius = (int)Math.Ceiling(Math.Sqrt(2) * (session.ChunkRadius + 2) * 16);
            BeOutbound.Send(session, BePackets.NetworkChunkPublisherUpdatePacket((int)Math.Floor(session.PlayerX),
                (int)Math.Floor(session.PlayerY - BeWorld.EyeHeight), (int)Math.Floor(session.PlayerZ), radius));
        }

        // ---------------------------------------------------------------- 区块推送节流

        /// <summary>
        /// 每连接每秒推送的区块上限。半径 8 的窗口是 17×17 = 289 个区块，
        /// 80/s 下约 3.6 秒铺满首屏；再低就要等十几秒，看起来像"只加载了中心"。
        /// </summary>
        public const int ChunkPacketsPerSecond = 80;

        private sealed class ChunkPush
        {
            public List<int[]> Chunks;
            public int Index;
            public long NextMs;
        }

        private static readonly Dictionary<RakNetSession, ChunkPush> _pushes =
            new Dictionary<RakNetSession, ChunkPush>();

        /// <summary>由 RakNet 监听线程每个循环调用一次，按速率吐区块包。</summary>
        internal static void PumpPush(long now)
        {
            if (_pushes.Count == 0)
            {
                return;
            }
            List<RakNetSession> finished = null;
            foreach (KeyValuePair<RakNetSession, ChunkPush> kv in _pushes)
            {
                ChunkPush p = kv.Value;
                int budget = 2;
                // 一个 50KB 的区块压完还要拆成几十个 RakNet 分片，窗口按"帧数"算就不能卡 64，
                // 否则每个 RTT 只推进一两个区块。
                while (p.Index < p.Chunks.Count && budget > 0 && now >= p.NextMs && kv.Key.PendingOutbound < 256)
                {
                    int[] chunk = p.Chunks[p.Index];
                    long key = ChunkKey(chunk[0], chunk[1]);
                    try
                    {
                        // 指纹要在发送前算：它对应的是"这一版内容"，用来判断以后要不要重发。
                        long hash = kv.Key.Terrain.ContentHash(chunk[0], chunk[1]);
                        BeOutbound.Send(kv.Key, kv.Key.Terrain.ChunkPacket(chunk[0], chunk[1]));
                        kv.Key.ChunkHashes[key] = hash;
                    }
                    catch (Exception e)
                    {
                        // 一个区块生成失败不能拖垮整条推送队列，也不能每轮重试刷日志。
                        BeLog.Info("[be] chunk " + chunk[0] + "," + chunk[1] + " 生成失败: " + e.Message);
                    }
                    kv.Key.SentChunks.Add(key);
                    p.Index++;
                    budget--;
                    p.NextMs = now + (1000L / ChunkPacketsPerSecond);
                }
                if (p.Index >= p.Chunks.Count)
                {
                    if (finished == null)
                    {
                        finished = new List<RakNetSession>();
                    }
                    finished.Add(kv.Key);
                }
            }
            if (finished != null)
            {
                for (int i = 0; i < finished.Count; i++)
                {
                    _pushes.Remove(finished[i]);
                    RakNetSession session = finished[i];
                    BeLog.Info("[be] view chunks queued " + session.Remote);
                    if (!session.PlayerSpawnSent)
                    {
                        BeOutbound.Send(session, BePackets.PlayStatusPacket(BePackets.StatusPlayerSpawn));
                        session.PlayerSpawnSent = true;
                        BeLog.Info("[be] PLAYER_SPAWN sent; waiting for 0x71 from " + session.Remote);
                    }
                }
            }
        }
    }
}
