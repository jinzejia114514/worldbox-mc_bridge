using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;

namespace WbMcBridge
{
    // Only select a complete Windows x64 JDK. Never change the user's JAVA_HOME or PATH.
    internal static class JdkBootstrap
    {
        const string Api = "https://api.adoptium.net/v3/assets/latest/21/hotspot?architecture=x64&image_type=jdk&os=windows&vendor=eclipse";

        internal static string Find(string runtime)
        {
            var saved = Path.Combine(runtime, "jdk.path");
            var candidates = new[] {
                Path.Combine(runtime, "jdk21"),
                Environment.GetEnvironmentVariable("JAVA_HOME"),
                File.Exists(saved) ? File.ReadAllText(saved) : null,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Java", "jdk-21")
            };
            foreach (var candidate in candidates) {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                try {
                    var home = Path.GetFullPath(candidate.Trim().Trim('"'));
                    // Build the executable path directly, including for a JAVA_HOME ending in '\'.
                    if (IsJdk(home)) return Path.Combine(home, "bin", "java.exe");
                } catch (Exception e) when (e is IOException || e is ArgumentException ||
                                            e is NotSupportedException || e is UnauthorizedAccessException) {
                    Main.Log("[install] Cannot inspect JDK " + candidate + ": " + e.Message);
                }
            }
            return null;
        }

        static bool IsJdk(string home)
        {
            foreach (var name in new[] { "bin/java.exe", "bin/javac.exe", "bin/server/jvm.dll", "release" })
                if (!File.Exists(Path.Combine(home, name))) return false;
            string[] lines = File.ReadAllLines(Path.Combine(home, "release"));
            return Array.Exists(lines, line => line == "JAVA_VERSION=\"21\"" || line.StartsWith("JAVA_VERSION=\"21.")) &&
                Array.Exists(lines, line => line == "OS_ARCH=\"x86_64\"" || line == "OS_ARCH=\"amd64\"");
        }

        static HttpWebResponse Open(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "WorldBoxMcBridge";
            request.Timeout = 40000;
            request.ReadWriteTimeout = 60000;
            var response = (HttpWebResponse)request.GetResponse();
            if (response.ResponseUri.Scheme == Uri.UriSchemeHttps && response.StatusCode == HttpStatusCode.OK)
                return response;
            response.Dispose();
            throw new IOException("Invalid JDK download response");
        }

        internal static string Download(string runtime, Action<string> progress)
        {
            var target = Path.Combine(runtime, "jdk21");
            if (Directory.Exists(target)) throw new IOException("Incomplete JDK at " + target + ". Check this folder or set JAVA_HOME.");
            progress("查询 JDK 21 版本");
            JToken package;
            using (var response = Open(Api))
            using (var reader = new StreamReader(response.GetResponseStream()))
                package = JArray.Parse(reader.ReadToEnd())[0]["binary"]["package"];
            string link = (string)package["link"], digest = (string)package["checksum"];
            if (link == null || !link.StartsWith("https://github.com/adoptium/", StringComparison.Ordinal) ||
                digest == null || digest.Length != 64) throw new IOException("Invalid Adoptium package metadata");

            var stage = Directory.CreateDirectory(Path.Combine(runtime, "jdk-" + Guid.NewGuid().ToString("N"))).FullName;
            try {
                var zip = Path.Combine(stage, "jdk.zip");
                progress("下载 JDK 21");
                using (var response = Open(link))
                using (var input = response.GetResponseStream())
                using (var output = File.Create(zip)) {
                    byte[] buffer = new byte[128 * 1024];
                    int count;
                    long last = 0;
                    while ((count = input.Read(buffer, 0, buffer.Length)) > 0) {
                        output.Write(buffer, 0, count);
                        var mb = output.Position / 1048576;
                        if (mb != last) {
                            progress("下载 JDK 21  " + mb + " MB");
                            last = mb;
                        }
                    }
                }
                progress("校验并解压 JDK 21");
                return Unpack(zip, digest, target);
            } finally { Directory.Delete(stage, true); }
        }

        internal static string Unpack(string zip, string digest, string target)
        {
            using (var hash = SHA256.Create())
            using (var file = File.OpenRead(zip)) {
                string actual = BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "");
                if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("JDK SHA-256 mismatch");
            }
            var root = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(zip), "files")).FullName;
            using (var input = File.OpenRead(zip))
            using (var archive = new ZipArchive(input, ZipArchiveMode.Read)) {
                foreach (var entry in archive.Entries) {
                    string path = Path.GetFullPath(Path.Combine(root, entry.FullName));
                    if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Invalid JDK entry: " + entry.FullName);
                    if (entry.Name.Length == 0) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var src = entry.Open())
                    using (var dest = File.Open(path, FileMode.CreateNew, FileAccess.Write))
                        src.CopyTo(dest);
                }
            }
            var dirs = Directory.GetDirectories(root);
            if (dirs.Length != 1 || !IsJdk(dirs[0])) throw new InvalidDataException("Expected a Windows x64 JDK 21");
            Directory.Move(dirs[0], target);
            return Path.Combine(target, "bin", "java.exe");
        }
    }
}
