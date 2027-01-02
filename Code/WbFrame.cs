using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using WbMcBridge;

/// <summary>
/// 一帧世界快照。数据用 <c>byte[]</c> 直接在同进程内传递（不走 base64 / JSON），
/// 服务端线程只读、不拷贝。
/// </summary>
public class WbFrame
{
    public int v = 2;

    /// <summary>WorldBox 的年份，给 UI 用</summary>
    public long tick;

    /// <summary>帧序号：地形真的变了才 +1</summary>
    public long seq;

    public int w;
    public int h;
    public bool paused;

    /// <summary>地形类型名表；tiles 里存的是这里的下标</summary>
    public List<string> kinds = new List<string>();

    /// <summary>
    /// w*h 字节：类型下标。**行号按 MC 的方向存**：索引 = (h-1-y)*w + x，
    /// 也就是行 0 = MC 的 z=0（北）。世界盒子的 tile y 朝屏幕上方（北），
    /// MC 的 +z 朝南，两边差一个翻转，在采集时翻一次，后面 MC 侧全部按 z 直接用。
    /// </summary>
    public byte[] tilesBytes;

    /// <summary>w*h 字节：WorldBox 原始 Height（开图后不再变化）</summary>
    public byte[] heightsBytes;

    /// <summary>w*h 字节：当前 TileType.height_min（255 = 该类型不参与高度分段）</summary>
    public byte[] basesBytes;

    /// <summary>w*h 字节：地物编号（0 无 / 1 树 / 2 火山），由建筑资产 id 判定</summary>
    public byte[] propsBytes;
    public ushort[] architecture;

    /// <summary>群系名表（WorldBox 的 BiomeAsset.id）；biomesBytes 里存这里的下标</summary>
    public List<string> biomes = new List<string>();

    /// <summary>w*h 字节：群系下标（索引 = y*w + x）</summary>
    public byte[] biomesBytes;

    /// <summary>
    /// 当前单位列表。**和地形解耦**：由 <see cref="WbSnapshot.TickActors"/> 独立采集，
    /// 地形没变的时候这里照样是新的。每次采集都换成一份新表，服务端线程只读、不原地改。
    /// </summary>
    public List<WbActor> actors = new List<WbActor>();
    public List<WbKingdom> kingdoms = new List<WbKingdom>();

    /// <summary>
    /// 最近的单位事件（受击 / 死亡），是**最近几轮的滚动窗口**，不是"这一帧新产生的"。
    /// MC 侧拿它播受伤和死亡动画，所以**不是**只为玩家攻击准备的：WorldBox 里单位互相打、
    /// 被雷劈、饿死，只要血量掉了或者人没了，都会进这里。
    /// 同一批事件会被连续读到好几轮，去重靠 <see cref="WbEvent.gen"/>，见 <see cref="WbSnapshot"/>。
    /// </summary>
    public List<WbEvent> events = new List<WbEvent>();

    /// <summary>当前投射物位置（WorldBox 格坐标），连接线程按自身位置过滤后发粒子。</summary>
    public List<WbShot> shots = new List<WbShot>();

    /// <summary>最近一次采集到的爆炸视觉事件（WorldBox 格坐标，最多保留短时窗口）。</summary>
    public List<WbBlast> blasts = new List<WbBlast>();

    /// <summary>当前活跃的 WorldBox 龙卷风；LiveView 客户端用 interaction 实体贴图渲染，无插件时走粒子兜底。</summary>
    public List<WbTornado> tornadoes = new List<WbTornado>();

    /// <summary>最近触发的 WorldBox 烟花视觉效果；客户端用烟花粒子回放，不生成实体。</summary>
    public List<WbFirework> fireworks = new List<WbFirework>();

    /// <summary>本轮 WorldBox 生物声音事件；x/y 为 WorldBox 格子坐标，sound 为 Minecraft 声音 id。</summary>
    public List<WbSound> sounds = new List<WbSound>();
}

public struct WbSound
{
    public float x, y;
    public string sound;
    public float volume, pitch;
}

public struct WbShot
{
    public double x, y, h;
    public int particle;
}

public enum BlastKind : byte { Ordinary, Atomic, Czar }

public struct WbBlast
{
    public BlastKind kind;
    public long serial, queuedMs, expiresMs;
    public double x, y, h;
    public float radius;
}

public struct WbTornado
{
    public int id;
    public double x, y;
    public float scale;
    public byte[] view;
    public bool flip;
    public float aspect;
}

public struct WbFirework
{
    public double x, y;
}

public class WbActor
{
    public long id;
    public string race;
    public float x;
    public float y;
    public int hp;
    public int max_hp;
    public int kingdom;
    public string name;
    public string job;
    public bool alive;
    /// <summary>WorldBox 的离地高度（格），用于飞行/跳跃单位的碰撞箱定位。</summary>
    public float altitude;

    /// <summary>人类村民的幼年外观，由 Unity 主线程采集。</summary>
    public bool baby;

    /// <summary>LiveView 采到的 WorldBox 单位 32×32 主贴图；null 表示该连接回退到原版实体映射。</summary>
    public byte[] view;
    internal ActorCard card;
    internal byte[] held;
    internal float heldX, heldY, heldWidth, heldHeight, gripX, gripY;
    public bool flip;
    public float displayHeight = 1.8f;
    public float aspect = 1f;
}

/// <summary>单位事件（受击 / 死亡），见 <see cref="WbFrame.events"/></summary>
public class WbEvent
{
    /// <summary>单位 id（`ActorData.id`）</summary>
    public long id;

    /// <summary>1 = 掉了血（受击），2 = 人没了（死亡）</summary>
    public byte kind;

    /// <summary>
    /// 事件轮次：同一次采集产生的事件共用一个值，只增不改。
    /// 事件窗口会保留最近几轮，连接侧只处理比它记下的大的轮次 —— 漏读一轮不会丢，读到同一轮不会重播。
    /// </summary>
    public long gen;
}

public class WbKingdom
{
    public int id;
    public string name;
    public string color;
    public int units;
    public int cities;
}

