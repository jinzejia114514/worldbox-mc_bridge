using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace WbMcBridge
{
    /// <summary>
    /// 【临时手段，随时可删】给 WorldBox 的单位**直接限速**。
    ///
    /// <para>
    /// 为什么需要它：WorldBox 一格 = Minecraft 四格，而单位在盒子里本来就有 2~4 格/秒，
    /// 换算到 MC 就是 8~16 格/秒。我们每 50 ms 采一次位置，全速时一次就是 3~4 个方块的位移，
    /// 客户端再插值也只能看到"每 tick 跳三格"，怎么发包都盖不住。
    /// 与其在发端做外推/钳速（会和盒子里的真实位置脱节），不如直接从源头把盒子里的速度压下来。
    /// </para>
    ///
    /// <para>
    /// 挂点：<c>Actor.getMovementDelta(float pElapsed, float pWalkedDistance)</c>，
    /// 它返回"这一帧往前走多少格"，喂给 <c>Vector2.MoveTowards(current_position, next_step_position, delta)</c>。
    /// 把它钳到 <see cref="MaxTilesPerSecond"/> × 帧时长，单位在游戏里就是匀速慢动作。
    /// </para>
    ///
    /// <para>
    /// **要撤掉**：删掉这个文件 + <c>Main.cs</c> 里那一行 <c>WbSpeedCap.Install()</c>，
    /// 其余代码没有一处依赖它。
    /// </para>
    /// </summary>
    public static class WbSpeedCap
    {
        /// <summary>
        /// 单位速度上限（WorldBox 格 / 秒）。1.5 格/秒 = MC 里 6 方块/秒，
        /// 比 MC 走路（4.3）快一点，按 20 Hz 采样每 tick 只有 0.3 个方块，看着是连续的。
        /// </summary>
        public static float MaxTilesPerSecond { get { return 6f / McServer.BlocksPerTile; } }

        private const string HarmonyId = "yg.worldbox.mcbridge.speedcap";

        /// <summary>只在有 Java 客户端在线时生效，没人连的时候 WorldBox 单位保持原速。</summary>
        public static volatile bool Enabled;

        public static bool Ready { get; private set; }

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
                MethodInfo postfix = AccessTools.Method(typeof(WbSpeedCap), "Postfix",
                    new[] { typeof(float).MakeByRefType(), typeof(float) });
                var harmony = new Harmony(HarmonyId);
                harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                Ready = true;
                Main.Log("[speed] unit speed cap hook installed (" + MaxTilesPerSecond + " tiles/s while a client is online)");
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
        }

        /// <summary>
        /// Harmony postfix：<c>__result</c> 是这一帧的位移（格），<c>pElapsed</c> 是帧时长（秒）。
        /// 超过 上限×帧时长 就压回去。
        /// </summary>
        public static void Postfix(ref float __result, float pElapsed)
        {
            if (!Enabled)
            {
                return;
            }
            float elapsed = pElapsed > 0f ? pElapsed : Time.deltaTime;
            float cap = MaxTilesPerSecond * elapsed;
            if (__result > cap)
            {
                __result = cap;
            }
        }
    }
}
