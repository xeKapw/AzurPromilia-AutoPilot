using Apap.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Windows;
using System.Windows.Controls;

namespace Apap.Desktop;

internal sealed partial class Shell
{
    private const string HubAddress = "https://ap.88480721.xyz/next/";
    private static readonly string[] HubTabs = ["routes", "plugins", "favorites", "published"];
    private WebView2? _hub;
    private bool _hubReady;
    private int _hubNavigation;
    private string? _hubTheme;
    private int _hubRadiusPx;
    private (int Width, int Height, int Radius) _hubClip;

    private void ClipHub(WebView2 view)
    {
        if (_hub != view || !view.IsVisible || view.Handle == 0) return;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(view);
        int width = (int)Math.Round(view.ActualWidth * dpi.DpiScaleX);
        int height = (int)Math.Round(view.ActualHeight * dpi.DpiScaleY);
        var clip = (width, height, _hubRadiusPx);
        if (clip != _hubClip && width > 0 && height > 0 &&
            WindowAppearance.RoundChildBottom(view.Handle, width, height, _hubRadiusPx))
            _hubClip = clip;
    }

    // WebView2 hosts sibling HWNDs. WPF Grid child order alone cannot place one over the other.
    private void ShowHubLayer(WebView2 view)
    {
        ClipHub(view);
        if (_hub == view && view.IsVisible && view.CoreWebView2 != null &&
            !WindowAppearance.RaiseChild(view.Handle))
            HubEvent(new { type = "error" });
    }

    private void CloseHub()
    {
        var view = _hub;
        _hub = null;
        _hubClip = default;
        _hubReady = false;
        if (view == null) return;
        if (view.Parent is Grid grid) grid.Children.Remove(view);
        view.Dispose();
    }