/// <summary>
/// 把 <c>MapBox.instance</c> 的状态读成一帧。**只能在 Unity 主线程调用。**
///
/// 两条互相独立的采集线：
/// <list type="bullet">
/// <item><see cref="Build"/> 管地形：靠 <see cref="DirtyTiles"/> 收集的脏格子做增量更新，
/// 另外每 5 秒做一次全图核对（顺便把漏掉的改动补上），避免静默失效。</item>
/// <item><see cref="TickActors"/> 管单位和事件：自己卡 20 Hz，**完全不看脏格子**。
/// 单位走路不写 tile、不会把格子标脏，所以由它单独采集。</item>
/// </list>
/// 两边都往同一份进程级发布槽里写，由 <see cref="WbFrame"/> 一次性交出去。
/// </summary>
public static class WbSnapshot
{
    /// <summary>进程级的“类型 → 下标”表：只增不改</summary>
    private static readonly List<string> _kindList = new List<string>();
    private static readonly Dictionary<string, byte> _kindMap = new Dictionary<string, byte>(StringComparer.Ordinal);

    /// <summary>进程级的“群系 id → 下标”表：只增不改，和服务端那边保持同一份下标空间</summary>
    private static readonly List<string> _biomeList = new List<string>();
    private static readonly Dictionary<string, byte> _biomeMap = new Dictionary<string, byte>(StringComparer.Ordinal);

    private static int _w;
    private static int _h;
    private static byte[] _tiles;
    private static byte[] _heights;
    private static byte[] _bases;
    private static byte[] _props;
    private static ushort[] _architecture;
    private static readonly ushort[][] _slotArchitecture = new ushort[Slots][];
    private static byte[] _biomes;

    // 发布用的轮转缓冲：服务端线程读第 N 个槽，主线程写第 N+1 个，不会互相踩。
    private const int Slots = 3;
    private static readonly byte[][] _slotTiles = new byte[Slots][];
    private static readonly byte[][] _slotHeights = new byte[Slots][];
    private static readonly byte[][] _slotBases = new byte[Slots][];
    private static readonly byte[][] _slotProps = new byte[Slots][];
    private static readonly byte[][] _slotBiomes = new byte[Slots][];
    private static int _slot;

    private static readonly List<int> _dirtyScratch = new List<int>(4096);
    private static readonly List<WbActor> _noActors = new List<WbActor>();
    private static readonly List<WbKingdom> _noKingdoms = new List<WbKingdom>();

