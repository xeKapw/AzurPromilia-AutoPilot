using System.Security.Cryptography;
using Apap.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

namespace ApapNativeDesktop;

internal static class DesktopProgram
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            if (args.Length > 2)
                throw new ArgumentException("用法：Apap.Desktop [React 构建目录] [C# 航线目录]");

            var bundled = Path.Combine(AppContext.BaseDirectory, "frontend", "dist");
            var frontend = Directory.Exists(bundled) ? bundled : "frontend/dist";
            if (args.Length > 0)
                frontend = args[0];
            var routes = Path.Combine(AppContext.BaseDirectory, "routes");
            var catalog = args.Length == 2 ? RouteCatalog.Load(args[1]) : LoadBundledRoutes(routes);
            return RunWorkbench(frontend, catalog);
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "APAP C# 桌面预览启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static RouteCatalog LoadBundledRoutes(string directory) =>
        Directory.Exists(directory) ? RouteCatalog.Load(directory) : new RouteCatalog([]);

    private static int RunWorkbench(string frontend, RouteCatalog catalog)
    {
        const string title = "AzurPromilia-AutoPilot · C# 桌面预览";
        var storage = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "APAP", "csharp-preview", "webview2");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        var host = PatrolHost.Build(builder, catalog, token, port: 0, frontendDirectory: frontend);
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            host.StartAsync(startup.Token).GetAwaiter().GetResult();
            var url = new UriBuilder(host.Urls.Single()) { Query = $"t={token}" };
            return Program.RunWindow(url.Uri.AbsoluteUri, storage, title, systemFrame: true);
        }
        finally
        {
            try
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                host.StopAsync(shutdown.Token).GetAwaiter().GetResult();
            }
            finally
            {
                host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
    }
}
