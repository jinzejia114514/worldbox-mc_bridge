using System;

/// <summary>
/// 地物编号 → 结构 id 的映射，以及 WorldBox 建筑资产 → 种族/档位的判定。
///
/// 编码（<see cref="PropIds.HouseBase"/> 起）：
///   编号 = HouseBase + race*10 + cls*2 + ruin
///   race: 0 人类 1 兽人 2 精灵 3 矮人
///   cls : 0 茅屋 1 小屋 2 中屋 3 大屋 4 厅（对应 WorldBox 等级 0/1-2/3/4-5/市政）
/// 这样一格一个字节就能塞下「谁的、多大、塌没塌」。
/// </summary>
internal static class StructCatalog
{
    public static readonly string[] Races = { "human", "orc", "elf", "dwarf" };

    /// <summary>档位名（和 resources/structures 文件名一致）</summary>
    public static readonly string[] ClassNames = { "hut", "small", "mid", "large", "hall" };

    public const int ClassHall = 4;
    public const int ClassLarge = 3;

    /// <summary>WorldBox 房子等级 → 档位</summary>
    public static int ClassForLevel(int level, bool hall)
    {
        if (hall)
        {
            return ClassHall;
        }
        if (level <= 0)
        {
            return 0;
        }
        if (level <= 2)
        {
            return 1;
        }
        if (level == 3)
        {
            return 2;
        }
        return ClassLarge;
    }

    public static string HouseId(int race, int cls, bool ruin)
    {
        if (race < 0 || race >= Races.Length)
        {
            race = 0;
        }
        if (cls < 0)
        {
            cls = 0;
        }
        string baseName = cls >= ClassHall
            ? "hall_" + Races[race]
            : "house_" + Races[race] + "_" + ClassNames[cls];
        return baseName + (ruin ? "_ruin" : "_norm");
    }

    public static string TentId(int race, bool ruin)
    {
        if (race < 0 || race >= Races.Length)
        {
            race = 0;
        }
        return "tent_" + Races[race] + (ruin ? "_ruin" : "_norm");
    }

    /// <summary>资产 id 里的种族（house_orc_0 / hall_elf_1 / tent_dwarf）</summary>
    public static int RaceOf(string assetId)
    {
        if (string.IsNullOrEmpty(assetId))
        {
            return 0;
        }
        string id = assetId.ToLowerInvariant();
        for (int i = 0; i < Races.Length; i++)
        {
            if (id.IndexOf(Races[i], StringComparison.Ordinal) >= 0)
            {
                return i;
            }
        }
        return 0;
    }

    public static bool IsHouseId(string assetId)
    {
        if (string.IsNullOrEmpty(assetId))
        {
            return false;
        }
        string id = assetId.ToLowerInvariant();
        return id.StartsWith("house_", StringComparison.Ordinal)
            || id.StartsWith("hall_", StringComparison.Ordinal)
            || id.StartsWith("tent_", StringComparison.Ordinal);
    }

    public static bool IsHallId(string assetId)
    {
        return !string.IsNullOrEmpty(assetId)
            && assetId.ToLowerInvariant().StartsWith("hall_", StringComparison.Ordinal);
    }

    public static bool IsTentId(string assetId)
    {
        return !string.IsNullOrEmpty(assetId)
            && assetId.ToLowerInvariant().StartsWith("tent_", StringComparison.Ordinal);
    }

    public static byte Encode(int race, int cls, bool ruin)
    {
        int code = PropIds.HouseBase + race * 10 + cls * 2 + (ruin ? 1 : 0);
        return code > 255 ? PropIds.None : (byte)code;
    }

    public static void Decode(byte code, out int race, out int cls, out bool ruin)
    {
        int v = code - PropIds.HouseBase;
        cls = (v % 10) / 2;
        race = v / 10;
        ruin = (v % 2) == 1;
        if (race < 0 || race >= Races.Length)
        {
            race = 0;
        }
        if (cls < 0 || cls > ClassHall)
        {
            cls = 0;
        }
    }

    public static bool IsHouse(byte code)
    {
        return code >= PropIds.HouseBase && code < PropIds.Road;
    }

    /// <summary>
    /// 道路贴片：一块纯色 4×4（`dirt_path`）。
    ///
    /// 早先按四邻掩码挑「直/拐/丁/十字/端头」，但 mod 侧不能在运行时旋转贴片 ——
    /// 东西向的路拿到南北向的件就成了一列列竖条纹。纯色没有朝向，四个方向接起来都对，
    /// 掩码也就不需要了（参数留着，将来若要做带花纹的路面再用）。
    /// </summary>
    public static string RoadId(int mask)
    {
        return "prop_road_norm";
    }
}
