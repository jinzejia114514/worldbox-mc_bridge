# WorldBox MC Bridge 0.7.5

在 WorldBox 画一座山，在 Minecraft 登上山顶。地形、城市和居民会随 WorldBox 的变化同步。Minecraft 里的挖掘和放置不会写回 WorldBox 地形。

Draw a mountain in WorldBox and climb it in Minecraft. Terrain, cities and residents follow changes in WorldBox. Mining and building in Minecraft do not edit the WorldBox map.

## 安装与连接 / Getting started

安装 [NeoModLoader](https://github.com/WorldBoxOpenMods/ModLoader)，打开 WorldBox 实验模式，订阅后载入地图。只启用一份桥接模组。打开底栏「MC 桥接」查看状态，使用 Java 1.21.1 连接 `127.0.0.1:25565`，或使用基岩版 1.21.113.01 连接 `127.0.0.1:19132`。两版进度独立，请勿向公网开放端口。

Install [NeoModLoader](https://github.com/WorldBoxOpenMods/ModLoader), enable Experimental Mode, subscribe and load a map. Enable only one copy of the bridge. Check the MC tab in the bottom toolbar. Connect locally with Java 1.21.1 at `127.0.0.1:25565` or Bedrock 1.21.113.01 at `127.0.0.1:19132`. These modes have separate progress. Keep the ports private.

## 两种 Java 模式 / Java modes

轻量投影开箱即用。想玩生存、交易和三维度，在 Windows x64 下打开「MC 桥接 → 安装服务端」，阅读并同意 Minecraft EULA 后开始安装。安装器会准备缺失的 JDK 21、Python 和 NeoForge 21.1.265。服务端安装完成后，断开 Java 玩家并回到主世界，再到「服务设置」切换。通过「模组目录」添加可信的服务端模组，保留 `wbmc.jar`。

Lightweight mode is ready immediately. For survival, trading and three dimensions on Windows x64, open the MC tab and click the download arrow. Review the Minecraft EULA and accept it if you agree. The installer prepares JDK 21, Python and NeoForge 21.1.265. Disconnect Java players, return to the Overworld and use the server icon to switch modes. Use the folder icon for trusted server mods. Keep `wbmc.jar` in place.

## 客户端插件 / Optional LiveView client

本条目附带 `Minecraft/wbmc-view-neoforge-0.7.5.jar`。移走旧版 LiveView，将新 JAR 复制到 Minecraft 1.21.1 的 NeoForge 客户端 `mods/` 目录。支持手持物、精细模型、国界、Jade 信息和核爆特效。客户端插件只对本机连接启用。

Find `Minecraft/wbmc-view-neoforge-0.7.5.jar` inside this Workshop item. Remove older LiveView copies and place this JAR in your Minecraft 1.21.1 NeoForge client’s `mods/` folder. It provides detailed models, held items, borders, Jade tooltips and nuclear effects on local connections.

**注意 / Warning**　LiveView 默认在启动时清理当前实例所有多人服务器的 DH 远景缓存。要保留缓存，请先添加 JVM 参数 `-Dwbmc.keepDhCache=true`。

LiveView clears the current instance’s Distant Horizons cache for **all multiplayer servers** at startup. To retain it, add `-Dwbmc.keepDhCache=true` to your JVM arguments before the first launch.

升级前备份存档。更多说明见 [更新记录](CHANGELOG.md) 和 [服务端说明](Server/README.md)。

Back up saves before updating. See the [project repository](https://github.com/jinzejia114514/worldbox-mc_bridge) for source, support and licenses.
