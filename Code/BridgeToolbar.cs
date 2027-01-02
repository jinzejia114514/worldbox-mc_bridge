using System.Collections.Generic;
using NeoModLoader.General;
using NeoModLoader.General.UI.Tab;
using UnityEngine;
using UnityEngine.UI;

namespace WbMcBridge
{
    internal static partial class BridgeSettingsWindow
    {
        private const string Address = "127.0.0.1:25565";
        private const string Group = "wbmc_controls";
        private static readonly Color Sky = new Color32(124,207,255,255);
        private static readonly Color Lilac = new Color32(223,170,255,255);
        private static readonly Image[] Worlds = new Image[3], Markers = new Image[3];
        private static Text _mode, _detail;

        private static void BuildToolbar()
        {
            var tab = TabManager.CreateTab("WbMcBridge", "wbmc_tab", Id + "_tip", TabIcon(), "hotkey_tip_tab_other");
            PowersTabExtension.SetLayout(tab, new List<string> { Group });
            Shortcut(tab,"server","服务设置","切换轻量投影和 NeoForge 生存，调整当前模式的视距。",
                BridgeIcons.Server, () => Open(0));
            Shortcut(tab,"install","安装服务端","准备 JDK 21、Python 和 NeoForge 服务端，查看安装进度。",
                BridgeIcons.Install, () => Open(3));
            Shortcut(tab,"terrain","地形投影","调整地图倍率和九档地形高度，预览投影范围。",
                BridgeIcons.Terrain, () => Open(1));
            Shortcut(tab,"styles","投影外观","选择建筑风格、单位模型和 DH 远景质量。",
                BridgeIcons.Styles, () => Open(2));
            Shortcut(tab,"mods","模组目录","打开服务端的 Server/run/mods 文件夹。请保留 wbmc.jar。",
                BridgeIcons.Folder, ServerInstaller.OpenMods);
            Shortcut(tab,"copy","复制地址","复制 Java 版本机连接地址 " + Address, BridgeIcons.Copy, () => {
                GUIUtility.systemCopyBuffer = Address;
                WorldTip.showNow("已复制 " + Address,false,"top");
            });

            string[] names = { "主世界", "下界", "末地" };
            var icons = new[] { BridgeIcons.Grass, BridgeIcons.Lava, BridgeIcons.End };
            for (int i=0; i<names.Length; i++) {
                int target = i;
                var power = Shortcut(tab,"world_"+i,"切换到"+names[i],
                    "在 WorldBox 中查看和编辑" + names[i] + "。完整模式下三张地图会一起保存。",
                    icons[i], () => {
                        if (BridgeSettings.Lightweight) {
                            WorldTip.showNow("轻量投影仅支持主世界，请在服务设置中启用 NeoForge",false,"top");
                            return;
                        }
                        Mc.EmbeddedMinecraftServer.Travel(target);
                    });
                Worlds[i] = power.icon;
                Markers[i] = Box(power.transform,0,-11,12,2,Mint);
            }

            // WorldBox sortButtons reserves space for non-button children named element_*.
            var info = Rect("element_wbmc_status",tab.transform,0,0,118,64);
            PowersTabExtension.PutElement(tab,Group,info,new Vector2(246,0),false);
            _mode = Label(info,"",0,16,118,16,11,Mint);
            Label(info,Address,0,0,118,14,10,Color.white);
            _detail = Label(info,"",0,-16,118,14,9,Soft);
            PowersTabExtension.UpdateLayout(tab);
            UpdateToolbar();
        }

        private static PowerButton Shortcut(PowersTab tab,string key,string title,string help,
            Sprite icon,UnityEngine.Events.UnityAction action)
        {
            string id = "wbmc_" + key;
            LM.AddToCurrentLocale(id,title);
            LM.AddToCurrentLocale(id + "_tip",help);
            var power = PowerButtonCreator.CreateSimpleButton(id,action,icon);
            var tip = power.GetComponent<TipButton>() ?? power.gameObject.AddComponent<TipButton>();
            tip.textOnClick = id;
            tip.textOnClickDescription = id + "_tip";
            tip.showOnClick = false;
            PowersTabExtension.AddPowerButton(tab,Group,power);
            return power;
        }

        private static bool Online => BridgeSettings.Lightweight ? Main.Server?.Running == true : Mc.EmbeddedMinecraftServer.Ready;
        private static string ModeStatus => Main.Switching ? "切换中…" :
            (BridgeSettings.Lightweight ? "轻量投影" : "NeoForge") +
            (Online ? "  在线" : BridgeSettings.Lightweight || Mc.EmbeddedMinecraftServer.Failed ? "  启动失败" : "  准备中");

        private static void UpdateToolbar()
        {
            if (!_mode.gameObject.activeInHierarchy) return;
            _mode.color = Online && !Main.Switching ? Mint : Gold;
            _mode.text = ModeStatus;
            _detail.text = ServerInstaller.Busy ? ServerInstaller.Steps[ServerInstaller.Stage] :
                "视距 " + CurrentView + "   /   投影 " + McProjection.Current.Scale + "×";
            int current = BridgeSettings.Lightweight ? 0 : Mc.EmbeddedMinecraftServer.CurrentDimension;
            for (int i=0; i<Worlds.Length; i++) {
                Markers[i].enabled = i==current;
                Worlds[i].color = BridgeSettings.Lightweight && i!=0 ? new Color(1,1,1,.4f) : Color.white;
            }
        }
    }
}
