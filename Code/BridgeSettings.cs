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
            try
            {
                JObject doc = ReadDocument();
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
                if (Mc.EmbeddedMinecraftServer.HasPlayers || BeServer.SessionCount != 0) return "请先退出 MC 服务器，再点应用。";
                if (SmoothLoader.isLoading()) return "世界加载中，请稍后再试。";
                JObject doc = ReadDocument();
                var projection = doc["Projection"] as JObject ?? new JObject();
                projection["Scale"] = scale;
                projection["Levels"] = JArray.FromObject(levels);
                doc["Projection"] = projection;
                SaveDocument(doc);
                McProjection.Publish(next);
                WbSnapshot.ForceRescan();
                Main.Log("[settings] applied " + next.CacheKey);
                return "已应用，可以连接 MC 了。";
            }
        }
    }
}
