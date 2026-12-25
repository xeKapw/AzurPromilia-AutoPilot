using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Apap.Core;

public sealed partial class AppUpdate
{
    private const string Official = "github.com";
    private const string Cnb = "cnb.cool";
    private static readonly string[] Sources = [Cnb, Official, "v4.gh-proxy.org", "gh-proxy.org",
        "cdn.gh-proxy.org", "xsadwsd.kdns.fr", "gh-proxy.com"];
    private string? _source;
    private long? _latency;
    private long _speed;
    private int _switches;

    public static string? MirrorPrefix(string value)
    {
        value = value.Trim();
        if (value.Length > 512 || !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            value.IndexOf("://", 8, StringComparison.Ordinal) >= 0 || value.IndexOfAny(['?', '#', '@', '\\']) >= 0 ||
            value.Any(char.IsWhiteSpace) || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') || uri.IsLoopback ||
            uri.Host == Official || uri.AbsolutePath.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase))
            return null;
        return uri.AbsoluteUri.TrimEnd('/') + "/";
    }

    private static string CheckedSource(string source) => source == "auto" || Sources.Contains(source)
        ? source : MirrorPrefix(source) ?? throw new DataError("update.badMirror");

    private static string Address(string source, AppRelease release) => source switch
    {
        Cnb => $"https://{Cnb}/APAPteam/AzurPromilia-AutoPilot/-/releases/download/{release.Tag}/{release.FileName}",
        Official => release.Url,
        _ => (Sources.Contains(source) ? $"https://{source}/" : source) + release.Url
    };

    public static bool ValidRange(ContentRangeHeaderValue? range, long start, long end, long size) =>
        range is { Unit: "bytes" } && range.From == start && range.To == end && range.Length == size;

    private sealed record Candidate(string Source, long? Latency, long Elapsed);

    private static async Task<(Candidate? Match, Exception? Failure)> ProbeAsync(HttpClient client, string source, AppRelease release, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Get, Address(source, release));
        int length = (int)Math.Min(16384, release.Size);
        request.Headers.Range = new RangeHeaderValue(0, length - 1);
        long start = Environment.TickCount64;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            long latency = Environment.TickCount64 - start;
            if (response.StatusCode != HttpStatusCode.PartialContent ||
                !ValidRange(response.Content.Headers.ContentRange, 0, length - 1, release.Size)) return default;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var sample = new byte[length];
            await stream.ReadExactlyAsync(sample, timeout.Token);
            return sample.AsSpan().StartsWith("PK\x03\x04"u8)
                ? (new Candidate(source, latency, Environment.TickCount64 - start), null) : default;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return (null, ex);
        }
    }

    private static async Task<(List<Candidate> Matches, Exception? Failure)> ProbeSourcesAsync(HttpClient client, AppRelease release, string source, CancellationToken token)
    {
        string[] sources = source == "auto" ? Sources : [source];
        var probes = await Task.WhenAll(sources.Select(s => ProbeAsync(client, s, release, token)));
        var matches = probes.Select(p => p.Match).OfType<Candidate>().OrderBy(c => c.Elapsed).ToList();
        return (matches, probes.All(p => p.Failure != null) ? probes[0].Failure : null);
    }

    public async Task<object> TestSourceAsync(string source, CancellationToken token)
    {
        // A known public asset keeps the test independent of the installed version and release API.
        AppRelease release;
        UpdateProxy proxy;
        lock (_gate)
        {
            proxy = _proxy;
            release = _release ?? new("0.2.3", "", "", 215484302, "", "beta-v0.2.3");
        }
        using var client = proxy.Open();
        var (results, failure) = await ProbeSourcesAsync(client, release, CheckedSource(source), token);
        var best = results.FirstOrDefault();
        return new { Available = results.Count, Total = source == "auto" ? Sources.Length : 1,
            Error = failure == null ? null : proxy.Failure(failure, "update.testFailed"),
            Host = best == null ? null : new Uri(Address(best.Source, release)).Host, LatencyMs = best?.Latency };
    }

    private async Task TransferAsync(HttpClient client, AppRelease release, string source, string part, CancellationToken token)
    {
        var candidates = new List<Candidate>();
        if (source == "auto")
        {
            (candidates, _) = await ProbeSourcesAsync(client, release, source, token);
            // Keep the original full download path even when range probes time out.
            if (candidates.All(c => c.Source != Official)) candidates.Add(new(Official, null, 0));
        }
        else candidates.Add(new(source, null, 0));

        await using var output = File.Create(part);
        bool invalid = false;
        string failure = "update.noSource";
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_source != null) _switches++;
                _source = new Uri(Address(candidate.Source, release)).Host;
                _latency = candidate.Latency;
                _speed = 0;
            }
            try
            {
                await ReceiveAsync(client, release, candidate.Source, output, token);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                failure = _proxy.Failure(ex, failure);
                if (output.Position < release.Size) continue;
            }
            output.Position = 0;
            var hash = await SHA256.HashDataAsync(output, token);
            if (Convert.ToHexString(hash).Equals(release.Digest, StringComparison.OrdinalIgnoreCase)) return;
            // A bad byte may have come from any previous source. Never reuse this prefix.
            invalid = true;
            output.SetLength(0);
            Interlocked.Exchange(ref _bytes, 0);
        }
        throw new DataError(invalid ? "update.invalid" : failure);
    }

    private async Task ReceiveAsync(HttpClient client, AppRelease release, string source, FileStream output, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Address(source, release));
        if (output.Position > 0) request.Headers.Range = new RangeHeaderValue(output.Position, null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var idle = TimeSpan.FromSeconds(12);
        timeout.CancelAfter(idle);
        long start = Environment.TickCount64;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        lock (_gate) _latency = Environment.TickCount64 - start;
        var headers = response.Content.Headers;
        bool full = response.StatusCode == HttpStatusCode.OK;
        if (!full && (response.StatusCode != HttpStatusCode.PartialContent ||
            !ValidRange(headers.ContentRange, output.Position, release.Size - 1, release.Size)))
            throw new HttpRequestException();
        long offset = full ? 0 : output.Position;
        if (headers.ContentLength is long length && length != release.Size - offset) throw new HttpRequestException();
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[131072];
        long sampleAt = Environment.TickCount64, sampleBytes = offset;
        while (offset < release.Size)
        {
            timeout.CancelAfter(idle);
            int count;
            try
            {
                count = await input.ReadAsync(buffer, timeout.Token);
            }
            catch (IOException ex) { throw new HttpRequestException(null, ex); }
            if (count == 0 || count > release.Size - offset) throw new HttpRequestException();
            if (offset == 0) output.SetLength(0);
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            offset += count;
            Interlocked.Exchange(ref _bytes, offset);
            long now = Environment.TickCount64;
            if (now - sampleAt < 500) continue;
            lock (_gate) _speed = (offset - sampleBytes) * 1000 / (now - sampleAt);
            sampleAt = now;
            sampleBytes = offset;
        }
    }
}
