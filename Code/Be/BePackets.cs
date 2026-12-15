using System;
using System.Collections.Generic;
using WbMcBridge.Be.RakNet;

namespace WbMcBridge.Be
{
    /// <summary>
    /// Bedrock 登录与开局包。
    ///
    /// **所有字段顺序都来自 CloudburstMC/Protocol 的 <c>3.0</c> 分支**（本地副本在
    /// <c>_projects/bedrock-ref/</c>），v844 对应的序列化器继承链：
    /// <code>
    /// StartGame: v827 → v818 → v776 → v685 → v671 → v589 → v582 → v567 → v544 → … → v291
    /// LevelChunk: v649 → v486 → v361
    /// NetworkSettings: v554 → v388      Login: v818 → v291
    /// </code>
    /// 不是照 wiki 猜的：wiki 的包表是按协议 2225 写的，和 844 不同。
    /// </summary>
    public static partial class BePackets
    {
        // ---------------------------------------------------------------- 包 id
        public const int Login = 0x01;
        public const int PlayStatus = 0x02;
        public const int Disconnect = 0x05;
        public const int ResourcePacksInfo = 0x06;
        public const int ResourcePackStack = 0x07;
        public const int ResourcePackClientResponse = 0x08;
        public const int Text = 0x09;
        public const int SetTime = 0x0A;
        public const int SetSpawnPosition = 0x2B;
        public const int SetCommandsEnabled = 0x3B;
        public const int SetDifficulty = 0x3C;
        public const int AvailableActorIdentifiers = 0x77;
        public const int BiomeDefinitionList = 0x7A;
        public const int CreativeContent = 0x91;
        public const int PacketViolationWarning = 0x9C;
        // 0x48 GameRulesChanged：844 换了二进制格式，客户端里写着
        //   "GameRulesChangedPacketData had its binary format reworked and should NOT use
        //    legacy read/write anymore"（GameRulesChangedPacket.cpp），手写字节会被拒，不发。
        public const int ItemRegistry = 0xA2; // 844 原版物品运行时 ID 与组件
        public const int StartGame = 0x0B;
        public const int LevelChunk = 0x3A;
        /// <summary>
        /// UpdateBlock。844 的字段是：Block Position | Block Runtime ID | Flags | Layer。
        /// 包 id 21（0x15），与 LevelChunk 的 58 同源。
        /// </summary>
        public const int UpdateBlock = 0x15;
        public const int RequestChunkRadius = 0x45;
        public const int ChunkRadiusUpdated = 0x46;
        public const int SetLocalPlayerAsInitialized = 0x71;
        public const int NetworkChunkPublisherUpdate = 0x79;
        public const int ClientCacheStatus = 0x81;      // 客户端 → 服务端（Cloudburst 注册在 129）
        public const int NetworkSettings = 0x8F;
        public const int RequestNetworkSettings = 0xC1;
        public const int ServerboundLoadingScreen = 0x138;
        public const int PlayerAuthInput = 0x90;
        public const int MovePlayer = 0x13;
        public const int AddActor = 0x0D;
        public const int RemoveActor = 0x0E;
        public const int MoveActorAbsolute = 0x12;
        public const int ActorEvent = 0x1B;
        public const int InventoryTransaction = 0x1E;
        public const int UpdateAbilities = 0xBB;
        /// <summary>
        /// RequestAbility（客户端请求改某项能力）。id 来自 1.21.111 的 protocol.json：
        /// 184 = request_ability，187 = update_abilities。
        /// 字段：ability zigzag32、value_type u8(1=bool,2=float)、bool_value、float_val。
        /// </summary>
        public const int RequestAbility = 0xB8;
        /// <summary>
        /// SetPlayerGameType：本地玩家的游戏模式（id 62）。
        /// 切飞行时必须**先发这个再发能力表**——Dragonfly 的 SendGameMode 就是
        /// `SetPlayerGameType` + `SendAbilities`，只发能力表客户端不会重新应用移动模式。
        /// </summary>
        public const int SetPlayerGameType = 0x3E;
        /// <summary>
        /// UpdateAttributes(0x1D)：玩家属性。
        ///
        /// Geyser 的 `SessionPlayerEntity.resetAttributes()` 会单独发一条 movement speed：
        /// `GeyserAttributeType.MOVEMENT_SPEED("minecraft:movement_speed", "minecraft:movement", 0f, 1024f, 0.1f)`。
        /// 不发这条时客户端用自己的默认值，地面移动速度会明显偏快。
        ///
        /// 包体（protocol.json 的 packet_update_attributes）：
        /// varint64 运行时 id、PlayerAttributes 数组、varint64 tick；
        /// 每项：min f32、max f32、current f32、default_min f32、default_max f32、
        /// default f32、name 字符串、modifiers 数组。
        /// </summary>
        public static byte[] MovementAttributePacket(ulong runtimeId, float value)
        {
            return Wrap(UpdateAttributes, w =>
            {
                w.VarULong(runtimeId);
                w.VarUInt(1);                       // 属性数量
                w.F32(0f);                          // min
                w.F32(1024f);                       // max
                w.F32(value);                       // current
                w.F32(0f);                          // default_min
                w.F32(1024f);                       // default_max
                w.F32(0.1f);                        // default
                w.Str("minecraft:movement");        // Geyser 用的就是这个 Bedrock 名
                w.VarUInt(0);                       // modifiers
                w.VarULong(0);                      // tick
            });
        }

