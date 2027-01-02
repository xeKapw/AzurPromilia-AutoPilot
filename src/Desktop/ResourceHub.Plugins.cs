using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Apap.Desktop;

internal sealed partial class Shell
{
    private bool _choosingPlugin;

    // The online page may ask for a picker, never supply a path or receive one.
    private async Task ChoosePluginAsync(CoreWebView2 core, Guid id, int navigation)
    {
        bool Current() => !_closing.IsCancellationRequested && !_sessionBlocked && _hubReady &&
            _hubNavigation == navigation && _hub?.CoreWebView2 == core && core.Source == HubAddress;
        void Reply(string? name, byte[]? data, string? error)
        {
            try
            {
                if (Current())
                    core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "pluginPicked", id, name, data, error }));
            }
            catch (InvalidOperationException) { HubEvent(new { type = "error" }); }
        }
        if (_choosingPlugin || _repairing)
        {
            Reply(null, null, "hub.pluginReadError");
            return;
        }
        _choosingPlugin = true;
        PendingCommands++;
        _pending++;
        string? name = null, error = null;
        byte[]? data = null;
        try
        {
            // Return from WebMessageReceived before starting a modal Windows message loop.
            var file = await Dispatcher.InvokeAsync(() =>
            {
                if (!Current() || _hub?.IsVisible != true || !IsEnabled) return null;
                var picker = new OpenFileDialog
                {
                    Title = T("hub.pluginPickerTitle"), Filter = T("filter.zip"), AddToRecent = false
                };
                return picker.ShowDialog(this) == true ? picker.FileName : null;
            });
            if (file != null && Current())
            {
                data = await Task.Run(() =>
                {
                    if (!string.Equals(Path.GetExtension(file), ".zip", StringComparison.OrdinalIgnoreCase))
                        throw new DataError("community.archive");
                    var bytes = CommunityArchive.Read(file);
                    CommunityArchive.ParseSubmission(bytes);
                    return bytes;
                }, _closing.Token);
                name = Path.GetFileName(file);
            }
        }
        catch (DataError e) { error = e.Key; }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { return; }
        catch (Exception) { error = "hub.pluginReadError"; }
        finally { _choosingPlugin = false; PendingCommands--; Finished(); }
        if (_hub?.IsVisible == true && error == null) Reply(name, data, null);
        else Reply(null, null, error);
    }

    // Only the local UI can request an install. Read the HTTPS response, never a ZIP sent by page JS.
    private async Task<JsonElement> CommunityResponse(JsonElement body, CancellationToken cancel)
    {
        if (body.TryGetProperty("hubResponse", out _)) throw new DataError("error.command");
        string? action = body.GetProperty("action").GetString();
        if (action is not ("refresh" or "download") || !_hubReady ||
            _hub?.CoreWebView2 is not { Source: HubAddress } core) return body;
        string? digest = action == "download" ? body.GetProperty("digest").GetString() : null;
        if (action == "download" && !PackFiles.IsHash(digest)) throw new DataError("community.digest");
        string path = action == "refresh" ? Workbench.CommunityCatalogPath : "download/" + digest;
        string url = Workbench.CommunityAddress + path;
        int limit = action == "refresh" ? 4 * 1024 * 1024 : CommunityArchive.Limit;
        var receive = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        async void Response(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
        {
            try
            {
                if (args.Request.Uri != url || args.Request.Method != "GET") return;
                if (args.Response.StatusCode != 200) throw new DataError("community.offline");
                using var input = await args.Response.GetContentAsync() ?? throw new DataError("community.offline");
                using var output = new MemoryStream();
                byte[] buffer = new byte[16384];
                int n;
                while ((n = await input.ReadAsync(buffer, token)) > 0)
                {
                    if (output.Length + n > limit) throw new DataError("community.schema");
                    output.Write(buffer, 0, n);
                }
                receive.TrySetResult(output.ToArray());
            }
            catch (Exception e) { receive.TrySetException(e); }
        }
        core.WebResourceResponseReceived += Response;
        try
        {
            // Same-origin public GET on the user's open workshop, with normal browser verification.
            string request = "void fetch(" + JsonSerializer.Serialize(url) +
                ", {cache:'no-store',redirect:'error'}).then(r=>r.arrayBuffer()).catch(()=>{})";
            await core.ExecuteScriptAsync(request).WaitAsync(token);
            var bytes = await receive.Task.WaitAsync(token);
            if (!_hubReady || _hub?.CoreWebView2 != core || core.Source != HubAddress)
                throw new DataError("community.offline");
            return JsonSerializer.SerializeToElement(new { action, digest, hubResponse = bytes });
        }
        catch (Exception error) when (!cancel.IsCancellationRequested && error is not DataError)
        { throw new DataError("community.offline", error); }
        finally
        {
            if (_hub?.CoreWebView2 == core) core.WebResourceResponseReceived -= Response;
        }
    }
}
