using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Text;

namespace WbMcBridge
{
    internal static class ServerInstaller
    {
        static string Root => Path.Combine(Main.ModFolder, "Server");
        static string Eula => Path.Combine(Root, "run", "eula.txt");
        internal static volatile bool Busy, Failed;
        internal static volatile int Stage;
        static volatile string detail;
        internal static string Status => detail ?? Steps[Stage];
        internal static string Failure => Stage == 2 ? "Java 启动失败，请检查 JDK 21" :
            Stage == 6 ? "保存安装状态失败" : Steps[Stage] + "失败";
        static readonly string[] Steps = { "检测安装环境", "准备 Java 21", "启动 Java 安装器", "下载并校验依赖", "生成 NeoForge 服务端", "部署桥接并自检", "安装完成" };
        internal static bool Accepted
        {
            get {
                try { return File.Exists(Eula) && Array.Exists(File.ReadAllLines(Eula),
                    line => string.Equals(line.Trim(), "eula=true", StringComparison.OrdinalIgnoreCase)); }
                catch (Exception) { return false; }
            }
        }
        internal static void OpenMods()
        {
            try {
                var path = Directory.CreateDirectory(Path.Combine(Root, "run", "mods"));
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path.FullName + "\"") { UseShellExecute = false });
            } catch (Exception e) { Main.Log("[install] " + e); WorldTip.showNow("无法打开 Server/run/mods",false,"top"); }
        }
        internal static void Start(bool mirror, bool accept)
        {
            if (Busy || Main.HasJvm || (!Accepted && !accept)) return;
            Busy = true;
            Failed = false;
            Stage = 0;
            detail = null;
            new Thread(() => {
                try {
                    if (!BridgeSettings.Prepared) Install(Root, mirror, false);
                    if (!BridgeSettings.Prepared) throw new IOException("Missing runtime files");
                    if (accept && !Accepted) File.WriteAllText(Eula, "eula=true\r\n");
                    Stage = 6;
                } catch (Exception e) {
                    Failed = true;
                    Main.Log("[install] " + Failure + " " + e);
                }
                finally { Busy = false; }
            }) { IsBackground = true, Name = "WBMC install" }.Start();
        }
        internal static void Install(string root, bool mirror, bool offline)
        {
            root = Path.GetFullPath(root);
            var runtime = Directory.CreateDirectory(Path.Combine(root, "runtime")).FullName;
            using (File.Open(Path.Combine(runtime, "bootstrap.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
                Stage = 1;
                var java = JdkBootstrap.Find(runtime);
                if (java == null) {
                    if (offline) throw new FileNotFoundException("No local x64 JDK 21");
                    java = JdkBootstrap.Download(runtime, value => detail = value);
                }
                Stage = 2;
                detail = null;
                Main.Log("[install] Starting " + java + " in " + root);
                // The executable and working directory never enter an argument string.
                var args = "-Dstdout.encoding=UTF-8 -Dstderr.encoding=UTF-8 Install.java" +
                    (mirror ? " --mirror" : "") + (offline ? " --offline" : "");
                var info = new ProcessStartInfo(java, args) {
                    WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                using (var p = new Process { StartInfo = info }) {
                    p.OutputDataReceived += Output;
                    p.ErrorDataReceived += Output;
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    p.WaitForExit();
                    if (p.ExitCode != 0 || Stage != 6)
                        throw new IOException(Steps[Stage] + "失败，Java exit " + p.ExitCode + ": " + java);
                }
            }
        }

        static void Output(object sender, DataReceivedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            if (e.Data.StartsWith("WBMC:libs:")) {
                detail = "下载并校验依赖  " + e.Data.Substring(10);
            } else if (e.Data.StartsWith("WBMC:") && int.TryParse(e.Data.Substring(5), out int step) && step >= 3 && step <= 6) {
                Stage = step;
                detail = null;
            } else Main.Log("[install] " + e.Data);
        }
    }
}
