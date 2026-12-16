using System;
using HarmonyLib;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 防止玩家在线时 WorldBox 的普通保存把 RPG 化身写进 actors_data。
    ///
    /// 本体没有 per-actor 的 skip_save：SavedMap.create() 只按
    /// `unit.isAlive() && !unit.asset.skip_save` 收集单位（SavedMap.cs:314-321），
    /// 而 "human" 是全局资产，不能为了玩家化身改它。
    /// 所有正常保存都经 SaveManager.currentWorldToSavedMap() 新建 SavedMap 并调用
    /// SavedMap.create()（SaveManager.cs:103-109；按钮、自动存档、工坊上传都汇入这里），
    /// 所以在 create() 的 postfix 里从结果 actors_data 剔除已登记的 RPG 化身即可：
    /// 不临时改 aliveness、不碰世界单位、不影响其他 human 居民。
    ///
    /// 使用：RPG 启动时调用一次 Install()；关闭 RPG/卸载时 Uninstall()。
    /// 化身在 RpgAvatar.Spawn 成功后自动登记，DespawnCleanup 时自动注销，无需逐次保存登记。
    /// 注意：本过滤只保证已登记化身不进入 actors_data；WorldBox 全局统计（如
    /// map_stats.creaturesCreated/population 计数）及化身若有自主拾取物品等世界副作用
    /// 不在过滤范围。RpgAvatar.Spawn 已关闭默认生成物以避免新建物品。
    /// </summary>
    internal static class RpgAvatarSaveFilter
    {
        private const string HarmonyId = "yg.worldbox.mcbridge.rpg.avatar-save-filter";

        internal static bool Installed { get; private set; }

        internal static bool Install()
        {
            if (Installed) return true;
            try
            {
                System.Reflection.MethodInfo target = AccessTools.Method(
                    typeof(SavedMap), "create", Type.EmptyTypes);
                if (target == null)
                {
                    Main.Log("[rpg] SavedMap.create not found; avatar save filter off");
                    return false;
                }

                System.Reflection.MethodInfo postfix = AccessTools.Method(
                    typeof(RpgAvatarSaveFilter), "Postfix", new[] { typeof(SavedMap) });
                if (postfix == null)
                {
                    Main.Log("[rpg] RpgAvatarSaveFilter.Postfix not found; avatar save filter off");
                    return false;
                }

                Harmony harmony = new Harmony(HarmonyId);
                harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                Installed = true;
                Main.Log("[rpg] avatar save filter installed (SavedMap.create postfix)");
                return true;
            }
            catch (Exception ex)
            {
                Main.Log("[rpg] avatar save filter install failed: " + ex);
                Installed = false;
                return false;
            }
        }

        internal static void Uninstall()
        {
            try
            {
                new Harmony(HarmonyId).UnpatchSelf();
            }
            catch (Exception ex)
            {
                Main.Log("[rpg] avatar save filter unpatch failed: " + ex.Message);
            }
            Installed = false;
        }

        private static void Postfix(SavedMap __instance)
        {
            try
            {
                RpgAvatar.StripFromSavedMap(__instance);
            }
            catch (Exception ex)
            {
                // 过滤自身失败不能中断 WorldBox 保存；日志保留排查线索。
                Main.Log("[rpg] avatar save filter failed: " + ex.Message);
            }
        }
    }
}
