# WorldBox × Minecraft 桥接

在 WorldBox 里玩 Minecraft。

装上这个模组，启动 WorldBox 的同时它就会在本机开一个 Minecraft 服务器。用 Minecraft 1.21.1 连上 `127.0.0.1:25565`，你脚下就是 WorldBox 的那张地图：海是海、山是山，火山真的会流岩浆，树是照着原版长得。

反过来也成立：你在 Minecraft 里走路，WorldBox 里就有一个人跟着走，还会给你建个国家、封你当国王。

![封面](icon.png)

## 需要什么

- WorldBox（带 NeoModLoader）
- Minecraft Java 版 1.21.1
- 两个都开着，同一个机器。不用装 Java 服务端，不用开第二个程序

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

地图上满地跑的动物和人都显示成兔子，头顶有名字牌，跟着 WorldBox 里的单位一起动。你自己的化身是一个人类国王，WorldBox 里能看见君王标记。

## 现在还不完善的地方

- 树种只做了两档形态（普通橡树、大橡树），针叶和棕榈先共用同一套
- 木材统一是橡木
- 断开连接后，你在 WorldBox 里的那个人不会自己消失，也不建国了
- 单位移动有点顿（5Hz 更新）
- 有些机器上岩浆会被画成水——这是客户端渲染的问题，换客户端或显卡驱动就好了，和模组无关（细节写在 `AGENTS.md`）

## 想改代码 / 想知道原理

技术细节、协议、地形管线、坐标换算这些都在 [AGENTS.md](AGENTS.md)。

## 许可

见 [LICENSE](LICENSE)。
