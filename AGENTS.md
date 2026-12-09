# WorldBox MC Bridge

WorldBox 里直接开一个 Minecraft 1.21.1 服务端，把世界铺成方块同步过去；MC 玩家反过来在 WorldBox 里有一个自定义生物化身（asset id `mc_player`）和一个王国，下线就消失。

只有一个进程。不用额外程序，不用 Java，服务端线程就跑在 `worldbox.exe` 里面，监听 25565。

## 怎么跑起来的

Unity 主线程每 50ms 采一次世界，塞进 `WbFrame` 这坨纯数据；每个连接一个服务端线程，读最近的 `WbFrame` 往外发。

```
Unity 主线程                        服务端线程（每连接一个）
Main.Update()                       McServer 主循环
  → WbSnapshot.Build()  ──WbFrame──→  RefreshFrame()
       ↑ 脏格子增量                    → 区块推送 / 重发
  DirtyTiles（钩子挂在                  → 实体同步
  MapBox.setTileDirty 上）
```

硬规矩就一条：`WbSnapshot` 摸的是 Unity 对象，只能在主线程；`McServer` 只摸 `WbFrame` 里的 `byte[]`，随便哪个线程。两边不共享可变状态，所以不用加锁。

## 文件

- `Code/Main.cs`：入口，管帧节奏、装钩子、起服务端、每帧驱动玩家化身的 tick
- `Code/WbFrame.cs`：`WbFrame` + 采集器 `WbSnapshot`。素材分类、增量、发布用的轮转槽
- `Code/DirtyTiles.cs`：`MapBox.setTileDirty` 的 Harmony postfix，记下改过的格子
- `Code/WbAccess.cs`：需要反射才能拿到的游戏字段，集中缓存
- `Code/McPlayerAsset.cs`：玩家化身那个自定义生物（克隆人类 + 自带一套贴图帧）
- `Code/McPlayerActor.cs`：MC 玩家 → 自定义生物，给他建个真王国，下线就抹掉
- `Code/Mc/McServer.cs`：握手、登录、configuration、play，区块推送与重发，主循环
- `Code/Mc/McChunkBody.cs`：区块包体，地形、调色板、光照、heightmap
- `Code/Mc/WbBiome.cs`：群系 → 生物群系 / 地表方块
- `Code/Mc/McEntityBody.cs` / `McEntitySync.cs`：附近单位 → 兔子 + 头顶命名牌
- `Code/Mc/McWire.cs`：VarInt、String、UUID、帧封装
- `Code/Mc/Props/`：地物（树、火山）

## 改代码时

1. 改完 `.cs` 先删 `NML/CompiledMods/<UID>.dll` 和同名 `.pdb`，不然 NML 用旧 DLL，测到的是上一版
2. 区块 / 实体包体动过之后，跑一遍 `_projects/tools` 下的离线自检（`biomecheck`、`heightcheck`、`treecheck`），少一个字节都要报错
3. 主线程别超 1ms；`WbSnapshot` 里任何全图循环都必须走脏格子
4. 不留调试开关、一次性日志、临时文件

## 再细一层

线格式在 **[PROTOCOL.md](PROTOCOL.md)**；其它实现细节按代码里的注释走，代码本身就是文档。
