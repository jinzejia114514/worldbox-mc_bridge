# WorldBox × Minecraft 桥接

在 WorldBox 里玩 Minecraft。

装上这个模组，启动 WorldBox 的同时它就会在本机开一个 Minecraft 服务器。用 Minecraft Java 版 1.21.1 连上 `127.0.0.1:25565`，或用基岩版 1.21.113.01（协议 844）连上 `127.0.0.1:19132`，即可进入以 WorldBox 地图为模板生成的、实时更新的世界。

![封面](icon.png)

## 需要什么

- WorldBox（带 NeoModLoader）
- Minecraft Java 版 1.21.1（TCP 25565），或 Minecraft 基岩版 1.21.113.01 / 协议 844（UDP 19132）
- Java 客户端可选安装同仓库的 Fabric 视图插件（`Fabric/`，Fabric API）；未安装时自动回退到原版实体映射
- 游戏和 WorldBox 都开着；跨机连接时需要放行对应端口（25565/TCP、19132/UDP）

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

MC玩家在WorldBox中作为一个特殊的人类国王处理，无敌，退出即删；创造模式与基岩版化身不会被 WorldBox 的敌对单位选作攻击目标。单位受击和角色自己受伤时会闪红并播放受伤音效。

地图外圈有一道蓝白条纹的边境墙，用于防止跑出去。

