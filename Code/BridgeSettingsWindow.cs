using System;
using NeoModLoader.General;
using UnityEngine;
using UnityEngine.UI;

namespace WbMcBridge
{
    // 独立的 WorldBox 底栏页。只借用原生窗口的标题、关闭按钮、缩放和输入管理。
    internal static partial class BridgeSettingsWindow
    {
        private const string Id = "wbmc_projection";
        private static ScrollWindow _window;
        private static RectTransform _panel, _server, _terrain;
        private static Text _preview, _message, _status, _hint, _viewLabel, _reset, _save;
        private static Image _lightCard, _neoCard, _lightMark, _neoMark;
        private static readonly Text[] Values = new Text[10];
        private static readonly Color Ink = new Color32(15, 24, 39, 255);
        private static readonly Color Slate = new Color32(33, 49, 69, 255);
        private static readonly Color Blue = new Color32(49, 73, 98, 255);
        private static readonly Color Teal = new Color32(24, 107, 103, 255);
        private static readonly Color Mint = new Color32(118, 244, 202, 255);
        private static readonly Color Gold = new Color32(255, 211, 128, 255);
        private static readonly Color Soft = new Color32(186, 208, 226, 255);
        private static bool _displayedLight, _light, _viewEdited, _accept, _mirror, _buildings, _dh;
        private static int _models;
        private static int _page;
        private static RectTransform _setup, _styles;
        private static Image _headingIcon, _headingLine, _progress;
        private static Text _heading, _caption;
        private static Text _stage, _agreement, _source, _build, _model, _quality;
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
            Box(_panel,0,119,218,24,Slate);
            _headingLine = Box(_panel,-108,119,2,24,Mint);
            _headingIcon = Box(_panel,-93,119,20,20,Color.white);
            _heading = Label(_panel,"", -51,119,56,18,12,Mint);
            _heading.alignment = TextAnchor.MiddleLeft;
            _caption = Label(_panel,"",42,119,120,16,9,Soft);
            _caption.alignment = TextAnchor.MiddleRight;
            _setup = Rect("Installer", _panel, 0, 0, 232, 210);
            _styles = Rect("Appearance", _panel, 0, 0, 232, 210);
            Box(_setup,0,79,218,43,Slate);
            Label(_setup,"NeoForge 21.1.265   /   MC 1.21.1",0,91,212,16,11,Mint);
            _stage = Label(_setup,"",0,74,214,15,10,Color.white);
            Box(_setup,0,58,218,3,Blue);
            _progress = Box(_setup,0,58,218,3,Mint);
            _source = Option(_setup,39,()=>_mirror=!_mirror);
            Label(_setup,"缺少 JDK 21 时会从官方源下载",0,19,218,14,9,Soft);
            Control(_setup,"阅读 Minecraft EULA",0,-1,218,20,Blue,()=>Application.OpenURL("https://aka.ms/MinecraftEULA"));
            _agreement = Option(_setup,-26,()=>_accept=!_accept);
            var mods = Control(_setup,"打开服务端模组文件夹",0,-57,218,23,Teal,ServerInstaller.OpenMods);
            Box(mods.transform,-91,0,16,16,Color.white).sprite=BridgeIcons.Folder;
            Label(_setup,"更改模组后，切回完整模式重新加载",0,-81,218,14,9,Soft);

            _build = StyleOption(75,"建筑","各文明的分级建筑与废墟",Gold,()=>_buildings=!_buildings);
            _model = StyleOption(11,"单位","立体模型需要客户端安装 LiveView",Lilac,()=>_models=(_models+1)%3);
            _quality = StyleOption(-53,"DH 远景","精细远景包含屋顶、树冠和水底",Sky,()=>_dh=!_dh);
            _server = Rect("Server", _panel, 0, 0, 232, 210);
            _terrain = Rect("Terrain", _panel, 0, 0, 232, 210);

            var scene = Box(_server, 0, 83, 218, 41, Color.white);
            scene.sprite = Landscape();
            _status = Label(_server, "", -37, 90, 136, 16, 11, Mint);
            Label(_server, Address, -37, 75, 136, 13, 10, Color.white);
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
            _styles.gameObject.SetActive(false);
            _setup.gameObject.SetActive(false);

