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

    [ThreadStatic]
    private static bool _captureCreature;

    public static bool Installed { get { return _installed; } }

    public static void Install()
    {
        if (_installed)
        {
            return;
        }
        MethodInfo target = AccessTools.Method(typeof(MusicBox), "playSound",
            new[] { typeof(string), typeof(float), typeof(float), typeof(bool), typeof(bool) });
        MethodInfo oneShot = AccessTools.Method(typeof(MusicBox), "PlayOneShot",
            new[] { typeof(FMOD.GUID), typeof(UnityEngine.Vector3), typeof(bool) });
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
            MethodInfo finalizer = AccessTools.Method(typeof(WbCreatureSounds), nameof(PlaySoundFinalizer));
            harmony.Patch(target,
                prefix: new HarmonyMethod(prefix),
                postfix: new HarmonyMethod(postfix),
                finalizer: new HarmonyMethod(finalizer));
            if (oneShot == null)
            {
                Main.Log("[sound] MusicBox.PlayOneShot(GUID,Vector3,bool) not found; PCM capture off");
            }
            else
            {
                MethodInfo capture = AccessTools.Method(typeof(WbCreatureSounds), nameof(PlayOneShotPrefix));
                harmony.Patch(oneShot, prefix: new HarmonyMethod(capture));
            }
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

    private static void PlaySoundPrefix(string __0, float __1, float __2)
    {
        _captureCreature = false;
        try
        {
            if (!WbSnapshot.WantActors || !McEntitySync.AnyLiveViewers)
            {
                return;
            }
            if (string.IsNullOrEmpty(__0) || !__0.StartsWith(Prefix, StringComparison.Ordinal))
            {
                return;
            }
            if (!MusicBox.sounds_on || __1 < 0f || __2 < 0f)
            {
                return;
            }
            _captureCreature = true;
        }
        catch
        {
            _captureCreature = false;
        }
    }

    private static void PlaySoundFinalizer()
    {
        _captureCreature = false;
    }

    /// <summary>
    /// playSound 内部紧接着调用 PlayOneShot。只有这个线程标记为生物音效且插件在线时，
    /// 才由 WbAudioStreams 自己创建并启动事件实例，再挂 DSP 抓 PCM；否则放行原版。
    /// </summary>
    private static bool PlayOneShotPrefix(FMOD.GUID __0, UnityEngine.Vector3 __1, bool __2,
        ref FMOD.Studio.EventInstance __result)
    {
        if (!_captureCreature || !__2)
        {
            return true;
        }
        try
        {
            FMOD.Studio.EventInstance instance;
            if (WbAudioStreams.TryPlay(__0, __1, out instance))
            {
                __result = instance;
                return false;
            }
        }
        catch (Exception e)
        {
            Main.Log("[sound] PCM playback hook: " + e.Message);
        }
        return true;
    }

    private static void Postfix(string __0, float __1, float __2)
    {
        _captureCreature = false;
        try
        {
            if (!WbSnapshot.WantActors || string.IsNullOrEmpty(__0) || __1 < 0f || __2 < 0f)
            {
                return;
            }
            if (!TryMap(__0, out string sound, out float pitch))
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
                    x = __1,
                    y = __2,
                    sound = sound,
                    volume = 1f,
                    pitch = pitch,
                });
            }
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
