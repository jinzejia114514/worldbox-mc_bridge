using System;
using System.Reflection;
using HarmonyLib;
using WbMcBridge;

/// <summary>
/// 旧版 Java 创造模式和基岩版的玩家化身（McPlayerActor）继续保留无敌状态，同时不让
/// WorldBox 的单位把它们选作攻击目标。RPG 生存化身走 RpgAvatar，不在本过滤范围内。
/// </summary>
internal static class CreativePlayerProtection
{
    private const string HarmonyId = "yg.worldbox.mcbridge.creative-player-targets";
    private static bool _installed;

    public static bool Installed { get { return _installed; } }

    public static void Install()
    {
        if (_installed)
        {
            return;
        }
        try
        {
            MethodInfo target = AccessTools.Method(typeof(BaseSimObject), "canAttackTarget",
                new[] { typeof(BaseSimObject), typeof(bool), typeof(bool) });
            if (target == null)
            {
                Main.Log("[player] BaseSimObject.canAttackTarget not found; creative avatar filter off");
                return;
            }
            MethodInfo postfix = AccessTools.Method(typeof(CreativePlayerProtection), nameof(Postfix));
            new Harmony(HarmonyId).Patch(target, postfix: new HarmonyMethod(postfix));
            _installed = true;
            Main.Log("[player] creative avatar target filter installed");
        }
        catch (Exception e)
        {
            Main.Log("[player] creative avatar target filter failed: " + e);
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
            Main.Log("[player] creative avatar filter unpatch failed: " + e.Message);
        }
        _installed = false;
    }

    private static void Postfix(BaseSimObject __instance, BaseSimObject __0, ref bool __result)
    {
        if (!__result || __0 == null)
        {
            return;
        }
        Actor target = __0 as Actor;
        if (target == null)
        {
            return;
        }
        ActorData data = WbAccess.Data(target);
        if (data != null && McPlayerActor.IsAvatar(data.id))
        {
            __result = false;
        }
    }
}
