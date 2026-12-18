using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using WbMcBridge;

/// <summary>
/// 只观察 WorldBox 投射物的命中：爆炸类型到达目标时把位置排入视觉队列，
/// 由 WbSnapshot 发布给各 MC 连接播 cb 32 爆炸包。这里不改投射物、伤害或地形。
/// </summary>
public static class WbProjectileEvents
{
    private const string HarmonyId = "yg.worldbox.mcbridge.projectile-effects";
    private const int MaxPending = 64;

    private static readonly object Gate = new object();
    private static readonly List<WbBlast> Pending = new List<WbBlast>();
    private static bool _installed;

    public static bool Installed { get { return _installed; } }

    public static void Install()
    {
        if (_installed)
        {
            return;
        }
        MethodInfo target = AccessTools.Method(typeof(Projectile), "targetReached", Type.EmptyTypes);
        if (target == null)
        {
            Main.Log("[fx] Projectile.targetReached not found; explosion visuals off");
            return;
        }
        try
        {
            MethodInfo postfix = AccessTools.Method(typeof(WbProjectileEvents), nameof(OnTargetReached));
            new Harmony(HarmonyId).Patch(target, postfix: new HarmonyMethod(postfix));
            _installed = true;
            Main.Log("[fx] projectile explosion observer installed");
        }
        catch (Exception e)
        {
            Main.Log("[fx] projectile explosion observer failed: " + e);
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
            Main.Log("[fx] projectile observer unpatch failed: " + e.Message);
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

    private static void OnTargetReached(Projectile __instance)
    {
        try
        {
            if (!WbSnapshot.WantActors || __instance == null || __instance.asset == null ||
                __instance.asset.id == null)
            {
                return;
            }
            ProjectileAsset asset = __instance.asset;
            string fx = asset.end_effect ?? string.Empty;
            bool explosion = fx.IndexOf("explosion", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!explosion)
            {
                switch (asset.id)
                {
                    case "fireball":
                    case "firebomb":
                    case "plasma_ball":
                    case "madness_ball":
                    case "cannonball":
                        explosion = true;
                        break;
                }
            }
            if (!explosion)
            {
                return;
            }
            Vector2 p = __instance.getCurrentPosition();
            float h = __instance.getCurrentHeight();
            if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(h) || float.IsInfinity(p.x) ||
                float.IsInfinity(p.y) || float.IsInfinity(h))
            {
                return;
            }
            int radius = Math.Max(1, Math.Min(8, asset.terraform_range));
            lock (Gate)
            {
                if (Pending.Count >= MaxPending)
                {
                    return;
                }
                Pending.Add(new WbBlast
                {
                    x = p.x,
                    y = p.y,
                    h = h,
                    radius = radius,
                });
            }
        }
        catch (Exception e)
        {
            // 观察器只负责视觉，任何异常都不能打断本体投射物结算。
            Main.Log("[fx] targetReached postfix: " + e.Message);
        }
    }

    public static void Drain(List<WbBlast> destination)
    {
        if (destination == null)
        {
            Clear();
            return;
        }
        lock (Gate)
        {
            for (int i = 0; i < Pending.Count; i++)
            {
                destination.Add(Pending[i]);
            }
            Pending.Clear();
        }
    }
}
