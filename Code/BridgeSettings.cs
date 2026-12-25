using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WbMcBridge.Be;
using WbMcBridge.Rpg;

namespace WbMcBridge
{
    internal static class BridgeSettings
    {
        internal static readonly object SessionGate = new object();
        internal static int JavaSessions;
        private static string FilePath => Path.Combine(Main.ModFolder, "rpg.json");

        // 复用已有本地文件，保留手工绑定、资源点、网络权限以及未知字段。新装使用本机临时世界。
        private static JObject ReadDocument()
        {
            return File.Exists(FilePath) ? RpgProfileStore.Read<JObject>(FilePath) :
                new JObject { ["TemporaryWorld"] = true, ["AllowRemote"] = false, ["CityId"] = 0 };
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

        internal static string Apply(int scale, int[] levels, bool enable)
        {
            var next = new McProjection(scale, levels);
            lock (SessionGate)
            {
                if (JavaSessions != 0 || BeServer.SessionCount != 0) return "请先退出 MC 服务器，再点应用。";
                if (!RpgRuntime.CanReconfigure || SmoothLoader.isLoading()) return "世界加载或角色结算中，请稍后再试。";
                JObject doc = ReadDocument();
                doc["Enabled"] = enable;
                doc["Projection"] = new JObject { ["Scale"] = scale, ["Levels"] = JArray.FromObject(levels) };
                var options = RpgOptions.Validate(doc.ToObject<RpgOptions>());
                bool switchMode = enable != RpgRuntime.Active;
                RpgProfileStore.Save(FilePath, doc.ToString(Formatting.Indented));
                McProjection.Publish(next);
                if (switchMode)
                {
                    RpgRuntime.Uninstall();
                    RpgRuntime.Install(Main.ModFolder);
                    if (enable && !RpgRuntime.Active) return "地形已保存，请检查 RPG 配置。";
                }
                WbSnapshot.ForceRescan();
                Main.Log("[settings] applied " + next.CacheKey + " RPG=" + enable);
                return switchMode && options != null && !options.TemporaryWorld
                    ? "已保存，请重新载入绑定的存档。" : "已应用，可以连接 MC 了。";
            }
        }
    }
}
