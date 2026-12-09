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
- `Code/Mc/Props/`：地物生成器
  - `TreeShapes.cs` / `TreeProfile.cs` / `TreePropBuilder.cs`：树（按原版生成算法）
  - `PlantTable.cs` / `PlantProp.cs`：小花小草
  - `VolcanoProp.cs`：火山
  - `HousePropBuilder.cs`：房子 / 帐篷 / 井 / 耕地 / 道路，全部按 `.nbt` 结构砌
  - `StructStamp.cs`：把一份结构贴到世界里（对齐、只写自己那几格、斜坡补地基）
  - `PropCatalog.cs` / `PropIds.cs`：地物编号总表（编号 → 生成器）
  - `PropRegistry.cs` / `PropWriter.cs`：按区块遍历地物、往区块里写方块
- `Code/Mc/Struct/`：Minecraft 结构（`.nbt`）的读取与登记
  - `StructNbt.cs`：gzip + NBT 解析（只认 size / palette / blocks）
  - `StructLibrary.cs`：按 id 从 `Resources/structures/*.nbt` 按需加载并缓存
  - `StructCatalog.cs`：编号 ↔ 种族/档位/废墟，道路贴片按邻接掩码选件
  - `StructBlocks.cs` + `StructBlockTable.cs`：方块状态 → MC 全局 state id（**自动生成**）

## 房屋 / 道路 / 耕地的结构文件

`Resources/structures/*.nbt` 是原版 structure 格式（gzip NBT），**全部由工具从客户端 jar
里的原版村庄件加工出来**，不手搓：

```
_projects/tools/housenbt/          # 结构生产线（Python，用 nbtlib + minecraft-data）
  recipes/house_<race>.py          # 每种族的档位 → 原版件映射 + 换材质
  recipes/streets.py               # 道路 / 广场 / 耕地 / 井
  gen.py --all                     # 生成 out/*.nbt + 预览图 + 索引
  install.py                       # 拷进 mod、重生成 StructBlockTable.cs、自检
  README.md                        # 完整用法
```

- 正常版和废墟版出自**同一份蓝图**（`edit.derive_ruin`），占地/墙位一致，屋顶拆光、墙头塌一截
- `StructBlockTable.cs` 是生成物，加了新结构一定要重跑 `python install.py`，否则新方块在游戏里会变空气
- `_projects/tools/structcheck` 是离线验证器：不启动游戏就能确认每个 `.nbt` 都能被 mod 侧读出方块

## 改代码时

1. 改完 `.cs` 先删 `NML/CompiledMods/<UID>.dll` 和同名 `.pdb`，不然 NML 用旧 DLL，测到的是上一版
2. 区块 / 实体包体动过之后，跑一遍 `_projects/tools` 下的离线自检（`biomecheck`、`heightcheck`、`treecheck`、`structcheck`），少一个字节都要报错
3. 动了地物（房子/道路/耕地）就跑 `python gen.py --all` + `python install.py`，让产物和 `StructBlockTable.cs` 一起更新
4. 主线程别超 1ms；`WbSnapshot` 里任何全图循环都必须走脏格子
5. 不留调试开关、一次性日志、临时文件
6. 改动按主题**本地提交**（一个主题一个 commit，信息写「做了什么 + 为什么」）；
   **不要主动 push、不要主动发 release**，等明确要求再推

## 再细一层

线格式在 **[PROTOCOL.md](PROTOCOL.md)**；其它实现细节按代码里的注释走，代码本身就是文档。
