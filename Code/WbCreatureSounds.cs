using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using WbMcBridge;

/// <summary>
/// 观察 WorldBox 生物播放声音：钩的是原版 MusicBox.playSound(string, float, float, bool, bool)。
/// Actor.playDeathSound / playIdleSound / makeSpawnSound / makeSoundAttack 以及 getHit 的 creature 声音
/// 最终都汇聚到这里。只把 event:/SFX/UNITS/... 的路径映射成 Minecraft 声音 id 放进短队列，
/// 由 WbSnapshot 随帧发布；不会把任何 WorldBox 音频资源存进 MC 模组。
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

    public static bool Installed { get { return _installed; } }

    public static void Install()
    {
        if (_installed)
        {
            return;
        }
        MethodInfo target = AccessTools.Method(typeof(MusicBox), "playSound",
            new[] { typeof(string), typeof(float), typeof(float), typeof(bool), typeof(bool) });
        if (target == null)
        {
            Main.Log("[sound] MusicBox.playSound(float,float) not found; creature sounds off");
            return;
        }
        try
        {
            MethodInfo postfix = AccessTools.Method(typeof(WbCreatureSounds), nameof(Postfix));
            new Harmony(HarmonyId).Patch(target, postfix: new HarmonyMethod(postfix));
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
    }

    private static void Postfix(string __0, float __1, float __2)
    {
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