        /// <summary>SetDefaultGameType：世界的默认游戏模式（id 105）</summary>
        public const int SetDefaultGameType = 0x69;
        /// <summary>SetEntityData：实体元数据（id 39）</summary>
        public const int SetEntityData = 0x27;

        // MetadataFlags1 的位号（1.21.111 protocol.json）：
        // 21 = can_fly、48 = has_collision、49 = affected_by_gravity。
        private const ulong MetaFlagCanFly = 1UL << 21;
        private const ulong MetaFlagHasCollision = 1UL << 48;
        private const ulong MetaFlagGravity = 1UL << 49;

        /// <summary>
        /// 玩家实体的元数据：只发 flags。
        ///
        /// **`affected_by_gravity` 必须显式置位**，否则客户端按"没有重力"处理：
        /// 人不会落地、停下来就一直悬浮/缓慢上飘，切飞行也没有任何物理变化。
        ///
        /// **`can_fly` 不要给玩家置位**：它是实体层面的"这个生物会飞"（蝙蝠、鹦鹉那种），
        /// 置上之后客户端会按飞行那套处理地面移动和 FOV——表现就是地面速度极快、视角变宽。
        /// 玩家的飞行权限只由能力表的 may_fly / flying 决定。
        ///
        /// 包体（protocol.json 的 packet_set_entity_data）：
        /// varint64 运行时 id、varint 条目数、每项 varint key + varint type + 值、
        /// EntityProperties（两个 varint 计数）、varint64 tick。
        /// key=flags 时值类型固定是 MetadataFlags1（zigzag64 位集），type 仍要写 7(long)。
        /// </summary>
        public static byte[] PlayerEntityDataPacket(ulong runtimeId)
        {
            ulong flags = MetaFlagHasCollision | MetaFlagGravity;
            return Wrap(SetEntityData, w =>
            {
                w.VarULong(runtimeId);
                w.VarUInt(1);                 // metadata 条目数
                w.VarUInt(0);                 // key = flags
                w.VarUInt(7);                 // type = long
                w.ZigZag64((long)flags);
                w.VarUInt(0);                 // properties.ints
                w.VarUInt(0);                 // properties.floats
                w.VarULong(0);                // tick
            });
        }
        public const int UpdateAttributes = 0x1D;

        /// <summary>PlayStatus 的取值（Cloudburst PlayStatusPacket.Status 的声明顺序）</summary>
        public const int StatusLoginSuccess = 0;
        public const int StatusPlayerSpawn = 3;

