using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace Apap.Launcher;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--check")
            return LauncherEnvironment.Detect().CanStart ? 0 : 1;

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            var root = AppDomain.CurrentDomain.BaseDirectory;
            var desktop = Path.Combine(root, "Apap.Desktop.exe");
            if (!File.Exists(desktop) || !File.Exists(Path.Combine(root, "frontend", "dist", "index.html"))
                || !File.Exists(Path.Combine(root, "WebView2Loader.dll")))
                throw new FileNotFoundException("精简包文件不完整。请将整个压缩包解压到同一个目录后再打开启动器。");
            var status = LauncherEnvironment.Detect();

            void StartDesktop(LauncherEnvironment environment)
            {
                var info = new ProcessStartInfo(desktop) { WorkingDirectory = root, UseShellExecute = false };
                // Point the apphost to the same x64 installation checked by the launcher.
                info.EnvironmentVariables["DOTNET_ROOT_X64"] = environment.DotNetRoot!;
                info.EnvironmentVariables["DOTNET_ROLL_FORWARD"] = "LatestPatch";
                using var process = Process.Start(info) ?? throw new InvalidOperationException("APAP 桌面进程未启动。");
            }

            if (status.CanStart)
            {
                StartDesktop(status);
                return 0;
            }

            using var form = new RuntimePrompt(status, StartDesktop);
            Application.Run(form);
            return form.Started ? 0 : 1;
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "APAP 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
