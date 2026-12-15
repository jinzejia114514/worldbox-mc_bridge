using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// 结构库：从 mod 目录的 `Resources/structures/*.nbt` 按需加载（gzip 的原版 structure 文件）。
/// 文件名就是 id（`house_human_hut_norm.nbt` → `house_human_hut_norm`）。
/// </summary>
internal static class StructLibrary
{
    private static readonly Dictionary<string, StructDef> _cache = new Dictionary<string, StructDef>(StringComparer.Ordinal);
    private static readonly HashSet<string> _missing = new HashSet<string>(StringComparer.Ordinal);
    private static readonly object _lock = new object();
    private static string _dir;
    private static bool _warned;

    /// <summary>必须先调一次（McServer 构造时把 mod 目录递进来）</summary>
    public static void Init(string modFolder)
    {
        _dir = Path.Combine(modFolder, "Resources", "structures");
        if (!Directory.Exists(_dir))
        {
            WbMcBridge.Main.Log("[struct] no structures dir: " + _dir);
            return;
        }
        string[] files = Directory.GetFiles(_dir, "*.nbt");
        WbMcBridge.Main.Log("[struct] " + files.Length + " structures in " + _dir
            + ", " + StructBlocks.Count + " block states");
    }

    public static StructDef Get(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        // 连接线程（Java）和基岩线程都会同时查结构库，字典本身不保证并发安全。
        lock (_lock)
        {
            StructDef def;
            if (_cache.TryGetValue(id, out def))
            {
                return def;
            }
            if (_missing.Contains(id) || _dir == null)
            {
                return null;
            }
            string path = Path.Combine(_dir, id + ".nbt");
            if (!File.Exists(path))
            {
                _missing.Add(id);
                if (!_warned)
                {
                    _warned = true;
                    WbMcBridge.Main.Log("[struct] missing " + id + ".nbt (that prop will be skipped)");
                }
                return null;
            }
            try
            {
                def = StructNbt.Read(id, File.ReadAllBytes(path));
            }
            catch (Exception e)
            {
                _missing.Add(id);
                WbMcBridge.Main.Log("[struct] load failed " + id + ": " + e.Message);
                return null;
            }
            _cache[id] = def;
            return def;
        }
    }

    public static int LoadedCount { get { lock (_lock) { return _cache.Count; } } }
}