        // ---------------------------------------------------------------- 组包

        /// <summary>把一个包体加上头，塞进批次里（RakNet 需要 0xFE 前缀）</summary>
        public static byte[] Batch(bool prefixed, params byte[][] packets)
        {
            return BeBatch.Encode(new List<byte[]>(packets), prefixed ? BeBatch.AlgoDeflate : BeBatch.AlgoNone, true, prefixed);
        }

        private static byte[] Wrap(int id, Action<BeWriter> body)
        {
            var w = new BeWriter(256);
            w.VarUInt(BeBatch.PackHeader(id, 0, 0));
            body(w);
            return w.ToArray();
        }

        /// <summary>RequestNetworkSettings 的应答：<c>[v388 部分] + uint16 LE 算法 + bool 限流 + byte 阈值 + float LE 系数</c></summary>
        public static byte[] NetworkSettingsPacket(int threshold)
        {
            return Wrap(NetworkSettings, w =>
            {
                w.U16((ushort)threshold);   // v388: 压缩阈值，short LE
                w.U16(0);                   // v554: 算法 ZLIB=0
                w.Bool(false);              // 限流开关
                w.U8(0);                    // 限流阈值
                w.F32(0f);                  // 限流系数
            });
        }

        /// <summary>PlayStatus：<c>int32 BE 状态序号</c></summary>
        public static byte[] PlayStatusPacket(int status)
        {
            return Wrap(PlayStatus, w =>
            {
                w.U8((byte)(status >> 24));
                w.U8((byte)(status >> 16));
                w.U8((byte)(status >> 8));
                w.U8((byte)status);
            });
        }

        /// <summary>
        /// ResourcePacksInfo(0x06)，844 = Cloudburst v818 链
        /// （v291 → v729 → v748 → v766 → v818）：
        /// forcedToAccept / hasAddonPacks / scriptingEnabled / vibrantVisualsForceDisabled(v818)
        /// / worldTemplateId(uuid) / worldTemplateVersion(str) / 资源包表(shortLE 计数)。
        /// 只发空资源包表，所以最后是 0。
        /// </summary>
        public static byte[] ResourcePacksInfoPacket()
        {
            return Wrap(ResourcePacksInfo, w =>
            {
                w.Bool(false);              // forcedToAccept
                w.Bool(false);              // hasAddonPacks
                w.Bool(false);              // scriptingEnabled
                w.Bool(false);              // vibrantVisualsForceDisabled（v818 加的，别漏）
                w.Uuid(Guid.Empty);         // worldTemplateId
                w.Str("");                  // worldTemplateVersion
                w.U16(0);                   // 资源包数量：writeShortLE
            });
        }

        /// <summary>
        /// ResourcePackStack(0x07)。
        ///
        /// 字段顺序是：版本串 → experiments 计数 → 两个包列表。
        /// 总长度相同不代表字段顺序正确，顺序反了客户端会静默不认。
        /// </summary>
        public static byte[] ResourcePackStackPacket(int protocol)
        {
            string version = BeVersions.NameOf(protocol);
            return Wrap(ResourcePackStack, w =>
            {
                w.Bool(false);              // forcedToAccept
                w.VarUInt(0);               // behaviorPacks：writeArray = varuint 计数 + 条目
                w.VarUInt(0);               // resourcePacks
                w.Str(version);             // base game version
                w.I32(0);                   // experiments：writeIntLE 计数
                w.Bool(false);              // experimentsPreviouslyToggled
                w.Bool(false);              // hasEditorPacks
            });
        }

        /// <summary>Disconnect(v712)：zigzag reason + messageSkipped + 两个串</summary>
        public static byte[] DisconnectPacket(string reason)
        {
            return Wrap(Disconnect, w =>
            {
                w.ZigZag32(0);      // reason：zigzag varint（v712）
                w.Bool(false);      // messageSkipped=false，后面才有两个串
                w.Str(reason);      // kickMessage
                w.Str(reason);      // filteredMessage
            });
        }

