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
    /// <summary>clientbound damage_event（0x1a）；客户端的 Entity.handleDamageEvent 会闪红并播放受伤音效。</summary>
    public const int PlayDamageEvent = 26;
    /// <summary>clientbound sound_entity_effect（0x67）；给 interaction 实体补原版受伤音效。</summary>
    public const int PlaySoundEntity = 103;
    /// <summary>clientbound sound_effect（0x68）；给没有 LiveView 插件的客户端兜底播报生物声音。</summary>
    public const int PlaySoundEffect = 104;
    public const int PlaySetEntityData = 88;
    public const int PlayRemoveEntities = 66;
    public const int PlayTeleportEntity = 112;
    /// <summary>rel_entity_move：只发位置（相对上一次的位移）</summary>
    public const int PlayMoveEntityPos = 46;
    /// <summary>entity_move_look：位置 + 朝向</summary>
    public const int PlayMoveEntityPosRot = 47;
    /// <summary>entity_look：只有朝向</summary>
    public const int PlayMoveEntityRot = 48;
    /// <summary>entity_head_rotation：头部朝向（不发给客户端的话头会一直朝着出生方向）</summary>
    public const int PlayRotateHead = 72;
    /// <summary>hurt_animation：受击动画（客户端 animateHurt → hurtTime=10，红色闪烁 + 后仰）</summary>
    public const int PlayHurtAnimation = 36;
    /// <summary>entity_status：实体状态事件（2 受伤音效 / 3 死亡）</summary>
    public const int PlayEntityEvent = 31;

    /// <summary>相对位移的单位：1/4096 格（<c>VecDeltaCodec</c> 的 TRUNCATION_STEPS）</summary>
    public const double PosSteps = 4096.0;

    /// <summary>单轴能塞进 short 的上限，约 7.8 格；超过就得用 teleport 重设基准</summary>
    public const double PosMaxStep = 32000.0 / PosSteps;

    const int MetaCustomName = 2;
    const int MetaCustomNameVisible = 3;
    /// <summary>set_entity_data 的 serializer 编号（EntityDataSerializers 注册顺序，从 0 数起）</summary>
    const int SerializerOptionalComponent = 6;
    const int SerializerFloat = 3;
    const int SerializerBoolean = 8;
    /// <summary>
    /// VILLAGER_DATA：写三个 varint（biome 类型 / 职业 / 等级）。
    /// 编号是 `EntityDataSerializers` 里 `registerSerializer` 的序号：
    /// BYTE 0 INT 1 LONG 2 FLOAT 3 STRING 4 COMPONENT 5 OPTIONAL_COMPONENT 6 ITEM_STACK 7
    /// BOOLEAN 8 ROTATIONS 9 BLOCK_POS 10 OPTIONAL_BLOCK_POS 11 DIRECTION 12 OPTIONAL_UUID 13
    /// BLOCK_STATE 14 OPTIONAL_BLOCK_STATE 15 COMPOUND_TAG 16 PARTICLE 17 PARTICLES 18 **VILLAGER_DATA 19**。
    /// 写成 20 会被客户端当成 OPTIONAL_UNSIGNED_INT 去解析，字节对不上 → 客户端直接断线。
    /// </summary>
    const int SerializerVillagerData = 19;
    const int MetadataTerminator = 0xFF;

    /// <summary>
    /// 元数据索引。沿类的继承链数 defineId 的顺序：
    /// Entity 0..7（8 条）→ LivingEntity 8..14（7 条）→ Mob 15 → AgeableMob 16（幼年标记）
    /// → AbstractVillager 17（不高兴计数器）→ Villager 18（村民外观）。
    /// </summary>
    const int MetaBaby = 16;
    const int MetaVillagerData = 18;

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
        b.WriteByte(1);                     // onGround
        return b.ToArray();
    }

    /// <summary>
    /// entity_move_look 包体：位置（相对上一次的位移，1/4096 格）+ 朝向。
    ///
    /// 客户端 `handleMoveEntity` 会用 `VecDeltaCodec` 把位移加回上一次的基准位置，
    /// 所以这里的 <paramref name="dx"/> 等是**增量**，不是绝对坐标。
    /// 位移全为 0 时客户端会直接返回基准位置（见 `VecDeltaCodec.decode`）。
    /// </summary>
    public static byte[] MoveEntityPosRot(int entityId, int dx, int dy, int dz, float yaw, float pitch)
    {
        var b = new MemoryStream(16);
        McWire.WriteVarInt(b, entityId);
        WriteShort(b, dx);
        WriteShort(b, dy);
        WriteShort(b, dz);
        b.WriteByte((byte)Angle(yaw));
        b.WriteByte((byte)Angle(pitch));
        b.WriteByte(1);                     // onGround：贴着地走，不然客户端当成在坠落
        return b.ToArray();
    }

    /// <summary>rel_entity_move 包体：只有位置</summary>
    public static byte[] MoveEntityPos(int entityId, int dx, int dy, int dz)
    {
        var b = new MemoryStream(12);
        McWire.WriteVarInt(b, entityId);
        WriteShort(b, dx);
        WriteShort(b, dy);
        WriteShort(b, dz);
        b.WriteByte(1);                     // onGround
        return b.ToArray();
    }

    /// <summary>entity_look 包体：只有朝向</summary>
    public static byte[] MoveEntityRot(int entityId, float yaw, float pitch)
    {
        var b = new MemoryStream(8);
        McWire.WriteVarInt(b, entityId);
        b.WriteByte((byte)Angle(yaw));
        b.WriteByte((byte)Angle(pitch));
        b.WriteByte(1);                     // onGround
        return b.ToArray();
    }

    /// <summary>entity_head_rotation 包体：头朝哪边</summary>
    public static byte[] RotateHead(int entityId, float headYaw)
    {
        var b = new MemoryStream(8);
        McWire.WriteVarInt(b, entityId);
        b.WriteByte((byte)Angle(headYaw));
        return b.ToArray();
    }

    /// <summary>
    /// damage_event 包体：客户端收到后调用 entity.handleDamageEvent，对 LivingEntity（包括本地玩家）
    /// 设置受击时间并播放对应音效。sourceTypeId 来自配置阶段下发的 damage_type 动态注册表；
    /// 资源表里的 minecraft:generic 是 17。
    /// </summary>
    public static byte[] DamageEvent(int entityId, int damageTypeId = 17)
    {
        var b = new MemoryStream(16);
        McWire.WriteVarInt(b, entityId);
        McWire.WriteVarInt(b, damageTypeId);
        McWire.WriteVarInt(b, 0);          // sourceCauseId：-1 可选值编码为 id+1 = 0
        McWire.WriteVarInt(b, 0);          // sourceDirectId：同上
        b.WriteByte(0);                    // sourcePosition Optional<Vec3>：缺席
        return b.ToArray();
    }

    /// <summary>
    /// sound_entity_effect 包体：在指定实体位置播放受伤音效。LivingEntity 的 damage_event
    /// 已经自带音效；interaction 公告板不是 LivingEntity，需要单独发这条。
    /// </summary>
    public static byte[] HurtSoundEntity(int entityId)
    {
        var b = new MemoryStream(64);
        McWire.WriteVarInt(b, 0);          // Holder.direct：0 后跟 SoundEvent 本体
        McWire.WriteString(b, "minecraft:entity.generic.hurt");
        b.WriteByte(0);                    // SoundEvent.fixedRange 缺席
        McWire.WriteVarInt(b, 7);          // SoundSource.PLAYERS
        McWire.WriteVarInt(b, entityId);
        McWire.WriteFloat(b, 1.0f);        // volume
        McWire.WriteFloat(b, 1.0f);        // pitch
        McWire.WriteLong(b, 0L);           // seed
        return b.ToArray();
    }

    /// <summary>
    /// sound_effect 包体（没有 LiveView 插件的客户端兜底）：direct sound holder、PLAYERS 声道、
    /// 坐标按 1/8 方块定点整数、音量、音高、seed。sound 是完整 Minecraft 声音 id。
    /// </summary>
    public static byte[] SoundEffect(string sound, double x, double y, double z, float volume, float pitch)
    {
        var b = new MemoryStream(64);
        McWire.WriteVarInt(b, 0);          // Holder.direct
        McWire.WriteString(b, sound ?? string.Empty);
        b.WriteByte(0);                    // fixedRange absent
        McWire.WriteVarInt(b, 7);          // SoundSource.PLAYERS
        McWire.WriteInt(b, (int)(x * 8.0));
        McWire.WriteInt(b, (int)(y * 8.0));
        McWire.WriteInt(b, (int)(z * 8.0));
        McWire.WriteFloat(b, volume);
        McWire.WriteFloat(b, pitch);
        McWire.WriteLong(b, 0L);
        return b.ToArray();
    }

    /// <summary>
    /// hurt_animation 包体：实体 id（varint）+ 攻击来源的朝向（**float**，度）。
    /// 客户端 `ClientboundHurtAnimationPacket::write` 就是 varint + writeFloat。
    /// </summary>
    public static byte[] HurtAnimation(int entityId, float yaw)
    {
        var b = new MemoryStream(12);
        McWire.WriteVarInt(b, entityId);
        McWire.WriteFloat(b, yaw);
        return b.ToArray();
    }

    /// <summary>
    /// entity_status 包体：实体 id（**writeInt，不是 varint**）+ 状态字节。
    /// 3 = 死亡：客户端 `LivingEntity.handleEntityEvent(3)` 会播放死亡音效并进入倒地姿态。
    /// </summary>
    public static byte[] EntityEvent(int entityId, byte status)
    {
        var b = new MemoryStream(8);
        McWire.WriteInt(b, entityId);
        b.WriteByte(status);
        return b.ToArray();
    }

    /// <summary>
    /// set_entity_data：村民外观（biome 变体 / 职业 / 等级）。
    /// 三条都是 varint，见 `VillagerData.STREAM_CODEC`（composite 三项）。
    /// </summary>
    public static byte[] SetVillagerData(int entityId, int biomeType, int profession, int level)
    {
        var b = new MemoryStream(16);
        McWire.WriteVarInt(b, entityId);
        b.WriteByte(MetaVillagerData);
        McWire.WriteVarInt(b, SerializerVillagerData);
        McWire.WriteVarInt(b, biomeType);
        McWire.WriteVarInt(b, profession);
        McWire.WriteVarInt(b, level);
        b.WriteByte(MetadataTerminator);
        return b.ToArray();
    }

    /// <summary>
    /// set_entity_data：幼年标记（AgeableMob.DATA_BABY_ID，元数据索引 16 / BOOLEAN 序列化器 8）。
    /// 可双向更新：人类婴儿长大后用 false 发包即可让客户端切回成年模型，无需重生成实体。
    /// </summary>
    public static byte[] SetBaby(int entityId, bool baby)
    {
        var b = new MemoryStream(8);
        McWire.WriteVarInt(b, entityId);
        b.WriteByte(MetaBaby);
        McWire.WriteVarInt(b, SerializerBoolean);
        b.WriteByte(baby ? (byte)1 : (byte)0);
        b.WriteByte(MetadataTerminator);
        return b.ToArray();
    }

    /// <summary>保留旧调用：只设置幼年标记为 true。</summary>
    public static byte[] SetBaby(int entityId)
    {
        return SetBaby(entityId, true);
    }

    /// <summary>
    /// Interaction 实体的碰撞箱尺寸/响应元数据。Interaction 默认宽高为 0，客户端射线拾取
    /// 依赖这里同步的真实宽高（索引 8/9 的 FLOAT），索引 10 的 BOOLEAN 打开交互响应。
    /// LiveView 的公告板绘制也按同一组宽度/高度反推贴图大小。
    /// </summary>
    public static byte[] SetInteractionDimensions(int entityId, float width, float height)
    {
        var b = new MemoryStream(24);
        McWire.WriteVarInt(b, entityId);
        b.WriteByte(8);
        McWire.WriteVarInt(b, SerializerFloat);
        McWire.WriteFloat(b, width);
        b.WriteByte(9);
        McWire.WriteVarInt(b, SerializerFloat);
        McWire.WriteFloat(b, height);
        b.WriteByte(10);
        McWire.WriteVarInt(b, SerializerBoolean);
        b.WriteByte(1);
        b.WriteByte(MetadataTerminator);
        return b.ToArray();
    }

    /// <summary>朝向角（度）→ 1/256 圈的那个字节，给外面比较"朝向变没变"用</summary>
    public static byte AngleByte(float degrees)
    {
        return (byte)Angle(degrees);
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
