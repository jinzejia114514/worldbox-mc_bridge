using System;
using System.Collections.Generic;
using NeoModLoader.General;
using NeoModLoader.General.UI.Tab;
using UnityEngine;
using UnityEngine.UI;
using WbMcBridge.Rpg;

namespace WbMcBridge
{
    // 独立的 WorldBox 底栏页。只借用原生窗口的标题、关闭按钮、缩放和输入管理。
    internal static class BridgeSettingsWindow
    {
        private const string Id = "wbmc_projection", Group = "wbmc_controls";
        private static ScrollWindow _window;
        private static RectTransform _panel;
        private static Text _preview, _message, _mode;
        private const int ViewRow = 10;
        private static readonly Text[] Values = new Text[ViewRow + 1];
        private static int _view;
        private static bool _viewEdited;
        private static readonly Color Ink = new Color32(25, 35, 47, 255);
        private static readonly Color Blue = new Color32(50, 85, 114, 255);
        private static readonly Color Teal = new Color32(26, 115, 98, 255);
        private static readonly Color Gold = new Color32(255, 216, 130, 255);
        private static int _scale;
        private static int[] _levels;
        private static bool _rpg;

        internal static void Install()
        {
            if (_window != null) return;
            LM.AddToCurrentLocale(Id, "MC 桥接设置");
            LM.AddToCurrentLocale(Id + "_tip", "调整 Java 服务端视距、世界倍率、九档海拔和 Java RPG 模式");
            LM.AddToCurrentLocale("wbmc_tab", "MC 桥接");
            _window = WindowCreator.CreateEmptyWindow(Id, Id, "ui/icons/iconOptions");
            _window.transform_scrollRect.gameObject.SetActive(false);
            _panel = Rect("WorldBox MC", _window.transform.Find("Background"), 0, -6, 232, 268);
            _panel.gameObject.AddComponent<Image>().color = Ink;
            Row(0, "边长倍率", 120, Gold);
            _preview = Label(_panel, "", 0, 103, 230, 15, 9, Color.white);
            _mode = ButtonAt("", 0, 84, 218, 19, Teal, () => { _rpg = !_rpg; Refresh(); });
            Row(ViewRow, "服务端视距", 64, Gold);
            for (int i = 0; i < McProjection.Names.Length; i++)
                Row(i + 1, McProjection.Names[i], 46 - i * 17, i < 3 ? new Color32(129, 213, 255, 255) : new Color32(166, 232, 173, 255));
            _message = Label(_panel, "", 0, -101, 228, 15, 9, Gold);
            ButtonAt("重置地形", -57, -121, 104, 19, Blue, () => { SetTerrain(McProjection.Default); Refresh(); });
            ButtonAt("保存并应用", 57, -121, 104, 19, Teal, Save);

            var tab = TabManager.CreateTab("WbMcBridge", "wbmc_tab", Id + "_tip", TabIcon(), "hotkey_tip_tab_other");
            PowersTabExtension.SetLayout(tab, new List<string> { Group });
            var button = PowerButtonCreator.CreateSimpleButton(Id, Open, SpriteTextureLoader.getSprite("ui/icons/iconOptions"));
            var tip = button.GetComponent<TipButton>() ?? button.gameObject.AddComponent<TipButton>();
            tip.textOnClick = Id;
            tip.textOnClickDescription = Id + "_tip";
            PowersTabExtension.AddPowerButton(tab, Group, button);
            string[] names = { "主世界", "下界", "末地" };
            string[] icons = { "continent", "box_world", "donut" };
            for (int i = 0; i < names.Length; i++) {
                int target = i;
                string id = "wbmc_world_" + i;
                LM.AddToCurrentLocale(id, "切换到" + names[i]);
                LM.AddToCurrentLocale(id + "_tip", "在 WorldBox 中查看和编辑" + names[i] + "。保存游戏时三张地图一起保存。");
                var icon = SpriteTextureLoader.getSprite("ui/new_world_templates_icons/template_" + icons[i]);
                var travel = PowerButtonCreator.CreateSimpleButton(id, () => Mc.EmbeddedMinecraftServer.Travel(target), icon ?? TabIcon());
                var help = travel.GetComponent<TipButton>() ?? travel.gameObject.AddComponent<TipButton>();
                help.textOnClick = id;
                help.textOnClickDescription = id + "_tip";
                PowersTabExtension.AddPowerButton(tab, Group, travel);
            }
            PowersTabExtension.UpdateLayout(tab);
            Main.Log("[settings] MC tab ready");
        }

        private static Sprite TabIcon()
        {
            var tex = new Texture2D(33, 11, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
            tex.SetPixels(new Color[33 * 11]);
            string[] rows = { "10001001111", "11011010000", "10101010000", "10001010000", "10001001111" };
            for (int y = 0; y < 5; y++) for (int x = 0; x < 11; x++)
                if (rows[y][x] == '1') for (int n = 0; n < 4; n++)
                    tex.SetPixel(6 + 2 * x + n % 2, 9 - 2 * y - n / 2, x < 5 ? Color.white : new Color32(125, 239, 178, 255));
            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, 33, 11), new Vector2(0.5f, 0.5f), 1);
        }