        public static byte[] SetTimePacket(long time)
        {
            return Wrap(SetTime, w => w.ZigZag32((int)time));
        }

        public static byte[] ChunkRadiusUpdatedPacket(int radius)
        {
            return Wrap(ChunkRadiusUpdated, w => w.ZigZag32(radius));
        }

        /// <summary>
        /// 单方块更新。用来把 WorldBox 的地形改动"补丁式"推给客户端：
        /// 客户端只重建受影响的子区块网格，不像整列 LevelChunk 那样把整列拆掉重来（就是闪的来源）。
        ///
        /// BlockPos 的 y 是 **unsigned varint**，x/z 是 zigzag；
        /// Block Runtime ID 这里按 **unsigned varint** 写（和区块调色板里的 zigzag 编码不同，
        /// 两个包各自这么定义，别混）。
        /// </summary>
        public static byte[] UpdateBlockPacket(int x, int y, int z, int blockHash, uint flags, uint layer)
        {
            return Wrap(UpdateBlock, w =>
            {
                w.ZigZag32(x);
                w.VarUInt((uint)y);
                w.ZigZag32(z);
                w.VarUInt((uint)blockHash);
                w.VarUInt(flags);
                w.VarUInt(layer);
            });
        }

        /// <summary>NetworkChunkPublisherUpdate：Vector3i + varuint 半径 + savedChunks(int32 LE 计数)</summary>
        public static byte[] NetworkChunkPublisherUpdatePacket(int x, int y, int z, int radius)
        {
            return Wrap(NetworkChunkPublisherUpdate, w =>
            {
                // Vector3i：三轴全 zigzag（不是 BlockPosition，y 不是无符号）
                w.ZigZag32(x); w.ZigZag32(y); w.ZigZag32(z);
                w.VarUInt((uint)radius);    // radius 是 varuint
                w.U32(0);                   // savedChunks 数量：writeArray 的 count 用 writeIntLE
            });
        }

        /// <summary>SetSpawnPosition(v407)：spawnType + BlockPos + dimension + BlockPos</summary>
        public static byte[] SetSpawnPositionPacket(int x, int y, int z)
        {
            return Wrap(SetSpawnPosition, w =>
            {
                w.ZigZag32(0);          // spawnType = PLAYER
                w.BlockPos(x, y, z);    // blockPosition
                w.ZigZag32(0);          // dimension = overworld
                w.BlockPos(x, y, z);    // spawnPosition
            });
        }

        /// <summary>SetDifficulty(v291)：varuint difficulty</summary>
        public static byte[] SetDifficultyPacket(int difficulty)
        {
            return Wrap(SetDifficulty, w => w.VarUInt((uint)difficulty));
        }

        /// <summary>SetCommandsEnabled(v291)：bool</summary>
        public static byte[] SetCommandsEnabledPacket(bool enabled)
        {
            return Wrap(SetCommandsEnabled, w => w.Bool(enabled));
        }

        /// <summary>
        /// AvailableActorIdentifiers(v313)：一个 NBT compound，里面必须有 <c>idlist</c>。
        ///
        /// 客户端 <c>AvailableActorIdentifiersPacket.cpp:84</c> 是这个写法：
        /// <code>
        ///   assert tag.contains("idlist");          // 失败消息 "Tag missing idlist"
        ///   ... 失败后 mov dword ptr [0], 0xdeadc0de
        /// </code>
        /// 每个元素的键在 .rdata 里都有：<c>id</c> / <c>is_spawnable</c> / <c>is_summonable</c>
        /// / <c>runtime_identifier</c>。
        /// </summary>
        public static byte[] AvailableActorIdentifiersPacket()
        {
            return AvailableActorIdentifiersPacket(DefaultActorIds);
        }

