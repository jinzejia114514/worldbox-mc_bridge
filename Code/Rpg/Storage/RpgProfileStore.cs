using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 本地实验设置（rpg.json）。世界绑定只认显式登记的 worldKey 与规范化存档目录，
    /// 不从地图尺寸、地图名、SaveManager 的“当前槽位”或单位 ID 推断。
    /// </summary>
    internal sealed class RpgOptions
    {
        public bool Enabled { get; set; }
        public string WorldKey { get; set; }
        public string SaveDirectory { get; set; }
        public bool TemporaryWorld { get; set; }
        public bool AllowRemote { get; set; }
        public long CityId { get; set; }
        public int CampX { get; set; } = -1;
        public int CampY { get; set; } = -1;
        public int WorkbenchX { get; set; } = -1;
        public int WorkbenchY { get; set; } = -1;
        public List<RpgResourceNodeOption> ResourceNodes { get; set; }

        internal static RpgOptions Read(string modFolder)
        {
            string path = Path.Combine(modFolder, "rpg.json");
            if (!File.Exists(path)) return null;
            return Validate(RpgProfileStore.Read<RpgOptions>(path));
        }

        internal static RpgOptions Validate(RpgOptions options)
        {
            if (!options.Enabled) return null;
            if (options.TemporaryWorld)
            {
                if (!string.IsNullOrWhiteSpace(options.SaveDirectory) || !string.IsNullOrWhiteSpace(options.WorldKey))
                    throw new InvalidDataException("TemporaryWorld cannot be combined with a saved-world binding.");
                options.WorldKey = null;
                options.SaveDirectory = null;
            }
            else
            {
                if (!Guid.TryParseExact(options.WorldKey, "N", out Guid id) || id == Guid.Empty ||
                    string.IsNullOrWhiteSpace(options.SaveDirectory) || !Path.IsPathRooted(options.SaveDirectory))
                    throw new InvalidDataException("RPG requires WorldKey (32 UUID hex digits) and an absolute SaveDirectory.");
                options.WorldKey = id.ToString("N");
                options.SaveDirectory = NormalizeDirectory(options.SaveDirectory);
            }
            if ((options.CampX == -1) != (options.CampY == -1) || options.CampX < -1 || options.CampY < -1 || options.CityId < 0)
                throw new InvalidDataException("Invalid RPG camp coordinates or city ID.");
            if ((options.WorkbenchX == -1) != (options.WorkbenchY == -1) ||
                options.WorkbenchX < -1 || options.WorkbenchY < -1)
                throw new InvalidDataException("Invalid RPG workbench coordinates.");
            if (options.ResourceNodes != null)
            {
                int count = 0;
                var ids = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < options.ResourceNodes.Count; i++)
                {
                    RpgResourceNodeOption node = options.ResourceNodes[i];
                    if (node == null || string.IsNullOrWhiteSpace(node.NodeId) ||
                        string.IsNullOrWhiteSpace(node.AssetId) || string.IsNullOrWhiteSpace(node.ItemKey) ||
                        node.TileX < 0 || node.TileY < 0 || node.Count <= 0 || node.Count > 64 ||
                        !ids.Add(node.NodeId) || !RpgTownRules.TryGetItem(node.ItemKey, out _))
                        throw new InvalidDataException("Invalid RPG resource node definition.");
                    if (++count > 64) throw new InvalidDataException("Too many RPG resource nodes.");
                }
            }
            return options;
        }

        internal static string NormalizeDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
                throw new InvalidDataException("Invalid RPG save directory.");
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    internal sealed class RpgResourceNodeOption
    {
        public string NodeId { get; set; }
        public int TileX { get; set; }
        public int TileY { get; set; }
        public string AssetId { get; set; }
        public string ItemKey { get; set; }
        public int Count { get; set; } = 1;
    }

    /// <summary>
    /// 每个持久档案的纯数据部分。运行中的 WorldBox Actor、连接、交互令牌和容器 ID 不写盘。
    /// 后续阶段通过 partial 方法扩展内容并校验。
    /// </summary>
    internal sealed partial class RpgProfile
    {
        internal const int CurrentSchema = 1;
        public int SchemaVersion { get; set; }
        public long Revision { get; set; }
        public double HealthRatio { get; set; } = 1;
        public bool Dead { get; set; }
        public int Food { get; set; } = 20;
        public int Experience { get; set; }
        public int Gold { get; set; }
        public List<RpgStack> Inventory { get; set; }
        public RpgStack Cursor { get; set; }
        public List<RpgStack> PendingRewards { get; set; }
        public int SelectedHotbar { get; set; }
        public bool StarterKitGranted { get; set; }
        public List<RpgQuestProgress> Quests { get; set; }

        internal static RpgProfile New() { return new RpgProfile { SchemaVersion = CurrentSchema }; }

        internal bool HealthyData()
        {
            bool extraValid = true;
            ValidateContents(ref extraValid);
            return extraValid && SchemaVersion == CurrentSchema && Revision >= 0 && Revision < long.MaxValue &&
                HealthRatio >= 0 && HealthRatio <= 1 && (!Dead || HealthRatio == 0) &&
                Food >= 0 && Food <= 20 && Experience >= 0 && Gold >= 0;
        }

        partial void ValidateContents(ref bool valid);
    }

    /// <summary>
    /// 档案文件读写与校验。主线程冻结/读取数据；磁盘线程只拿冻结的 JSON 字符串。
    /// 正式文件由同目录临时文件原子替换，旧正式文件留作 .bak。
    /// </summary>
    internal static class RpgProfileStore
    {
        private const long MaxFileBytes = 256 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            MaxDepth = 24,
            TypeNameHandling = TypeNameHandling.None,
            ObjectCreationHandling = ObjectCreationHandling.Replace,
            Formatting = Formatting.Indented,
            CheckAdditionalContent = true
        };

        internal static T Read<T>(string path) where T : class
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length <= 0 || input.Length > MaxFileBytes)
                    throw new InvalidDataException("Invalid RPG file length.");
                using (var text = new StreamReader(input, Utf8, true))
                using (var json = new JsonTextReader(text))
                    return JsonSerializer.Create(Settings).Deserialize<T>(json) ??
                        throw new InvalidDataException("Empty RPG data.");
            }
        }

        internal static string Freeze(RpgProfile profile)
        {
            if (profile == null || !profile.HealthyData())
                throw new InvalidDataException("Invalid RPG profile state.");
            using (var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture))
            using (var json = new JsonTextWriter(output))
            {
                JsonSerializer.Create(Settings).Serialize(json, profile);
                return output.ToString();
            }
        }

        internal static RpgProfile Clone(RpgProfile profile)
        {
            if (profile == null) return null;
            string json = Freeze(profile);
            RpgProfile copy = JsonConvert.DeserializeObject<RpgProfile>(json, Settings);
            if (copy == null || !copy.HealthyData())
                throw new InvalidDataException("RPG profile clone failed validation.");
            return copy;
        }

        internal static RpgProfile Load(string path, out bool recovered)
        {
            recovered = false;
            if (path == null) return RpgProfile.New();
            try
            {
                return LoadValid(path);
            }
            catch (Exception original) when (DataOrIoFailure(original))
            {
                try
                {
                    RpgProfile backup = LoadValid(path + ".bak");
                    recovered = true;
                    return backup;
                }
                catch (Exception backupError) when (DataOrIoFailure(backupError))
                {
                    if (Missing(original) && Missing(backupError)) return RpgProfile.New();
                    throw new InvalidDataException("Neither RPG profile nor backup could be opened and validated.", original);
                }
            }
        }

        private static RpgProfile LoadValid(string path)
        {
            RpgProfile profile = Read<RpgProfile>(path);
            if (!profile.HealthyData()) throw new InvalidDataException("Unsupported or invalid RPG profile.");
            return profile;
        }

        /// <summary>正式文件已经校验失败而倒入备份成功时，先挪走坏正式文件，绝不让下次保存覆盖它。</summary>
        internal static string PreserveBrokenPrimary(string path)
        {
            if (!File.Exists(path)) return null;
            string original = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N");
            File.Move(path, original);
            return original;
        }

        internal static void Save(string path, string snapshot)
        {
            byte[] bytes = Utf8.GetBytes(snapshot ?? string.Empty);
            if (bytes.Length <= 0 || bytes.Length > MaxFileBytes)
                throw new InvalidDataException("RPG profile exceeds the size limit.");
            string directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory)) throw new InvalidDataException("RPG profile has no directory.");
            Directory.CreateDirectory(directory);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush(true);
                }
                if (File.Exists(path))
                {
                    // 扫描/备份程序在原子替换瞬间可能短暂占用刚写完的文件；有限退避后仍是失败就报错。
                    IOException last = null;
                    for (int attempt = 0; attempt < 5; attempt++)
                    {
                        try
                        {
                            File.Replace(temp, path, path + ".bak");
                            last = null;
                            break;
                        }
                        catch (IOException e)
                        {
                            last = e;
                            if (attempt < 4) Thread.Sleep(40 * (attempt + 1));
                        }
                    }
                    if (last != null) throw last;
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        /// <summary>档案目录只由经过校验的 worldKey、规范化根目录与玩家键哈希组成，不拼原始输入名字。</summary>
        internal static string ProfilePath(string saveDirectory, string worldKey, string playerKey)
        {
            if (!Guid.TryParseExact(worldKey, "N", out _) || string.IsNullOrEmpty(playerKey))
                throw new InvalidDataException("Invalid RPG profile identity.");
            string root = RpgOptions.NormalizeDirectory(saveDirectory);
            string name;
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Utf8.GetBytes(playerKey));
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                name = sb.ToString();
            }
            string path = Path.Combine(root, "rpg-data", worldKey, "players", name + ".json");
            string prefix = Path.GetFullPath(Path.Combine(root, "rpg-data", worldKey, "players")) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(path);
            if (!full.StartsWith(prefix, PathComparison))
                throw new InvalidDataException("RPG profile path escaped its world directory.");
            return full;
        }

        internal static bool SameDirectory(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            try
            {
                string a = RpgOptions.NormalizeDirectory(left);
                string b = RpgOptions.NormalizeDirectory(right);
                return string.Equals(a, b, PathComparison);
            }
            catch
            {
                return false;
            }
        }

        private static StringComparison PathComparison
        {
            get { return Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal; }
        }

        private static bool Missing(Exception e) { return e is FileNotFoundException || e is DirectoryNotFoundException; }

        private static bool DataOrIoFailure(Exception e)
        {
            return e is IOException || e is InvalidDataException || e is JsonException ||
                e is DecoderFallbackException || e is UnauthorizedAccessException ||
                e is ArgumentException || e is NotSupportedException;
        }
    }
}
