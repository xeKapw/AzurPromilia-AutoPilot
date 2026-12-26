using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace Apap.Windows;

// 官网云游戏的会话阶段。取值来自注入脚本 __apapCloudState，名字与 CloudState.js 一一对应。
public enum CloudPhase
{
    Unknown,
    Outside,
    Lobby,
    Resume,
    Start,
    Login,
    Queue,
    Error,
    Ended,
    Play,
}

// 专用 Edge 进程 + 页面 CDP 会话 + 两个注入脚本。
// 只负责「起浏览器、连页面、注入脚本、报当前阶段」，取帧与输入在 CloudDevice 里。
public sealed class CloudBrowser : IAsyncDisposable
{
    public const string LobbyUrl = "https://azurpromilia.manjuu.com/cloudgame";
    public const string PlayPath = "/cloudgame/play";
    public const string Origin = "https://azurpromilia.manjuu.com";
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(45);
    // 连接后等页面稳定到可判定阶段的上限：与端口/页面超时同量级，不另造第三套数字。
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private readonly Process _process;
    private readonly CloudCdp _page;
    private string? _scriptId;

    public int Port { get; }
    public string ExecutablePath { get; }
    public string ProfileDirectory { get; }
    public CloudCdp Page => _page;
    public bool IsOpen => _page.IsOpen;

    private CloudBrowser(Process process, CloudCdp page, int port, string executablePath, string profileDirectory)
    {
        _process = process;
        _page = page;
        Port = port;
        ExecutablePath = executablePath;
        ProfileDirectory = profileDirectory;
    }

