using System.Net;
using System.Text.Json;

namespace Apap.Core;

public sealed partial class AppUpdate
{
    private static async Task<AppRelease?> FindReleaseAsync(HttpClient client, Version current, bool preview, CancellationToken token)
    {
        const string api = "https://api.github.com/repos/" + RepositoryPath + "/releases";
        using var primary = CancellationTokenSource.CreateLinkedTokenSource(token);
        primary.CancelAfter(TimeSpan.FromSeconds(9));
        AppRelease? best = null;
        try
        {
            using var page = JsonDocument.Parse(await client.GetByteArrayAsync(api + "?per_page=30", primary.Token));
            best = SelectRelease(page.RootElement, current, preview, BuildStage);
            if (page.RootElement.GetArrayLength() < 30 || best is { Preview: false }) return best;

            // Many consecutive preview releases can push the stable build off the first page.
            using var response = await client.GetAsync(api + "/latest", primary.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return best;
            response.EnsureSuccessStatusCode();
            using var stable = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(primary.Token));
            var other = SelectRelease(stable.RootElement, current, false, BuildStage);
            return other != null && (best == null || Version.Parse(other.Version) >= Version.Parse(best.Version)) ? other : best;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            // The public stable redirect is independent of the REST quota. Never infer
            // a preview from HTML, or report "current" when the preview check failed.
            return best ?? await StableRedirectAsync(client, current, token);
        }
    }

    private static async Task<AppRelease> StableRedirectAsync(HttpClient client, Version current, CancellationToken token)
    {
        using var page = await client.GetAsync(Repository + "/releases/latest", HttpCompletionOption.ResponseHeadersRead, token);
        page.EnsureSuccessStatusCode();
        var url = page.RequestMessage?.RequestUri?.AbsoluteUri;
        const string prefix = Repository + "/releases/tag/";
        if (url == null || !url.StartsWith(prefix, StringComparison.Ordinal)) throw new DataError("update.checkFailed");
        var tag = url[prefix.Length..];
        var text = tag.StartsWith('v') ? tag[1..] : tag;
        if (!Version.TryParse(text, out var version) || version.Build < 0 || version.ToString(3) != text ||
            version < new Version(current.ToString(3)) || (text == current.ToString(3) && BuildStage == "stable"))
            throw new DataError("update.checkFailed");
        var release = new AppRelease(text, "", "", 0, "", tag);
        var digest = await ReadDigestAsync(client, release, token);
        using var request = new HttpRequestMessage(HttpMethod.Get, release.Url);
        request.Headers.Range = new(0, 0);
        using var zip = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (zip.StatusCode != HttpStatusCode.PartialContent || zip.Content.Headers.ContentRange?.Length is not long size ||
            size <= 0 || !ValidRange(zip.Content.Headers.ContentRange, 0, 0, size)) throw new DataError("update.checkFailed");
        return release with { Size = size, Digest = digest };
    }

    private static async Task<string> ReadDigestAsync(HttpClient client, AppRelease release, CancellationToken token)
    {
        var digest = release.Digest;
        if (digest == "")
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var sidecar = await client.GetStringAsync(release.Url + ".sha256", timeout.Token);
            digest = sidecar.Trim().Split(' ')[0];
        }
        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit)) throw new DataError("update.hashMissing");
        return digest;
    }
}
