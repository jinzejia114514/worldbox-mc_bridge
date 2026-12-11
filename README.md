# WorldBox × Minecraft 桥接

在 WorldBox 里玩 Minecraft。

装上这个模组，启动 WorldBox 的同时它就会在本机开一个 Minecraft 服务器。用 Minecraft 1.21.1 连上 `127.0.0.1:25565`，即可进入WorldBox地图为范本生成的实时更新的世界中

![封面](icon.png)

## 需要什么

- WorldBox（带 NeoModLoader）
- Minecraft Java 版 1.21.1
- 两个都开着，同一个局域网。

## 怎么装

1. 下压缩包（Releases 里的 `KANAZAWA_WorldBoxMcBridge_*.zip`）
2. 解压到 WorldBox 的 `worldbox_Data\StreamingAssets\mods\`，会得到一个 `WorldBoxMcBridge` 文件夹
3. 启动 WorldBox

模组加载成功的话，游戏日志里会有这么一行：

```
[main] Minecraft server ready on 25565
```

## 怎么玩

1. Minecraft 1.21.1 → 多人游戏 → 直接连接 → 填 `127.0.0.1:25565`
2. 进去以后就是你 WorldBox 存档的地形。出生点在地图中间
3. 想换地方？先在 WorldBox 里把视角移到你想去的位置，再进 MC

MC玩家在WorldBox中作为一个特殊的人类国王处理，无敌，退出即删

地图外圈有一道蓝白条纹的边境墙，用于防止跑出去。

WorldBox 的群系也会转译为我的世界的群系了：对照表见 [AGENTS.md 的群系对照一节](AGENTS.md#群系对照)。

树也分树种了：具体也去给我看AGENTS.md。

## 装 Distant Horizons 看远景

正常情况下 Minecraft 只渲染你视野距离那么远。装了 Distant Horizons（简称 DH）之后，远处的地形也渲染出来——整张 WorldBox 地图都能一眼看到，不用跑图。

**只装在 Minecraft 客户端，WorldBox 这边不用装、也不用设置。**

1. 给 Minecraft 1.21.1 装一个模组加载器：NeoForge 或 Fabric 都行
2. 把 DH 的 jar 放进客户端的 `mods` 文件夹。**必须是 3.4.1**（协议 17）
3. 启动游戏 → 多人游戏 → 连接 `127.0.0.1:25565` 进世界
4. 想看得更远：ESC → 模组 → Distant Horizons → 设置，把 LOD 渲染距离拉到你要的数值（比如 512、1024）
5. 第一次进服它会花一点时间把远景拉下来，之后就是即时的

注意：

- **远景里只有地形，没有树、没有房子**。DH 只画地表，走近到正常视野距离内，树和建筑才会渲染
- 远处的水面是整块的，看不到水下的地形，可能会有点怪异

## 房子、街道、农田、市政建筑

WorldBox 的城市现在是一栋栋能走进去的建筑：

- **房子（四大种族均完成）**：具体见AGENTS.md
- **废墟**：房子如果毁坏，原地换成同尺寸的废墟
- **帐篷**：4×5 的帆布棚，正面开口
- **街道**：土径，是地物不是建筑
- **农田**：种着东西的是麦田，刚翻好地或刚收完的是空耕地
- **市政**：[教堂 10×7]、[市场 7×7]、[矿洞 11×11（铁轨 + 坑口木架）]、[雕塑 6×5]、
  风车 7×7×18、码头 15×9、篝火 5×5、围栏畜栏 5×6、井 4×4


## 想改代码 / 想知道原理

技术细节、协议、地形管线、坐标换算这些都在 [AGENTS.md](AGENTS.md)。

## 许可

见 [LICENSE](LICENSE)。
