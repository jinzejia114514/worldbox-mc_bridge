using System;
using System.Reflection;
using HarmonyLib;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 只观察 WorldBox 719 的装载/清空入口，不改原方法结果。加载是 SmoothLoader 异步管线：
    /// 前缀负责尽早封住旧会话，clearWorld/finishingUpLoading 提供实际完成证据，
    /// 最终仍要主线程等 SmoothLoader 结束并发布新帧后才开放登录。
    /// </summary>
    internal static class RpgWorldHooks
    {
        private const string HarmonyId = "yg.worldbox.mcbridge.rpg.world";
        private static Harmony _harmony;
        private static bool _installed;

        internal static bool Install()
        {
            if (_installed) return true;
            try
            {
                MethodInfo loadWorld = AccessTools.Method(typeof(SaveManager), "loadWorld",
                    new[] { typeof(string), typeof(bool) });
                MethodInfo loadData = AccessTools.Method(typeof(SaveManager), "loadData",
                    new[] { typeof(SavedMap), typeof(string) });
                MethodInfo generate = AccessTools.Method(typeof(MapBox), "generateNewMap", Type.EmptyTypes);
                MethodInfo clear = AccessTools.Method(typeof(MapBox), "clearWorld", Type.EmptyTypes);
                MethodInfo finish = AccessTools.Method(typeof(MapBox), "finishingUpLoading", Type.EmptyTypes);
                MethodInfo pLoadWorld = AccessTools.Method(typeof(RpgWorldHooks), "OnLoadWorldPrefix");
                MethodInfo pLoadData = AccessTools.Method(typeof(RpgWorldHooks), "OnLoadDataPrefix");
                MethodInfo pGenerate = AccessTools.Method(typeof(RpgWorldHooks), "OnGenerateMapPrefix");
                MethodInfo pClear = AccessTools.Method(typeof(RpgWorldHooks), "OnClearWorldPrefix");
                MethodInfo pFinish = AccessTools.Method(typeof(RpgWorldHooks), "OnFinishingUpPostfix");
                if (loadWorld == null || loadData == null || generate == null || clear == null || finish == null ||
                    pLoadWorld == null || pLoadData == null || pGenerate == null || pClear == null || pFinish == null)
                {
                    Main.Log("[rpg] world lifecycle hook target missing");
                    return false;
                }

                var harmony = new Harmony(HarmonyId);
                harmony.Patch(loadWorld, prefix: new HarmonyMethod(pLoadWorld));
                harmony.Patch(loadData, prefix: new HarmonyMethod(pLoadData));
                harmony.Patch(generate, prefix: new HarmonyMethod(pGenerate));
                harmony.Patch(clear, prefix: new HarmonyMethod(pClear));
                harmony.Patch(finish, postfix: new HarmonyMethod(pFinish));
                _harmony = harmony;
                _installed = true;
                Main.Log("[rpg] hooked loadWorld/loadData/generateNewMap/clearWorld/finishingUpLoading");
                return true;
            }
            catch (Exception e)
            {
                Main.Log("[rpg] world lifecycle hook failed: " + e);
                try { if (_harmony != null) _harmony.UnpatchSelf(); }
                catch { }
                _harmony = null;
                _installed = false;
                return false;
            }
        }

        internal static void Uninstall()
        {
            if (!_installed) return;
            try { _harmony.UnpatchSelf(); }
            catch (Exception e) { Main.Log("[rpg] world hook unpatch failed: " + e.Message); }
            _harmony = null;
            _installed = false;
        }

        private static void OnLoadWorldPrefix(string __0, bool __1)
        {
            RpgRuntime.OnLoadWorldStart(__0);
        }

        private static void OnLoadDataPrefix(SavedMap __0, string __1)
        {
            RpgRuntime.OnLoadDataStart(__1);
        }

        private static void OnGenerateMapPrefix()
        {
            RpgRuntime.OnGenerateNewMapStart();
        }

        private static void OnClearWorldPrefix()
        {
            RpgRuntime.OnClearWorldStart();
        }

        private static void OnFinishingUpPostfix()
        {
            RpgRuntime.OnFinishingUpLoading();
        }
    }
}
