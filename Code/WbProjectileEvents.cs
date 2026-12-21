using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using WbMcBridge;

/// <summary>
/// 观察 WorldBox 的爆炸、投射物命中和烟花视觉事件，把位置排入视觉队列。
/// 只负责表现：不改投射物、伤害、地形或 WorldBox 自身的粒子。
/// </summary>
public static class WbProjectileEvents
{
    private const string HarmonyId = "yg.worldbox.mcbridge.projectile-effects";
    private const int MaxPending = 64;
    private const int MaxFireworks = 64;

    private static readonly object Gate = new object();
    private static readonly List<WbBlast> Pending = new List<WbBlast>();
    private static readonly List<WbFirework> PendingFireworks = new List<WbFirework>();
    private static long _lastBlastQueueMs;
    private static float _lastBlastQueueX;
    private static float _lastBlastQueueY;
    private static float _lastBlastQueueR;
    private static bool _installed;

    public static bool Installed { get { return _installed; } }

    public static void Install()
    {
        if (_installed)
        {
            return;
        }
        MethodInfo projectileTarget = AccessTools.Method(typeof(Projectile), "targetReached", Type.EmptyTypes);
        MethodInfo explodeTile = AccessTools.Method(typeof(MapAction), "explodeTile",
            new[] { typeof(WorldTile), typeof(float), typeof(float), typeof(WorldTile), typeof(TerraformOptions) });
        MethodInfo fireworkSpawn = AccessTools.Method(typeof(Fireworks), "spawnOnTile",
            new[] { typeof(WorldTile) });
        if (projectileTarget == null && explodeTile == null && fireworkSpawn == null)
        {
            Main.Log("[fx] no observer target found; explosion/firework visuals off");
            return;
        }

        var harmony = new Harmony(HarmonyId);
        try
        {
            if (projectileTarget != null)
            {
                harmony.Patch(projectileTarget, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(WbProjectileEvents), nameof(OnTargetReached))));
                Main.Log("[fx] projectile target observer installed");
            }
            if (explodeTile != null)
            {
                harmony.Patch(explodeTile, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(WbProjectileEvents), nameof(OnExplodeTile))));
                Main.Log("[fx] map explosion observer installed");
            }
            if (fireworkSpawn != null)
            {
                harmony.Patch(fireworkSpawn, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(WbProjectileEvents), nameof(OnFireworkSpawn))));
                Main.Log("[fx] firework observer installed");
            }
            else
            {
                Main.Log("[fx] Fireworks.spawnOnTile not found; firework visuals off");
            }
            _installed = true;
        }
        catch (Exception e)
        {
            Main.Log("[fx] effect observer install failed: " + e);
            try { harmony.UnpatchSelf(); }
            catch { }
            _installed = false;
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
            Main.Log("[fx] effect observer unpatch failed: " + e.Message);
        }
        _installed = false;
        Clear();
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Pending.Clear();
            PendingFireworks.Clear();
            _lastBlastQueueMs = 0L;
            _lastBlastQueueX = 0f;
            _lastBlastQueueY = 0f;
            _lastBlastQueueR = 0f;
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
            int radius = Math.Max(1, Math.Min(8, asset.terraform_range));
            EnqueueBlast(p.x, p.y, h, radius);
        }
        catch (Exception e)
        {
            // 观察器只负责视觉，任何异常都不能打断本体投射物结算。
            Main.Log("[fx] targetReached postfix: " + e.Message);
        }
    }

    /// <summary>
    /// MapAction.explodeTile 每个受爆炸影响的格子都会调用；只在爆炸中心入队一次。
    /// 这样 TNT、地雷、水雷和炸弹落点不依赖 Projectile 路径也能同步。
    /// </summary>
    private static void OnExplodeTile(WorldTile pTile, float pDist, float pRadius,
        WorldTile pExplosionCenter, TerraformOptions pOptions)
    {
        try
        {
            if (!WbSnapshot.WantActors || pTile == null || pExplosionCenter == null)
            {
                return;
            }
            // 中心格引用相等；周围格子也会进入 explodeTile，避免整片重复发射爆炸包。
            if (!ReferenceEquals(pTile, pExplosionCenter))
            {
                return;
            }
            if (pRadius <= 0f)
            {
                return;
            }
            float radius = Math.Max(1f, Math.Min(8f, pRadius * 0.6f));
            EnqueueBlast(pTile.pos.x + 0.5f, pTile.pos.y + 0.5f, 0f, radius);
        }
        catch (Exception e)
        {
            Main.Log("[fx] explodeTile prefix: " + e.Message);
        }
    }

    private static void OnFireworkSpawn(Fireworks __instance, WorldTile pTile)
    {
        try
        {
            if (!WbSnapshot.WantActors || pTile == null)
            {
                return;
            }
            lock (Gate)
            {
                if (PendingFireworks.Count >= MaxFireworks)
                {
                    return;
                }
                PendingFireworks.Add(new WbFirework
                {
                    x = pTile.pos.x + 0.5,
                    y = pTile.pos.y + 0.5,
                });
            }
        }
        catch (Exception e)
        {
            Main.Log("[fx] firework spawn prefix: " + e.Message);
        }
    }

    private static void EnqueueBlast(double x, double y, float h, float radius)
    {
        if (double.IsNaN(x) || double.IsNaN(y) || float.IsNaN(h) || float.IsNaN(radius) ||
            double.IsInfinity(x) || double.IsInfinity(y) || float.IsInfinity(h) || float.IsInfinity(radius))
        {
            return;
        }
        lock (Gate)
        {
            long now = WbClock.Ms;
            // Projectile 命中与 explodeTile 中心可能在同一帧重复报同一点；短时去重。
            if (_lastBlastQueueMs != 0L && now - _lastBlastQueueMs <= 150L &&
                Math.Abs(x - _lastBlastQueueX) <= 0.75 && Math.Abs(y - _lastBlastQueueY) <= 0.75 &&
                Math.Abs(radius - _lastBlastQueueR) <= 0.5f)
            {
                return;
            }
            if (Pending.Count >= MaxPending)
            {
                return;
            }
            _lastBlastQueueMs = now;
            _lastBlastQueueX = (float)x;
            _lastBlastQueueY = (float)y;
            _lastBlastQueueR = radius;
            Pending.Add(new WbBlast
            {
                x = x,
                y = y,
                h = h,
                radius = radius,
            });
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

    public static void DrainFireworks(List<WbFirework> destination)
    {
        if (destination == null)
        {
            Clear();
            return;
        }
        lock (Gate)
        {
            for (int i = 0; i < PendingFireworks.Count; i++)
            {
                destination.Add(PendingFireworks[i]);
            }
            PendingFireworks.Clear();
        }
    }
}