        public static byte[] AvailableActorIdentifiersPacket(string[] ids)
        {
            if (ids == null)
            {
                ids = EmptyIds;
            }
            return Wrap(AvailableActorIdentifiers, w =>
            {
                NbtTag(w, NbtCompound, "");             // 根 compound
                NbtTag(w, NbtList, "idlist");
                w.U8(NbtCompound);                      // 元素类型
                w.ZigZag32(ids.Length);                // 网络 NBT 的 TAG_List 长度
                for (int i = 0; i < ids.Length; i++)
                {
                    string id = ids[i];
                    NbtTag(w, NbtString, "id");
                    NbtName(w, id);
                    NbtTag(w, NbtByte, "is_spawnable");
                    w.U8(1);
                    NbtTag(w, NbtByte, "is_summonable");
                    w.U8(1);
                    NbtTag(w, NbtString, "runtime_identifier");
                    NbtName(w, id);
                    w.U8(NbtEnd);                       // 元素 compound 结束
                }
                w.U8(NbtEnd);                           // 根 compound 结束
            });
        }

        // ---------------------------------------------------------------- NBT 小工具
        //
        // Bedrock 网络 NBT：字符串用 VarUInt 字节数，TAG_Int 和列表长度用 ZigZag VarInt。

        private const byte NbtEnd = 0;
        private const byte NbtByte = 1;
        private const byte NbtString = 8;
        private const byte NbtList = 9;
        private const byte NbtCompound = 10;

        private static readonly string[] EmptyIds = new string[0];

        private static void NbtName(BeWriter w, string s)
        {
            w.Str(s);
        }

        private static void NbtTag(BeWriter w, byte type, string name)
        {
            w.U8(type);
            NbtName(w, name);
        }

        /// <summary>
        /// 下发的实体标识表，**直接等于客户端自带的原版实体定义集合**。
        ///
        /// 内容必须与客户端认的 identifier 完全一致，共 125 条，表跟着原版资源包的实体定义走。
        /// 手挑容易混进不存在的 id（例如 <c>minecraft:evoker</c> 的真实 id 是
        /// <c>evocation_illager</c>，以及 <c>minecraft:item</c>），客户端碰到不认识的 id
        /// 会整包解析失败，表现为不崩但报错断开。
        /// </summary>
        public static readonly string[] DefaultActorIds = new string[]
        {
            "minecraft:agent", "minecraft:allay", "minecraft:area_effect_cloud", "minecraft:armadillo",
            "minecraft:armor_stand", "minecraft:arrow", "minecraft:axolotl", "minecraft:balloon",
            "minecraft:bat", "minecraft:bee", "minecraft:blaze", "minecraft:boat",
            "minecraft:bogged", "minecraft:breeze", "minecraft:breeze_wind_charge_projectile", "minecraft:camel",
            "minecraft:cat", "minecraft:cave_spider", "minecraft:chest_boat", "minecraft:chest_minecart",
            "minecraft:chicken", "minecraft:cod", "minecraft:command_block_minecart", "minecraft:copper_golem",
            "minecraft:cow", "minecraft:creaking", "minecraft:creeper", "minecraft:dolphin",
            "minecraft:donkey", "minecraft:dragon_fireball", "minecraft:drowned", "minecraft:egg",
            "minecraft:elder_guardian", "minecraft:ender_crystal", "minecraft:ender_dragon", "minecraft:ender_pearl",
            "minecraft:enderman", "minecraft:endermite", "minecraft:evocation_illager", "minecraft:eye_of_ender_signal",
            "minecraft:fireball", "minecraft:fireworks_rocket", "minecraft:fishing_hook", "minecraft:fox",
            "minecraft:frog", "minecraft:ghast", "minecraft:glow_squid", "minecraft:goat",
            "minecraft:guardian", "minecraft:happy_ghast", "minecraft:hoglin", "minecraft:hopper_minecart",
            "minecraft:horse", "minecraft:husk", "minecraft:ice_bomb", "minecraft:iron_golem",
            "minecraft:lightning_bolt", "minecraft:lingering_potion", "minecraft:llama", "minecraft:llama_spit",
            "minecraft:magma_cube", "minecraft:minecart", "minecraft:mooshroom", "minecraft:mule",
            "minecraft:npc", "minecraft:ocelot", "minecraft:ominous_item_spawner", "minecraft:panda",
            "minecraft:parrot", "minecraft:phantom", "minecraft:pig", "minecraft:piglin",
            "minecraft:piglin_brute", "minecraft:pillager", "minecraft:player", "minecraft:polar_bear",
            "minecraft:pufferfish", "minecraft:rabbit", "minecraft:ravager", "minecraft:salmon",
            "minecraft:sheep", "minecraft:shulker", "minecraft:shulker_bullet", "minecraft:silverfish",
            "minecraft:skeleton", "minecraft:skeleton_horse", "minecraft:slime", "minecraft:small_fireball",
            "minecraft:sniffer", "minecraft:snow_golem", "minecraft:snowball", "minecraft:spider",
            "minecraft:splash_potion", "minecraft:squid", "minecraft:stray", "minecraft:strider",
            "minecraft:tadpole", "minecraft:thrown_trident", "minecraft:tnt", "minecraft:tnt_minecart",
            "minecraft:trader_llama", "minecraft:tripod_camera", "minecraft:tropicalfish", "minecraft:turtle",
            "minecraft:vex", "minecraft:villager", "minecraft:villager_v2", "minecraft:vindicator",
            "minecraft:wandering_trader", "minecraft:warden", "minecraft:wind_charge_projectile", "minecraft:witch",
            "minecraft:wither", "minecraft:wither_skeleton", "minecraft:wither_skull", "minecraft:wither_skull_dangerous",
            "minecraft:wolf", "minecraft:xp_bottle", "minecraft:xp_orb", "minecraft:zoglin",
            "minecraft:zombie", "minecraft:zombie_horse", "minecraft:zombie_pigman", "minecraft:zombie_villager",
            "minecraft:zombie_villager_v2",
        };

