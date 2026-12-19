using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using WbMcBridge;

/// <summary>
/// 观察并接管 WorldBox 生物声音的播放入口。Actor.playDeathSound / playIdleSound /
/// makeSpawnSound / makeSoundAttack 以及受击音效最终都汇聚到 MusicBox.playSound。
/// 插件客户端在线时，WbAudioStreams 会自己创建 FMOD EventInstance，在上面挂 DSP 实时抓取
/// PCM，经 wbmc:sound 发给客户端播放。原来的 event:/SFX/UNITS/... → Minecraft 声音 id
/// 映射只保留给未装插件/未握手的连接，不会把任何 WorldBox 音频资源存进 MC 模组。
/// </summary>
public static class WbCreatureSounds
{
    public const string Channel = "wbmc:sound";
    public const string Prefix = "event:/SFX/UNITS/";
    private const string HarmonyId = "yg.worldbox.mcbridge.creature-sounds";
    private const int MaxPending = 128;

    private static readonly object Gate = new object();
    private static readonly Queue<WbSound> Pending = new Queue<WbSound>();
    private static bool _installed;
    private static bool _captureLogged;
    private static bool _seenLogged;
    private static bool _guidErrorLogged;

    [ThreadStatic]
    private static bool _skipPostfix;

    [ThreadStatic]
    private static long _soundActorId;

    [ThreadStatic]
    private static Stack<long> _soundActorStack;

    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly FieldInfo ActorDataField = typeof(Actor).GetField("data", AnyInstance);
    private static readonly PropertyInfo ActorIdProperty = typeof(ActorData).GetProperty("id", AnyInstance);

    public static bool Installed { get { return _installed; } }

    public static void Install()
    {
        if (_installed)
        {
            return;
        }
        MethodInfo target = AccessTools.Method(typeof(MusicBox), "playSound",
            new[] { typeof(string), typeof(float), typeof(float), typeof(bool), typeof(bool) });
        MethodInfo tileTarget = AccessTools.Method(typeof(MusicBox), "playSound",
            new[] { typeof(string), typeof(WorldTile), typeof(bool), typeof(bool) });
        if (target == null)
        {
            Main.Log("[sound] MusicBox.playSound(float,float) not found; creature sounds off");
            return;
        }
        try
        {
            Harmony harmony = new Harmony(HarmonyId);
            MethodInfo prefix = AccessTools.Method(typeof(WbCreatureSounds), nameof(PlaySoundPrefix));
            MethodInfo postfix = AccessTools.Method(typeof(WbCreatureSounds), nameof(Postfix));
            harmony.Patch(target,
                prefix: new HarmonyMethod(prefix),
                postfix: new HarmonyMethod(postfix));
            if (tileTarget != null)
            {
                MethodInfo tilePrefix = AccessTools.Method(typeof(WbCreatureSounds), nameof(PlaySoundTilePrefix));
                harmony.Patch(tileTarget, prefix: new HarmonyMethod(tilePrefix));
            }
            else
            {
                Main.Log("[sound] MusicBox.playSound(WorldTile) not found; tile-event capture off");
            }
            PatchSoundSource(harmony, "playDeathSound",
                AccessTools.Method(typeof(Actor), "playDeathSound", new[] { typeof(Actor) }));
            PatchSoundSource(harmony, "playIdleSound",
                AccessTools.Method(typeof(Actor), "playIdleSound", Type.EmptyTypes));
            PatchSoundSource(harmony, "makeSpawnSound",
                AccessTools.Method(typeof(Actor), "makeSpawnSound", new[] { typeof(bool) }));
            PatchSoundSource(harmony, "makeSoundAttack",
                AccessTools.Method(typeof(Actor), "makeSoundAttack", Type.EmptyTypes));
            PatchSoundSource(harmony, "getHit",
                AccessTools.Method(typeof(Actor), "getHit", new[]
                {
                    typeof(float), typeof(bool), typeof(AttackType), typeof(BaseSimObject),
                    typeof(bool), typeof(bool), typeof(bool)
                }));
            _installed = true;
            Main.Log("[sound] WorldBox creature sound observer installed");
        }
        catch (Exception e)
        {
            Main.Log("[sound] creature sound observer failed: " + e);
        }
    }

