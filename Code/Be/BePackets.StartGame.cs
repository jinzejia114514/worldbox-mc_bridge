using System;

namespace WbMcBridge.Be
{
    public static partial class BePackets
    {
        // ---------------------------------------------------------------- StartGame 844

        /// <summary>
        /// StartGame，协议 844 的确切字段顺序。
        ///
        /// 外层（v544/v527/v582/v589/v827 拼出来的）：
        /// EntityId, RuntimeId, GameType, Position, Rotation, [LevelSettings],
        /// LevelId, LevelName, TemplateContentIdentity, IsTrial, MovementSettings,
        /// LevelCurrentTime, EnchantmentSeed, BlockProperties, MultiplayerCorrelationId,
        /// EnableItemStackNetManager, ServerVersion, PlayerPropertyData, BlockRegistryChecksum,
        /// WorldTemplateId, ClientSideGenerationEnabled, BlockNetworkIdsHashed,
        /// TickDeathSystemsEnabled, NetworkPermissions。
        /// </summary>
        public static byte[] StartGamePacket(
            long entityId, long runtimeId, float x, float y, float z,
            int protocol, string serverName, int spawnX, int spawnY, int spawnZ)
        {
            return Wrap(StartGame, w =>
            {
                // --- 头部 ---
                w.ZigZag64(entityId);           // ActorUniqueID
                w.VarULong((ulong)runtimeId);   // ActorRuntimeID
                w.ZigZag32(1);                  // GameType = Creative(1)（和 Java 侧一致，方便先看地形）
                w.F32(x); w.F32(y); w.F32(z);   // Position
                w.F32(0f); w.F32(0f);           // Rotation（pitch, yaw）

                // --- LevelSettings（v582 主干 + v671/hardcore + v685 三串 + v818 ownerId）---
                w.I64(0L);                      // seed：writeLongLE，8 字节（v527 覆写）
                w.U16(0);                       // spawnBiomeType，short LE
                w.Str("");                      // customBiomeName
                w.ZigZag32(0);                  // dimensionId = overworld
                w.ZigZag32(1);                  // generatorId = 1（无限）
                w.ZigZag32(1);                  // levelGameType
                w.Bool(false);                  // hardcore（v671 插在这里）
                w.ZigZag32(1);                  // difficulty
                w.BlockPos(spawnX, spawnY, spawnZ);  // defaultSpawn
                w.Bool(true);                   // achievementsDisabled
                w.ZigZag32(0);                  // editorWorldType = NON_EDITOR
                w.Bool(false);                  // createdInEditor
                w.Bool(false);                  // exportedFromEditor
                w.ZigZag32(-1);                 // dayCycleStopTime（-1 = 不锁时间）
                w.ZigZag32(0);                  // eduEditionOffers
                w.Bool(false);                  // eduFeaturesEnabled
                w.Str("");                      // educationProductionId
                w.F32(0f);                      // rainLevel
                w.F32(0f);                      // lightningLevel
                w.Bool(false);                  // platformLockedContentConfirmed
                w.Bool(true);                   // multiplayerGame
                w.Bool(true);                   // broadcastingToLan
                w.ZigZag32(4);                  // xblBroadcastMode = InviteOnly? 取 FriendsOfFriends(4) 以免被拦
                w.ZigZag32(4);                  // platformBroadcastMode
                w.Bool(false);                  // commandsEnabled
                w.Bool(false);                  // texturePacksRequired
                w.VarUInt(0);                   // gamerules 数量
                w.I32(0);               // experiments 计数：writeIntLE，4 字节
                w.Bool(false);                  // experimentsPreviouslyToggled
                w.Bool(false);                  // bonusChestEnabled
                w.Bool(false);                  // startingWithMap
                w.ZigZag32(1);                  // defaultPlayerPermission = Member
                w.I32(4);                       // serverChunkTickRange，int32 LE
                w.Bool(false);                  // behaviorPackLocked
                w.Bool(false);                  // resourcePackLocked
                w.Bool(false);                  // fromLockedWorldTemplate
                w.Bool(false);                  // usingMsaGamertagsOnly
                w.Bool(false);                  // fromWorldTemplate
                w.Bool(false);                  // worldTemplateOptionLocked
                w.Bool(false);                  // onlySpawningV1Villagers
                w.Bool(false);                  // disablingPersonas
                w.Bool(false);                  // disablingCustomSkins
                w.Bool(false);                  // emoteChatMuted
                // 原版 Level::高度选择（RVA 0x5760C80）以 1.18.0 为界。
                // 基础版本必须与下发的 -64..319 主世界高度一致。
                w.Str(BeVersions.NameOf(protocol)); // BaseGameVersion，844 = 1.21.111
                w.I32(0);                       // limitedWorldWidth
                w.I32(0);                       // limitedWorldHeight
                w.Bool(false);                  // netherType
                w.Str("");                      // edu button name
                w.Str("");                      // edu link uri
                w.Bool(false);                  // forceExperimentalGameplay（optional，present=false 也写？见下）
                w.U8(0);                        // chatRestrictionLevel
                w.Bool(false);                  // disablingPlayerInteractions
                w.Str("");                      // v685 serverId
                w.Str("worldbox");              // v685 worldId
                w.Str("");                      // v685 scenarioId
                w.Str("");                      // v818 ownerId

                // --- 尾部 ---
                w.Str("worldbox");              // LevelId
                w.Str(serverName);              // LevelName
                w.Str("");                      // TemplateContentIdentity
                w.Bool(false);                  // IsTrial

                w.ZigZag32(40);                 // rewindHistorySize
                w.Bool(false);                  // MovementSettings.serverAuthoritativeBlockBreaking
                w.U64(0UL);                     // LevelCurrentTime
                w.ZigZag32(0);                  // EnchantmentSeed
                w.VarUInt(0);                    // BlockProperties：只用于自定义方块，不重注册原版方块
                w.Str("");                      // MultiplayerCorrelationId
                w.Bool(false);                  // inventoriesServerAuthoritative
                w.Str("WorldBox-McBridge");     // serverEngine
                // PlayerPropertyData：一个空的 TAG_Compound（网络 NBT）
                NbtTag(w, NbtCompound, "");
                w.U8(NbtEnd);
                w.I64(0L);                      // BlockRegistryChecksum
                w.Uuid(Guid.Empty);             // WorldTemplateId
                w.Bool(false);                  // ClientSideGenerationEnabled（v544）
                w.Bool(true);                   // 区块调色板使用原版方块状态哈希
                w.Bool(false);                  // TickDeathSystemsEnabled（v827）
                w.Bool(false);                  // NetworkPermissions.serverAuthSounds（v589）
            });
        }
    }
}
