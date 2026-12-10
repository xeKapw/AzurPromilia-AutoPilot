using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Apap.Maps;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Apap.Server.Tests;

public sealed class MapOverviewTests
{
    [Fact]
    public async Task OnlyServesTheCurrentOverviewOfAnInstalledMap()
    {
        using var fixture = new MapFixture();
        fixture.Write("sprout_valley", 8192, 8192, 1);
        fixture.Write("felis", 8193, 8193, 1);
        var calls = 0;
        var overview = new MapOverviewCatalog(fixture.Root, (stream, _, _) =>
        {
            Interlocked.Increment(ref calls);
            stream.Position = 24;
            return [(byte)stream.ReadByte()];
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        await using var app = PatrolHost.Build(builder, new RouteCatalog([]), "test-token", 0, maps: overview);
        await app.StartAsync(timeout.Token);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };

        var first = await WaitFor(http, "sprout_valley", "ready", timeout.Token);
        var revision = first["display_revision"]!.GetValue<string>();
        Assert.Equal(0, first["max_z"]!.GetValue<int>());
        Assert.Equal(3000, first["refresh_interval_ms"]!.GetValue<int>());
        var tileUrl = $"/api/maps/sprout_valley/tiles/0/0/0?v={revision}";
        using var tile = await http.GetAsync(tileUrl, timeout.Token);
        Assert.Equal("image/png", tile.Content.Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 1 }, await tile.Content.ReadAsByteArrayAsync(timeout.Token));
        Assert.Equal(1, Volatile.Read(ref calls));
        using var invalidTile = await http.GetAsync($"/api/maps/sprout_valley/tiles/1/0/0?v={revision}", timeout.Token);
        Assert.Equal(HttpStatusCode.NotFound, invalidTile.StatusCode);

        var geometry = (await http.GetFromJsonAsync<JsonNode>("/api/maps/sprout_valley/geometry", timeout.Token))!["map"]!;
        Assert.False(geometry["image_available"]!.GetValue<bool>());
        await WaitFor(http, "felis", "failed", timeout.Token);
        fixture.WriteTruncated("felis");
        await WaitFor(http, "felis", "failed", timeout.Token);
        Assert.Equal(1, Volatile.Read(ref calls));

        fixture.Write("sprout_valley", 8192, 8192, 2);
        using var oldTile = await http.GetAsync(tileUrl, timeout.Token);
        Assert.Equal(HttpStatusCode.NotFound, oldTile.StatusCode);
        var next = await WaitFor(http, "sprout_valley", "ready", timeout.Token);
        var nextRevision = next["display_revision"]!.GetValue<string>();
        Assert.NotEqual(revision, nextRevision);
        Assert.Equal(new byte[] { 2 }, await http.GetByteArrayAsync($"/api/maps/sprout_valley/tiles/0/0/0?v={nextRevision}", timeout.Token));

        fixture.Remove("sprout_valley");
        await WaitFor(http, "sprout_valley", "unavailable", timeout.Token);
        Assert.Equal(2, Volatile.Read(ref calls));
        await app.StopAsync(timeout.Token);
    }

    private static async Task<JsonNode> WaitFor(HttpClient http, string map, string expected, CancellationToken token)
    {
        while (true)
        {
            var state = (await http.GetFromJsonAsync<JsonNode>($"/api/maps/{map}/tiles", token))!;
            var actual = state["state"]!.GetValue<string>();
            if (actual == expected) return state;
            Assert.Equal("preparing", actual);
            await Task.Delay(10, token);
        }
    }

    private sealed class MapFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("apap-maps-");
        public string Root => _root.FullName;
        private string AssetDirectory => Path.Combine(Root, "assets", "map");

        public void Write(string map, int width, int height, byte marker)
        {
            Directory.CreateDirectory(AssetDirectory);
            var bytes = new byte[24 + marker];
            new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82 }.CopyTo(bytes, 0);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
            bytes[24] = marker;
            File.WriteAllBytes(Path.Combine(AssetDirectory, map + ".png"), bytes);
        }

        public void Remove(string map) => File.Delete(Path.Combine(AssetDirectory, map + ".png"));

        public void WriteTruncated(string map) => File.WriteAllBytes(Path.Combine(AssetDirectory, map + ".png"), [137, 80]);

        public void Dispose()
        {
            if (Directory.Exists(AssetDirectory))
            {
                Remove("sprout_valley");
                Remove("felis");
                Directory.Delete(AssetDirectory);
                Directory.Delete(Path.Combine(Root, "assets"));
            }
            _root.Delete();
        }
    }
}
