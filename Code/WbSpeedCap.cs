using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace WbMcBridge
{
    /// <summary>
    /// 给 WorldBox 单位施加与 Minecraft 1 倍速一致的移动上限。
    ///
    /// <para>
    /// 挂点：<c>Actor.getMovementDelta(float pElapsed, float pWalkedDistance)</c>，它返回
    /// 这一帧往前走多少格，随后喂给 <c>Vector2.MoveTowards</c>。上限按
    /// <c>4.317 / BlocksPerTile</c> 格/秒换算，1 倍速时始终约为 MC 每秒 4.317 方块；
    /// 同时尊重更慢的天然速度、已经走过的 <c>pWalkedDistance</c> 以及动画帧时间倍率。
    /// </para>
    /// <para>仅在 Java 或基岩版有玩家在线时由 <see cref="Main"/> 置 Enabled，下线后恢复原速。</para>
    /// </summary>
    public static class WbSpeedCap
    {
        /// <summary>1 倍速下 MC 玩家每游戏刻的行走距离：4.317 方块/秒（20 tick）。</summary>
        public const float MaxBlocksPerSecond = 4.317f;

        /// <summary>按当前投影倍率换算后的 WorldBox 格/秒上限。</summary>
        public static float MaxTilesPerSecond { get { return MaxBlocksPerSecond / Math.Max(1, McServer.BlocksPerTile); } }

        private const string HarmonyId = "yg.worldbox.mcbridge.speedcap";

        /// <summary>只在有客户端在线时生效，没人连的时候 WorldBox 单位保持原速。</summary>
        public static volatile bool Enabled;

        public static bool Ready { get; private set; }

        // WorldBox 每个渲染帧跑固定的模拟 tick；实际耗时与 fixedDeltaTime 的比值
        // 用于把“每帧位移”换回与真实时间一致的速度上限。
        private static volatile float _frameRatio = 1f;

        public static bool Install()
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(Actor), "getMovementDelta",
                    new[] { typeof(float), typeof(float) });
                if (target == null)
                {
                    Main.Log("[speed] Actor.getMovementDelta not found, speed cap off");
                    return false;
                }
                MethodInfo update = AccessTools.Method(typeof(MapBox), "Update");
                MethodInfo postfix = AccessTools.Method(typeof(WbSpeedCap), nameof(Postfix),
                    new[] { typeof(float).MakeByRefType(), typeof(float), typeof(float) });
                var harmony = new Harmony(HarmonyId);
                if (update != null)
                {
                    MethodInfo frame = AccessTools.Method(typeof(WbSpeedCap), nameof(Frame));
                    harmony.Patch(update, prefix: new HarmonyMethod(frame));
                }
                harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                Ready = true;
                Main.Log("[speed] unit speed cap installed (" + MaxTilesPerSecond
                    + " tiles/s at " + McServer.BlocksPerTile + " blocks/tile, 1x MC speed)");
                return true;
            }
            catch (Exception e)
            {
                Main.Log("[speed] hook failed, speed cap off: " + e);
                return false;
            }
        }

        public static void Uninstall()
        {
            try
            {
                new Harmony(HarmonyId).UnpatchSelf();
            }
            catch (Exception e)
            {
                Main.Log("[speed] unpatch failed: " + e.Message);
            }
            Ready = false;
            Enabled = false;
            _frameRatio = 1f;
        }

        /// <summary>MapBox.Update 前缀：记录每帧固定步长相对于真实帧耗时的比例。</summary>
        public static void Frame()
        {
            float fixedStep = Time.fixedDeltaTime;
            _frameRatio = fixedStep > 0f
                ? Math.Min(0.125f, Time.unscaledDeltaTime) / fixedStep
                : 1f;
        }

        /// <summary>
        /// 本帧剩余可走距离：先扣除同一步里已消费的 <paramref name="walked"/>，
        /// 再与 1 倍速上限的剩余额度取小；较慢的天然速度不会被抬高。
        /// </summary>
        public static float Limit(float delta, float elapsed, float walked)
        {
            return Math.Min(delta, Math.Max(0f, MaxTilesPerSecond * elapsed - walked));
        }

        /// <summary>
        /// Harmony postfix：<c>__result</c> 是这一帧的位移（格），<c>__0</c> 是模拟帧时长，
        /// <c>__1</c> 是同一步里已经消耗的位移额度。
        /// </summary>
        public static void Postfix(ref float __result, float __0, float __1)
        {
            if (!Enabled)
            {
                return;
            }
            __result = Limit(__result, __0 * _frameRatio, __1);
        }
    }
}
