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
    // Nuclear events survive several snapshots so a busy connection cannot miss a one-frame cue.
    private static readonly List<WbBlast> RecentClouds = new List<WbBlast>();
    private static long _cloudSerial;
    private static int _explodeCenterLogs;
    private static int _targetExplosionLogs;
    private static bool _installed;

    public static bool Installed { get { return _installed; } }

    public static void Install()
    {
        if (_installed)
        {
            return;
        }
        MethodInfo projectileTarget = AccessTools.Method(typeof(Projectile), "targetReached", Type.EmptyTypes);
        MethodInfo damageWorld = AccessTools.Method(typeof(MapAction), "damageWorld",
            new[] { typeof(WorldTile), typeof(int), typeof(TerraformOptions), typeof(BaseSimObject) });
        MethodInfo explodeBomb = AccessTools.Method(typeof(ExplosionsEffects), "explodeBomb",
            new[] { typeof(WorldTile), typeof(bool) });
        MethodInfo fireworkSpawn = AccessTools.Method(typeof(Fireworks), "spawnOnTile",
            new[] { typeof(WorldTile) });
        if (projectileTarget == null && damageWorld == null && explodeBomb == null && fireworkSpawn == null)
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
            if (damageWorld != null)
            {
                harmony.Patch(damageWorld, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(WbProjectileEvents), nameof(OnDamageWorld))));
                Main.Log("[fx] map damageWorld observer installed");
            }
            if (explodeBomb != null)
            {
                harmony.Patch(explodeBomb, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(WbProjectileEvents), nameof(OnExplodeBomb))));
                Main.Log("[fx] explodeBomb observer installed");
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
            RecentClouds.Clear();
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
            int radius = Math.Max(1, asset.terraform_range);
            EnqueueBlast(p.x, p.y, h, radius);
            if (_targetExplosionLogs++ < 8)
            {
                Main.Log("[fx] projectile explosion id=" + asset.id + " at=" + p.x + "," + p.y +
                    " radius=" + radius);
            }
        }
        catch (Exception e)
        {
            // 观察器只负责视觉，任何异常都不能打断本体投射物结算。
            Main.Log("[fx] targetReached postfix: " + e.Message);
        }
    }

    /// <summary>
    /// MapAction.damageWorld 是炸弹、核弹、投射物爆炸落点的统一入口；pRad 在这里就是
    /// WorldBox 的格半径，完整保留给客户端，不要再截成 8。
    /// </summary>
    private static void OnDamageWorld(WorldTile pTile, int pRad, TerraformOptions pOptions,
        BaseSimObject pByWho)
    {
        try
        {
            if (!WbSnapshot.WantActors || pTile == null || pOptions == null || pRad <= 0)
                return;
            BlastKind kind = Classify(pOptions.id);
            if (kind == BlastKind.Ordinary && !pOptions.explosion_pixel_effect)
            {
                return;
            }
            float radius = Math.Max(1f, pRad);
            EnqueueBlast(pTile.pos.x + 0.5f, pTile.pos.y + 0.5f, 0f, radius, kind);
            if (_explodeCenterLogs++ < 12)
            {
                Main.Log("[fx] damageWorld blast tile=" + pTile.pos.x + "," + pTile.pos.y +
                    " tileRadius=" + radius + " option=" + (pOptions.id ?? "?"));
            }
        }
        catch (Exception e)
        {
            Main.Log("[fx] damageWorld prefix: " + e.Message);
        }
    }

    /// <summary>
    /// 立即爆炸的 TNT/地雷/水雷会直接走 ExplosionsEffects.explodeBomb 而不经过 damageWorld；
    /// delayed 的炸弹在真正爆炸时还会走 damageWorld，这里不重复入队。
    /// </summary>
    private static void OnExplodeBomb(WorldTile pBombTile, bool pForce)
    {
        try
        {
            if (!WbSnapshot.WantActors || pBombTile == null || pBombTile.Type == null)
            {
                return;
            }
            if (pBombTile.Type.explodable_delayed && !pForce)
            {
                return;
            }
            if (!pBombTile.Type.explodable)
            {
                return;
            }
            float radius = Math.Max(1f, pBombTile.Type.explode_range);
            EnqueueBlast(pBombTile.pos.x + 0.5f, pBombTile.pos.y + 0.5f, 0f, radius);
        }
        catch (Exception e)
        {
            Main.Log("[fx] explodeBomb prefix: " + e.Message);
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

    internal static BlastKind Classify(string id)
    {
        if (id == "atomic_bomb") return BlastKind.Atomic;
        if (id == "czar_bomba") return BlastKind.Czar;
        return BlastKind.Ordinary;
    }

    internal static void EnqueueBlast(double x, double y, float h, float radius,
        BlastKind kind = BlastKind.Ordinary)
    {
        if (double.IsNaN(x) || double.IsNaN(y) || float.IsNaN(h) || float.IsNaN(radius) ||
            double.IsInfinity(x) || double.IsInfinity(y) || float.IsInfinity(h) || float.IsInfinity(radius))
        {
            return;
        }
        lock (Gate)
        {
            long now = WbClock.Ms;
            for (int i = RecentClouds.Count - 1; i >= 0; i--)
            {
                WbBlast prev = RecentClouds[i];
                if (now - prev.queuedMs > 150L) break;
                if (Math.Abs(x - prev.x) <= 0.75 && Math.Abs(y - prev.y) <= 0.75 &&
                    (prev.kind == kind || kind == BlastKind.Ordinary)) return;
            }
            if (kind != BlastKind.Ordinary)
            {
                Pending.RemoveAll(b => Math.Abs(x - b.x) <= 0.75 && Math.Abs(y - b.y) <= 0.75);
                if (RecentClouds.Count >= 8) RecentClouds.RemoveAt(0);
                RecentClouds.Add(new WbBlast {
                    x = x, y = y, h = h, radius = radius, kind = kind,
                    serial = ++_cloudSerial, queuedMs = now
                });
                return;
            }
            // 投射物命中与 damageWorld 可能在同一帧重复报同一点；短时去重，保留首次（通常是完整 pRad）。
            if (_lastBlastQueueMs != 0L && now - _lastBlastQueueMs <= 150L &&
                Math.Abs(x - _lastBlastQueueX) <= 0.75 && Math.Abs(y - _lastBlastQueueY) <= 0.75)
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
            long now = WbClock.Ms;
            // A large terrain edit can block the Unity thread. Start retention on first publication.
            while (RecentClouds.Count > 0 && RecentClouds[0].expiresMs != 0 && now >= RecentClouds[0].expiresMs)
                RecentClouds.RemoveAt(0);
            for (int i = 0; i < RecentClouds.Count; i++)
            {
                WbBlast cloud = RecentClouds[i];
                if (cloud.expiresMs == 0)
                {
                    cloud.expiresMs = now + 1000L;
                    RecentClouds[i] = cloud;
                }
                destination.Add(cloud);
            }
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
