using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WbMcBridge.Be;

namespace WbMcBridge
{
    internal static class BridgeSettings
    {
        internal static readonly object SessionGate = new object();
        private static string FilePath => Path.Combine(Main.ModFolder, "bridge.json");

        internal static bool Lightweight { get; set; }
        internal static bool NextLightweight { get; private set; }
        internal static volatile int LightView = 8;
        internal static volatile bool Buildings=true, DetailedLod=true;
        internal static volatile int Models=2;
        internal static string Style(bool buildings, int models, bool lod)
        {
            lock(SessionGate) {
                if (Main.Server?.HasClients == true || Mc.EmbeddedMinecraftServer.HasPlayers || BeServer.SessionCount!=0)
                    return "请先断开 MC 连接";
                var doc=ReadDocument();
                doc["CivilizationBuildings"]=buildings;
                doc["VoxelModels"]=models != 0;
                doc["ModelQuality"]=models;
                doc["DetailedLod"]=lod;
                SaveDocument(doc);
                Buildings=buildings; Models=models; DetailedLod=lod;
                Main.Server?.InvalidateTerrain();
                WbSnapshot.ForceRescan();
                return "外观已应用，请重新连接";
            }
        }
        internal static bool Prepared
        {
            get
            {
                string root = Path.Combine(Main.ModFolder, "Server", "runtime");
                const string version = "21.1.265";
                string neo = Path.Combine(root, "neo", "libraries", "net", "neoforged", "neoforge", version);
                return File.Exists(Path.Combine(neo, "neoforge-" + version + "-server.jar")) &&
                    File.Exists(Path.Combine(neo, "neoforge-" + version + "-universal.jar")) &&
                    File.Exists(Path.Combine(root, "host", "Host.class")) &&
                    File.Exists(Path.Combine(root, "neoforge.args")) &&
                    File.Exists(Path.Combine(root, "neo", "launch.txt")) &&
                    File.Exists(Path.Combine(Main.ModFolder, "Server", "run", "mods", "wbmc.jar")) &&
                    File.Exists(Path.Combine(Main.ModFolder, "Server", "run", "embedded.properties")) &&
                    !File.Exists(Path.Combine(Main.ModFolder, "Server", "runtime.pending"));
            }
        }

        internal static void SaveServer(bool lightweight, int lightView)
        {
            if (lightView < 2 || lightView > 32) throw new ArgumentOutOfRangeException(nameof(lightView));
            lock (SessionGate)
            {
                var doc = ReadDocument();
                doc["JavaMode"] = lightweight ? "Lightweight" : "NeoForge";
                doc["LightViewDistance"] = lightView;
                SaveDocument(doc);
                NextLightweight = lightweight;
                LightView = lightView;
            }
        }

        private static JObject ReadDocument()
        {
            if (File.Exists(FilePath)) return JObject.Parse(File.ReadAllText(FilePath));
            var doc = new JObject();
            string legacy = Path.Combine(Main.ModFolder, "rpg.json");
            if (File.Exists(legacy))
            {
                var old = JObject.Parse(File.ReadAllText(legacy));
                foreach (string key in new[] { "Projection", "Caves" })
                    if (old[key] is JObject section) doc[key] = section;
            }
            return doc;
        }

        private static void SaveDocument(JObject doc)
        {
            string path = FilePath;
            string temp = path + ".tmp";
            try
            {
                File.WriteAllText(temp, doc.ToString(Formatting.Indented));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal static void Load()
        {
            Lightweight = NextLightweight = !Prepared;
            LightView = 8;
            try
            {
                JObject doc = ReadDocument();
                Buildings=(bool?)doc["CivilizationBuildings"] ?? true;
                Models=Math.Max(0, Math.Min(2, (int?)doc["ModelQuality"] ?? ((bool?)doc["VoxelModels"] == false ? 0 : 2)));
                DetailedLod=(bool?)doc["DetailedLod"] ?? true;
                string mode = (string)doc["JavaMode"];
                if (mode == "Lightweight" || mode == "NeoForge")
                    Lightweight = NextLightweight = mode == "Lightweight";
                if (int.TryParse((string)doc["LightViewDistance"], out int distance))
                    LightView = Math.Max(2, Math.Min(32, distance));
                JToken p = doc["Projection"];
                if (p != null) McProjection.Publish(new McProjection((int)p["Scale"], p["Levels"].ToObject<int[]>()));
                JToken c = doc["Caves"];
                if (c != null)
                {
                    bool enabled = c["Enabled"] == null ? McCaveSettings.Default.Enabled : (bool)c["Enabled"];
                    int seed = c["Seed"] == null ? McCaveSettings.Default.Seed : (int)c["Seed"];
                    bool entrances = c["Entrances"] == null ? McCaveSettings.Default.Entrances : (bool)c["Entrances"];
                    McCaveGenerator.Publish(new McCaveSettings(enabled, seed, entrances));
                    Main.Log("[settings] caves enabled=" + enabled + " seed=" + seed + " entrances=" + entrances);
                }
            }
            catch (Exception e) { Main.Log("[settings] 使用默认地形：" + e.Message); }
        }

        internal static string Apply(int scale, int[] levels)
        {
            var next = new McProjection(scale, levels);
            lock (SessionGate)
            {
                if (Main.Server?.HasClients == true || Mc.EmbeddedMinecraftServer.HasPlayers || BeServer.SessionCount != 0) return "请先退出 MC 服务器，再点应用。";
                if (SmoothLoader.isLoading()) return "世界加载中，请稍后再试。";
                JObject doc = ReadDocument();
                var projection = doc["Projection"] as JObject ?? new JObject();
                projection["Scale"] = scale;
                projection["Levels"] = JArray.FromObject(levels);
                doc["Projection"] = projection;
                SaveDocument(doc);
                McProjection.Publish(next);
                Main.Server?.InvalidateTerrain();
                WbSnapshot.ForceRescan();
                Main.Log("[settings] applied " + next.CacheKey);
                return "已应用，可以连接 MC 了。";
            }
        }
    }
}