        private static RectTransform Rect(string name, Transform parent, float x, float y, float w, float h)
        {
            var r = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
            r.SetParent(parent, false);
            r.anchorMin = r.anchorMax = r.pivot = new Vector2(0.5f, 0.5f);
            r.anchoredPosition = new Vector2(x, y);
            r.sizeDelta = new Vector2(w, h);
            return r;
        }

        private static Text Label(Transform parent, string value, float x, float y, float width, float height, int size, Color color)
        {
            var text = Rect("Label", parent, x, y, width, height).gameObject.AddComponent<Text>();
            text.font = LocalizedTextManager.instance.simplified_chinese_font ?? LocalizedTextManager.current_font;
            text.fontSize = size;
            text.alignment = TextAnchor.MiddleCenter;
            text.verticalOverflow = VerticalWrapMode.Overflow;
            text.horizontalOverflow = HorizontalWrapMode.Overflow;
            text.color = color;
            text.raycastTarget = false;
            text.text = value;
            return text;
        }

        private static Text ButtonAt(string name, float x, float y, float w, float h, Color color, UnityEngine.Events.UnityAction click)
        {
            var r = Rect("Control", _panel, x, y, w, h);
            var bg = r.gameObject.AddComponent<Image>();
            bg.color = color;
            var b = r.gameObject.AddComponent<Button>();
            b.targetGraphic = bg;
            b.onClick.AddListener(click);
            return Label(r, name, 0, 0, w, h, 10, Color.white);
        }

        private static void Row(int row, string name, int y, Color color)
        {
            Label(_panel, name, -81, y, 57, 16, 10, color);
            Values[row] = Label(_panel, "", 28, y, 39, 16, 11, Color.white);
            int big = row == 0 ? 4 : 5;
            ButtonAt("-" + big, -38, y, 27, 15, Blue, () => Change(row, -big));
            ButtonAt("-", -8, y, 26, 15, Blue, () => Change(row, -1));
            ButtonAt("+", 64, y, 26, 15, Blue, () => Change(row, 1));
            ButtonAt("+" + big, 95, y, 28, 15, Blue, () => Change(row, big));
        }

        private static void SetTerrain(McProjection p) { _scale = p.Scale; _levels = p.CopyLevels(); }
        private static void Open()
        {
            SetTerrain(McProjection.Current);
            _view = Mc.EmbeddedMinecraftServer.ViewDistance;
            _viewEdited = false;
            _rpg = RpgRuntime.Active;
            Refresh();
            ScrollWindow.showWindow(Id);
        }

        private static void Change(int row, int delta)
        {
            int i = row - 1;
            if (row == ViewRow)
            {
                _view = Mathf.Clamp(_view + delta, 2, 32);
                _viewEdited = true;
            }
            else if (i < 0) _scale = Mathf.Clamp(_scale + delta, McProjection.MinScale, McProjection.MaxScale);
            else _levels[i] = Mathf.Clamp(_levels[i] + delta, McProjection.Minimum(_levels, i), McProjection.Maximum(_levels, i));
            Refresh();
        }

        private static void Refresh()
        {
            Values[0].text = _scale + "×";
            Values[ViewRow].text = _view + " 区块";
            for (int i = 0; i < _levels.Length; i++) Values[i + 1].text = _levels[i].ToString();
            _mode.text = _rpg ? "Java RPG   开启   ·   点击切换为创造" : "Java 创造   ·   点击开启 RPG";
            _mode.transform.parent.GetComponent<Image>().color = _rpg ? Teal : Blue;
            var map = new McWorldBounds(MapBox.width, MapBox.height, _scale);
            _preview.text = "地图 " + map.Width + " × " + map.Depth + "   |   边界 " + map.Side + " × " + map.Side;
            _message.text = "视距 2–32 区块，可在线调整。改地形请先离线";
        }

        private static void Save()
        {
            try
            {
                var current = McProjection.Current;
                bool terrain = _rpg != RpgRuntime.Active || _scale != current.Scale ||
                    !System.Linq.Enumerable.SequenceEqual(_levels, current.CopyLevels());
                if (terrain)
                    _message.text = BridgeSettings.Apply(_scale, _levels, _rpg);
                if (_viewEdited)
                {
                    if (Mc.EmbeddedMinecraftServer.SetViewDistance(_view))
                    {
                        if (!terrain) _message.text = "正在应用服务端视距…";
                    }
                    else _message.text = "请等 Java 服务端就绪后再保存视距";
                }
                else if (!terrain) _message.text = "当前设置已生效";
            }
            catch (Exception e) { _message.text = "设置保存失败，详见模组日志。"; Main.Log("[settings] " + e); }
        }
    }
}
