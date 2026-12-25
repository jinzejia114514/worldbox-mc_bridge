# WorldBox 内嵌生存服 · 最小实验

Windows x64 / JDK 21 / Minecraft Java 1.21.1。只需启动 WorldBox；服务端的 JVM、原版游戏线程、25565 监听都在 `worldbox.exe` 内。没有额外的 `java.exe` 服务进程，也没有内部 TCP 数据桥。旧 C# Java 协议服不再启动。UDP 基岩版仍走原实现，和 Java 生存世界不互通。

## 本地准备

1. 安装 64 位 JDK 21，设置 `JAVA_HOME`，或使用默认的 `C:\Program Files\Java\jdk-21`。关闭 WorldBox。进入 `Server` 执行 `./prepare.ps1`。准备脚本会下载并校验 Mojang 1.21.1 官方服务端，仅在本机生成运行包。脚本使用 `java` 和 `javac` 构建，不启动 Minecraft。
2. 阅读 [Minecraft EULA](https://aka.ms/MinecraftEULA)，同意后自行在 `run/eula.txt` 填入 `eula=true`。运行配置首次从 `embedded.properties` 复制到 `run/embedded.properties`。实验使用离线身份，保持只监听 `127.0.0.1`。保持 `max-tick-time=-1`，避免原版看门狗关闭宿主进程。
3. 启动 WorldBox，等模组 `mod.log` 出现 `[embedded] ready :25565`，使用 Java 1.21.1 客户端连接 `127.0.0.1:25565`。换世界会断开玩家，需等下一条 ready 后重连。原版日志在 `run/embedded.log`，适配器错误在 `run/host.log`。

## 当前边界

- 只在出生区域写入 2×2 个区块（32×32 方块），以外是普通原版地形，边缘可能有落差。暂不导入 WorldBox 生物、群系、RPG 或远景。原版生物和生存机制由 Minecraft 运行。
- C# 在主线程复制地形数据，在工作线程生成区块，经 JNI 交给原版服务端线程。最多每秒合并一次变化。只写入相邻两次采样中发生变化、且 MC 当前方块仍等于旧地形的格子。玩家建造、挖出的空气以及自然模拟产生的差异原地保留，不随山体上下平移。之后水、熔岩和重力仍按原版规则生效。
- WorldBox 落盘成功后异步请求原版保存玩家和各维度，并把快照写到该档目录的 `wbmc/`。看到 `snapshot saved` 才代表 MC 也保存完成。存档副本包含 `wb-base.gz`，用于区分原地形与 MC 改动。加载时从副本恢复，首帧只记录对照。MC 运行时写入 `run/session-*`，正常切图/退出清理临时副本。未存过的新世界首次退出会提示，再次退出放弃本次进度。强制结束进程可能留下临时目录。
- 这是小范围验证，不是全图实现。两个游戏的保存并非一次原子操作，异常中断或磁盘满时应核对两边的日志。请用独立测试档。

## 构建来源

`Prepare.java` 只处理 SHA-1 为 `59353fb40c36d304f2035d51e7d6e6baa98dc05c` 的官方 1.21.1 服务端，在本地副本捕获服务端实例、隔离配置路径、移交退出管理。`Session.java` 的原版符号仅适用该版本。`runtime/`、`run/` 均不纳入版本控制，不分发原版或修改后的游戏包。
