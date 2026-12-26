using System;
using System.Collections.Generic;
using NeoModLoader.General;
using NeoModLoader.General.UI.Tab;
using UnityEngine;
using UnityEngine.UI;

namespace WbMcBridge
{
    // 独立的 WorldBox 底栏页。只借用原生窗口的标题、关闭按钮、缩放和输入管理。
    internal static class BridgeSettingsWindow
    {
        private const string Id = "wbmc_projection", Group = "wbmc_controls";
        private static ScrollWindow _window;
        private static RectTransform _panel, _server, _terrain;
        private static Text _preview, _message, _status, _hint, _viewLabel, _reset, _save;
        private static Image _serverTab, _terrainTab, _lightCard, _neoCard, _lightMark, _neoMark;
        private static readonly Text[] Values = new Text[10];
        private static readonly Color Ink = new Color32(15, 24, 39, 255);
        private static readonly Color Slate = new Color32(33, 49, 69, 255);
        private static readonly Color Blue = new Color32(49, 73, 98, 255);
        private static readonly Color Teal = new Color32(24, 107, 103, 255);
        private static readonly Color Mint = new Color32(118, 244, 202, 255);
        private static readonly Color Gold = new Color32(255, 211, 128, 255);
        private static readonly Color Soft = new Color32(186, 208, 226, 255);
        private static bool _showTerrain, _light, _viewEdited;
        private static int _scale, _view;
        private static int[] _levels;
        private static float _nextStatus;