    private static float _nextVerifyAt;
    private static float _nextActorAt;
    private static List<WbActor> _lastActors = _noActors;
    private static List<WbKingdom> _lastKingdoms = _noKingdoms;
    private static readonly List<WbShot> _noShots = new List<WbShot>();
    private static readonly List<WbBlast> _noBlasts = new List<WbBlast>();
    private static readonly List<WbTornado> _noTornadoes = new List<WbTornado>();
    private static readonly List<WbFirework> _noFireworks = new List<WbFirework>();
    private static readonly List<WbSound> _noSounds = new List<WbSound>();
    private static readonly FieldInfo StackEffectsField = typeof(MapBox).GetField("stack_effects",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo StackEffectsGetMethod = typeof(StackEffects).GetMethod("get",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo EffectListMethod = typeof(BaseEffectController).GetMethod("getList",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo EffectActiveField = typeof(BaseEffect).GetField("active",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo EffectStateField = typeof(BaseEffect).GetField("state",
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static int _tornadoCollectLogs;
    private static List<WbShot> _lastShots = _noShots;
    private static List<WbBlast> _lastBlasts = _noBlasts;
    private static List<WbTornado> _lastTornadoes = _noTornadoes;
    private static List<WbFirework> _lastFireworks = _noFireworks;
    private static List<WbSound> _lastSounds = _noSounds;

    // 事件窗口：单位事件按轮次发布，保留最近几轮给还没读到的连接（只在主线程读写）
    private static readonly List<WbEvent> _eventWindow = new List<WbEvent>();
    private static List<WbEvent> _lastEvents = new List<WbEvent>();
    private static long _eventRound;

    // 受击/死亡检测用的上一帧快照（只在主线程读写）
    private static readonly Dictionary<long, int> _prevHp = new Dictionary<long, int>();
    private static readonly Dictionary<long, float> _prevX = new Dictionary<long, float>();
    private static readonly Dictionary<long, float> _prevY = new Dictionary<long, float>();
    private static readonly HashSet<long> _seen = new HashSet<long>();

    /// <summary>最近一次采集到的单位/国家/事件（地形没变时也要能拿到最新的）</summary>
    public static List<WbActor> LastActors { get { return _lastActors; } }
    public static List<WbKingdom> LastKingdoms { get { return _lastKingdoms; } }
    public static List<WbEvent> LastEvents { get { return _lastEvents; } }
    public static List<WbShot> LastShots { get { return _lastShots; } }
    public static List<WbBlast> LastBlasts { get { return _lastBlasts; } }
    public static List<WbTornado> LastTornadoes { get { return _lastTornadoes; } }
    public static List<WbFirework> LastFireworks { get { return _lastFireworks; } }
    public static List<WbSound> LastSounds { get { return _lastSounds; } }

    /// <summary>服务端告诉我们要采哪一带的单位（WorldBox 格子坐标）</summary>
    internal static WbMcBridge.Mc.EmbeddedPlayers.Position[] JavaFoci;
    private static bool NearViewer(float x,float z,int radius,bool bedrock)
    {
        var players=JavaFoci;
        if (players!=null) foreach (var p in players)
            if (Math.Abs(x-p.X)<=radius && Math.Abs(z-p.Z)<=radius) return true;
        return bedrock &&
               Math.Abs(x-FocusTileX)<=radius && Math.Abs(z-FocusTileZ)<=radius;
    }
    public static int FocusTileX = -1;
    public static int FocusTileZ = -1;

    /// <summary>采集半径（格子）</summary>
    public static int FocusRadiusTiles = 40;

    /// <summary>单次采集最多收多少个单位</summary>
    public const int ActorLimit = 256;

    /// <summary>
    /// 单位采集的节拍（秒）。20 Hz 和 <see cref="McEntitySync"/> 那边的平滑假设对得上：
    /// 连接侧约 45 ms 一 tick，每 tick 朝最新采样点走掉 35% 的差距，采样也是 20 Hz 就不会看到台阶。
    /// </summary>
    public const float ActorInterval = 0.05f;

    /// <summary>事件窗口保留的轮数。连接侧 45 ms 一读、采集 50 ms 一轮，留 4 轮足够跨过任何抖动</summary>
    private const int EventWindowRounds = 4;

    /// <summary>事件窗口的硬上限，防大规模死亡时列表无界膨胀</summary>
    private const int EventWindowMax = 8192;

    // ---- 统计（写进日志，方便看真实开销）----
    public static long FramesBuilt;
    public static long CellsUpdated;
    public static long VerifyFixes;
    public static float LastBuildMs;
    public static float MaxBuildMs;

    /// <summary>单位采集跑过多少轮（和 <see cref="FramesBuilt"/> 无关，地形不动时它照样涨）</summary>
    public static long ActorSamples;
    public static float LastActorMs;
    public static float MaxActorMs;

    /// <summary>收集单位数据（没有客户端连着时就跳过，省一大笔开销）</summary>
    public static bool WantActors;

    /// <summary>
    /// 采集单位、国家和单位事件。**和地形采集完全无关**，自己按 <see cref="ActorInterval"/> 卡节拍，
    /// 每帧调一次就行，地形有没有变化都照样刷新。
    ///
    /// 只在 Unity 主线程调用。发布出去的三份列表每轮都是新的，服务端线程只读、不原地改。
    /// </summary>
    public static void TickActors()
    {
        if (!WantActors)
        {
            return;         // 没客户端：一个对象都不造
        }
        MapBox world = MapBox.instance;
        if (world == null || MapBox.width <= 0 || MapBox.height <= 0)
        {
            return;
        }

        float now = Time.realtimeSinceStartup;
        if (now < _nextActorAt)
        {
            return;
        }
        _nextActorAt = now + ActorInterval;

        var actors = new List<WbActor>(ActorLimit);
        var kingdoms = new List<WbKingdom>(16);
        var events = new List<WbEvent>();
        var shots = new List<WbShot>(64);
        var blasts = new List<WbBlast>(8);
        var tornadoes = new List<WbTornado>(8);
        var fireworks = new List<WbFirework>(8);
        var sounds = new List<WbSound>(8);

        float t0 = Time.realtimeSinceStartup;
        // Tornado textures share LiveView's read-frame quota; request them before actor skins.
        CollectTornadoes(world, tornadoes);
        CollectActors(world, actors, kingdoms, events);
        CollectProjectiles(world, shots, blasts);
        WbProjectileEvents.DrainFireworks(fireworks);
        WbCreatureSounds.Drain(sounds);
        float ms = (Time.realtimeSinceStartup - t0) * 1000f;

        LastActorMs = ms;
        if (ms > MaxActorMs)
        {
            MaxActorMs = ms;
        }
        ActorSamples++;

        _lastActors = actors;
        _lastKingdoms = kingdoms;
        _lastShots = shots;
        _lastBlasts = blasts;
        _lastTornadoes = tornadoes;
        _lastFireworks = fireworks;
        _lastSounds = sounds;
        PublishEvents(events);
    }

    private static void CollectProjectiles(MapBox world, List<WbShot> shots, List<WbBlast> blasts)
    {
        int w = MapBox.width;
        int h = MapBox.height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        if (world.projectiles != null && !Config.paused)
        {
            List<Projectile> list = world.projectiles.list;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    Projectile shot = list[i];
                    if (shot == null || shot.asset == null || shot.asset.id == null)
                    {
                        continue;
                    }
                    Vector2 p = shot.getCurrentPosition();
                    if (p.x < 0f || p.y < 0f || p.x >= w || p.y >= h)
                    {
                        continue;
                    }
                    string id = shot.asset.id;
                    int particle = id.IndexOf("fire", StringComparison.OrdinalIgnoreCase) >= 0 ? 31
                        : id.IndexOf("necro", StringComparison.OrdinalIgnoreCase) >= 0 ? 54
                        : id.IndexOf("acid", StringComparison.OrdinalIgnoreCase) >= 0 ? 7
                        : id.IndexOf("freeze", StringComparison.OrdinalIgnoreCase) >= 0
                            || id.IndexOf("snow", StringComparison.OrdinalIgnoreCase) >= 0 ? 37
                        : id.IndexOf("plasma", StringComparison.OrdinalIgnoreCase) >= 0
                            || id.IndexOf("lightning", StringComparison.OrdinalIgnoreCase) >= 0 ? 97
                        : id.IndexOf("arrow", StringComparison.OrdinalIgnoreCase) >= 0 ? 5 : 19;
                    shots.Add(new WbShot
                    {
                        x = p.x,
                        y = p.y,
                        h = shot.getCurrentHeight(),
                        particle = particle,
                    });
                    if (shots.Count >= 512)
                    {
                        break;
                    }
                }
            }
        }

        WbProjectileEvents.Drain(blasts);
    }

    /// <summary>
    /// 采集当前活跃的 fx_tornado 实例。位置取 transform.localPosition，大小取
    /// transform.localScale.x；客户端只根据这两个值发粒子，不创建 Minecraft 实体。
    /// </summary>
    private static void CollectTornadoes(MapBox world, List<WbTornado> tornadoes)
    {
        if (world == null || tornadoes == null || StackEffectsField == null ||
            StackEffectsGetMethod == null || EffectListMethod == null ||
            EffectActiveField == null || EffectStateField == null)
        {
            if (_tornadoCollectLogs++ < 2)
            {
                Main.Log("[fx] tornado reflection unavailable: field=" + (StackEffectsField != null) +
                    " get=" + (StackEffectsGetMethod != null) + " list=" + (EffectListMethod != null) +
                    " active=" + (EffectActiveField != null) + " state=" + (EffectStateField != null));
            }
            return;
        }
        object stackEffects = StackEffectsField.GetValue(world);
        if (stackEffects == null)
        {
            return;
        }
        object controller;
        try
        {
            controller = StackEffectsGetMethod.Invoke(stackEffects, new object[] { "fx_tornado" });
        }
        catch (Exception)
        {
            return;
        }
        if (controller == null)
        {
            return;
        }
        List<BaseEffect> list;
        try
        {
            list = EffectListMethod.Invoke(controller, null) as List<BaseEffect>;
        }
        catch (Exception)
        {
            return;
        }
        if (list == null)
        {
            return;
        }
        if (_tornadoCollectLogs < 12)
        {
            int activeCount = 0;
            for (int j = 0; j < list.Count; j++)
            {
                if (list[j] != null && (bool)EffectActiveField.GetValue(list[j])) activeCount++;
            }
            Main.Log("[fx] tornado list count=" + list.Count + " active=" + activeCount);
            _tornadoCollectLogs++;
        }
        int w = MapBox.width;
        int h = MapBox.height;
        for (int i = 0; i < list.Count && tornadoes.Count < 64; i++)
        {
            BaseEffect effect = list[i];
            if (effect == null || effect.transform == null)
            {
                continue;
            }
            if (!(bool)EffectActiveField.GetValue(effect) ||
                (int)EffectStateField.GetValue(effect) == 3)
            {
                continue;
            }
            if (!(effect is TornadoEffect))
            {
                continue;
            }
            Vector3 p = effect.transform.localPosition;
            float scale = effect.transform.localScale.x;
            if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(scale) ||
                float.IsInfinity(p.x) || float.IsInfinity(p.y) || float.IsInfinity(scale) ||
                scale <= 0.05f)
            {
                continue;
            }
            if (p.x < 0f || p.y < 0f || p.x > w || p.y > h)
            {
                continue;
            }
            bool flip;
            float aspect;
            byte[] view = LiveView.CaptureTornado((TornadoEffect)effect, out flip, out aspect);
            tornadoes.Add(new WbTornado
            {
                id = effect.GetInstanceID(),
                x = p.x,
                y = p.y,
                scale = scale,
                view = view,
                flip = flip,
                aspect = aspect,
            });
        }
    }

    /// <summary>
    /// 把这一轮新产生的事件挂进发布窗口。
    ///
    /// 这里不能"发完就清空"：连接侧约 45 ms 读一次，采集 50 ms 一轮，两边节奏对不齐，
    /// 总有某一轮会在两次读之间整个过去。所以窗口保留最近 <see cref="EventWindowRounds"/> 轮，
    /// 靠 <see cref="WbEvent.gen"/> 让每条连接只处理自己没见过的轮次 ——
    /// 代价是同一批事件会被连续读到几次，去重那一步在连接侧，不能省。
    /// </summary>
    private static void PublishEvents(List<WbEvent> fresh)
    {
        if (fresh.Count == 0)
        {
            return;         // 没新事件：窗口原样留着，别白造一份
        }

        long round = ++_eventRound;
        for (int i = 0; i < fresh.Count; i++)
        {
            fresh[i].gen = round;
        }
        _eventWindow.AddRange(fresh);

        long min = round - EventWindowRounds;
        int drop = 0;
        while (drop < _eventWindow.Count && _eventWindow[drop].gen <= min)
        {
            drop++;
        }
        if (drop > 0)
        {
            _eventWindow.RemoveRange(0, drop);
        }
        if (_eventWindow.Count > EventWindowMax)
        {
            _eventWindow.RemoveRange(0, _eventWindow.Count - EventWindowMax);
        }

        _lastEvents = new List<WbEvent>(_eventWindow);
    }

    /// <summary>
    /// 构建一帧。返回 null 表示地形没有任何变化（调用方什么都不用做）。
    /// 单位部分不受影响：返回 null 时调用方照样可以从 <see cref="LastActors"/> 拿到最新列表。
    /// </summary>
    public static WbFrame Build()
    {
        MapBox world = MapBox.instance;
        if (world == null)
        {
            return null;
        }
        int w = MapBox.width;
        int h = MapBox.height;
        if (w <= 0 || h <= 0)
        {
            return null;
        }

        float t0 = Time.realtimeSinceStartup;
        bool sizeChanged = _tiles == null || _w != w || _h != h;

        bool needPublish = false;

        if (sizeChanged)
        {
            _w = w;
            _h = h;
            int n = w * h;
            _tiles = new byte[n];
            _heights = new byte[n];
            _bases = new byte[n];
            _props = new byte[n];
            _architecture = new ushort[n];
            _biomes = new byte[n];
            for (int s = 0; s < Slots; s++)
            {
                _slotTiles[s] = new byte[n];
                _slotHeights[s] = new byte[n];
                _slotBases[s] = new byte[n];
                _slotProps[s] = new byte[n];
                _slotArchitecture[s] = new ushort[n];
                _slotBiomes[s] = new byte[n];
            }
            _dirtyScratch.Clear();
            DirtyTiles.Take(_dirtyScratch, out _);      // 丢掉旧世界的脏记录
            _dirtyScratch.Clear();

            ScanAll(world, w, h);
            needPublish = true;
            CellsUpdated += w * h;
        }
        else
        {
            bool allDirty;
            int count = DirtyTiles.Take(_dirtyScratch, out allDirty);
            if (count == 0 && !allDirty)
            {
                // 没有脏格子：只有到点时做一次全图核对，其余情况直接返回
                float nowv = Time.realtimeSinceStartup;
                if (nowv < _nextVerifyAt)
                {
                    return null;
                }
                _nextVerifyAt = nowv + 5f;
                if (VerifyAll(world, w, h) == 0)
                {
                    return null;
                }
                needPublish = true;
            }
            else if (allDirty)
            {
                ScanAll(world, w, h);
                needPublish = true;
                CellsUpdated += w * h;
                _dirtyScratch.Clear();
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    int key = _dirtyScratch[i];
                    int x = key & 0xFFFF;
                    int y = (key >> 16) & 0xFFFF;
                    if (x >= w || y >= h)
                    {
                        continue;
                    }
                    UpdateCell(world, x, y);
                }
                _dirtyScratch.Clear();
                CellsUpdated += count;
                needPublish = true;
            }
        }

        if (!needPublish)
        {
            return null;
        }

        // 只在真要发布时才造对象：地形不动的时候这里每秒能跑 20 次，白造没用
        var frame = new WbFrame();
        frame.w = w;
        frame.h = h;
        frame.paused = WbAccess.IsPaused(world);
        frame.tick = WbAccess.Year(world);

        // 发布一份稳定快照
        int slot = _slot;
        _slot = (_slot + 1) % Slots;
        Buffer.BlockCopy(_tiles, 0, _slotTiles[slot], 0, _tiles.Length);
        Buffer.BlockCopy(_heights, 0, _slotHeights[slot], 0, _heights.Length);
        Buffer.BlockCopy(_bases, 0, _slotBases[slot], 0, _bases.Length);
        Buffer.BlockCopy(_props, 0, _slotProps[slot], 0, _props.Length);
        Buffer.BlockCopy(_biomes, 0, _slotBiomes[slot], 0, _biomes.Length);
        frame.propsBytes = _slotProps[slot];
        Array.Copy(_architecture, _slotArchitecture[slot], _architecture.Length);
        frame.architecture = _slotArchitecture[slot];
        frame.tilesBytes = _slotTiles[slot];
        frame.heightsBytes = _slotHeights[slot];
        frame.basesBytes = _slotBases[slot];
        frame.biomesBytes = _slotBiomes[slot];

        frame.kinds.Clear();
        frame.kinds.AddRange(_kindList);
        frame.biomes.Clear();
        frame.biomes.AddRange(_biomeList);

        // 单位/国家/事件：地形这边完全不碰，只把 <see cref="TickActors"/> 已经发布的那一份挂上去。
        // 采集节拍在那边管，这里不判断 WantActors、也不卡时间。
        frame.actors = _lastActors;
        frame.kingdoms = _lastKingdoms;
        frame.events = _lastEvents;

        float ms = (Time.realtimeSinceStartup - t0) * 1000f;
        LastBuildMs = ms;
        if (ms > MaxBuildMs)
        {
            MaxBuildMs = ms;
        }
        FramesBuilt++;
        return frame;
    }


    // ------------------------------------------------------------------
    // 地形读写
    // ------------------------------------------------------------------

    /// <summary>
    /// 地物编号。WorldBox 的建筑都挂在 <c>WorldTile.building</c> 上，
    /// 但树、浆果丛、小花小草、房子、麦田都是建筑，**必须先看 building_type**：
    /// 只按 id 子串判断的话，一株小草会被当成整棵树。
    ///
    /// 道路不在这里：它是地形叠加层，地表方块由 <see cref="Material"/> 铺成 `dirt_path`。
    /// 地物编号与建筑共用同一层格子，道路再占就会和房子抢位置。
    /// </summary>
    private static ushort ArchitectureAt(WorldTile t)
    {
        Building b = t?.building;
        if (!BridgeSettings.Buildings || b == null || b.current_tile != t ||
            WbAccess.BuildingKind(b) != WbBuildingKind.Civ) return 0;
        string id = WbAccess.BuildingAssetId(b);
        string city = CivDesign.Shared(id) ? b.city?.getActorAsset()?.architecture_id : null;
        return CivDesign.Resolve(id, city, WbAccess.BuildingRuin(b));
    }

    public static byte PropCode(WorldTile t)
    {
        if (t == null)
        {
            return 0;
        }
        Building b = t.building;
        if (b != null)
        {
            // 一栋建筑的地块（BuildingFundament：房子是 3×3 ~ 7×7 格）上每一格都挂着同一个
            // building，只在主格 current_tile 出编号，其余格给空 ——
            // 否则一栋 3×3 的房子会被当成 9 栋房子，在 MC 里挤成一堆。
            WorldTile main = b.current_tile;
            if (main != null && main != t)
            {
                return 0;
            }
            return PropCatalog.CodeOf(
                WbAccess.BuildingAssetId(b),
                WbAccess.BuildingKind(b),
                WbAccess.BuildingLevel(b),
                WbAccess.BuildingRuin(b),
                WbAccess.WheatLevel(b));
        }
        // 「field」是 WorldBox 的耕地地形（TopTileLibrary 里 id="field"、farm_field=true）：
        // 城市翻好地、还没种东西时就是这种格子 —— 这里必须铺空耕地，
        // 只靠麦田建筑的成长等级是不够的（没建筑时根本没人给编号）。
        // 它在**叠加层**上，不在 main_type，所以要读 t.Type（= top_type ?? main_type）。
        TileTypeBase render = t.Type;
        if (render != null && render.farm_field)
        {
            return PropIds.FarmEmpty;
        }
        return 0;
    }

    private static byte KindIndex(string typeId)
    {
        return IndexOf(_kindList, _kindMap, typeId);
    }

    private static byte IndexOf(List<string> list, Dictionary<string, byte> map, string name)
    {
        if (name == null)
        {
            name = "";
        }
        byte idx;
        if (map.TryGetValue(name, out idx))
        {
            return idx;
        }
        if (list.Count >= 255)
        {
            return 0;
        }
        idx = (byte)list.Count;
        list.Add(name);
        map[name] = idx;
        return idx;
    }

    private static byte BiomeIndex(string biomeId)
    {
        return IndexOf(_biomeList, _biomeMap, biomeId);
    }

    /// <summary>
    /// 一格的群系。WorldBox 把群系挂在**可见的那层 tile 类型**上
    /// （`TopTileLibrary` 里每个 top tile 都 `setBiome("biome_xxx")`），
    /// 所以先看 <c>t.Type</c>（= top_type ?? main_type），再看 top/main 兜底。
    /// 石头、海水这类没有群系的格子返回空串，由 MC 侧按材质给默认群系。
    /// </summary>
    private static string BiomeOf(WorldTile t, TileTypeBase ground, TileTypeBase top)
    {
        if (t != null && t.Type != null && !string.IsNullOrEmpty(t.Type.biome_id))
        {
            return t.Type.biome_id;
        }
        if (top != null && !string.IsNullOrEmpty(top.biome_id))
        {
            return top.biome_id;
        }
        if (ground != null && !string.IsNullOrEmpty(ground.biome_id))
        {
            return ground.biome_id;
        }
        return "";
    }

    private static void WriteCell(int i, WorldTile t)
    {
        if (t == null)
        {
            _tiles[i] = 0;
            _heights[i] = 0;
            _bases[i] = 255;
            _biomes[i] = 0;
            return;
        }

        // 关键：段位与材质取 **地面**（main_type），不取 tile.Type。
        // tile.Type == top_type ?? main_type，山上盖的树/草皮/结冰后的类型都会把它换掉，
        // 而 top 类型自带一个低地段的 height_min —— 不能让它决定高度。
        // 但 tile.Type 仍然要用来判断“表层是不是雪/冰”（冻结只改 Type，不写 top_type）。
        TileTypeBase ground = t.main_type != null ? t.main_type : t.Type;
        TileTypeBase top = t.top_type;
        string building = BuildingId(t);

        _tiles[i] = KindIndex(Material(ground, top, t.Type, building));
        _props[i] = PropCode(t);
        _architecture[i] = ArchitectureAt(t);
        _biomes[i] = BiomeIndex(BiomeOf(t, ground, top));
        int hh = t.Height;
        _heights[i] = (byte)(hh < 0 ? 0 : (hh > 255 ? 255 : hh));
        int hm = ground != null ? ground.height_min : -1;
        _bases[i] = (byte)(hm < 0 ? 255 : (hm > 255 ? 255 : hm));
    }

    /// <summary>格子上建筑的材质 id（没有建筑则为 null）</summary>
    private static string BuildingId(WorldTile t)
    {
        if (t == null)
        {
            return null;
        }
        return WbAccess.BuildingAssetId(t.building);
    }

    /// <summary>是不是岩浆类型（看标志位，其次看 id 前缀）</summary>
    private static bool IsLava(TileTypeBase t)    {
        if (t == null)
        {
            return false;
        }
        if (t.lava)
        {
            return true;
        }
        return t.id != null && t.id.StartsWith("lava", StringComparison.Ordinal);
    }

    public static string Material(TileTypeBase ground, TileTypeBase top)
    {
        return Material(ground, top, null);
    }

    public static string Material(TileTypeBase ground, TileTypeBase top, TileTypeBase render)
    {
        return Material(ground, top, render, null);
    }

    /// <summary>
    /// <paramref name="buildingId"/> 是该格上的建筑材质 id。
    /// 世界盒子的火山是**建筑**，它画的岩浆/黑曜石并不写进 tile 的类型，
    /// 所以火山格必须按建筑 id 覆盖成火山岩，否则会照地面材质渲染成沙子。
    /// </summary>
    public static string Material(TileTypeBase ground, TileTypeBase top, TileTypeBase render, string buildingId)
    {
        if (!string.IsNullOrEmpty(buildingId))
        {
            if (IsLava(ground) || IsLava(top) || IsLava(render)
                || buildingId.IndexOf("lava", StringComparison.Ordinal) >= 0
                || buildingId.IndexOf("magma", StringComparison.Ordinal) >= 0)
            {
                return "lava";
            }
            if (buildingId == "volcano")
            {
                return "volcano";
            }
        }
        // 岩浆在世界盒子里是**叠加层**：底下的 ground 可能还是 sand（lava0 的
        // decrease_to_id 就是 sand），真正标着 lava 的是 top_type / Type。
        // 只查 ground.lava 会让整片岩浆渲染成沙子。
        if (IsLava(ground) || IsLava(top) || IsLava(render))
        {
            return "lava";
        }
        // 耕地地形（top tile "field"）：铺耕地，别照底下那层土渲染成草地
        if (render != null && render.farm_field)
        {
            return "farm";
        }
        // 道路地形（top tile "road"）：同样在叠加层上，不在 main_type
        if (render != null && render.road)
        {
            return "road";
        }
        return MaterialFrom(
            ground != null && ground.liquid,
            ground != null && ground.lava,
            ground != null && ground.ocean,
            ground != null && ground.mountains,
            ground != null && ground.summit,
            ground != null && ground.rocks,
            ground != null && ground.sand,
            ground != null && ground.road,
            ground != null && ground.wall,
            ground != null && ground.layer_type == TileLayerType.Ocean,
            ground != null ? ground.id : null,
            top != null ? top.id : null,
            render != null ? render.id : null);
    }

    /// <summary>不依赖 Unity 的纯函数版本，方便离线测试</summary>
    public static string MaterialFrom(
        bool liquid, bool lava, bool ocean, bool mountains, bool summit,
        bool rocks, bool sand, bool road, bool wall, bool oceanLayer,
        string groundId, string topId, string renderId)
    {
        // 岩浆在叠加层里，纯函数这边只能按 id 前缀认（lava0..lava3）
        if (StartsWithLava(topId) || StartsWithLava(renderId) || StartsWithLava(groundId))
        {
            return "lava";
        }

        // 覆盖层优先：结冰的湖、雪山顶，表层材质应该是冰/雪。
        // topId 是 top_type，renderId 是 tile.Type（冻结会改它而不写 top_type）。
        string ov = OverlayMaterial(topId) ?? OverlayMaterial(renderId);
        if (ov != null)
        {
            return ov;
        }

        if (groundId == null)
        {
            return "grass";
        }
        if (lava)
        {
            return "lava";
        }
        if (liquid || ocean || oceanLayer)
        {
            return "water";
        }
        if (summit)
        {
            return "summit";
        }
        if (mountains)
        {
            return "mountain";
        }
        if (rocks)
        {
            return "hills";
        }
        if (sand)
        {
            return "sand";
        }
        if (road)
        {
            return "road";
        }
        if (wall)
        {
            return "wall";
        }
        if (groundId.IndexOf("goo", StringComparison.Ordinal) >= 0)
        {
            return "goo";
        }
        if (groundId.IndexOf("pit", StringComparison.Ordinal) >= 0)
        {
            return "pit";
        }
        return "grass";
    }

    private static bool StartsWithLava(string id)
    {
        return !string.IsNullOrEmpty(id) && id.StartsWith("lava", StringComparison.Ordinal);
    }

    private static string OverlayMaterial(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        // 地面上的爆炸物覆盖层统一投成 TNT：tnt / tnt_timed / water_bomb / landmine。
        if (id == "tnt" || id == "tnt_timed" || id == "water_bomb" || id == "landmine")
        {
            return "wb_tnt";
        }
        if (id == "fireworks")
        {
            return "wb_fireworks";
        }
        if (id.IndexOf("snow", StringComparison.Ordinal) >= 0
            || id.IndexOf("frozen", StringComparison.Ordinal) >= 0)
        {
            return "snow";
        }
        if (id.IndexOf("ice", StringComparison.Ordinal) >= 0)
        {
            return "ice";
        }
        return null;
    }

    private static void UpdateCell(MapBox world, int x, int y)
    {
        // 行号翻转：世界盒子的 tile y 朝上（北），MC 的 z 朝下（南），见 FrameRow
        WriteCell(FrameRow(y) * _w + x, world.GetTileSimple(x, y));
    }

    /// <summary>
    /// 世界盒子 tile y → 帧行号（= MC 的 z 行）。
    /// 世界盒子的 tile y 越大越靠屏幕上方（北，`WorldTile.posV = (x, y)`，Unity y 朝上），
    /// 而 MC 的 +z 是南（俯视朝下），所以这里必须翻一次；不翻整张地图就上下镜像了。
    /// </summary>
    public static int FrameRow(int tileY)
    {
        return _h - 1 - tileY;
    }

    private static void ScanAll(MapBox world, int w, int h)
    {
        for (int y = 0; y < h; y++)
        {
            int row = FrameRow(y) * w;
            for (int x = 0; x < w; x++)
            {
                WriteCell(row + x, world.GetTileSimple(x, y));
            }
        }
    }

    /// <summary>
    /// 全图核对：把每个格子和缓存比一遍，不一致就写回并报告。
    /// 用来兜住“脏标记可能漏掉的改动”，每 5 秒一次，代价约 0.3 ms。
    /// </summary>
    private static int VerifyAll(MapBox world, int w, int h)
    {
        int fixedCount = 0;
        for (int y = 0; y < h; y++)
        {
            int row = FrameRow(y) * w;
            for (int x = 0; x < w; x++)
            {
                int i = row + x;
                WorldTile t = world.GetTileSimple(x, y);
                if (t == null)
                {
                    continue;
                }
                TileTypeBase ground = t.main_type != null ? t.main_type : t.Type;
                TileTypeBase top = t.top_type;
                string mat = Material(ground, top, t.Type, BuildingId(t));
                int hh = t.Height;
                if (hh < 0) hh = 0; else if (hh > 255) hh = 255;
                int hm = ground != null ? ground.height_min : -1;
                if (hm < 0) hm = 255; else if (hm > 255) hm = 255;

                byte ti = _tiles[i];
                byte prop = PropCode(t);
                if (_heights[i] == (byte)hh && _bases[i] == (byte)hm && _props[i] == prop && _architecture[i] == ArchitectureAt(t)
                    && ti < _kindList.Count && _kindList[ti] == mat
                    && _biomes[i] < _biomeList.Count && _biomeList[_biomes[i]] == BiomeOf(t, ground, top))
                {
                    continue;
                }
                WriteCell(i, t);
                fixedCount++;
            }
        }
        if (fixedCount > 0)
        {
            VerifyFixes += fixedCount;
            Main.Log("[dirty] full verify fixed " + fixedCount + " cells the hook missed");
        }
        return fixedCount;
    }

    // ------------------------------------------------------------------
    // 单位
    // ------------------------------------------------------------------

    /// <summary>
    /// 扫一遍单位，把单位、国家和事件分别塞进三份表。
    /// 输出表由调用方造（每轮一份新的），这里只往里加，不读旧内容。
    /// </summary>
    private static void CollectActors(MapBox world, List<WbActor> actors, List<WbKingdom> kingdoms, List<WbEvent> events)
    {
        var kingdomsSeen = new Dictionary<int, Kingdom>();
        var kingdomUnits = new Dictionary<int, int>();

        var units = world.units != null ? world.units.getSimpleList() : null;
        bool bedrock = FocusTileX>=0 && FocusTileZ>=0 && WbMcBridge.Be.BeServer.PlayersInGame>0;
        int viewers = (JavaFoci==null ? 0 : JavaFoci.Length) + (bedrock ? 1 : 0);
        bool filter = viewers>0;
        int limit = ActorLimit * Math.Max(1,viewers);
        int r = Math.Max(8, FocusRadiusTiles);
        if (units != null)
        {
            foreach (Actor actor in units)
            {
                ActorData ad = WbAccess.Data(actor);
                if (actor == null || ad == null)
                {
                    continue;
                }
                if (McPlayerActor.IsAvatar(ad.id)) continue;
                WorldTile at = actor.current_tile;
                if (at != null && filter)
                {
                    // 先按距离筛，再取名（getName 会造字符串，是这里最贵的调用）
                    if (!NearViewer(at.x,at.y,r,bedrock))
                    {
                        continue;
                    }
                }
                if (McPlayerActor.IsAvatar(ad.id)) continue;
                if (actors.Count >= limit)
                {
                    break;
                }
                int kingdomId = actor.kingdom != null ? (int)actor.kingdom.id : 0;

                // 位置取**连续**坐标，不是格子坐标：
                //   `BaseSimObject.current_position` 是单位自己 MoveTowards 出来的小数格位置
                //   （`Actor.updateMovement` 里往 `next_step_position` 一格一格走），
                //   而 `WorldTile.posV3 = tile + sprite_offset`，sprite_offset = (0.5, 0.5)，
                //   所以它和 `at.pos + 0.5`（格子中心）是同一套坐标，不用补偏移。
                // 用格子坐标的话，单位位置永远吸附在格心，位移的最小粒度就是 1 格 = 4 方块，
                // MC 那边发得再勤也只能是「四格一跳」。
                // 刚生成 / 被传送时它可能是 `Globals.emptyVector`(-100000,-10000)，那就退回格心。
                float ax = at != null ? at.pos.x + 0.5f : 0f;
                float ay = at != null ? at.pos.y + 0.5f : 0f;
                Vector2 cp = actor.current_position;
                if (cp.x >= -1f && cp.y >= -1f && cp.x <= _w + 1 && cp.y <= _h + 1)
                {
                    ax = cp.x;
                    ay = cp.y;
                }

                var dto = new WbActor
                {
                    id = ad.id,
                    race = actor.asset != null ? actor.asset.id : "unknown",
                    x = ax,
                    y = ay,
                    hp = actor.getHealth(),
                    max_hp = actor.getMaxHealth(),
                    kingdom = kingdomId,
                    name = actor.getName(),
                    alive = actor.isAlive(),
                    altitude = actor.position_height,
                };
                dto.baby = EntityMap.IsHuman(dto.race) && actor.isBaby();
                if (actor.citizen_job != null)
                {
                    dto.job = actor.citizen_job.id;
                }
                // 掉血 → 受击；血量掉到 0（或者已经 isAlive=false）→ 死亡。
                // WorldBox 单位死了之后尸体可能还在 units 列表里待一会儿，
                // 只靠「从列表里消失」判死会漏掉整段死亡动画。
                int prevHp;
                bool hadPrev = _prevHp.TryGetValue(ad.id, out prevHp);
                bool dead = dto.hp <= 0 || !dto.alive;
                _seen.Add(ad.id);
                if (dead)
                {
                    if (!hadPrev || prevHp > 0)
                    {
                        events.Add(new WbEvent { id = ad.id, kind = 2 });
                    }
                    _prevHp[ad.id] = dto.hp;
                    _prevX[ad.id] = ax;
                    _prevY[ad.id] = ay;
                    continue;           // 尸体不再当成活着的单位同步
                }

                // 只在有 LiveView 客户端在线时读取可访问贴图；否则这一调用很快返回。
                LiveView.FillActor(dto, actor);
                if (hadPrev && dto.hp < prevHp)
                {
                    events.Add(new WbEvent { id = ad.id, kind = 1 });
                }
                _prevHp[ad.id] = dto.hp;
                _prevX[ad.id] = ax;
                _prevY[ad.id] = ay;

                actors.Add(dto);

                if (kingdomId != 0 && actor.kingdom != null)
                {
                    kingdomsSeen[kingdomId] = actor.kingdom;
                    int n;
                    kingdomUnits.TryGetValue(kingdomId, out n);
                    kingdomUnits[kingdomId] = n + 1;
                }
            }
        }

        // 人没了：上一帧还在、这一帧没见到。
        // 但要排除「只是走出采集半径」的情况 —— 上一帧位置贴着采样边缘的，算离开视野，不报死亡。
        {
            var gone = new List<long>();
            foreach (var kv in _prevHp)
            {
                if (_seen.Contains(kv.Key))
                {
                    continue;
                }
                gone.Add(kv.Key);
                if (filter && _prevX.ContainsKey(kv.Key))
                {
                    float px = _prevX[kv.Key];
                    float py = _prevY[kv.Key];
                    if (!NearViewer(px,py,r-1,bedrock))
                    {
                        continue;       // 贴边的：当它走出了视野
                    }
                }
                events.Add(new WbEvent { id = kv.Key, kind = 2 });
            }
            for (int i = 0; i < gone.Count; i++)
            {
                _prevHp.Remove(gone[i]);
                _prevX.Remove(gone[i]);
                _prevY.Remove(gone[i]);
            }
        }
        _seen.Clear();

        foreach (var kv in kingdomsSeen)
        {
            Kingdom k = kv.Value;
            ColorAsset color = k.getColor();
            int unitsCount;
            kingdomUnits.TryGetValue(kv.Key, out unitsCount);
            kingdoms.Add(new WbKingdom
            {
                id = kv.Key,
                name = k.name != null ? k.name : "",
                color = color != null ? color.color_main : "#888888",
                units = unitsCount,
                cities = k.cities != null ? k.cities.Count : 0,
            });
        }
    }

    /// <summary>下一帧强制全图重扫（换图 / 世界重载时用）</summary>
    public static void ForceRescan()
    {
        _tiles = null;
        DirtyTiles.MarkAll();
    }

    /// <summary>
    /// 世界装载/清空时丢弃上一世界的采集状态。WorldBox 同尺寸重载会原地复用
    /// WorldTile 和单位 id，所以不能靠尺寸/引用/编号判断旧帧是否仍有效。
    /// </summary>
    public static void ResetForWorldChange()
    {
        _tiles = null;
        _heights = null;
        _bases = null;
        _props = null;
        _architecture = null;
        _biomes = null;
        _w = 0;
        _h = 0;
        _prevHp.Clear();
        _prevX.Clear();
        _prevY.Clear();
        _seen.Clear();
        _eventWindow.Clear();
        _eventRound = 0;
        _lastActors = _noActors;
        _lastKingdoms = _noKingdoms;
        _lastEvents = new List<WbEvent>();
        _lastShots = _noShots;
        _lastBlasts = _noBlasts;
        _lastTornadoes = _noTornadoes;
        _lastFireworks = _noFireworks;
        _lastSounds = _noSounds;
        WbProjectileEvents.Clear();
        WbCreatureSounds.Clear();
        LiveView.ResetForWorldChange();
        McPlayerActor.ResetAtlas();
        _nextActorAt = 0f;
        _nextVerifyAt = 0f;
        DirtyTiles.MarkAll();
    }
}