        /// <summary>
        /// BiomeDefinitionList(v800 外层 + v827 的 id + v844 的定义体)：
        /// <c>varuint 数量</c>，每条 <c>u16LE 名字索引</c> + 定义体；最后 <c>varuint 字符串数</c> + 各字符串。
        /// 定义体 = id(i16LE，-1 表示不在此包里分配 ID) + 5 个 f32LE + i32LE 颜色 + bool rain
        ///          + optional tags + optional chunkGenData。
        /// 原版 plains 在群系定义里不带 ID；区块仍用客户端内置的 plains ID 1。
        /// </summary>
        public static byte[] BiomeDefinitionListPacket()
        {
            return Wrap(BiomeDefinitionList, w =>
            {
                w.VarUInt(1);                       // 生物群系数量
                w.U16(0);                           // 名字在字符串表里的下标
                // v844 调用 v827 覆写：直接写 short LE（无 present bool）。
                w.I16(-1);                          // 原版群系不能在定义包里重分配显式 ID
                w.F32(0.8f);                        // temperature
                w.F32(0.4f);                        // downfall
                w.F32(0.3f);                        // foliageSnow
                w.F32(0.1f);                        // depth
                w.F32(0.05f);                       // scale
                w.I32(unchecked((int)0xFF4E8B4E));  // mapWaterColor (ARGB)
                w.Bool(true);                       // rain
                w.Bool(false);                      // tags 不存在
                w.Bool(false);                      // chunkGenData 不存在
                w.VarUInt(1);                       // 字符串表数量
                w.Str("plains");
            });
        }

        /// <summary>CreativeContent(v776)：物品表 + 分组表，都发空</summary>
        public static byte[] CreativeContentPacket()
        {
            return Wrap(CreativeContent, w =>
            {
                w.VarUInt(0);   // groups（v776 把 groups 放在 contents 之前）
                w.VarUInt(0);   // contents
            });
        }

    }
}