            BuildToolbar();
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

        private static Text Option(Transform parent, int y, Action action)
        {
            return Control(parent,"",0,y,218,22,Blue,()=> {
                if (_page==3 && ServerInstaller.Busy) return;
                action(); Refresh();
            }).GetComponentInChildren<Text>(true);
        }
        private static Text StyleOption(int y,string title,string description,Color accent,Action change)
        {
            Box(_styles,0,y,218,54,Slate);
            Box(_styles,-108,y,2,54,accent);
            Label(_styles,title,-68,y+9,74,16,11,accent);
            var option = Control(_styles,"",36,y+9,130,22,Blue,()=> { change(); Refresh(); });
            Label(option.transform,">",53,0,14,16,10,accent);
            Label(_styles,description,0,y-14,212,14,9,Soft);
            return option.GetComponentInChildren<Text>(true);
        }

        private static void Open(int page)
        {
            SetTerrain(McProjection.Current);
            _light = BridgeSettings.Lightweight;
            _viewEdited = _accept = false;
            ReadStyle();
            Page(page);
            ScrollWindow.showWindow(Id);
        }
        private static void ReadStyle()
        {
            _buildings=BridgeSettings.Buildings;
            _models=BridgeSettings.Models;
            _dh=BridgeSettings.DetailedLod;
        }
        private static void Page(int page)
        {
            _page = page;
            _server.gameObject.SetActive(page==0);
            _terrain.gameObject.SetActive(page==1);
            _styles.gameObject.SetActive(page==2);
            _setup.gameObject.SetActive(page==3);
            _headingIcon.sprite = page==0 ? BridgeIcons.Server : page==1 ? BridgeIcons.Terrain :
                page==2 ? BridgeIcons.Styles : BridgeIcons.Install;
            _headingLine.color = _heading.color = page==0 ? Sky : page==2 ? Lilac : Mint;
            _heading.text = page==0 ? "服务设置" : page==1 ? "地形投影" : page==2 ? "投影外观" : "安装服务端";
            _caption.text = page==0 ? "模式与视距" : page==1 ? "倍率与海拔" : page==2 ? "点击选项切换" : "Windows  x64";
            _reset.text = page==1 ? "重置地形" : page==3 ? "关闭" : "撤销修改";
            _save.text = page==1 ? "应用地形" : page==2 ? "应用外观" : "应用服务设置";
            Refresh();
        }
        private static void Reset()
        {
            if (_page==1) SetTerrain(McProjection.Default);
            else if (_page==2) ReadStyle();
            else if (_page==3) { _window.hide(); return; }
            else { _light = BridgeSettings.Lightweight; _viewEdited = false; }
            Refresh();
        }
        internal static void Tick(float now)
        {
            if (_status == null || now < _nextStatus) return;
            _nextStatus = now + .35f;
            UpdateToolbar();
            if (!_panel.gameObject.activeInHierarchy) return;
            if (_page==3) UpdateSetup();
            if (_page==0) {
                if (_displayedLight!=BridgeSettings.Lightweight) {
                    _light=BridgeSettings.Lightweight;
                    _viewEdited=false;
                    Refresh();
                } else UpdateStatus();
            }
        }
        private static void UpdateSetup()
        {
            bool accepted = ServerInstaller.Accepted;
            bool prepared = BridgeSettings.Prepared;
            bool done = prepared && accepted;
            bool busy = ServerInstaller.Busy;
            _stage.text = busy ? ServerInstaller.Status :
                done ? "已安装，可直接启用" : ServerInstaller.Failed ? ServerInstaller.Failure :
                prepared ? "服务端已就绪，请确认 EULA" : "将自动安装运行环境和服务端";
            float w=218f*(done ? 1 : busy ? (ServerInstaller.Stage+1)/7f : 0);
            _progress.rectTransform.sizeDelta=new Vector2(w,3);
            _progress.rectTransform.anchoredPosition=new Vector2((w-218)/2,58);
            _source.text=_mirror ? "服务端下载    镜像优先" : "服务端下载    官方优先，自动回退";
            _agreement.text=accepted ? "已接受 Minecraft EULA" : (_accept ? "[已勾选]" : "[未勾选]")+" 我已阅读并同意 EULA";
            _agreement.color = accepted || _accept ? Mint : Color.white;
            _save.text=busy ? "正在安装…" : done ? "前往服务设置" : prepared ? "确认协议" : ServerInstaller.Failed ? "重新安装" : "安装服务端";
        }