    // 起一个用专用 profile 的浏览器并连到它的页面。profile 决定登录态，同一目录只能有一个进程在用。
    public static async Task<CloudBrowser> StartAsync(string profileDirectory, string? browserPath = null,
        string? initialUrl = null, CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory)) throw new ArgumentException("profileDirectory", nameof(profileDirectory));
        var exe = ResolveExecutable(browserPath);
        Directory.CreateDirectory(profileDirectory);
        // 上一次的端口记录会让本次连到已关闭的端口，先清掉。
        var portFile = Path.Combine(profileDirectory, "DevToolsActivePort");
        if (File.Exists(portFile)) File.Delete(portFile);

        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        foreach (var arg in StartArguments(profileDirectory, Path.GetFileName(exe))) info.ArgumentList.Add(arg);
        info.ArgumentList.Add(string.IsNullOrWhiteSpace(initialUrl) ? "about:blank" : initialUrl);

        var process = Process.Start(info) ?? throw new InvalidOperationException("cloud.browserStart");
        try
        {
            int port = await WaitForPortAsync(portFile, process, cancel).ConfigureAwait(false);
            var page = await ConnectPageAsync(port, cancel).ConfigureAwait(false);
            var browser = new CloudBrowser(process, page, port, exe, profileDirectory);
            await browser.PrepareAsync(cancel).ConfigureAwait(false);
            return browser;
        }
        catch
        {
            Kill(process);
            throw;
        }
    }

    // 命令行参数：顺序与取值来自 ok-ap 的 browser.py:208-240，去掉管道专用项（本次用 TCP 端口）。
    private static IEnumerable<string> StartArguments(string profileDirectory, string exeName)
    {
        yield return "--remote-debugging-port=0";
        yield return "--user-data-dir=" + profileDirectory;
        // 不再带 --disable-blink-features=AutomationControlled：它会让 Edge 在页面顶部挂一条黄色「不受支持的命令行标志」横幅，
        // 挤掉可视高度（实测 inner 1896×907），取窗口画面时也会被算进首帧。
        yield return "--no-first-run";
        yield return "--no-default-browser-check";
        yield return "--disable-sync";
        yield return "--disable-background-networking";
        // 后台/最小化时定时器与合成器不降频：页面采样、授权到期、指针移动都依赖它。
        yield return "--disable-background-timer-throttling";
        yield return "--disable-renderer-backgrounding";
        yield return "--disable-backgrounding-occluded-windows";
        yield return "--disable-features=CalculateNativeWinOcclusion";
        yield return "--force-device-scale-factor=1";
        yield return "--window-size=1920,1080";
        // 只有系统 Edge 会因为兼容层重启新进程，重启后端口和页面会话都会断。
        if (string.Equals(exeName, "msedge.exe", StringComparison.OrdinalIgnoreCase))
            yield return "--edge-skip-compat-layer-relaunch";
    }

    private static string ResolveExecutable(string? browserPath)
    {
        if (!string.IsNullOrWhiteSpace(browserPath))
        {
            if (!File.Exists(browserPath)) throw new FileNotFoundException("cloud.browserPathMissing", browserPath);
            return browserPath;
        }
        foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("ProgramFiles") })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var candidate = Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("cloud.browserMissing");
    }

    // DevToolsActivePort 第一行是端口，第二行是浏览器级 WebSocket 路径。
    private static async Task<int> WaitForPortAsync(string portFile, Process process, CancellationToken cancel)
    {
        var deadline = DateTime.UtcNow + StartTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancel.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                // 退出码 0 说明 Edge 把启动请求交给了已在用这个 profile 的实例：同一 profile 只能有一个浏览器进程。
                throw new InvalidOperationException(process.ExitCode == 0 ? "cloud.profileBusy" : $"cloud.browserExited:{process.ExitCode}");
            }
            if (File.Exists(portFile))
            {
                var lines = await ReadLinesAsync(portFile).ConfigureAwait(false);
                if (lines.Length > 0 && int.TryParse(lines[0], out int port) && port is > 0 and <= 65535) return port;
            }
            await Task.Delay(100, cancel).ConfigureAwait(false);
        }
        throw new TimeoutException("cloud.browserPortTimeout");
    }

    private static async Task<string[]> ReadLinesAsync(string path)
    {
        try
        {
            // 端口文件可能正被浏览器写入，读到空或半个数字时按未就绪处理。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return (await reader.ReadToEndAsync().ConfigureAwait(false))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (IOException) { return []; }
    }

    private static async Task<CloudCdp> ConnectPageAsync(int port, CancellationToken cancel)
    {
        var deadline = DateTime.UtcNow + StartTimeout;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var targets = await CloudCdp.ListTargetsAsync(port, 3000, cancel).ConfigureAwait(false);
                var page = targets.FirstOrDefault(t => t.Type == "page" && t.WebSocketUrl.Length > 0);
                if (page is not null) return await CloudCdp.ConnectAsync(page.WebSocketUrl, 5000, cancel).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException && !cancel.IsCancellationRequested)
            {
                // 调试端口还没开始监听：继续等到超时。
            }
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("cloud.pageTargetTimeout");
            await Task.Delay(200, cancel).ConfigureAwait(false);
        }
    }

    // 页面会话就绪：焦点仿真 + 注入两个脚本（对之后每次导航的 document-start 都生效）+ 停在官网大厅。
    private async Task PrepareAsync(CancellationToken cancel)
    {
        await _page.SendAsync("Page.enable", null, 5000, cancel).ConfigureAwait(false);
        await _page.SendAsync("Emulation.setFocusEmulationEnabled", new { enabled = true }, 5000, cancel).ConfigureAwait(false);
        // 视口强制 1920×1080（16:9）：云串流的画布分辨率跟着视口走，窗口内实际可视高度只有 907 时
        // 画布会变成 1896×906（约 2.09:1），云守卫按 16:9 判定就没有稳帧表面。这层按会话生效，断开即清。
        await _page.SendAsync("Emulation.setDeviceMetricsOverride",
            new Dictionary<string, object?>
            {
                ["width"] = 1920, ["height"] = 1080, ["deviceScaleFactor"] = 1, ["mobile"] = false,
            }, 5000, cancel).ConfigureAwait(false);
        var payload = GuardScript + "\n" + StateScript;
        var added = await _page.SendAsync("Page.addScriptToEvaluateOnNewDocument",
            new Dictionary<string, object?> { ["source"] = payload }, 5000, cancel).ConfigureAwait(false);
        if (added is { } id && id.TryGetProperty("identifier", out var value)) _scriptId = value.GetString();

        var current = await _page.EvaluateAsync("location.href", 4000, cancel).ConfigureAwait(false);
        var href = current is { ValueKind: JsonValueKind.String } hrefValue ? hrefValue.GetString() ?? "" : "";
        if (!href.StartsWith(Origin, StringComparison.OrdinalIgnoreCase))
            await _page.SendAsync("Page.navigate", new Dictionary<string, object?> { ["url"] = LobbyUrl }, 10000, cancel).ConfigureAwait(false);
        // 已有页面（刷新/复用）注入才生效；新导航由上面的 document-start 注入负责，这里不做无谓等待。
        if (href.StartsWith(Origin, StringComparison.OrdinalIgnoreCase))
            await _page.EvaluateAsync(payload, 4000, cancel).ConfigureAwait(false);
    }

    // 打开一个用户自己操作的登录窗口：同一个 profile、同一站点，登录态与程序连接时共享。
    // 不接管、不追踪这个进程，窗口由用户自己关；它开着时 ConnectAsync 会报 cloud.profileBusy。
    public static bool OpenLoginWindow(string profileDirectory, string? browserPath = null)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory)) throw new ArgumentException("profileDirectory", nameof(profileDirectory));
        var exe = ResolveExecutable(browserPath);
        Directory.CreateDirectory(profileDirectory);
        var info = new ProcessStartInfo(exe) { UseShellExecute = false };
        info.ArgumentList.Add("--user-data-dir=" + profileDirectory);
        info.ArgumentList.Add("--no-first-run");
        info.ArgumentList.Add("--no-default-browser-check");
        info.ArgumentList.Add("--window-size=1400,1000");
        info.ArgumentList.Add(LobbyUrl);
        return Process.Start(info) is not null;
    }

    // 读当前阶段。不在官网域名或不在大厅/串流路径时为 Outside。
    public async Task<CloudPhase> ProbeAsync(CancellationToken cancel = default)
    {
        var value = await _page.EvaluateAsync(
            "window.__apapCloudState ? window.__apapCloudState({ action: 'probe' }) : null", 4000, cancel).ConfigureAwait(false);
        return value is { ValueKind: JsonValueKind.String } phase ? Parse(phase.GetString()) : CloudPhase.Unknown;
    }

    // 稳帧表面是否就绪（注入脚本量出的 16:9 画面区域，代表可以取帧与输入）。
    public async Task<bool> HasSurfaceAsync(CancellationToken cancel = default)
    {
        var value = await _page.EvaluateAsync("!!(window.__apapCloud && window.__apapCloud.surface())", 4000, cancel).ConfigureAwait(false);
        return value is { ValueKind: JsonValueKind.True };
    }

    public static CloudPhase Parse(string? phase) => phase switch
    {
        "outside" => CloudPhase.Outside,
        "lobby" => CloudPhase.Lobby,
        "resume" => CloudPhase.Resume,
        "start" => CloudPhase.Start,
        "login" => CloudPhase.Login,
        "queue" => CloudPhase.Queue,
        "error" => CloudPhase.Error,
        "ended" => CloudPhase.Ended,
        "play" => CloudPhase.Play,
        _ => CloudPhase.Unknown,
    };

    // 阶段对应的文案键。中文只在 web/src/*zh*.json 里写，C# 侧只用键。
    public static string Key(CloudPhase phase) => phase switch
    {
        CloudPhase.Login => "cloud.phase.login",
        CloudPhase.Queue => "cloud.phase.queue",
        CloudPhase.Error => "cloud.phase.error",
        CloudPhase.Ended => "cloud.phase.ended",
        CloudPhase.Play => "cloud.phase.play",
        // 就绪与未就绪不能共用一个键：lobby 是「正在加载」，有开始/继续按钮的 resume/start 与串流中的 play 才算就绪。
        CloudPhase.Lobby => "cloud.phase.lobby",
        CloudPhase.Resume or CloudPhase.Start => "cloud.phase.play",
        CloudPhase.Outside => "cloud.phase.outside",
        _ => "cloud.phase.unknown",
    };

    private static string GuardScript => Load("CloudGuard.js");
    private static string StateScript => Load("CloudState.js");

    private static string Load(string name)
    {
        using var stream = typeof(CloudBrowser).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException("cloud.scriptMissing:" + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // 只关自己启动的那个进程。不同 profile 的 Edge 是独立进程，不会误杀用户自己的浏览器。
    public async ValueTask DisposeAsync()
    {
        if (_scriptId is { Length: > 0 } id && _page.IsOpen)
        {
            try { await _page.SendAsync("Page.removeScriptToEvaluateOnNewDocument", new Dictionary<string, object?> { ["identifier"] = id }, 1500).ConfigureAwait(false); }
            catch (Exception ex) when (ex is CloudCdpException or TimeoutException or WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        }
        try { await _page.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        // 先请浏览器自己退出（WM_CLOSE）：Chromium 只有在正常退出时才把会话 cookie 落盘，
        // 直接杀进程会让下一次启动掉回未登录。
        Close(_process);
        var portFile = Path.Combine(ProfileDirectory, "DevToolsActivePort");
        try { if (File.Exists(portFile)) File.Delete(portFile); } catch (IOException) { }
    }

    public static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private static void Close(Process process)
    {
        try
        {
            if (process.HasExited) return;
            if (process.CloseMainWindow() && process.WaitForExit((int)CloseTimeout.TotalMilliseconds)) return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        Kill(process);
    }

    private static void Kill(Process process)
    {
        try
        {
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
            process.WaitForExit((int)StopTimeout.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }
}
