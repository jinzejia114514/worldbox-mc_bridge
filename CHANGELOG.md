# WorldBox MC Bridge 更新记录

## 0.7.5 · 从世界盒子里开服

### 安装修复

- 完整模式改由 C# 直接启动 Java 安装器，移除玩家端的 PowerShell 和 Python 依赖。修复 JDK 路径包含空格并以反斜杠结尾时可能安装失败的问题。已有缓存可继续使用。

### 从 0.7.1 升级

- **服务端安装搬进游戏。** 在 WorldBox 底栏打开「MC 桥接」，可以直接安装服务端、打开模组目录、复制连接地址、调整视距、地形和外观。底栏显示当前模式、在线状态和地图倍率，草方块、熔岩和浮岛分别对应三个世界。
- **轻量投影和 NeoForge 生存可以热切换。** 让 Java 玩家断开连接，在 WorldBox 回到主世界，然后打开「服务设置」切换。生存进度会暂存，轻量投影中的改动不会覆盖生存背包和建筑。
- **城市和人物有了更多细节。** 文明建筑按种族和等级变化，加入门、楼梯、台阶、栏杆和玻璃板。单位可选精细拼装、经典立体或平面贴图，支持手持物品和头顶姓名。安装 Jade 15 可查看年龄、氏族、城市、王国、生命和装备，没装时可按住 Shift 瞄准。
- **LiveView 改用原生 NeoForge。** 主世界国界支持 Xaero 世界地图、小地图和 JourneyMap，也能读取外交大修的平滑边界。完整模式下按 K 打开王国图鉴和城镇告示。
- **远景和特效。** DH 远景可切换精细或快速模式，精细模式包含树冠、屋顶和水下地形。在主世界引爆原子弹或沙皇炸弹，LiveView 会显示火球、冲击环和蘑菇云。

### 安装与兼容性

1. 使用 NeoModLoader 并打开 WorldBox 实验模式。手动安装时，解压 `KANAZAWA_WorldBoxMcBridge_0.7.5.zip` 到 `worldbox_Data/StreamingAssets/mods/`。工坊订阅版和手动版只启用一份。升级前请备份存档和个人配置。
2. 载入地图后，轻量投影可直接连接。完整模式需要 Windows x64，在「MC 桥接 → 安装服务端」阅读并同意 Minecraft EULA 后安装。缺失的 JDK 21 会从官方源获取，安装器会准备 Minecraft 1.21.1、NeoForge 21.1.265 和服务端桥接组件。安装后到「服务设置」切换模式。
3. 原有完整服升级请关闭 WorldBox，覆盖新版后按 `Server/README.md` 重新运行 `java Install.java` 更新桥接组件。保留 `Server/run/`、`bridge.json` 和自己的存档。额外服务端模组放在 `Server/run/mods/`，保留其中的 `wbmc.jar`。
4. 可选客户端插件为 `wbmc-view-neoforge-0.7.5.jar`。移走旧版 LiveView，把新 JAR 放进 Minecraft Java 1.21.1 的 NeoForge 实例 `mods/`。GitHub Release 提供独立 JAR，工坊版附在条目的 `Minecraft/` 目录。无需 Fabric API 或 Connector。
5. Java 版连接 `127.0.0.1:25565`。基岩版 1.21.113.01 连接 `127.0.0.1:19132`，两者进度独立。

**DH 缓存提醒**　新版 LiveView 默认在客户端启动时清理此实例 `Distant_Horizons_server_data/` 下所有多人服务器的远景缓存，包括其他服务器。单人存档不受影响。要保留缓存，请在首次启动前添加 JVM 参数 `-Dwbmc.keepDhCache=true`。
