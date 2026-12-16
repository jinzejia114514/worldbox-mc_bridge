using System;
using System.IO;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// Java 1.21.1（协议 767）RPG 会话状态包的包体编码。
    /// 只写包体字段，不写帧长度和包 id；帧与发送由调用方（McServer）负责。
    ///
    /// 对应包 id（1.21.1 / 767）：
    ///   clientbound respawn=71、player_position=64、player_abilities=56、
    ///   set_health=93、set_experience=92、game_event=34、boss_event=10
    ///   serverbound client_command=9、accept_teleportation=0、move_player_pos_rot=27
    ///
    /// 同维度重生时客户端会做/不会做的事（依据 ClientPacketListener.handleRespawn）：
    ///   - 复用当前 ClientLevel（不重建区块、光照、地图、其它实体、方块预测序列）。
    ///   - 关闭旧 LocalPlayer 打开的容器；新建 LocalPlayer（沿用旧 entity id），
    ///     所以新玩家背包为空、经验为 0，resetPos() 会把本地生命设为最大 20。
    ///   - 不会自动清 ClientPacketListener 的 scoreboard / playerInfo / 命令树，
    ///     不会清 Gui 的 bossOverlay / 聊天 / 标题 / 动作栏；
    ///     不会清 showDeathScreen（新 LocalPlayer 继承旧值）。
    ///
    /// 同维度重生时服务端需要失效/清理：
    ///   - 旧传送确认状态（旧 awaiting id、等待位置、超时计时），改用新递增传送 id；
    ///   - 旧位置基准（firstGood/lastGood）与旧输入队列；
    ///   - 交互令牌、菜单令牌、非 0 窗口 id、光标物品；
    ///   - 旧实体映射（旧 entity id 不得继续指向已死/已重生化身或新单位）；
    ///   - 已展示的 Boss 条（先发 WriteBossRemove，再决定是否重新添加）；
    ///   - 生命/经验/背包的已发送缓存与重复重生请求（DEAD→RESPAWNING 只处理一次）；
    ///   - 旧 worldEpoch/sessionEpoch 的迟到包与旧世界帧。
    ///
    /// 同维度重生时服务端需要重发：
    ///   - respawn(71) → player_position(64)，并等待匹配的 accept_teleportation(0)
    ///     后才解除移动/玩法门禁（客户端 ack 后会紧随 move_player_pos_rot(27)）；
    ///   - set_experience(92)、set_health(93)、player_abilities(56)；
    ///   - container_set_content(19, containerId=0, stateId, 41 槽, carried) 与
    ///     set_carried_item(83)（否则客户端仍是空背包/0 经验/满血）；
    ///   - game_event(34, type=13, param=0)（LEVEL_CHUNKS_LOAD_START）；不发它会
    ///     让 ReceivingLevelScreen 等到 30 秒超时；若重生点不在已加载区块内，
    ///     还要先更新视野中心并补发区块；
    ///   - 已用 Boss 条按需重新添加。
    ///
    /// 明确死亡界面：Login 包 showDeathScreen=true 且 hardcore=false；
    ///   先发 set_health(0, food, saturation)，紧接着发 player_combat_kill(60,
    ///   playerEntityId, Component NBT)。健康时血条按 hp/maxHp*20 映射并保留
    ///   至少一小格可见值（如最小 1.0F），只有本体确认死亡才发 0。
    /// </summary>
    public static class McRpgStateWire
    {
        // ---- GameType（CommonPlayerSpawnInfo.gameType 是 byte）----
        public const byte GameModeSurvival = 0;
        public const byte GameModeCreative = 1;
        public const byte GameModeAdventure = 2;
        public const byte GameModeSpectator = 3;
        /// <summary>无 previousGameType 时写入的 byte（-1）。</summary>
        public const byte GameModeNone = 0xFF;

        // ---- ClientboundPlayerPositionPacket.flags（一个 u8）----
        public const byte RelativeX = 1;
        public const byte RelativeY = 2;
        public const byte RelativeZ = 4;
        public const byte RelativeYRot = 8;
        public const byte RelativeXRot = 16;

        // ---- ClientboundGameEventPacket.Type ----
        public const byte GameEventChangeGameMode = 3;
        public const byte GameEventImmediateRespawn = 11;
        public const byte GameEventLevelChunksLoadStart = 13;

        // ---- ClientboundBossEventPacket.OperationType（写 VarInt ordinal）----
        public const int BossOperationAdd = 0;
        public const int BossOperationRemove = 1;

        // ---- ServerboundClientCommandPacket.Action（写 VarInt ordinal）----
        public const int ClientCommandPerformRespawn = 0;
        public const int ClientCommandRequestStats = 1;

        private const string OverworldDimension = "minecraft:overworld";

        /// <summary>
        /// 写 CommonPlayerSpawnInfo（respawn 与 login 共用；字段顺序按 1.21.1 源码）：
        /// VarInt dimensionType holder id、ResourceLocation dimension、long hashedSeed、
        /// byte gameType、byte previousGameType、bool isDebug、bool isFlat、
        /// Optional&lt;GlobalPos&gt; lastDeathLocation（bool + [dimension 字符串 + long BlockPos]）、
        /// VarInt portalCooldown。
        /// 本方法只写 CommonPlayerSpawnInfo 本身，不写 dataToKeep。
        /// </summary>
        public static void WriteCommonSpawnInfo(
            Stream s,
            int dimensionTypeId,
            string dimension,
            long hashedSeed,
            byte gameMode,
            byte previousGameMode,
            bool isDebug,
            bool isFlat,
            bool hasLastDeathLocation,
            string lastDeathDimension,
            long lastDeathBlockPos,
            int portalCooldown)
        {
            if (s == null) throw new ArgumentNullException("s");

            // DimensionType.STREAM_CODEC = ByteBufCodecs.holderRegistry(DIMENSION_TYPE)
            McWire.WriteVarInt(s, dimensionTypeId);
            // writeResourceKey 写 ResourceLocation 字符串（VarInt 长度 + UTF-8）
            McWire.WriteString(s, string.IsNullOrEmpty(dimension) ? OverworldDimension : dimension);
            McWire.WriteLong(s, hashedSeed);
            s.WriteByte(gameMode);
            s.WriteByte(previousGameMode);
            s.WriteByte(isDebug ? (byte)1 : (byte)0);
            s.WriteByte(isFlat ? (byte)1 : (byte)0);

            if (hasLastDeathLocation)
            {
                if (string.IsNullOrEmpty(lastDeathDimension))
                {
                    throw new ArgumentException("lastDeathDimension is required when hasLastDeathLocation is true", "lastDeathDimension");
                }

                s.WriteByte(1);
                McWire.WriteString(s, lastDeathDimension);
                // BlockPos.asLong() 打包为 big-endian long，不是 VarInt xyz
                McWire.WriteLong(s, lastDeathBlockPos);
            }
            else
            {
                s.WriteByte(0);
            }

            McWire.WriteVarInt(s, portalCooldown);
        }

        /// <summary>
        /// 写 clientbound respawn(71) 包体（最小同维度固定配置）：
        /// CommonPlayerSpawnInfo = overworld / dimensionType=0 / hashedSeed(默认 0) /
        /// gameType=2(ADVENTURE) / previousGameType=0xFF / isDebug=false / isFlat=false /
        /// lastDeathLocation 缺失 / portalCooldown=0；最后写 byte dataToKeep（默认 0，
        /// 原版死亡重生传 0，表示不保留属性 modifiers 与 entity data）。
        /// </summary>
        public static void WriteRespawn(Stream s, long hashedSeed = 0, byte dataToKeep = 0)
        {
            WriteRespawn(
                s,
                0,
                OverworldDimension,
                hashedSeed,
                GameModeAdventure,
                GameModeNone,
                false,
                false,
                false,
                null,
                0L,
                0,
                dataToKeep);
        }

        /// <summary>
        /// 写 clientbound respawn(71) 包体的完整参数版本。
        /// 同维度重生必须让 dimension/dimensionType 与客户端当前 ClientLevel 一致
        /// （ResourceKey 经 intern，字符串相同才复用同维度）；死亡重生 dataToKeep 用 0。
        /// </summary>
        public static void WriteRespawn(
            Stream s,
            int dimensionTypeId,
            string dimension,
            long hashedSeed,
            byte gameMode,
            byte previousGameMode,
            bool isDebug,
            bool isFlat,
            bool hasLastDeathLocation,
            string lastDeathDimension,
            long lastDeathBlockPos,
            int portalCooldown,
            byte dataToKeep)
        {
            if (s == null) throw new ArgumentNullException("s");

            WriteCommonSpawnInfo(
                s,
                dimensionTypeId,
                dimension,
                hashedSeed,
                gameMode,
                previousGameMode,
                isDebug,
                isFlat,
                hasLastDeathLocation,
                lastDeathDimension,
                lastDeathBlockPos,
                portalCooldown);
            s.WriteByte(dataToKeep);
        }

        /// <summary>
        /// 写 clientbound player_position(64) 包体：
        /// double x/y/z、float yRot/xRot、u8 flags、VarInt teleportId。
        /// flags 是字节不是 VarInt；绝对传送用 0（不要用相对标志组合）。
        /// teleportId 每次传送递增（不要复用 0）；客户端收到后立即应用位置/旋转，
        /// 先发 serverbound accept_teleportation(0) 回同 id，再发 move_player_pos_rot(27)。
        /// 服务端仅在 id 匹配当前 awaiting id 时才确认传送、解除移动门禁。
        /// </summary>
        public static void WritePlayerPosition(
            Stream s,
            double x,
            double y,
            double z,
            float yRot,
            float xRot,
            byte flags,
            int teleportId)
        {
            if (s == null) throw new ArgumentNullException("s");

            McWire.WriteDouble(s, x);
            McWire.WriteDouble(s, y);
            McWire.WriteDouble(s, z);
            McWire.WriteFloat(s, yRot);
            McWire.WriteFloat(s, xRot);
            s.WriteByte(flags);
            McWire.WriteVarInt(s, teleportId);
        }

        /// <summary>
        /// 写 clientbound player_abilities(56) 包体：
        /// byte flags（1 invulnerable、2 flying、4 canFly、8 instabuild）、
        /// float flyingSpeed、float walkingSpeed。
        /// 默认值为 adventure 所需：flags=0、0.05F、0.1F。
        /// 注意 mayBuild 不在本包中；客户端靠 CommonPlayerSpawnInfo.gameType=2
        /// 或 game_event(3, 2.0F) 的 setLocalMode 更新，服务端仍须自行校验禁挖放。
        /// </summary>
        public static void WriteAbilities(
            Stream s,
            byte flags = 0,
            float flyingSpeed = 0.05f,
            float walkingSpeed = 0.1f)
        {
            if (s == null) throw new ArgumentNullException("s");

            s.WriteByte(flags);
            McWire.WriteFloat(s, flyingSpeed);
            McWire.WriteFloat(s, walkingSpeed);
        }

        /// <summary>
        /// 写 clientbound set_health(93) 包体：float health、VarInt food、float saturation。
        /// 客户端会把 health clamp 到 [0, 20]；活着时映射 hp/maxHp*20 并保留至少
        /// 一小格可见值（例如最小 1.0F），只有本体确认死亡才传 0.0F。
        /// health 变化会触发客户端受伤闪烁，只在变化或重同步时发送。
        /// </summary>
        public static void WriteSetHealth(Stream s, float health, int food, float saturation)
        {
            if (s == null) throw new ArgumentNullException("s");

            McWire.WriteFloat(s, health);
            McWire.WriteVarInt(s, food);
            McWire.WriteFloat(s, saturation);
        }

        /// <summary>
        /// 写 clientbound set_experience(92) 包体。
        /// 逐字段写顺序：float experienceProgress、VarInt experienceLevel、
        /// VarInt totalExperience（构造参数顺序是 progress,total,level，别写反）。
        /// </summary>
        public static void WriteSetExperience(Stream s, float progress, int level, int totalExperience)
        {
            if (s == null) throw new ArgumentNullException("s");

            McWire.WriteFloat(s, progress);
            McWire.WriteVarInt(s, level);
            McWire.WriteVarInt(s, totalExperience);
        }

        /// <summary>
        /// 写 clientbound game_event(34) 包体：byte type、float param。
        /// 常用：type=3 CHANGE_GAME_MODE（param=模式 id）、type=11 IMMEDIATE_RESPAWN
        /// （param=0 设 showDeathScreen=true，1 设 false）、type=13 LEVEL_CHUNKS_LOAD_START
        /// （param=0；重生后必须发，否则 ReceivingLevelScreen 等到 30 秒超时）。
        /// </summary>
        public static void WriteGameEvent(Stream s, byte type, float param)
        {
            if (s == null) throw new ArgumentNullException("s");

            s.WriteByte(type);
            McWire.WriteFloat(s, param);
        }

        /// <summary>
        /// 写 clientbound boss_event(10) 的 REMOVE 操作包体：
        /// UUID 16 字节（大端 two longs）+ VarInt OperationType ordinal（1 = REMOVE）。
        /// REMOVE 后无其它负载。同维度重生不会自动清客户端 Boss 条，必须显式移除。
        /// </summary>
        public static void WriteBossRemove(Stream s, Guid bossId)
        {
            if (s == null) throw new ArgumentNullException("s");

            McWire.WriteUuid(s, bossId);
            McWire.WriteVarInt(s, BossOperationRemove);
        }

        /// <summary>
        /// 写 serverbound client_command(9) 包体：VarInt action ordinal
        /// （0 PERFORM_RESPAWN、1 REQUEST_STATS）。这是客户端上行包，
        /// 仅供测试样例/解码对照用；服务端只处理 action=0 且限 Dead 状态一次。
        /// </summary>
        public static void WriteClientCommand(Stream s, int action)
        {
            if (s == null) throw new ArgumentNullException("s");

            McWire.WriteVarInt(s, action);
        }
    }
}
