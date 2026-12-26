using System;
using System.IO;

/// <summary>
/// play 状态 `login`（客户端登录进场）包体构造。
///
/// 字段顺序严格照 1.21.1 的 schema（minecraft-data `packet_login` → `SpawnInfo`），
/// 并与 Velocity 的 `JoinGamePacket.encode1202Up` 逐行对应：
///
///   i32 entityId
///   bool hardcore
///   array&lt;string&gt; worldNames      (varint 计数)
///   varint maxPlayers
///   varint viewDistance
///   varint simulationDistance
///   bool reducedDebugInfo
///   bool enableRespawnScreen
///   bool doLimitedCrafting
///   --- SpawnInfo ---
///   varint dimension            (dimension_type 注册表 id)
///   string dimensionName
///   i64 hashedSeed
///   i8 gamemode
///   u8 previousGamemode
///   bool isDebug
///   bool isFlat
///   option&lt;death&gt;             (bool + [string dimension + position])
///   varint portalCooldown
///   --- /SpawnInfo ---
///   bool enforcesSecureChat
///
/// 注意：1.21.1 **没有** seaLevel（那是 1.21.2+ 才加的）。
/// </summary>
public static class McLoginBody
{
    public const int DimensionTypeOverworld = 0;

    public static byte[] Build(int entityId)
    {
        return Build(entityId, (byte)1);
    }

    public static byte[] Build(int entityId, byte gameMode, int viewDistance = 20)
    {
        if (gameMode > 3) throw new ArgumentOutOfRangeException("gameMode");
        var b = new MemoryStream(64);
        McWire.WriteInt(b, entityId);                  // i32
        b.WriteByte(0);                                // bool hardcore
        McWire.WriteVarInt(b, 1);                      // array count
        McWire.WriteString(b, "minecraft:overworld");  // array element
        McWire.WriteVarInt(b, 20);                     // maxPlayers
        McWire.WriteVarInt(b, viewDistance);           // viewDistance
        McWire.WriteVarInt(b, viewDistance);           // simulationDistance
        b.WriteByte(0);                                // reducedDebugInfo
        b.WriteByte(1);                                // enableRespawnScreen
        b.WriteByte(0);                                // doLimitedCrafting
        // ---- SpawnInfo ----
        McWire.WriteVarInt(b, DimensionTypeOverworld); // dimension
        McWire.WriteString(b, "minecraft:overworld");  // dimensionName
        McWire.WriteLong(b, 0);                        // hashedSeed
        b.WriteByte(gameMode);                         // gamemode (i8) = creative(1) / adventure(2)
        b.WriteByte(0xFF);                             // previousGamemode (u8) = -1
        b.WriteByte(0);                                // isDebug
        b.WriteByte(0);                                // isFlat
        b.WriteByte(0);                                // death: none
        McWire.WriteVarInt(b, 0);                      // portalCooldown
        // ---- /SpawnInfo ----
        b.WriteByte(0);                                // enforcesSecureChat
        return b.ToArray();
    }
}
