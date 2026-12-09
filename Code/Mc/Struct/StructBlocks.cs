using System;
using System.Collections.Generic;

/// <summary>
/// 结构里用到的方块状态 → MC 全局 state id。
///
/// 数据由 `_projects/tools/housenbt/emit_table.py` 从所有 .nbt 里扫出来生成，
/// 不是手写的清单：表单里没有的状态说明结构里出现了没登记过的方块，
/// 加载时按空气处理（会在日志里报一次）。
/// </summary>
internal static class StructBlocks
{
    private static readonly Dictionary<string, int> _map = Build();

    private static Dictionary<string, int> Build()
    {
        var map = new Dictionary<string, int>(StructBlockTable.Keys.Length, StringComparer.Ordinal);
        for (int i = 0; i < StructBlockTable.Keys.Length; i++)
        {
            map[StructBlockTable.Keys[i]] = StructBlockTable.Ids[i];
        }
        return map;
    }

    /// <summary>方块名 + 属性 → 查表键。属性按名字排序，和生成端一致</summary>
    public static string Key(string name, Dictionary<string, string> props)
    {
        if (props == null || props.Count == 0)
        {
            return name;
        }
        var keys = new List<string>(props.Keys);
        keys.Sort(StringComparer.Ordinal);
        var sb = new System.Text.StringBuilder(name);
        sb.Append('|');
        for (int i = 0; i < keys.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }
            sb.Append(keys[i]).Append('=').Append(props[keys[i]]);
        }
        return sb.ToString();
    }

    public static bool TryGet(string key, out int id)
    {
        return _map.TryGetValue(key, out id);
    }

    public static int Count { get { return _map.Count; } }

    /// <summary>地基裙边用的方块（表里一定有 cobblestone；万一没有就退回石头）</summary>
    public static int Cobblestone
    {
        get
        {
            int id;
            return _map.TryGetValue("cobblestone", out id) ? id : 1;
        }
    }

    /// <summary>耕地（`field` 地形铺的方块）：优先水深 7 的耕地，退一步用默认耕地</summary>
    public static int Farmland
    {
        get
        {
            int id;
            if (_map.TryGetValue("farmland|moisture=7", out id))
            {
                return id;
            }
            if (_map.TryGetValue("farmland", out id))
            {
                return id;
            }
            return 11;      // coarse_dirt
        }
    }
}
