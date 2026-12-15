using System;

namespace WbMcBridge.Be
{
    public static partial class BePackets
    {
        // ---------------------------------------------------------------- UpdateAbilities 844

        // 能力位，顺序见 gophertunnel minecraft/protocol/ability.go。
        private const uint AbilityBuild = 1u << 0;
        private const uint AbilityMine = 1u << 1;
        private const uint AbilityDoorsAndSwitches = 1u << 2;
        private const uint AbilityOpenContainers = 1u << 3;
        private const uint AbilityAttackPlayers = 1u << 4;
        private const uint AbilityAttackMobs = 1u << 5;
        private const uint AbilityFlying = 1u << 9;
        private const uint AbilityMayFly = 1u << 10;
        private const uint AbilityInstantBuild = 1u << 11;
        private const uint AbilityFlySpeed = 1u << 13;
        private const uint AbilityWalkSpeed = 1u << 14;
        private const uint AbilityVerticalFlySpeed = 1u << 19;

        /// <summary>创造模式基础层：能挖能放、能攻击、允许飞。</summary>
        private const uint CreativeBaseAbilities =
            AbilityBuild | AbilityMine | AbilityDoorsAndSwitches | AbilityOpenContainers
            | AbilityAttackPlayers | AbilityAttackMobs | AbilityMayFly | AbilityInstantBuild
            | AbilityFlySpeed | AbilityWalkSpeed | AbilityVerticalFlySpeed;

        /// <summary>
        /// 是否允许创造模式飞行。默认开；留这个开关只是为了排查时能一键关掉对照。
        /// </summary>
        public static bool AllowFlight = true;

        /// <summary>
        /// UpdateAbilities(0xBB)。
        ///
        /// **关键：`abilitiesSet` 和 `abilityValues` 是两个不同的位集。**
        /// `abilitiesSet` = 这一层"支持哪些能力"（有没有这个开关），
        /// `abilityValues` = 每个能力"当前开还是关"。
        ///
        /// 两个位集不能用同一个掩码：发 `flying=false` 时如果把 Flying 位从 abilitiesSet 里也删掉，
        /// 客户端会认为这一层根本没有 flying 能力，于是**不会把飞行改回 false**，自己停在飞行态，
        /// 表现就是解除飞行后一直无重力、慢慢往上飘。
        /// 所以 Flying 始终留在 abilitiesSet 里，只在 abilityValues 里跟着状态开关。
        ///
        /// AbilityLayer 的线格式是固定小端：u16 层类型、u32 能力集、u32 值集、
        /// flySpeed、**verticalFlySpeed**、walkSpeed。少写 verticalFlySpeed 会让客户端
        /// 整条能力表作废（不是只错层）。
        /// </summary>
        /// <summary>全部 20 个能力都允许（对齐 Dragonfly 的 `AbilityCount - 1`）。</summary>
        private const uint AllAbilities = (1u << 20) - 1u;

        /// <summary>
        /// 能力集/值集。allowed（集合）按 Dragonfly 的做法给全量，
        /// enabled（值集）才是实际状态——客户端据此决定哪些能力"能切"、哪些"当前为真"。
        /// </summary>
        private static void AbilitySets(bool flying, out uint set, out uint values)
        {
            set = AllAbilities;
            values = CreativeBaseAbilities | (flying ? AbilityFlying : 0u);
            if (!AllowFlight)
            {
                set &= ~(AbilityMayFly | AbilityFlying);
                values &= ~(AbilityMayFly | AbilityFlying);
            }
        }

        public static byte[] UpdateAbilitiesPacket(bool flying)
        {
            uint set, values;
            AbilitySets(flying, out set, out values);
            return Wrap(UpdateAbilities, w => WriteAbilityBody(w, set, values));
        }

        /// <summary>
        /// SetPlayerGameType(0x3E)：本地玩家的游戏模式。切飞行时必须先发这个，
        /// 再发能力表——Dragonfly 的 SendGameMode 就是这个顺序。
        /// </summary>
        public static byte[] SetPlayerGameTypePacket(int gameType)
        {
            return Wrap(SetPlayerGameType, w => w.ZigZag32(gameType));
        }

        /// <summary>SetDefaultGameType(105)：世界的默认游戏模式。</summary>
        public static byte[] SetDefaultGameTypePacket(int gameType)
        {
            return Wrap(SetDefaultGameType, w => w.ZigZag32(gameType));
        }

        /// <summary>
        /// MovePlayer(0x13)。字段按 1.21.111 的 packet_move_player：
        /// varint runtimeId、vec3f 位置（眼睛高度）、pitch、yaw、headYaw、
        /// u8 mode（0 normal / 2 teleport）、bool onGround、varint 骑乘 id、varint64 tick。
        /// 服务端权威移动下这条能把玩家"放"到指定位置。
        /// </summary>
        public static byte[] MovePlayerPacket(int runtimeId, float x, float y, float z,
            float pitch, float yaw, bool onGround)
        {
            return Wrap(MovePlayer, w =>
            {
                w.VarUInt((uint)runtimeId);
                w.F32(x);
                w.F32(y);
                w.F32(z);
                w.F32(pitch);
                w.F32(yaw);
                w.F32(yaw);         // headYaw
                w.U8(0);            // mode = normal
                w.Bool(onGround);
                w.VarUInt(0);       // ridden runtime id
                w.VarULong(0);      // tick
            });
        }

        /// <summary>
        /// 能力层的公共包体（protocol.json 的 packet_update_abilities）：
        /// li64 目标 id、u8 玩家权限、u8 命令权限、u8 层数，
        /// 每层 lu16 类型、lu32 能力集、lu32 值集、lf32 三个速度。
        /// 注意层数是 u8（array countType），不是 varuint。
        /// </summary>
        private static void WriteAbilityBody(BeWriter w, uint set, uint values)
        {
            w.I64(1L);              // 目标 actor unique id，必须等于 StartGame 里的 1
            w.U8(1);                // permission_level = member
            w.U8(0);                // command_permission = normal
            w.U8(1);                // 能力层数
            w.U16(1);               // 层类型 = base
            w.U32(set);             // 能力集：这一层支持哪些能力
            w.U32(values);          // 值集：对应位为 1 表示该项当前为真/速度值生效
            w.F32(0.05f);           // flySpeed（原版默认 0.05，不是倍率）
            w.F32(1f);              // verticalFlySpeed（纵向，默认 1）
            w.F32(0.1f);            // walkSpeed（默认 0.1，客户端会转成 movement speed 属性）
        }
    }
}