WorldBox 的群系也会转译为我的世界的群系了：对照表见 [AGENTS.md 的群系对照一节](AGENTS.md#群系对照)。

树也按树种分别生成，对照表见 [AGENTS.md 的树种对照一节](AGENTS.md#树种对照)。

WorldBox 的投射物会在 Java 客户端显示为粒子轨迹，火球、等离子球、炮弹等命中时发送爆炸包；单位在有 Java/基岩玩家在线时限速到 Minecraft 1 倍速的 4.317 方块/秒基准，较慢的自然速度保持不变。

## 可选客户端插件：LiveView 精确外观

Java 客户端默认使用原版实体映射显示 WorldBox 单位。想让 WorldBox 单位在 MC 里显示原来的像素外观，并把 MC 玩家皮肤显示回 WorldBox，可以额外安装同仓库的 Fabric 插件：

1. 准备一个已启动过的 Minecraft 1.21.1 Fabric 配置（带 Fabric API）和 JDK 21。
2. 在仓库根目录执行：

   ```powershell
   .\tools\build-fabric.ps1 -Profile 'Minecraft版本目录' -Jdk 'JDK21目录'
   ```

3. 把生成的 `bin/wbmc-view-0.6.1-rc3.jar` 放进该配置的 `mods` 文件夹，连同 Fabric API。插件同时承载 `wbmc:sound` 通道：WorldBox 的生物叫声、攻击声、受击声和死亡声由服务端在运行时从 FMOD 事件抓取真实 PCM，经通道实时流到客户端，由客户端直接播放；不向 MC 模组写入任何 WorldBox 音频资源，也不是把事件映射成原版声音。未装插件时服务端改发原版 `sound_effect` 包兜底。
4. 重新连接本地 `127.0.0.1:25565`。服务端在 play 阶段发起 `wbmc:view` 握手，只有收到客户端确认后才为 WorldBox 单位改用 `interaction` 公告板实体；`interaction` 的宽度、高度和响应元数据按采集到的 WorldBox 贴图比例同步，客户端用它绘制公告板和命中箱。

客户端没有安装插件、插件被禁用，或某个单位暂时没有取到贴图时，该会话/单位继续使用现有的原版实体映射（人类→村民等），不需要切换服务端配置。插件自身校对连接必须来自本机回环地址，非本地连接保持回退。

## Java RPG 实验设置

> 当前为仅完成离线核对、尚未实机验证的实验设置。默认关闭；关闭时沿用现有 Java 创造模式流程。确认测试世界和存档副本后，再按下面的步骤启用。

1. 把模组目录里的 [rpg.example.json](rpg.example.json) 复制为同目录下的 `rpg.json`，修改后再把 `"Enabled"` 设为 `true`。默认的 `"Enabled": false` 表示不启用 RPG，仍保持原来的 Java 创造模式行为。
2. 填好世界绑定：
   - `WorldKey` 是这个测试存档专用的稳定 ID，必须是 32 位十六进制字符、不带连字符的 UUID（`N` 格式）。不要把示例值用到真实存档；可以用 PowerShell 的 `[guid]::NewGuid().ToString("N")` 或 Python 的 `uuid.uuid4().hex` 生成，并固定写在这个存档的配置里。
   - `SaveDirectory` 填该存档的**绝对目录**。Windows 上通常在 `C:\Users\<用户名>\AppData\LocalLow\mkarpenko\WorldBox\saves\saveN`（自动存档在 `autosaves` 下）；目录里应有该世界的 `map.wbox`。注意 `worldbox_Data` 不是这里说的存档目录。
   - `TemporaryWorld` 默认 `false`，用于绑定上面的保存世界。改成 `true` 时仅用于临时实验，此时必须让 `WorldKey` 和 `SaveDirectory` 留空。
   - `AllowRemote` 默认 `false`，只在本机回环地址联机。设为 `true` 只应用于隔离、可信的测试网络，不要把端口直接暴露到公网。
3. `CityId` 可以填 `0` 让运行库自动从当前加载世界里随机挑一座有效城市（有辖区和王国）；选中的城市也决定默认出生点，世界加载后如果暂时还没有城市，登录不会受阻，等城市出现后会自动绑定。只有想固定城市时才从存档读出 `CityId`（十进制正整数）：
   - `map.wbox` 是 zlib 压缩的 JSON，不是 zip。解压后，在 `cities` 数组里按城市名找到目标城市，记下该元素的 `id`，填入 `CityId`（十进制正整数）。
   - 在 `buildings` 数组里找 `"asset_id": "bonfire"` 且 `"cityID"` 等于上面城市 ID 的篝火，记下它的 `mainX`、`mainY`，分别填入 `CampX`、`CampY`。这两个值是 WorldBox 的格子坐标（`WorldTile.x/y`），必须是整数。
   - 也可以用只读命令直接打印（不会改存档）：

     ```powershell
     python -c "import sys,zlib,json; b=open(sys.argv[1],'rb').read(); d=json.loads(zlib.decompress(b)); print('cities:', [(c.get('id'), c.get('name')) for c in d.get('cities', [])]); print('bonfires:', [(x.get('cityID'), x.get('mainX'), x.get('mainY')) for x in d.get('buildings', []) if x.get('asset_id') == 'bonfire'])"
     ```

     把命令最后的参数换成实际的 `map.wbox` 路径。`cities[].id` 与 `buildings[].cityID` 相等的那条 `bonfire` 记录就是同一座城市；若有多条同名城市，请结合城市名、世界中的位置和 `cityID` 交叉确认。
   - 也可以让 `CampX`、`CampY` 都保持 `-1`，此时运行时会用选中城市的锚格作为出生点（优先存活的篝火，否则城市建筑）；`CityId` 为 `0` 时选中的也是随机城市。若要显式指定营地锚格，两者要么都填有效坐标，要么都填 `-1`，不能只填一个。
4. 城镇玩法锚点（可选）：
   - `WorkbenchX/WorkbenchY` 是右键打开工作台制作菜单的 WorldBox 锚格；都留 `-1` 时退回城市锚格。和营地坐标一样，两者要么都填有效整数，要么都为 `-1`。
   - `ResourceNodes` 是野外采集点数组（最多 64 个）。每项 `NodeId` 在本配置内唯一；`TileX/TileY` 是该资源建筑的真实 WorldBox 主格；`AssetId` 必须等于本体 `BuildingAsset.id`（例如 `herbs`）；`ItemKey` 使用 RPG 物品键（如 `herb`），`Count` 为每次采集数量（1–64）。示例里的 `herbs_1/TileX=0/TileY=0` 只是占位，必须换成测试世界里真实存在的草药建筑主格；右键该锚格附近（水平 4 方块内）才会采集，且本体资产必须仍存活可用。未配置有效节点时草药委托不会发布。
   - 右键本城当前委托人实体打开任务菜单，右键商人实体打开买卖菜单，右键营地或工作台锚格附近打开制作菜单；城里没有合适委托人时，营地/工作台菜单会附带告示板任务选项。委托和商人由当前选中城市的真实存活居民中挑选，不固定单位身份。主手拿着面包/绷带时右键只执行进食/治疗，不会同时打开菜单或采集。
5. 坐标换算：`CampX/CampY` 是 WorldBox 锚格，不是 Minecraft 方块坐标。换算到 Java 世界的方块起点是 `x = CampX * 4`、`z = (mapH - 1 - tileY) * 4`，其中 `tileY` 就是 `CampY`、`mapH` 是地图的 WorldBox 格子高度。**z 是 `(mapH - 1 - tileY) * 4`，不是 `(mapH - tileY) * 4`**；少减这个 1 会整体偏 4 个方块。
6. 改完 `rpg.json` 后重新启动/重开 WorldBox 并载入这个测试世界（运行库在启动安装阶段读取一次配置）。在模组日志 `mod.log` 里依次核对：
   - `[rpg] enabled world=... source=... city=<CityId> ...`：配置被读取并进入启用路径；
   - `[rpg] load settled ... rpg=True source=bound:...`：当前载入世界与配置绑定；
   - `[rpg] world ready ... rpg=True key=...`：世界首帧已就绪，允许后续 RPG 登录；
   - 用 Java 客户端连接后，查看 `[rpg] session granted ... spawnHint=x,y`：`x,y` 等于 `CampX,CampY`；若两者留 `-1`，则等于选中城市的锚格。`CityId=0` 时日志会出现 `[rpg] auto city selected id=...`。
   - 若看到 `[rpg] disabled (no enabled rpg.json)`、`[rpg] rpg.json rejected` 或 `rpg=False`，先检查文件位置、JSON 格式、世界绑定和存档目录，再继续联机测试。

当前阶段只完成了离线日志/协议核对，以上流程尚未实机验证。

## RPG 界面与指南针（仅 RPG 会话）

以下内容只在 RPG 会话里生效；关闭 RPG 或使用老的 Java 创造模式、基岩版时，聊天、TAB 列表、背包和命令树保持原样，不会出现这些元素。

- 聊天菜单使用可点击富文本：委托、交付、购买、出售、制作和领取等待领物等选项带颜色、粗体和悬停提示，点击即执行对应命令；`/wbrpg journal`、`/wbrpg claim`、`/wbrpg compass` 等指令仍可手动输入作为兜底。
- 按 `Tab` 打开玩家列表时，标题与页脚会显示当前城市、指南针模式与目标、生命/饥饿、金币、经验、委托数量和坐标。
- 起始背包里的「WorldBox 冒险指南」是成书；把它放到快捷栏并右键（对着空气或方块均可）打开阅读。
- 每个 RPG 角色会获得一枚「冒险指南针」（起始物品自动发放；旧档登录时缺了会补发一枚）。指南针会指向当前模式的目标，物品提示显示模式和目标坐标。用 `/wbrpg compass` 打开可点击菜单，或用 `/wbrpg compass camp|giver|merchant|tower|node` 在营地、委托人、商人、哨塔、采集点之间切换。目标由服务端按当前城市和真实单位/建筑计算，找不到目标时指针会空转。

## 基岩版怎么连

1. 启动 WorldBox，日志里出现 `[main] bedrock server ready on 19132` 即可
2. 打开 Minecraft 基岩版（Windows 版 1.21.113.01，协议 844）→ 游戏 → 服务器 → 添加服务器
3. 服务器地址填 `127.0.0.1`，端口 `19132`，进入

基岩版当前能力：

- 实时看到 WorldBox 的地形（群系、树、房子、水面）和地形改动
- 可以走动、跳跃、飞行（创造模式）；玩家在 WorldBox 里会显示成一个人类化身
- 地形以基岩版 844 协议逐区块下发，视距上限 8 个区块

基岩版也会同步 WorldBox 的单位：附近 96 格最多 64 个，包含受击与死亡动画；左键攻击会传回 WorldBox 结算伤害。单位外观按种族映射成原版实体，位置跟随 WorldBox 中的实际移动。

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

- **房子（四大种族均完成）**：人类、精灵、矮人、兽人各五档，正常版和废墟版成对；占地与结构来源见 [AGENTS.md 的结构文件一节](AGENTS.md#结构文件房子--道路--耕地--市政建筑)
- **废墟**：房子如果毁坏，原地换成同尺寸的废墟
- **帐篷**：帆布棚，正面开口（人类 4×5，其余三族 5×7 ~ 7×7）
- **街道**：土径，是地物不是建筑
- **农田**：种着东西的是麦田，刚翻好地或刚收完的是空耕地
- **市政与地物**：教堂 10×7、风车 7×7×18、码头 15×9、围栏畜栏 5×6、井 4×4、广场、哨塔 7×7×17
- **特殊建筑**：金脑子、冰塔、火塔，以及村庄中心的篝火；市场、矿洞、雕塑使用新增 NBT 结构，图书馆、兵营、纪念碑、间歇泉、航点、储物堆等零碎地物由程序化地物生成
- **矿物**：骨头、精金、秘银、宝石、石头、金属、金、银八种散落在地上的矿堆
- **覆盖材质**：TNT、地雷、火药引信、烟花、水晶、糖果、赛博、炼狱、腐化、冻土、荒地等 WorldBox 覆盖层保留对应的 MC 方块外观


## 想改代码 / 想知道原理

技术细节、协议、地形管线、坐标换算这些都在 [AGENTS.md](AGENTS.md)。

## 许可

见 [LICENSE](LICENSE)。