    public static void Uninstall()
    {
        if (!_installed)
        {
            return;
        }
        try
        {
            new Harmony(HarmonyId).UnpatchSelf();
        }
        catch (Exception e)
        {
            Main.Log("[sound] observer unpatch failed: " + e.Message);
        }
        _installed = false;
        Clear();
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Pending.Clear();
        }
        WbAudioStreams.Clear();
    }

    private static void PatchSoundSource(Harmony harmony, string name, MethodInfo target)
    {
        if (target == null)
        {
            Main.Log("[sound] Actor." + name + " not found; source actor filter incomplete");
            return;
        }
        MethodInfo prefix = AccessTools.Method(typeof(WbCreatureSounds), nameof(SoundSourcePrefix));
        MethodInfo finalizer = AccessTools.Method(typeof(WbCreatureSounds), nameof(SoundSourceFinalizer));
        harmony.Patch(target,
            prefix: new HarmonyMethod(prefix),
            finalizer: new HarmonyMethod(finalizer));
    }

    private static long ActorIdOf(Actor actor)
    {
        if (actor == null || ActorDataField == null || ActorIdProperty == null)
        {
            return -1L;
        }
        try
        {
            object data = ActorDataField.GetValue(actor);
            object id = data != null ? ActorIdProperty.GetValue(data, null) : null;
            return id is long value ? value : -1L;
        }
        catch
        {
            return -1L;
        }
    }

    private static void SoundSourcePrefix(Actor __instance)
    {
        if (_soundActorStack == null)
        {
            _soundActorStack = new Stack<long>();
        }
        _soundActorStack.Push(_soundActorId);
        _soundActorId = ActorIdOf(__instance);
    }

    private static void SoundSourceFinalizer()
    {
        if (_soundActorStack != null && _soundActorStack.Count > 0)
        {
            _soundActorId = _soundActorStack.Pop();
        }
    }

    private static bool TryCaptureCreature(string path, float x, float y)
    {
        if (!WbSnapshot.WantActors || !McEntitySync.AnyLiveViewers)
        {
            return false;
        }
        if (string.IsNullOrEmpty(path) || !path.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        if (!McEntitySync.AnyAudioViewerNearTile(x, y))
        {
            return false;
        }
        if (!_seenLogged)
        {
            _seenLogged = true;
            Main.Log("[sound] creature playSound seen: " + path + " sounds_on=" + MusicBox.sounds_on);
        }
        if (!MusicBox.sounds_on || x < 0f || y < 0f)
        {
            return false;
        }

        FMOD.GUID guid;
        try
        {
            guid = FMODUnity.RuntimeManager.PathToGUID(path);
        }
        catch (Exception e)
        {
            if (!_guidErrorLogged)
            {
                _guidErrorLogged = true;
                Main.Log("[sound] event GUID lookup failed: " + path + ": " + e.Message);
            }
            return false;
        }

        FMOD.Studio.EventInstance instance;
        long sourceActor = _soundActorId > 0L ? _soundActorId : -1L;
        if (!WbAudioStreams.TryPlay(guid, new UnityEngine.Vector3(x, y, 0f), sourceActor, out instance))
        {
            return false;
        }
        if (!_captureLogged)
        {
            _captureLogged = true;
            Main.Log("[sound] creature PCM capture active: " + path);
        }
        return true;
    }

    /// <summary>
    /// 在带 WorldTile 的 playSound 入口直接接管，绕过 WorldBox 的可见性/低画质过滤，
    /// MC 附近单位即使不在 WorldBox 镜头里也能同步真实 PCM。
    /// </summary>
    private static bool PlaySoundTilePrefix(string __0, WorldTile __1)
    {
        try
        {
            if (__1 == null)
            {
                return true;
            }
            float x = __1.pos.x;
            float y = __1.pos.y;
            if (!TryCaptureCreature(__0, x, y))
            {
                return true;
            }
            QueueMapped(__0, x, y);
            return false; // 跳过原方法，不再进入 5 参数重载
        }
        catch (Exception e)
        {
            Main.Log("[sound] tile PCM capture hook: " + e.Message);
            return true;
        }
    }

    /// <summary>
    /// 直接调用 5 参数 playSound(string,float,float,...) 的入口同样接管；
    /// 插件在线时用同一事件 GUID 自己创建、启动并挂 DSP 抓 PCM，返回 false 跳过原版。
    /// </summary>
    private static bool PlaySoundPrefix(string __0, float __1, float __2)
    {
        _skipPostfix = false;
        try
        {
            if (!TryCaptureCreature(__0, __1, __2))
            {
                return true;
            }
            // 同一服务器可能还有未装插件的客户端，旧映射回退仍要入队。
            QueueMapped(__0, __1, __2);
            _skipPostfix = true;
            return false;
        }
        catch (Exception e)
        {
            Main.Log("[sound] PCM capture hook: " + e.Message);
            return true;
        }
    }

    private static void QueueMapped(string path, float x, float y)
    {
        if (!TryMap(path, out string sound, out float pitch))
        {
            return;
        }
        lock (Gate)
        {
            if (Pending.Count >= MaxPending)
            {
                return;
            }
            Pending.Enqueue(new WbSound
            {
                x = x,
                y = y,
                sound = sound,
                volume = 1f,
                pitch = pitch,
            });
        }
    }

    private static void Postfix(string __0, float __1, float __2)
    {
        if (_skipPostfix)
        {
            _skipPostfix = false;
            return;
        }
        try
        {
            if (!WbSnapshot.WantActors || string.IsNullOrEmpty(__0) || __1 < 0f || __2 < 0f)
            {
                return;
            }
            QueueMapped(__0, __1, __2);
        }
        catch (Exception e)
        {
            // 观察器不能打断 WorldBox 原有的声音与 AI 结算。
            Main.Log("[sound] postfix: " + e.Message);
        }
    }

    public static void Drain(List<WbSound> destination)
    {
        if (destination == null)
        {
            Clear();
            return;
        }
        lock (Gate)
        {
            while (Pending.Count > 0)
            {
                destination.Add(Pending.Dequeue());
            }
        }
    }

    /// <summary>把 WorldBox Units 音效事件路径映射到 Minecraft 声音 id。</summary>
    public static bool TryMap(string path, out string sound, out float pitch)
    {
        sound = null;
        pitch = 1f;
        if (string.IsNullOrEmpty(path) || !path.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        string rest = path.Substring(Prefix.Length);
        int slash = rest.IndexOf('/');
        if (slash <= 0 || slash + 1 >= rest.Length)
        {
            return false;
        }
        string race = rest.Substring(0, slash).ToLowerInvariant();
        int lastSlash = rest.LastIndexOf('/');
        string action = rest.Substring(lastSlash + 1).ToLowerInvariant();
        string baseId = BaseForRace(race);

        if (baseId == "entity.ender_dragon")
        {
            if (action == "death" || action == "hurt")
            {
                sound = baseId + "." + action;
            }
            else if (action == "fire_breath")
            {
                sound = "entity.ender_dragon.growl";
            }
            else if (action == "swoop")
            {
                sound = "entity.ender_dragon.flap";
            }
            else
            {
                sound = "entity.ender_dragon.ambient";
            }
        }
        else if (baseId == "entity.slime")
        {
            sound = action == "hurt" ? "entity.slime.hurt"
                : action == "death" ? "entity.slime.death" : "entity.slime.squish";
        }
        else
        {
            switch (action)
            {
                case "hurt": sound = baseId + ".hurt"; break;
                case "death": sound = baseId + ".death"; break;
                default: sound = AmbientFor(baseId); break;
            }
        }

        if (!string.IsNullOrEmpty(sound))
        {
            if (action == "spawn")
            {
                pitch = 1.08f;
            }
            else if (action == "attack")
            {
                pitch = 0.96f;
            }
            return true;
        }
        return false;
    }

    private static string AmbientFor(string baseId)
    {
        switch (baseId)
        {
            case "entity.bee": return "entity.bee.loop";
            case "entity.turtle": return "entity.turtle.ambient_land";
            case "entity.allay": return "entity.allay.ambient_without_item";
            default: return baseId + ".ambient";
        }
    }

    private static string BaseForRace(string race)
    {
        if (Has(race, "human") || Has(race, "elf") || Has(race, "dwarf") || Has(race, "druid") ||
            Has(race, "villager"))
        {
            return "entity.villager";
        }
        if (Has(race, "orc")) return "entity.piglin";
        if (Has(race, "bandit")) return "entity.pillager";
        if (Has(race, "zombie")) return "entity.zombie";
        if (Has(race, "skeleton")) return "entity.skeleton";
        if (Has(race, "spider")) return "entity.spider";
        if (Has(race, "dragon")) return "entity.ender_dragon";
        if (Has(race, "cold")) return "entity.stray";
        if (Has(race, "ghost")) return "entity.vex";
        if (Has(race, "slime")) return "entity.slime";
        if (Has(race, "demon") || Has(race, "fire_elemental") || Has(race, "blaze")) return "entity.blaze";
        if (Has(race, "wolf")) return "entity.wolf";
        if (Has(race, "bear")) return "entity.polar_bear";
        if (Has(race, "cat")) return "entity.cat";
        if (Has(race, "fox")) return "entity.fox";
        if (Has(race, "rabbit")) return "entity.rabbit";
        if (Has(race, "chicken")) return "entity.chicken";
        if (Has(race, "cow")) return "entity.cow";
        if (Has(race, "sheep")) return "entity.sheep";
        if (Has(race, "pig")) return "entity.pig";
        if (Has(race, "horse")) return "entity.horse";
        if (Has(race, "frog")) return "entity.frog";
        if (Has(race, "bee")) return "entity.bee";
        if (Has(race, "bat")) return "entity.bat";
        if (Has(race, "goat")) return "entity.goat";
        if (Has(race, "panda")) return "entity.panda";
        if (Has(race, "parrot")) return "entity.parrot";
        if (Has(race, "turtle")) return "entity.turtle";
        if (Has(race, "dolphin")) return "entity.dolphin";
        if (Has(race, "squid")) return "entity.squid";
        if (Has(race, "fish")) return "entity.cod";
        if (Has(race, "rat") || Has(race, "snake")) return "entity.silverfish";
        if (Has(race, "fairy")) return "entity.allay";
        return "entity.villager";
    }

    private static bool Has(string race, string part)
    {
        return race.IndexOf(part, StringComparison.Ordinal) >= 0;
    }
}
