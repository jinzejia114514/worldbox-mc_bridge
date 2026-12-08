using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

/// <summary>
/// 生物相关的包体构造（1.21.1 / 协议 767）。
///
/// 全部字段顺序都是从客户端 jar 的字节码里读出来的，不是猜的：
///   add_entity        : VarInt id / UUID / VarInt typeId / double x,y,z / byte pitch,yaw,headYaw
///                       / VarInt data / short vx,vy,vz
///   set_entity_data   : VarInt id / 重复[ u8 序列化器 / VarInt 索引 / 值 ] / u8 0xFF 结束
///   teleport_entity   : VarInt id / double x,y,z / byte yaw,pitch / bool onGround
///   remove_entities   : VarInt 数量 / VarInt id × N
///
/// 元数据索引（Entity 的 defineId 顺序）：0 flags, 1 air, 2 custom_name, 3 custom_name_visible …
/// 序列化器编号（EntityDataSerializers 注册顺序）：6 = OPTIONAL_COMPONENT, 8 = BOOLEAN
/// </summary>
public static class McEntityBody
{
    // ---- clientbound play 包 id ----
    public const int PlayAddEntity = 1;
    public const int PlaySetEntityData = 88;
    public const int PlayRemoveEntities = 66;
    public const int PlayTeleportEntity = 112;

    /// <summary>1.21.1 entity_type 注册表里 minecraft:rabbit 的 id（fernrumc registries.json）</summary>
    public const int EntityTypeRabbit = 84;

    const int MetaCustomName = 2;
    const int MetaCustomNameVisible = 3;
    const int SerializerOptionalComponent = 6;
    const int SerializerBoolean = 8;
    const int MetadataTerminator = 0xFF;

    /// <summary>add_entity 包体</summary>
    public static byte[] AddEntity(int entityId, Guid uuid, int typeId,
        double x, double y, double z, float yaw, float pitch, float headYaw, int data)
    {
        var b = new MemoryStream(64);
        McWire.WriteVarInt(b, entityId);
        McWire.WriteUuid(b, uuid);
        McWire.WriteVarInt(b, typeId);
        McWire.WriteDouble(b, x);
        McWire.WriteDouble(b, y);
        McWire.WriteDouble(b, z);
        b.WriteByte((byte)Angle(pitch));
        b.WriteByte((byte)Angle(yaw));
        b.WriteByte((byte)Angle(headYaw));
        McWire.WriteVarInt(b, data);
        WriteShort(b, 0);           // 速度：0
        WriteShort(b, 0);
        WriteShort(b, 0);
        return b.ToArray();
    }

    /// <summary>
    /// set_entity_data：设自定义名字 + 名字可见（原版就会在头顶画命名牌）。
    ///
    /// 每条元数据的字段顺序照 `SynchedEntityData$DataValue.write` 的字节码来：
    ///   writeByte(id)                  ← metadata 索引（u8）
    ///   writeVarInt(serializerId)      ← 序列化器编号（**VarInt**）
    ///   serializer.encode(ops, buf, v) ← 值
    ///
    /// OPTIONAL_COMPONENT 的 codec 是 `ByteBufCodecs.optional(TRUSTED_STREAM_CODEC)`
    /// （见 `ByteBufCodecs$20`：writeBoolean(isPresent) 然后是值），
    /// 值本身是 {"text":"..."} 的 NBT 文本组件。
    /// 所以名字这一条是：02 06 01 &lt;NBT&gt;
    /// </summary>
    public static byte[] SetName(int entityId, string name)
    {
        var b = new MemoryStream(64);
        McWire.WriteVarInt(b, entityId);

        b.WriteByte(MetaCustomName);                 // 索引
        McWire.WriteVarInt(b, SerializerOptionalComponent);
        b.WriteByte(1);                              // Optional.present
        WriteTextComponent(b, name);

        b.WriteByte(MetaCustomNameVisible);           // 索引
        McWire.WriteVarInt(b, SerializerBoolean);
        b.WriteByte(1);                              // true

        b.WriteByte(MetadataTerminator);
        return b.ToArray();
    }

    /// <summary>teleport_entity 包体</summary>
    public static byte[] Teleport(int entityId, double x, double y, double z, float yaw, float pitch)
    {
        var b = new MemoryStream(32);
        McWire.WriteVarInt(b, entityId);
        McWire.WriteDouble(b, x);
        McWire.WriteDouble(b, y);
        McWire.WriteDouble(b, z);
        b.WriteByte((byte)Angle(yaw));
        b.WriteByte((byte)Angle(pitch));
        b.WriteByte(0);                     // onGround
        return b.ToArray();
    }

    /// <summary>remove_entities 包体</summary>
    public static byte[] RemoveEntities(IList<int> ids)
    {
        var b = new MemoryStream(8 + ids.Count * 3);
        McWire.WriteVarInt(b, ids.Count);
        for (int i = 0; i < ids.Count; i++)
        {
            McWire.WriteVarInt(b, ids[i]);
        }
        return b.ToArray();
    }

    // ------------------------------------------------------------------

    /// <summary>TAG_Compound { text: "..." }</summary>
    private static void WriteTextComponent(Stream s, string text)
    {
        s.WriteByte(10);                            // TAG_Compound
        s.WriteByte(8);                             // TAG_String
        WriteShort(s, 4);
        s.WriteByte((byte)'t');
        s.WriteByte((byte)'e');
        s.WriteByte((byte)'x');
        s.WriteByte((byte)'t');
        byte[] utf = Encoding.UTF8.GetBytes(text ?? "");
        WriteShort(s, utf.Length);
        s.Write(utf, 0, utf.Length);
        s.WriteByte(0);                             // TAG_End
    }

    /// <summary>角度（度）→ 1/256 圈</summary>
    private static int Angle(float degrees)
    {
        int a = (int)(degrees * 256f / 360f) & 0xFF;
        return a;
    }

    private static void WriteShort(Stream s, int v)
    {
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }
}
