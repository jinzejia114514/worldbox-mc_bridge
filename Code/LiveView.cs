using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace WbMcBridge
{
    /// <summary>
    /// 客户端安装 NeoForge 模组时，用 32×32 实时贴图还原 WorldBox 单位的本来外观，
    /// 并把 MC 玩家皮肤回填到 WorldBox；没装插件的连接保持原有实体映射。
    ///
    /// 所有 Unity 调用都在主线程执行；连接线程只把图像排进队列或调用 Ping。
    /// </summary>
    internal static partial class LiveView
    {
        public const string Channel = "wbmc:view";
        public const int Side = 32;
        public const int Bytes = Side * Side * 4;
        private const string HarmonyId = "yg.worldbox.mcbridge.liveview";
        private const int ImageLifetimeMs = 3000;
        private const int PlayerSide = 10;

        private sealed class Incoming
        {
            public int Viewer;
            public byte[] Pixels;
        }

        private sealed class PlayerIcon
        {
            public Texture2D Texture;
            public Sprite Sprite;
        }

        private static readonly object Gate = new object();
        private static readonly ConcurrentQueue<Incoming> Inbox = new ConcurrentQueue<Incoming>();

        private static readonly Dictionary<int, PlayerIcon> PlayerIcons = new Dictionary<int, PlayerIcon>();
        private static readonly Dictionary<Actor, int> ActorViewers =
            new Dictionary<Actor, int>(ReferenceComparer<Actor>.Instance);

        private static readonly Dictionary<Sprite, byte[]> Frames = new Dictionary<Sprite, byte[]>();
        private static readonly Dictionary<Tuple<Sprite, Sprite, int, int>, byte[]> Composed =
            new Dictionary<Tuple<Sprite, Sprite, int, int>, byte[]>();

        private static readonly MethodInfo Render =
            typeof(Actor).GetMethod("getSpriteToRender", (BindingFlags)52);
        private static readonly MethodInfo CheckHead =
            typeof(Actor).GetMethod("checkSpriteHead", (BindingFlags)52);
        private static readonly FieldInfo Head =
            typeof(Actor).GetField("cached_sprite_head", (BindingFlags)52);
        private static readonly FieldInfo Offset =
            typeof(AnimationFrameData).GetField("pos_head", (BindingFlags)52);
        private static readonly FieldInfo Flip =
            typeof(Actor).GetField("flip", (BindingFlags)52);

        private static long _expires;
        private static Texture2D _read;
        private static int _remaining;
        private static bool _warned;
        private static bool _logged;
        private static bool _tornadoCaptureWarned;
        private static bool _patched;
        private static volatile bool _hasBindings;
        private static volatile bool _hasPublishedIcons;

        public static bool Active { get { return Interlocked.Read(ref _expires) >= WbClock.Ms; } }
        public static bool Installed { get { return _patched; } }

        /// <summary>由已启用 LiveView 的连接线程调用，给主线程采集端一个短暂有效期。</summary>
        public static void Ping()
        {
            Interlocked.Exchange(ref _expires, WbClock.Ms + ImageLifetimeMs);
        }

        /// <summary>连接线程收到 wbmc:view 的 op 2 图像后入队。</summary>
        public static void Receive(byte[] payload, int viewerId)
        {
            if (viewerId <= 0 || payload == null || payload.Length != Bytes + 3 || payload[0] != 2)
            {
                return;
            }
            if (Inbox.Count < 96)
            {
                Inbox.Enqueue(new Incoming { Viewer = viewerId, Pixels = payload });
            }
        }

        /// <summary>断线和图片按同一队列处理，避免迟到的待处理帧在清理后重新创建贴图。</summary>
        public static void RemoveViewer(int viewerId)
        {
            if (viewerId > 0)
            {
                Inbox.Enqueue(new Incoming { Viewer = viewerId, Pixels = null });
            }
        }

        /// <summary>主线程：把一个玩家化身绑定到其 MC 会话号，用于显示客户端回传的皮肤。</summary>
        public static void BindPlayerActor(int viewerId, Actor actor)
        {
            if (viewerId <= 0 || actor == null)
            {
                return;
            }
            lock (Gate)
            {
                var stale = new List<Actor>();
                foreach (var pair in ActorViewers)
                {
                    if (pair.Value == viewerId || ReferenceEquals(pair.Key, actor))
                    {
                        stale.Add(pair.Key);
                    }
                }
                for (int i = 0; i < stale.Count; i++)
                {
                    ActorViewers.Remove(stale[i]);
                }
                ActorViewers[actor] = viewerId;
                _hasBindings = true;
            }
        }

        public static void UnbindPlayerActor(Actor actor)
        {
            if (actor == null)
            {
                return;
            }
            lock (Gate)
            {
                ActorViewers.Remove(actor);
                _hasBindings = ActorViewers.Count > 0;
            }
        }

        /// <summary>世界切换时丢弃旧的 Actor 引用；玩家贴图仍保留给仍连接的玩家。</summary>
        public static void ResetForWorldChange()
        {
            lock (Gate)
            {
                ActorViewers.Clear();
                _hasBindings = false;
            }
            Frames.Clear();
            Composed.Clear();
            ResetCards();
        }

        public static void Install()
        {
            if (_patched)
            {
                return;
            }
            try
            {
                var harmony = new Harmony(HarmonyId);
                Patch(harmony, "calculateMainSprite", Type.EmptyTypes, nameof(MainSpritePostfix));
                Patch(harmony, "calculateColoredSprite", new[] { typeof(Sprite), typeof(bool) },
                    nameof(ColoredSpritePostfix));
                Patch(harmony, "getSpriteToRender", Type.EmptyTypes, nameof(RenderSpritePostfix));
                Patch(harmony, "hasColoredSprite", Type.EmptyTypes, nameof(HasColoredPostfix));
                _patched = true;
                Main.Log("[view] player sprite override hooks installed");
            }
            catch (Exception e)
            {
                Main.Log("[view] player sprite override hooks failed: " + e);
            }
        }

        public static void Uninstall()
        {
            if (!_patched)
            {
                return;
            }
            try
            {
                new Harmony(HarmonyId).UnpatchSelf();
            }
            catch (Exception e)
            {
                Main.Log("[view] unpatch failed: " + e.Message);
            }
            _patched = false;
            lock (Gate)
            {
                ActorViewers.Clear();
                _hasBindings = false;
                foreach (PlayerIcon icon in PlayerIcons.Values)
                {
                    if (icon.Texture != null) UnityEngine.Object.Destroy(icon.Texture);
                    if (icon.Sprite != null) UnityEngine.Object.Destroy(icon.Sprite);
                }
                PlayerIcons.Clear();
                _hasPublishedIcons = false;
            }
            Inbox.Clear();
        }

        private static void Patch(Harmony harmony, string name, Type[] args, string postfixName)
        {
            MethodInfo target = AccessTools.Method(typeof(Actor), name, args);
            if (target == null)
            {
                Main.Log("[view] Actor." + name + " not found, hook skipped");
                return;
            }
            MethodInfo postfix = AccessTools.Method(typeof(LiveView), postfixName);
            harmony.Patch(target, postfix: new HarmonyMethod(postfix));
        }

        private static bool TryGetActorSprite(Actor actor, out Sprite sprite)
        {
            sprite = null;
            if (!_hasBindings || !_hasPublishedIcons || actor == null)
            {
                return false;
            }
            // ActorManager 会在线程池的 Parallel.For 中调用 calculateMainSprite/hasColoredSprite，
            // 因此渲染线程读取的映射必须和主线程的绑定/换肤共用同一把锁。
            lock (Gate)
            {
                if (!ActorViewers.TryGetValue(actor, out int viewer) ||
                    !PlayerIcons.TryGetValue(viewer, out PlayerIcon icon) || icon == null)
                {
                    return false;
                }
                sprite = icon.Sprite;
                return sprite != null;
            }
        }

        internal static void MainSpritePostfix(Actor __instance, ref Sprite __result)
        {
            if (TryGetActorSprite(__instance, out Sprite sprite))
            {
                __result = sprite;
            }
        }

        internal static void ColoredSpritePostfix(Actor __instance, ref Sprite __result)
        {
            if (TryGetActorSprite(__instance, out Sprite sprite))
            {
                __result = sprite;
            }
        }

        internal static void RenderSpritePostfix(Actor __instance, ref Sprite __result)
        {
            if (TryGetActorSprite(__instance, out Sprite sprite))
            {
                __result = sprite;
            }
        }

        internal static void HasColoredPostfix(Actor __instance, ref bool __result)
        {
            if (__result && TryGetActorSprite(__instance, out _))
            {
                __result = false;
            }
        }

        /// <summary>主线程每轮调用：处理客户端回传的玩家贴图和断开清理。</summary>
        public static void Tick()
        {
            _remaining = 3;
            int processed = 0;
            while (processed < 3 && Inbox.TryDequeue(out Incoming message))
            {
                if (message.Pixels == null)
                {
                    RemoveViewerNow(message.Viewer);
                    continue;
                }
                processed++;
                ApplyPlayerImage(message);
            }
        }

        private static void RemoveViewerNow(int viewerId)
        {
            PlayerIcon icon = null;
            lock (Gate)
            {
                var stale = new List<Actor>();
                foreach (var pair in ActorViewers)
                {
                    if (pair.Value == viewerId)
                    {
                        stale.Add(pair.Key);
                    }
                }
                for (int i = 0; i < stale.Count; i++)
                {
                    ActorViewers.Remove(stale[i]);
                }
                _hasBindings = ActorViewers.Count > 0;
                PlayerIcons.TryGetValue(viewerId, out icon);
                PlayerIcons.Remove(viewerId);
                _hasPublishedIcons = PlayerIcons.Count > 0;
            }
            if (icon != null)
            {
                // 玩家覆盖贴图在 Capture 中直接返回，不进入头部合成缓存。
                if (icon.Sprite != null) Frames.Remove(icon.Sprite);
                if (icon.Sprite != null) UnityEngine.Object.Destroy(icon.Sprite);
                if (icon.Texture != null) UnityEngine.Object.Destroy(icon.Texture);
            }
        }

        private static void ApplyPlayerImage(Incoming message)
        {
            if (message == null || message.Pixels == null || message.Pixels.Length != Bytes + 3)
            {
                return;
            }
            byte[] p = message.Pixels;
            var colors = new Color32[Side * Side];
            int visible = 0;
            for (int i = 0, j = 3; i < colors.Length; i++, j += 4)
            {
                colors[i] = new Color32(p[j], p[j + 1], p[j + 2], p[j + 3]);
                if (p[j + 3] > 10)
                {
                    visible++;
                }
            }
            if (visible == 0)
            {
                return;
            }

            Color32[] small = Resize(colors, Side, PlayerSide);
            PlayerIcon icon;
            bool existing;
            lock (Gate)
            {
                existing = PlayerIcons.TryGetValue(message.Viewer, out icon);
            }
            if (existing && icon != null)
            {
                if (icon.Texture != null)
                {
                    icon.Texture.SetPixels32(small);
                    icon.Texture.Apply(false, false);
                    // 贴图对象本身没变，Capture 的 Sprite 缓存要失效后才会把新皮肤传给其他玩家。
                    if (icon.Sprite != null) Frames.Remove(icon.Sprite);
                }
                return;
            }

            Texture2D texture = new Texture2D(PlayerSide, PlayerSide, TextureFormat.RGBA32, false);
            texture.filterMode = FilterMode.Point;
            texture.SetPixels32(small);
            texture.Apply(false, false);
            Sprite sprite = Sprite.Create(texture, new Rect(0, 0, PlayerSide, PlayerSide),
                new Vector2(0.5f, 0.05f), 1f);
            icon = new PlayerIcon { Texture = texture, Sprite = sprite };
            lock (Gate)
            {
                PlayerIcons[message.Viewer] = icon;
                _hasPublishedIcons = true;
            }
            if (!_logged)
            {
                _logged = true;
                Main.Log("[view] MC player frame pixels=" + visible);
            }
        }

        private static Color32[] Resize(Color32[] src, int side, int size)
        {
            var dst = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int r = 0, g = 0, b = 0, a = 0, n = 0;
                    for (int v = y * side / size; v < (y + 1) * side / size; v++)
                    {
                        for (int u = x * side / size; u < (x + 1) * side / size; u++)
                        {
                            Color32 p = src[v * side + u];
                            r += p.r * p.a;
                            g += p.g * p.a;
                            b += p.b * p.a;
                            a += p.a;
                            n++;
                        }
                    }
                    if (a > 0)
                    {
                        dst[y * size + x] = new Color32((byte)(r / a), (byte)(g / a), (byte)(b / a),
                            (byte)Math.Min(255, 2 * a / Math.Max(1, n)));
                    }
                }
            }
            return dst;
        }

        /// <summary>
        /// 主线程：读取一个 WorldBox 单位的当前主贴图（含头部合成），缓存到 32×32 帧。
        /// 返回 null 表示本采样暂不可用（已达本轮读回上限、设备不支持或贴图为空）。
        /// </summary>
        private static byte[] Capture(Actor a, out bool flip, out float aspect, out Sprite body)
        {
            flip = false;
            aspect = 1f;
            body = null;
            if (a == null || a.asset == null || !Active ||
                SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                return null;
            }
            try
            {
                flip = Flip != null && (bool)Flip.GetValue(a);
                bool overridden = TryGetActorSprite(a, out _);
                Sprite sprite = Render != null ? (Sprite)Render.Invoke(a, null) : null;
                if (!sprite || !sprite.texture)
                {
                    return null;
                }
                aspect = Mathf.Clamp(sprite.rect.width / Mathf.Max(1f, sprite.rect.height), 0.35f, 3f);
                body = overridden ? null : sprite;
                byte[] pixels = ReadFrame(sprite);
                if (pixels == null || overridden || CheckHead == null || Head == null || Offset == null)
                {
                    return pixels;
                }

                var anim = a.getAnimationFrameData();
                if (anim == null || !anim.show_head)
                {
                    return pixels;
                }
                try
                {
                    CheckHead.Invoke(a, null);
                    var top = Head.GetValue(a) as Sprite;
                    if (!top || top == sprite || !top.texture)
                    {
                        return pixels;
                    }
                    var pos = sprite.pivot + (Vector2)Offset.GetValue(anim) - top.pivot;
                    int left = Mathf.RoundToInt(Side * pos.x / sprite.rect.width);
                    int bottom = Mathf.RoundToInt(Side * pos.y / sprite.rect.height);
                    var key = Tuple.Create(sprite, top, left, bottom);
                    byte[] result;
                    if (Composed.TryGetValue(key, out result))
                    {
                        return result;
                    }
                    var layer = ReadFrame(top);
                    if (layer == null)
                    {
                        return pixels;
                    }
                    int w = Mathf.Max(1, Mathf.RoundToInt(Side * top.rect.width / sprite.rect.width));
                    int h = Mathf.Max(1, Mathf.RoundToInt(Side * top.rect.height / sprite.rect.height));
                    result = (byte[])pixels.Clone();
                    for (int y = Math.Max(0, bottom); y < Math.Min(Side, bottom + h); y++)
                    {
                        for (int x = Math.Max(0, left); x < Math.Min(Side, left + w); x++)
                        {
                            int src = 4 * (((y - bottom) * Side / h) * Side + (x - left) * Side / w);
                            if (layer[src + 3] > 100)
                            {
                                Buffer.BlockCopy(layer, src, result, 4 * (y * Side + x), 4);
                            }
                        }
                    }
                    if (Composed.Count >= 512)
                    {
                        Composed.Clear();
                    }
                    Composed[key] = result;
                    return result;
                }
                catch (Exception ex)
                {
                    if (!_warned)
                    {
                        Main.Log("[view] head: " + ex.Message);
                        _warned = true;
                    }
                    return pixels;
                }
            }
            catch (Exception e)
            {
                if (!_warned)
                {
                    Main.Log("[view] " + e);
                    _warned = true;
                }
                return null;
            }
        }

        /// <summary>
        /// 主线程：抓取 fx_tornado 当前 Sprite，走和其它生物相同的 32×32 贴图通道。
        /// </summary>
        public static byte[] CaptureTornado(TornadoEffect effect, out bool flip, out float aspect)
        {
            flip = false;
            aspect = 1f;
            if (effect == null || !Active ||
                SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                return null;
            }
            try
            {
                SpriteRenderer renderer = effect.GetComponent<SpriteRenderer>();
                if (renderer == null)
                {
                    if (!_tornadoCaptureWarned)
                    {
                        _tornadoCaptureWarned = true;
                        Main.Log("[view] tornado SpriteRenderer missing");
                    }
                    return null;
                }
                Sprite sprite = renderer.sprite;
                if (!sprite || !sprite.texture)
                {
                    if (!_tornadoCaptureWarned)
                    {
                        _tornadoCaptureWarned = true;
                        Main.Log("[view] tornado sprite missing");
                    }
                    return null;
                }
                flip = renderer.flipX;
                aspect = Mathf.Clamp(sprite.rect.width / Mathf.Max(1f, sprite.rect.height), 0.35f, 3f);
                return ReadFrame(sprite);
            }
            catch (Exception e)
            {
                if (!_warned)
                {
                    _warned = true;
                    Main.Log("[view] tornado capture: " + e.Message);
                }
                return null;
            }
        }

        /// <summary>主线程：把 LiveView 的帧与尺寸写进纯数据快照。</summary>
        public static void FillActor(WbActor dto, Actor actor)
        {
            if (dto == null || actor == null || !Active)
            {
                return;
            }
            bool flip;
            float aspect;
            Sprite body;
            byte[] view = Capture(actor, out flip, out aspect, out body);
            if (WbClock.Ms < Interlocked.Read(ref _detailsUntil))
                FillDetails(dto, actor, body);
            if (view == null)
            {
                return;
            }
            dto.view = view;
            dto.flip = flip;
            dto.aspect = aspect;
            int size = actor.asset == null ? 13 : (int)actor.asset.actor_size;
            float height = size == 17 ? 4.5f : size > 13 ? 1.8f + (size - 13) * 0.27f : 0.44f + 0.105f * size;
            if (actor.isBaby())
            {
                height *= 0.65f;
            }
            dto.displayHeight = height;
        }

        private static byte[] ReadFrame(Sprite sprite)
        {
            byte[] cached;
            if (Frames.TryGetValue(sprite, out cached))
            {
                return cached;
            }
            if (_remaining-- <= 0)
            {
                return null;
            }
            Rect rect = sprite.textureRect;
            Texture2D texture = sprite.texture;
            if (!_read)
            {
                _read = new Texture2D(Side, Side, TextureFormat.RGBA32, false);
            }
            RenderTexture previous = RenderTexture.active;
            RenderTexture rt = RenderTexture.GetTemporary(Side, Side, 0, RenderTextureFormat.ARGB32);
            try
            {
                Graphics.Blit(texture, rt,
                    new Vector2(rect.width / texture.width, rect.height / texture.height),
                    new Vector2(rect.x / texture.width, rect.y / texture.height));
                RenderTexture.active = rt;
                _read.ReadPixels(new Rect(0, 0, Side, Side), 0, 0, false);
                Color32[] pixels = _read.GetPixels32();
                byte[] data = new byte[Bytes];
                int visible = 0;
                for (int i = 0, j = 0; i < pixels.Length; i++, j += 4)
                {
                    Color32 c = pixels[i];
                    data[j] = c.r;
                    data[j + 1] = c.g;
                    data[j + 2] = c.b;
                    data[j + 3] = c.a;
                    if (c.a > 10)
                    {
                        visible++;
                    }
                }
                if (visible == 0 || (visible == pixels.Length && data[0] == 205 && data[3] == 205))
                {
                    return null;
                }
                if (!_logged)
                {
                    _logged = true;
                    Main.Log("[view] WB frame pixels=" + visible);
                }
                if (Frames.Count >= 512)
                {
                    Frames.Clear();
                }
                Frames[sprite] = data;
                return data;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
        {
            internal static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();

            public bool Equals(T x, T y) { return ReferenceEquals(x, y); }
            public int GetHashCode(T obj) { return obj == null ? 0 : RuntimeHelpers.GetHashCode(obj); }
        }
    }
}
