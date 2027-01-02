using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace WbMcBridge
{
    internal static class ServerInstaller
    {
        static string Root => Path.Combine(Main.ModFolder, "Server");
        static string Eula => Path.Combine(Root, "run", "eula.txt");
        internal static volatile bool Busy, Failed;
        internal static volatile int Stage;
        internal static readonly string[] Steps = { "检测安装环境", "准备 Java 21", "准备 Python", "下载并校验依赖", "生成 NeoForge 服务端", "编译并自检", "安装完成" };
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
            new Thread(() => {
                try {
                    if (!BridgeSettings.Prepared) {
                        var info = new ProcessStartInfo("powershell.exe",
                            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File .\\setup.ps1" + (mirror ? " -Mirror" : "")) {
                            WorkingDirectory = Root, CreateNoWindow = true, UseShellExecute = false,
                            RedirectStandardOutput = true, RedirectStandardError = true
                        };
                        string marker = Path.Combine(Root, "runtime.pending");
                        File.WriteAllText(marker, "Installing");
                        using (var p = new Process { StartInfo = info }) {
                            p.OutputDataReceived += Output;
                            p.ErrorDataReceived += Output;
                            p.Start();
                            p.BeginOutputReadLine();
                            p.BeginErrorReadLine();
                            p.WaitForExit();
                            if (p.ExitCode != 0 || Stage != 6) throw new IOException("setup exit " + p.ExitCode);
                        }
                        File.Delete(marker);
                    }
                    if (!BridgeSettings.Prepared) throw new IOException("Missing runtime files");
                    if (accept && !Accepted) File.WriteAllText(Eula, "eula=true\r\n");
                    Stage = 6;
                } catch (Exception e) { Failed = true; Main.Log("[install] " + e); }
                finally { Busy = false; }
            }) { IsBackground = true, Name = "WBMC install" }.Start();
        }
        static void Output(object sender, DataReceivedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            if (e.Data.StartsWith("WBMC:") && int.TryParse(e.Data.Substring(5), out int step) && step >= 1 && step <= 6)
                Stage = step;
            else Main.Log("[install] " + e.Data);
        }
    }
}
