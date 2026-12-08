# 协议说明

> 架构、文件分工、高度管线、调试方式见 **[README.md](README.md)**。
>
> 本文件只记线格式（wire format）细节。早期版本描述的是一个 27031 端口的 JSON/TCP 桥，
> 那套方案已经废弃，内容全部重写。

服务端跑在 WorldBox 进程内，监守 `0.0.0.0:25565`，协议版本 **767**（Minecraft 1.21.1）。

## 连接流程

```
handshake(0) → status(1) 或 login(2)
login:  serverbound hello(0) → clientbound game_profile(2) → serverbound login_acknowledged(3)
configuration:
        clientbound 回放 Resources/registry_blob.bin（49164 B，11 帧，原样字节流）
        serverbound finish_configuration(3)
play:   clientbound login(43) → game_event(34, 13) → set_chunk_cache_center(84)
        → chunk_batch_start(13) → level_chunk_with_light(39) × N → chunk_batch_finished(12)
        → player_position(64)
        之后：keep_alive(38) 每 2~3 s；地形变化时重发区块
```

## 包 id 速查（1.21.1）

| 方向 | 名称 | id |
|---|---|---|
| cb | add_entity | 1 |
| cb | chunk_batch_finished | 12 |
| cb | chunk_batch_start | 13 |
| cb | custom_payload | 25 |
| cb | keep_alive | 38 |
| cb | level_chunk_with_light | 39 |
| cb | login | 43 |
| cb | remove_entities | 66 |
| cb | set_entity_data | 88 |
| cb | teleport_entity | 112 |
| cb | game_event | 34 |
| cb | player_position | 64 |
| cb | set_chunk_cache_center | 84 |
| sb | accept_teleportation | 0 |
| sb | chunk_batch_received | 8 |
| sb | keep_alive | 24 |
| sb | move_player_pos | 26 |
| sb | move_player_pos_rot | 27 |

## 几个容易错的字段

`add_entity`
```
VarInt id │ UUID(16B) │ VarInt entityType │ double x,y,z │ byte pitch,yaw,headYaw
│ VarInt data │ short vx,vy,vz
```

`set_entity_data`
```
VarInt entityId │ [ u8 index │ VarInt serializerId │ value ]× │ u8 0xFF
```
**索引在前、序列化器在后**（照 `SynchedEntityData$DataValue.write` 的字节码）。
`OPTIONAL_COMPONENT`(6) 的编码是 `bool present` + NBT 组件（`ByteBufCodecs.optional`）。

`level_chunk_with_light`
```
i32 x │ i32 z │ NBT heightmaps │ buffer chunkData │ array blockEntities
│ BitSet skyLightMask / blockLightMask / emptySkyLightMask / emptyBlockLightMask
│ array skyLight │ array blockLight
```
段内调色板容器：`byte bits` → 调色板 → `VarInt longCount` + longs。
**bits == 0 时调色板只有值、没有 count**（`SingleValuePalette.write`）。

每个 section 是「方块容器 + 群系容器」两段，群系容器同样格式但索引序和位宽不同：

```
群系：4×4×4，索引 ((y*4 + z)*4 + x)
bits 0     单值      → VarInt 1 │ VarInt id │ VarInt 0
bits 1/2/3 2/4/8 个  → 调色板 │ VarInt n │ longs = ceil(64 / (64/bits))
bits 6     全局      → **没有调色板** │ longs = 7（数组里直接是注册表下标）
```

`PalettedContainer.read` 是拿 bits 反推存储的（`Strategy.SECTION_BIOMES.getConfiguration`），
所以 4、5 这种值会被当成全局调色板 —— 只允许 0/1/2/3/6。

网络 NBT（`NbtIo.writeAnyTag`）**没有长度前缀**，但数组长度是定长 `int` 不是 VarInt。
这两点都踩过。