        private static void UpdateStatus()
        {
            _status.color = Online && !Main.Switching ? Mint : Gold;
            _status.text = ModeStatus;
            if (!_viewEdited) _view = CurrentView;
            _viewLabel.text = _view.ToString();
        }

        private static void Refresh()
        {
            if (_page==3) {
                UpdateSetup();
                _message.text = ServerInstaller.Busy ? "安装过程中可以关闭此面板" :
                    BridgeSettings.Prepared && ServerInstaller.Accepted ? "服务端已就绪，无需重复安装" :
                    ServerInstaller.Failed ? "请查看 mod.log，重试会复用已校验文件" : "安装完成后可在服务设置中切换模式";
                return;
            }
            if (_page==2) {
                _build.text=(_buildings ? "文明专属" : "经典结构");
                _model.text=(_models==2 ? "精细拼装" : _models==1 ? "经典立体" : "原始平面贴图");
                _quality.text=(_dh ? "精细" : "快速");
                _message.text="请先断开 MC 再应用"; return;
            }
            if (_page==0)
            {
                _displayedLight=BridgeSettings.Lightweight;
                UpdateStatus();
                _lightCard.color = _light ? Teal : Slate;
                _neoCard.color = _light ? Slate : new Color32(87, 60, 39, 255);
                _lightMark.color = _light ? Mint : Blue;
                _neoMark.color = _light ? Blue : Gold;
                bool need = !_light && (!BridgeSettings.Prepared || !ServerInstaller.Accepted);
                _hint.text = need ? "点击下方安装，轻量服可继续使用" : "使用同一端口，切换后请重新连接";
                _save.text = need ? "安装服务端" : _light!=BridgeSettings.Lightweight ? "立即切换" : "保存服务设置";
                _message.text = _light != BridgeSettings.Lightweight ? "切换前请退出 MC 并回到主世界" : "视距可在线调整，两个模式分别保存";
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
                if (Main.Switching || ServerInstaller.Busy) { _message.text="请等待当前操作完成"; return; }
                if (_page==3) {
                    if (BridgeSettings.Prepared && ServerInstaller.Accepted) { _light=false; Page(0); return; }
                    if (!_accept && !ServerInstaller.Accepted) { _message.text="请先阅读并确认 EULA"; return; }
                    if (Main.HasJvm) { _message.text="请先重启 WorldBox 再安装"; return; }
                    ServerInstaller.Start(_mirror,_accept); Refresh(); return;
                }
                if (_page==2) { _message.text=BridgeSettings.Style(_buildings,_models,_dh); return; }
                if (_page==1)
                {
                    var p = McProjection.Current;
                    _message.text = _scale == p.Scale && System.Linq.Enumerable.SequenceEqual(_levels, p.CopyLevels())
                        ? "地形设置未变更" : BridgeSettings.Apply(_scale, _levels);
                    return;
                }
                bool light = BridgeSettings.Lightweight;
                if (!_light && (!BridgeSettings.Prepared || !ServerInstaller.Accepted)) { Page(3); return; }
                if (_light != light || (_light && Main.Server==null)) { _viewEdited=false; _message.text=Main.SwitchMode(_light); return; }
                BridgeSettings.SaveServer(_light, light ? _view : BridgeSettings.LightView);
                if (!light && _viewEdited && !Mc.EmbeddedMinecraftServer.SetViewDistance(_view))
                {
                    _message.text = "模式已保存，生存服未就绪，视距未改";
                    return;
                }
                _viewEdited = false;
                _message.text = "服务设置已保存";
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
