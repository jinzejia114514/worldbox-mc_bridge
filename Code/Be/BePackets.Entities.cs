using System;

namespace WbMcBridge.Be
{
    public static partial class BePackets
    {
        // ---------------------------------------------------------------- 实体同步（844）

        /// <summary>
        /// AddActor（0x0D）。字段顺序取自 1.21.111 protocol.json 的 packet_add_entity：
        /// unique_id(zigzag64) runtime_id(varuint64) entity_type 位置 速度 朝向 pitch/yaw/head_yaw/body_yaw
        /// attributes metadata properties(ints, floats) links。属性和元数据都留空。
        /// </summary>
        public static byte[] AddActorPacket(long uniqueId, long runtimeId, string identifier,
            float x, float y, float z, float pitch, float yaw, float headYaw)
        {
            return Wrap(AddActor, w =>
            {
                w.ZigZag64(uniqueId);
                w.VarULong((ulong)runtimeId);
                w.Str(identifier);
                w.Vec3(x, y, z);
                w.Vec3(0f, 0f, 0f);
                w.F32(pitch);
                w.F32(yaw);
                w.F32(headYaw);
                w.F32(yaw);                     // body_yaw
                w.VarUInt(0);                   // attributes
                w.VarUInt(0);                   // metadata
                w.VarUInt(0);                   // properties.ints
                w.VarUInt(0);                   // properties.floats
                w.VarUInt(0);                   // links
            });
        }

        /// <summary>
        /// MoveActorAbsolute（0x12）：runtime_id、flags、位置、三个 byterot。
        /// 线序是 pitch / yaw / head_yaw（PocketMine 的 decodePayload 与 Cloudburst 的
        /// MoveEntityAbsoluteSerializer 都是先 pitch 再 yaw；protocol.json 里的 Rotation 把顺序写反了）。
        /// flags：1 on_ground，2 teleport。
        /// </summary>
        public static byte[] MoveActorAbsolutePacket(long runtimeId, float x, float y, float z,
            float pitch, float yaw, float headYaw, byte flags)
        {
            return Wrap(MoveActorAbsolute, w =>
            {
                w.VarULong((ulong)runtimeId);
                w.U8(flags);
                w.Vec3(x, y, z);
                w.U8(ByteRotation(pitch));
                w.U8(ByteRotation(yaw));
                w.U8(ByteRotation(headYaw));
            });
        }

        public static byte[] RemoveActorPacket(long uniqueId)
        {
            return Wrap(RemoveActor, w => w.ZigZag64(uniqueId));
        }

        /// <summary>ActorEvent（0x1B）：event 2 = hurt_animation，3 = death_animation。</summary>
        public static byte[] ActorEventPacket(long runtimeId, byte eventId, int data)
        {
            return Wrap(ActorEvent, w =>
            {
                w.VarULong((ulong)runtimeId);
                w.U8(eventId);
                w.ZigZag32(data);
            });
        }

        private static byte ByteRotation(float degrees)
        {
            int v = (int)Math.Round(degrees / 360f * 256f) % 256;
            if (v < 0)
            {
                v += 256;
            }
            return (byte)v;
        }
    }
}