        internal static void Install()
        {
            if (_window != null) return;
            LM.AddToCurrentLocale(Id, "MC 桥接设置");
            LM.AddToCurrentLocale(Id + "_tip", "选择轻量投影或 NeoForge 生存，调整视距和地形");
            LM.AddToCurrentLocale("wbmc_tab", "MC 桥接");
            _window = WindowCreator.CreateEmptyWindow(Id, Id, "ui/icons/iconOptions");
            _window.transform_scrollRect.gameObject.SetActive(false);
            _panel = Rect("WorldBox MC", _window.transform.Find("Background"), 0, -6, 232, 268);
            _panel.gameObject.AddComponent<Image>().color = Ink;
            _serverTab = Control(_panel, "服务端", -55, 119, 108, 21, Slate, () => Page(false));
            _terrainTab = Control(_panel, "地形投影", 55, 119, 108, 21, Slate, () => Page(true));
            _server = Rect("Server", _panel, 0, 0, 232, 210);
            _terrain = Rect("Terrain", _panel, 0, 0, 232, 210);

            var scene = Box(_server, 0, 83, 218, 41, Color.white);
            scene.sprite = Landscape();
            _status = Label(_server, "", -37, 90, 136, 16, 11, Mint);
            Label(_server, "127.0.0.1:25565", -37, 75, 136, 13, 10, Color.white);
            _lightCard = Card(-55, true, "轻量投影", "创造飞行", "仅主世界", "免装服务端", out _lightMark);
            _neoCard = Card(55, false, "NeoForge", "生存与交易", "三个维度", "支持模组", out _neoMark);
            _hint = Label(_server, "", 0, -28, 218, 16, 9, Soft);
            Box(_server, 0, -64, 218, 49, Slate);
            Label(_server, "当前服视距", -68, -52, 80, 14, 10, Soft);
            Label(_server, "2 - 32 区块", 67, -52, 78, 14, 9, Soft);
            _viewLabel = Stepper(_server, -73, 5, d => {
                _view = Mathf.Clamp(_view + d, 2, 32);
                _viewEdited = true;
                Refresh();
            }, 0, 1.4f);

            Row(0, "边长倍率", 94, Gold);
            _preview = Label(_terrain, "", 0, 76, 218, 14, 9, Soft);
            for (int i = 0; i < McProjection.Names.Length; i++)
                Row(i + 1, McProjection.Names[i], 57 - i * 17, i < 3 ? new Color32(119, 205, 255, 255) :
                    i == 3 ? Gold : i < 7 ? Mint : Color.white);

            _message = Label(_panel, "", 0, -100, 224, 14, 9, Gold);
            _reset = Control(_panel, "", -68, -120, 82, 20, Blue, Reset).GetComponentInChildren<Text>(true);
            _save = Control(_panel, "", 43, -120, 132, 20, Teal, Save).GetComponentInChildren<Text>(true);
            _terrain.gameObject.SetActive(false);

            var tab = TabManager.CreateTab("WbMcBridge", "wbmc_tab", Id + "_tip", TabIcon(), "hotkey_tip_tab_other");
            PowersTabExtension.SetLayout(tab, new List<string> { Group });
            var button = PowerButtonCreator.CreateSimpleButton(Id, Open, SpriteTextureLoader.getSprite("ui/icons/iconOptions"));
            var tip = button.GetComponent<TipButton>() ?? button.gameObject.AddComponent<TipButton>();
            tip.textOnClick = Id;
            tip.textOnClickDescription = Id + "_tip";
            PowersTabExtension.AddPowerButton(tab, Group, button);
            string[] names = { "主世界", "下界", "末地" };
            string[] icons = { "continent", "box_world", "donut" };
            for (int i = 0; !BridgeSettings.Lightweight && BridgeSettings.Prepared && i < names.Length; i++) {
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

        private static Image Box(Transform parent, float x, float y, float w, float h, Color color)
        {
            var image = Rect("Fill", parent, x, y, w, h).gameObject.AddComponent<Image>();
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        private static Image Control(Transform parent, string name, float x, float y, float w, float h,
            Color color, UnityEngine.Events.UnityAction click)
        {
            var bg = Box(parent, x, y, w, h, color);
            bg.raycastTarget = true;
            var button = bg.gameObject.AddComponent<Button>();
            button.targetGraphic = bg;
            button.onClick.AddListener(click);
            if (name != null) Label(bg.transform, name, 0, 0, w, h, 10, Color.white);
            return bg;
        }

        private static Image Card(int x, bool light, string title, string line1, string line2,
            string line3, out Image mark)
        {
            var card = Control(_server, null, x, 18, 106, 78, Slate, () => { _light = light; Refresh(); });
            var parent = card.transform;
            mark = Box(parent, 0, 37, 106, 3, Mint);
            Label(parent, title, 0, 22, 100, 16, 12, Color.white);
            Label(parent, line1, 0, 4, 100, 13, 10, Soft);
            Label(parent, line2, 0, -10, 100, 13, 10, Soft);
            Label(parent, line3, 0, -25, 100, 13, 10, light ? Mint : Gold);
            return card;
        }

        private static Text Stepper(Transform parent, int y, int big, Action<int> change, int x, float stretch)
        {
            int[] steps = { -big, -1, 1, big };
            int[] offsets = { -57, -29, 29, 57 };
            for (int i = 0; i < steps.Length; i++)
            {
                int step = steps[i];
                string name = (step < 0 ? "-" : "+") + (Math.Abs(step) == 1 ? "" : big.ToString());
                Control(parent, name, x + offsets[i] * stretch, y, 26 * stretch, stretch > 1 ? 19 : 15,
                    Blue, () => change(step));
            }
            return Label(parent, "", x, y, 32 * stretch, 15, 10, Color.white);
        }

        private static void Row(int row, string name, int y, Color color)
        {
            Box(_terrain, 0, y, 218, 15, row % 2 == 0 ? Slate : Ink);
            Box(_terrain, -108, y, 2, 15, color);
            Label(_terrain, name, -74, y, 62, 15, 10, color);
            Values[row] = Stepper(_terrain, y, row == 0 ? 4 : 5, d => {
                int i = row - 1;
                if (i < 0) _scale = Mathf.Clamp(_scale + d, McProjection.MinScale, McProjection.MaxScale);
                else _levels[i] = Mathf.Clamp(_levels[i] + d, McProjection.Minimum(_levels, i), McProjection.Maximum(_levels, i));
                Refresh();
            }, 38, 1);
        }

        private static void SetTerrain(McProjection p) { _scale = p.Scale; _levels = p.CopyLevels(); }
        private static int CurrentView => BridgeSettings.Lightweight ? BridgeSettings.LightView : Mc.EmbeddedMinecraftServer.ViewDistance;

        private static void Open()
        {
            SetTerrain(McProjection.Current);
            _light = BridgeSettings.NextLightweight;
            _viewEdited = false;
            Page(false);
            ScrollWindow.showWindow(Id);
        }

        private static void Page(bool terrain)
        {
            _showTerrain = terrain;
            _terrain.gameObject.SetActive(terrain);
            _server.gameObject.SetActive(!terrain);
            _serverTab.color = terrain ? Slate : Teal;
            _terrainTab.color = terrain ? Teal : Slate;
            _reset.text = terrain ? "重置地形" : "撤销修改";
            _save.text = terrain ? "应用地形" : "保存服务设置";
            Refresh();
        }

        private static void Reset()
        {
            if (_showTerrain) SetTerrain(McProjection.Default);
            else { _light = BridgeSettings.NextLightweight; _viewEdited = false; }
            Refresh();
        }

        internal static void Tick(float now)
        {
            if (_status == null || !_status.gameObject.activeInHierarchy || now < _nextStatus) return;
            _nextStatus = now + 1;
            UpdateStatus();
        }

        private static void UpdateStatus()
        {
            bool light = BridgeSettings.Lightweight;
            bool ready = light ? Main.Server?.Running == true : Mc.EmbeddedMinecraftServer.Ready;
            bool failed = !ready && (light || Mc.EmbeddedMinecraftServer.Failed);
            _status.color = ready ? Mint : Gold;
            _status.text = (light ? "轻量投影" : "NeoForge") + (ready ? "  在线" : failed ? "  启动失败" : "  准备中");
            if (!_viewEdited) _view = CurrentView;
            _viewLabel.text = _view.ToString();
        }

        private static void Refresh()
        {
            if (!_showTerrain)
            {
                UpdateStatus();
                _lightCard.color = _light ? Teal : Slate;
                _neoCard.color = _light ? Slate : new Color32(87, 60, 39, 255);
                _lightMark.color = _light ? Mint : Blue;
                _neoMark.color = _light ? Blue : Gold;
                _hint.text = !_light && !BridgeSettings.Prepared ? "先运行 Server/prepare.ps1 准备生存服" :
                    "下次启动  /  " + (_light ? "轻量投影" : "NeoForge 生存");
                _message.text = _light != BridgeSettings.Lightweight ? "切换模式需重启 WorldBox" : "视距可在线调整，两个模式分别保存";
                return;
            }
            Values[0].text = _scale + "×";
            for (int i = 0; i < _levels.Length; i++) Values[i + 1].text = _levels[i].ToString();
            var map = new McWorldBounds(MapBox.width, MapBox.height, _scale);
            _preview.text = "地图 " + map.Width + " × " + map.Depth + "    边界 " + map.Side + " × " + map.Side;
            _message.text = "海平面 63   /   请先断开 MC 再应用";
        }

        private static void Save()
        {
            try
            {
                if (_showTerrain)
                {
                    var p = McProjection.Current;
                    _message.text = _scale == p.Scale && System.Linq.Enumerable.SequenceEqual(_levels, p.CopyLevels())
                        ? "地形设置未变更" : BridgeSettings.Apply(_scale, _levels);
                    return;
                }
                bool light = BridgeSettings.Lightweight;
                BridgeSettings.SaveServer(_light, light ? _view : BridgeSettings.LightView);
                if (!light && _viewEdited && !Mc.EmbeddedMinecraftServer.SetViewDistance(_view))
                {
                    _message.text = "模式已保存，生存服未就绪，视距未改";
                    return;
                }
                _viewEdited = false;
                _message.text = _light != light ? "已保存，重启 WorldBox 切换模式" : "服务设置已保存";
            }
            catch (Exception e) { _message.text = "设置保存失败，请查看 mod.log"; Main.Log("[settings] " + e); }
        }

        // A small dusk panorama drawn once at native pixel resolution.
        private static Sprite Landscape()
        {
            var tex = new Texture2D(218, 41, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
            Color sky = new Color32(29, 44, 78, 255), glow = new Color32(211, 138, 104, 255);
            for (int x = 0; x < 218; x++)
            {
                int peak = 24 - Math.Abs(x - 154) * 2 / 3;
                int ridge = Math.Max(peak, 18 - Math.Abs(x - 204) / 2);
                for (int y = 0; y < 41; y++)
                {
                    Color c = Color.Lerp(glow, sky, y / 36f);
                    if (y > 23 && (x * 47 + y * 13) % 137 == 0) c = Soft;
                    if ((x - 184) * (x - 184) + (y - 26) * (y - 26) <= 42) c = Gold;
                    if (y <= ridge) c = y > 18 && y > peak - 4 ? Soft : Blue;
                    if (y <= 9 + Mathf.RoundToInt(4 * Mathf.Sin(x * 0.09f))) c = Teal;
                    if (y < 6) c = (x + 3 * y) % 23 < 5 ? Blue : Slate;
                    tex.SetPixel(x, y, Color.Lerp(Ink, c, Mathf.Clamp01((x - 94) / 46f)));
                }
            }
            foreach (int x in new[] { 130, 136, 142, 197, 204, 211 })
            {
                int height = 10 + x % 13;
                for (int y = 0; y < height; y++)
                {
                    int width = (height - y) / 4;
                    for (int dx = -width; dx <= width; dx++) tex.SetPixel(x + dx, y, Ink);
                }
            }
            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, 218, 41), new Vector2(0.5f, 0.5f), 1);
        }
    }
}
