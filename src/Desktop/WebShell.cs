using System.Windows;
using System.Windows.Threading;
using Apap.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;

namespace Apap.Desktop;

internal sealed partial class Shell
{
    private const string Host = "next.local";
    private const string Origin = "https://" + Host + "/";
    private WebView2? _web;
    private System.Windows.Controls.Canvas? _cloudLayer;
    private bool _ready;
    private bool _visible = true;
    private Task? _publisher;
    private bool _previewPage;
    private int _pageGeneration;
    private long _coverageAck;
    private int _pauseSequence;
    private int _scanStops, _farmStops, _communityStops;
    internal int PendingCommands { get; private set; }

    internal void InvalidatePendingControl()
    {
        if (_remote == null) return;
        Interlocked.Increment(ref _pauseSequence);
        _remote.PauseClientClose();
        EpochChanged();
    }

    // Sample on the dispatcher, never enqueue an older value from a stop thread.
    private void EpochChanged() => Dispatcher.InvokeAsync(SendEpoch);

    private void SendEpoch()
    {
        if (_closing.IsCancellationRequested) return;
        int epoch = _remote == null ? _workspace!.ControlEpoch : _remote.Epoch + Volatile.Read(ref _pauseSequence);
        try { _web?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { @event = "controlEpoch", epoch })); }
        catch (InvalidOperationException) { _ready = false; }
    }

    private static bool Trusted(string? uri) => uri is Origin or Origin + "index.html";

    private void StopWeb()
    {
        _ready = _previewPage = false;
        if (_publisher != null)
        {
            if (_remote != null) _remote.EpochChanged -= EpochChanged;
            else _workspace!.EpochChanged -= EpochChanged;
        }
        try
        {
            if (_web?.CoreWebView2 is not { } core) return;
            core.WebMessageReceived -= Receive;
            core.WebResourceRequested -= Serve;
            core.Stop();
        }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Stop browser: {0}", error); }
    }

    private void DisposeWeb()
    {
        CloseHub();
        var browser = _web;
        if (browser == null) return;
        _web = null;
        try { browser.Dispose(); }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Dispose browser: {0}", error); }
    }

    private async Task OpenWeb()
    {
        if (_closing.IsCancellationRequested) return;
        _ready = _previewPage = false;
        DisposeWeb();
        try
        {
            string root = Path.Combine(AppContext.BaseDirectory, "web");
            if (!File.Exists(Path.Combine(root, "index.html"))) throw new FileNotFoundException();
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(_controller.Root, "WebView2"),
                new CoreWebView2EnvironmentOptions("--disk-cache-size=67108864"));
            if (_closing.IsCancellationRequested) return;
            var browser = _web = new WebView2 { AllowExternalDrop = false };
            var layer = new System.Windows.Controls.Canvas
            {
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = true,
            };
            System.Windows.Controls.Panel.SetZIndex(browser, 0);
            System.Windows.Controls.Panel.SetZIndex(layer, 1);
            var grid = new System.Windows.Controls.Grid();
            grid.Children.Add(browser);
            grid.Children.Add(layer);
            _frame.Body.Content = grid;
            _cloudLayer = layer;
            _workspace?.AttachCloudLayer(_cloudLayer);
            await browser.EnsureCoreWebView2Async(environment);
            if (browser != _web || _closing.IsCancellationRequested) return;
            var core = browser.CoreWebView2;
            var settings = core.Settings;
            settings.AreHostObjectsAllowed = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsWebMessageEnabled = true;
            core.SetVirtualHostNameToFolderMapping(Host, root, CoreWebView2HostResourceAccessKind.Deny);
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += Serve;
            core.NavigationStarting += (_, e) =>
            {
                e.Cancel = _closing.IsCancellationRequested || !Trusted(e.Uri);
                if (!e.Cancel && _ready) { CloseHub(); ResetView(); }
            };
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.ProcessFailed += (_, e) =>
            {
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or
                    CoreWebView2ProcessFailedKind.RenderProcessExited) ShowProblem(T("app.webview"));
            };
            core.WebMessageReceived += Receive;
            core.NavigationCompleted += (_, e) =>
            {
                if (_closing.IsCancellationRequested || browser != _web) return;
                _ready = e.IsSuccess;
                _pageGeneration++;
                if (!_ready) ShowProblem(T("app.webview"));
                else
                {
                    SendEpoch();
                }
            };
            core.Navigate(Origin + "index.html");
            if (_publisher == null)
            {
                if (_remote != null) _remote.EpochChanged += EpochChanged;
                else _workspace!.EpochChanged += EpochChanged;
                StateChanged += (_, _) => _visible = WindowState != WindowState.Minimized && IsVisible;
                IsVisibleChanged += (_, _) => _visible = IsVisible && WindowState != WindowState.Minimized;
                _publisher = Publish();
            }
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowProblem(T("app.missingWebview"), missingWebView: true);
        }
        catch (Exception error)
        {
            ShowProblem(T("app.webview") + " · " + error.GetType().Name);
        }
    }

    private void Serve(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (_closing.IsCancellationRequested) return;
        var core = (CoreWebView2)sender!;
        var uri = new Uri(args.Request.Uri);
        if (uri.Scheme is "blob" or "data") return;
        if (uri.Scheme == "https" && uri.Host == Host && uri.IsDefaultPort && args.Request.Method == "GET") return;
        if (uri.Scheme == "https" && uri.Host == "atlas.next.invalid" && uri.IsDefaultPort &&
            uri.AbsolutePath == "/cloud.jpg" && args.Request.Method == "GET" && _remote == null)
        {
            const string headers = "Content-Type: image/jpeg\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff";
            if (_workspace is { MaskCloudPreview: true } workspace)
            {
                ServeGenerated(core, args, _ => headers, () => Task.FromResult(workspace.MaskedCloudPreview()));
                return;
            }
            var bytes = _workspace?.CloudPreview;
            args.Response = bytes == null
                ? core.Environment.CreateWebResourceResponse(null, 204, "No Content", headers)
                : core.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false), 200, "OK", headers);
            return;
        }
        // The static WebView folder mapping takes precedence over handlers. Keep private image data on its own origin.
        if (args.Request.Method != "GET" || SessionResource.Parse(uri) is not { } image)
        {
            args.Response = core.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
            return;
        }
        if (image.Kind == ResourceKind.InvalidTile)
        {
            args.Response = core.Environment.CreateWebResourceResponse(null, 400, "Bad Request", "");
            return;
        }
        if (_remote != null)
        {
            ServeGenerated(core, args, image.Headers, () => _remote.Image(uri));
            return;
        }
        if (_workspace == null) return;
        if (image.Generated)
        {
            var cancel = _closing.Token;
            ServeGenerated(core, args, image.Headers, () => image.Generate(_workspace, cancel));
            return;
        }
        string? path = image.FilePath(_workspace);
        if (path != null)
        {
            try
            {
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                args.Response = core.Environment.CreateWebResourceResponse(stream, 200, "OK", image.Headers());
                return;
            }
            catch (IOException) { }
        }
        args.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
    }

    private async void ServeGenerated(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args,
        Func<string, string> headers, Func<Task<(byte[] Bytes, string ContentType)?>> render)
    {
        var deferral = args.GetDeferral();
        _pending++;
        try
        {
            var result = await Task.Run(render, _closing.Token);
            if (_closing.IsCancellationRequested) return;
            args.Response = result == null
                ? core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "")
                : core.Environment.CreateWebResourceResponse(new MemoryStream(result.Value.Bytes, writable: false),
                    200, "OK", headers(result.Value.ContentType));
        }
        catch (Exception error)
        {
            if (!_closing.IsCancellationRequested)
            {
                _workspace?.NoteFault(error);
                try { args.Response = core.Environment.CreateWebResourceResponse(null, 500, "Error", ""); }
                catch (Exception) { }
            }
        }
        finally
        {
            try { deferral.Complete(); }
            catch (Exception) { }
            Finished();
        }
    }

    private async Task Publish()
    {
        var cancel = _closing.Token;
        string? prior = null;
        int generation = -1;
        Workbench.CoverageSnapshot? sentCoverage = null;
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                bool paint = _visible && _ready;
                bool preview = paint && _previewPage;
                if (generation != _pageGeneration)
                {
                    generation = _pageGeneration;
                    prior = null;
                    sentCoverage = null;
                }
                if (prior == null) _coverageAck = 0;
                Workbench.CoverageSnapshot? coverage = null;
                string? payload = _remote != null ? await _remote.Ask("tick", new { preview, paint, fullLogs = prior == null, coverageAck = _coverageAck }) : await Task.Run(() =>
                {
                    _workspace!.PreviewRequested = preview;
                    if (!paint) return null;
                    var snapshot = _workspace.Snapshot(true, sentCoverage, out coverage, prior == null);
                    return JsonSerializer.Serialize(new { @event = "tick", data = snapshot }, JsonFile.Options);
                }, cancel);
                _specialAlert.Observe(_remote?.SpecialAlertAt ?? _workspace!.SpecialAlertAt);
                if (!string.IsNullOrEmpty(payload) && payload != prior && !cancel.IsCancellationRequested &&
                    _ready && generation == _pageGeneration && _web?.CoreWebView2 is { } core)
                {
                    core.PostWebMessageAsJson(payload);
                    prior = payload;
                    sentCoverage = coverage;
                }
                await Task.Delay(paint ? 170 : 900, cancel);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (!cancel.IsCancellationRequested)
                {
                    prior = null;
                    sentCoverage = null;
                    _workspace?.NoteFault(error);
                    try { await Task.Delay(850, cancel); }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
                }
            }
        }
    }

    private static string ReadFileName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string((name ?? "").Where(c => !invalid.Contains(c)).Take(80).ToArray());
    }

    private string? Dialog(string command, JsonElement body)
    {
        if (command == "start" && body.TryGetProperty("workflow", out var flow) &&
            flow.TryGetProperty("shutdown", out var seconds) && seconds.GetInt32() > 0)
            return WorkbenchDialog.Confirm(this, "task.shutdown", T("wf.powerPrompt"), "dialog.proceed") ? "confirmed" : null;
        if (command == "importPack" && body.GetProperty("folder").GetBoolean())
        {
            var picker = new OpenFolderDialog { Title = T("dialog.folder"), Multiselect = false };
            return picker.ShowDialog(this) == true ? picker.FolderName : null;
        }
        FileDialog? dialog = command switch
        {
            "chooseMap" => new OpenFileDialog { Title = T("dialog.map"), Filter = T("filter.image") },
            "chooseExe" => new OpenFileDialog { Title = T("dialog.client"), Filter = T("filter.exe") },
            "chooseAlertSound" => new OpenFileDialog { Title = T("alert.choose"), Filter = T("alert.filter") },
            "chooseLauncher" => new OpenFileDialog { Title = T("dialog.launcher"), Filter = T("filter.exe") },
            "exportWorkflow" => new SaveFileDialog
            {
                Title = T("wf.export"), Filter = T("wf.filter"), DefaultExt = ".json",
                FileName = "APAP-" + ReadFileName(body.GetProperty("plan").GetProperty("name").GetString()) + ".workflow.json"
            },
            "importRoute" => new OpenFileDialog { Title = T("dialog.route"), Filter = T("filter.json") },
            "importPack" or "importCommunity" => new OpenFileDialog { Title = T("dialog.pack"), Filter = T("filter.zip") },
            "exportPack" or "exportRoute" or "exportPlaylist" => new SaveFileDialog
            {
                Title = T("dialog.export"), Filter = T("filter.zip"), FileName = "APAP-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
            },
            "exportStorage" => new SaveFileDialog
            {
                Title = T("dialog.exportStorage"), Filter = T("dialog.zip"), DefaultExt = ".zip",
                AddExtension = true, OverwritePrompt = true, FileName = $"APAP-NEXT-Data-{DateTime.Now:yyyyMMdd-HHmmss}.zip"
            },
            "diagnostics" => new SaveFileDialog
            {
                Title = T("dialog.diagnostics"), Filter = T("dialog.zip"), FileName = "APAP-NEXT-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
            },
            _ => null
        };
        return dialog?.ShowDialog(this) == true ? dialog.FileName : null;
    }

    // A targeted stop can arrive while the dispatcher awaits the child view.
    private int TargetedStops(string command) => command switch
    {
        "codexScanStart" => _scanStops,
        "codexFarmStart" => _farmStops,
        "communityRun" => _communityStops,
        _ => 0
    };

    private async Task<string> InvokeRemote(string id, string command, JsonElement body, string? file, int? epoch, CancellationToken cancel)
    {
        string root = _controller.Root;
        string? folder = command switch
        {
            "openScreenshots" => Workbench.ScreenshotsAt(root),
            "openExports" => Workbench.ExportsAt(root),
            "openData" => root,
            _ => null
        };
        string? shot = null;
        if (folder == null)
        {
            if (command == "codexScanStop") _scanStops++;
            if (command == "codexFarmStop") _farmStops++;
            if (command == "communityCancel") _communityStops++;
            if (command is "start" or "explore" or "codexScanStart" or "codexFarmStart" or "communityRun" or "resume")
            {
                int pause = Volatile.Read(ref _pauseSequence);
                int stops = TargetedStops(command);
                await _controller.WaitForView(cancel);
                if (stops != TargetedStops(command) || pause != Volatile.Read(ref _pauseSequence) || epoch != _remote!.Epoch)
                    throw new DataError("error.cancelled");
                if (command is "start" or "resume" or "communityRun") _remote.AllowClientClose();
            }
            int seconds = command is "start" or "explore" or "codexScanStart" or "codexFarmStart" ? 660 : 600;
            string reply = await _remote!.Ask("invoke", new { id, command, body, file }, seconds, epoch);
            if (command != "copyScreenshot") return reply;
            using var doc = JsonDocument.Parse(reply);
            if (!doc.RootElement.GetProperty("ok").GetBoolean()) return reply;
            shot = doc.RootElement.GetProperty("data").GetString();
            if (shot == null || shot != ReadFileName(shot) || !shot.StartsWith("APAP_", StringComparison.Ordinal) ||
                !shot.EndsWith(".png", StringComparison.Ordinal)) throw new DataError("shot.gone");
        }
        try
        {
            if (folder != null)
                await Task.Run(() => GameDevice.OpenDirectory(Directory.CreateDirectory(folder).FullName), cancel);
            else
                await Task.Run(() => Workbench.CopyScreenshot(root, shot!, cancel), cancel);
        }
        catch (UnauthorizedAccessException) { throw new DataError("storage.access"); }
        catch (IOException) { throw new DataError("storage.io"); }
        return JsonSerializer.Serialize(new { id, ok = true, data = true });
    }

    private async void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_closing.IsCancellationRequested || _sessionBlocked || !IsEnabled || !Trusted(args.Source) || sender != _web?.CoreWebView2) return;
        string? id = null;
        string command = "";
        string json = args.WebMessageAsJson;
        string reply;
        PendingCommands++;
        _pending++;
        try
        {
            using var doc = JsonDocument.Parse(json, new() { MaxDepth = 48 });
            var message = doc.RootElement;
            if (message.TryGetProperty("coverageAck", out var ack))
            {
                _coverageAck = ack.GetInt64();
                return;
            }
            if (ReceiveExternal(message)) return;
            if (message.TryGetProperty("controlReady", out _))
            {
                SendEpoch();
                return;
            }
            if (message.TryGetProperty("dialogTheme", out var theme))
            {
                _frame.ApplyTheme(theme);
                if (message.TryGetProperty("appIcon", out var icon) && icon.ValueKind == JsonValueKind.String)
                    ApplyBranding(icon.GetString());
                return;
            }
            id = message.GetProperty("id").GetString();
            if (!Guid.TryParse(id, out _)) return;
            command = message.GetProperty("command").GetString() ?? "";
            if (_repairing && command is not ("stop" or "feedbackMark" or "pause" or "ping" or "readiness"))
                throw new DataError("session.guard.busy");
            if (_remote != null && command is "stop" or "feedbackMark")
            {
                if (command == "feedbackMark") await _remote.FeedbackButton();
                else _remote.StopButton();
            }
            var body = message.GetProperty("body");
            if (command == "watchPreview") _previewPage = body.GetProperty("visible").GetBoolean();
            int? epoch = message.TryGetProperty("epoch", out var stamp) && stamp.ValueKind == JsonValueKind.Number &&
                stamp.TryGetInt32(out int value) ? value : null;
            if (_remote != null && command == "pause") InvalidatePendingControl();
            if (_remote != null && command is "start" or "explore" or "codexScanStart" or "codexFarmStart" or "communityRun" or "resume" or "sessionLaunch")
            {
                // The renderer counts pauses too; only emergency edges advance the worker pipe.
                epoch -= Volatile.Read(ref _pauseSequence);
                if (epoch != _remote.Epoch) throw new DataError("error.cancelled");
            }
            int intent = _workspace?.ReceiveControl(command, epoch) ?? 0;
            if (_remote != null && command == "start" && body.TryGetProperty("workflow", out var workflow) &&
                workflow.TryGetProperty("shutdown", out var power) && power.GetInt32() > 0)
                throw new DataError("session.power");
            // A native file dialog must run after the WebView callback has returned.
            bool session = command.StartsWith("session", StringComparison.Ordinal);
            string? file = session || _remote != null && command is "start" or "explore" or "codexScanStart" or "codexFarmStart"
                or "codexScanStop" or "codexFarmStop" or "communityRun" or "communityCancel" or "pause" or "stop" or "resume" or "feedbackMark"
                ? null : await Dispatcher.InvokeAsync(() => _closing.IsCancellationRequested ? null : Dialog(command, body), DispatcherPriority.Normal);
            var cancel = _closing.Token;
            cancel.ThrowIfCancellationRequested();
            if (command == "community") body = await CommunityResponse(body, cancel);
            if (command == "hubView")
            {
                await HubView(body);
                reply = JsonSerializer.Serialize(new { id, ok = true, data = true });
            }
            else if (command == "cloudView")
            {
                bool preview = body.TryGetProperty("preview", out var mirror) && mirror.GetBoolean();
                bool muted = body.TryGetProperty("muted", out var mute) && mute.GetBoolean();
                int x = body.GetProperty("x").GetInt32(), y = body.GetProperty("y").GetInt32();
                int width = body.GetProperty("width").GetInt32(), height = body.GetProperty("height").GetInt32();
                bool interactive = body.GetProperty("interactive").GetBoolean();
                if (width <= 0 || height <= 0)
                {
                    x = 0;
                    y = 0;
                    width = 0;
                    height = 0;
                }
                if (_workspace is { } workspace)
                {
                    if (Dispatcher.CheckAccess()) await workspace.CloudViewAsync(x, y, width, height, interactive, muted, preview);
                    else await await Dispatcher.InvokeAsync(() => workspace.CloudViewAsync(x, y, width, height, interactive, muted, preview),
                        DispatcherPriority.Normal);
                }
                reply = JsonSerializer.Serialize(new { id, ok = true, data = true }, JsonFile.Options);
            }
            else if (command is "alertSound" or "chooseAlertSound" or "setAlertSound" or "previewAlertSound" or "stopAlertSound")
            {
                var data = await _specialAlert.CommandAsync(command, body, file, cancel);
                reply = JsonSerializer.Serialize(new { id, ok = true, data }, JsonFile.Options);
            }
            else if (command == "desktopShortcut")
            {
                await UpdateShortcutAsync(create: true);
                reply = JsonSerializer.Serialize(new { id, ok = true, data = true }, JsonFile.Options);
            }
            else if (session)
            {
                object? data = await SessionCommand(command, body, epoch);
                reply = JsonSerializer.Serialize(new { id, ok = true, data }, JsonFile.Options);
            }
            // Return a snapshot without replaying the urgent edge after a later start.
            else if (_remote != null && command == "feedbackMark")
                reply = JsonSerializer.Serialize(new { id, ok = true, data = true }, JsonFile.Options);
            else reply = _remote != null ? await InvokeRemote(id, command == "stop" ? "ping" : command,
                body, file, epoch, cancel) : await Task.Run(async () =>
            {
                object? data = await _workspace!.InvokeAsync(command, body, file, intent, cancel);
                return JsonSerializer.Serialize(new { id, ok = true, data }, JsonFile.Options);
            }, cancel);
            // The file dialog and Explorer belong to the visible desktop, even when a child worker wrote the ZIP.
            if (command == "exportStorage" && file != null && !cancel.IsCancellationRequested &&
                System.Text.Json.Nodes.JsonNode.Parse(reply)?["data"] is System.Text.Json.Nodes.JsonObject exported &&
                exported["path"]?.GetValue<string>() == file)
            {
                try { await Task.Run(() => GameDevice.OpenDirectory(Path.GetDirectoryName(file)!), cancel); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                    System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
                {
                    exported["openFailed"] = true;
                    reply = exported.Root.ToJsonString(JsonFile.Options);
                }
            }
            if (!_closing.IsCancellationRequested && _remote == null && command == "applyUpdate") { Close(); return; }
        }
        catch (Exception error)
        {
            if (_closing.IsCancellationRequested) return;
            string key = _workspace?.NoteFault(error, command) ?? (error is DataError problem ? problem.Key :
                error.Message.StartsWith("session.", StringComparison.Ordinal) ? error.Message : "session.failed");
            reply = JsonSerializer.Serialize(new { id, ok = false, error = key });
        }
        finally { PendingCommands--; Finished(); }
        if (_closing.IsCancellationRequested || !ReferenceEquals(sender, _web?.CoreWebView2)) return;
        try { _web?.CoreWebView2?.PostWebMessageAsJson(reply); }
        catch (InvalidOperationException) { _ready = false; }
    }
}