    private void HubEvent(object value)
    {
        if (!_closing.IsCancellationRequested && _ready)
            _web?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { @event = "hub", value }));
    }

    // The community WebView only sends the request to open the local route page.
    private static string SusuHubTab() => $$"""
        (() => {
            if (location.href !== {{JsonSerializer.Serialize(HubAddress)}}) return;
            const host = window.chrome.webview;
            const labels = {{JsonSerializer.Serialize(HubTabs.ToDictionary(tab => tab, tab => Program.Text("hub." + tab)))}};
            const button = document.createElement('button');
            button.type = 'button';
            button.textContent = {{JsonSerializer.Serialize(Program.Text("susu.tab"))}};
            button.addEventListener('click', () => host.postMessage({ type: 'susu' }));
            function find(tab) {
                return Array.from(document.querySelectorAll('header.topbar .tabs > button'))
                    .find(item => item !== button && item.textContent.trim() === labels[tab]);
            }
            let attached = false;
            function place() {
                const routes = find('routes');
                if (routes && routes.nextElementSibling !== button) routes.after(button);
                if (!routes) button.remove();
                const present = button.isConnected;
                if (attached !== present) {
                    attached = present;
                    host.postMessage({ type: 'susuTab', attached });
                }
            }
            host.addEventListener('message', ({ data }) => {
                if (data.type === 'tab') find(data.tab)?.click();
            });
            new MutationObserver(place).observe(document, { childList: true, subtree: true, characterData: true });
            place();
        })();
        """;

    // No desktop command dispatcher or host objects on the network WebView.
    private async Task HubView(JsonElement body)
    {
        string? action = body.GetProperty("action").GetString();
        if (action == "close") { CloseHub(); return; }
        if (action == "tab")
        {
            string? tab = body.GetProperty("tab").GetString();
            if (HubTabs.Contains(tab) && _hubReady && _hub?.CoreWebView2 is { Source: HubAddress } community)
                community.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "tab", tab }));
            return;
        }
        if (action == "send")
        {
            if (!_hubReady || _hub?.CoreWebView2 is not { Source: HubAddress } target)
                throw new DataError("hub.unavailable");
            target.PostWebMessageAsJson(body.GetProperty("message").GetRawText());
            return;
        }
        if (action == "hide")
        {
            if (_hub != null) _hub.Visibility = Visibility.Hidden;
            return;
        }
        if (action != "show" || _web?.Parent is not Grid grid) return;
        var view = _hub;
        bool first = view == null;
        if (view == null)
        {
            view = _hub = new WebView2 { AllowExternalDrop = false };
            view.SizeChanged += (_, _) => ClipHub(view);
            view.IsVisibleChanged += (_, e) =>
            {
                if (e.NewValue is true) ShowHubLayer(view);
            };
            grid.Children.Add(view);
        }
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(grid);
        int Pixels(string key) => Math.Max(0, body.GetProperty(key).GetInt32());
        _hubRadiusPx = Pixels("radiusPx");
        view.Margin = new Thickness(Pixels("leftPx") / dpi.DpiScaleX, Pixels("topPx") / dpi.DpiScaleY,
            Pixels("rightPx") / dpi.DpiScaleX, Pixels("bottomPx") / dpi.DpiScaleY);
        view.Visibility = Visibility.Visible;
        ClipHub(view);
        var settings = System.Text.Json.Nodes.JsonObject.Create(body.GetProperty("theme"))!;
        settings["pluginHost"] = Workbench.CommunityHost.ToString(3);
        var theme = settings.ToJsonString();
        if (!first && theme == _hubTheme) return;
        _hubTheme = theme;
        if (!first)
        {
            if (_hubReady && view.CoreWebView2 is { Source: HubAddress } current)
                current.PostWebMessageAsJson(_hubTheme);
            return;
        }
        try
        {
            await view.EnsureCoreWebView2Async(_web.CoreWebView2.Environment);
            if (_hub != view) return;
            ShowHubLayer(view);
            var core = view.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.NavigationStarting += (_, e) =>
            {
                e.Cancel = _hub != view || !Uri.TryCreate(e.Uri,UriKind.Absolute,out var uri) ||
                    uri.GetLeftPart(UriPartial.Path) != HubAddress;
                if (!e.Cancel)
                {
                    _hubReady = false;
                    _hubNavigation++;
                    HubEvent(new { type = "loading" });
                }
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (_hub == view && !e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    HubEvent(new { type = "error" });
            };
            core.DownloadStarting += (_, e) =>
            {
                var url = e.DownloadOperation.Uri;
                if (!System.Text.RegularExpressions.Regex.IsMatch(url,
                    @"^https://ap\.88480721\.xyz/api/(next/resources/[a-f0-9]{32}|admin/diagnostics/[\w-]+)/download$"))
                    e.Cancel = true;
                else e.ResultFilePath = Path.Combine(Path.GetDirectoryName(e.ResultFilePath)!,
                    "APAP-" + Guid.NewGuid().ToString("N") + ".zip");
            };
            core.WebMessageReceived += (_, e) =>
            {
                if (_hub != view || _sessionBlocked || _closing.IsCancellationRequested ||
                    e.Source != HubAddress || core.Source != HubAddress) return;
                try
                {
                    string raw = e.WebMessageAsJson;
                    if (raw.Length > 10*1024*1024) return;
                    using var doc = JsonDocument.Parse(raw,new() { MaxDepth = 48 });
                    var msg = doc.RootElement;
                    if (msg.ValueKind != JsonValueKind.Object || !msg.TryGetProperty("type", out var type) ||
                        type.ValueKind != JsonValueKind.String) return;
                    var kind = type.GetString();
                    // The tab can attach before the community page signals readiness.
                    if (kind == "susuTab") { HubEvent(msg); return; }
                    if (kind == "ready")
                    {
                        _hubReady = true;
                        core.PostWebMessageAsJson(_hubTheme!);
                    }
                    else if (!_hubReady || !view.IsVisible) return;
                    else if (kind == "choosePlugin")
                    {
                        if (msg.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                            id.TryGetGuid(out var request)) _ = ChoosePluginAsync(core, request, _hubNavigation);
                        return;
                    }
                    else if (kind == "plugins")
                    {
                        // A remote card can focus a catalog entry, never start a download or approve it.
                        var digest = msg.TryGetProperty("digest", out var value) && value.ValueKind == JsonValueKind.String
                            ? value.GetString() : null;
                        HubEvent(new { type = "plugins", focus = PackFiles.IsHash(digest) ? digest : null });
                        return;
                    }
                    else if (kind is not ("choose" or "import" or "susu")) return;
                    HubEvent(msg);
                }
                catch (JsonException) { }
            };
            try { await core.AddScriptToExecuteOnDocumentCreatedAsync(SusuHubTab()); }
            catch (System.Runtime.InteropServices.COMException) { /* Keep the local workshop tab available. */ }
            if (_hub == view) core.Navigate(HubAddress);
        }
        catch when (_hub != view) { }
        catch { CloseHub(); throw new DataError("hub.unavailable"); }
    }
}
