using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

namespace Apap.Server.Tests;

public sealed class WorkbenchTests
{
    [Fact]
    public async Task ServesReactAndItsAssetsWithoutShadowingTheApi()
    {
        var fixture = Directory.CreateTempSubdirectory("apap-workbench-test-");
        try
        {
            File.WriteAllText(Path.Combine(fixture.FullName, "index.html"), "<div id=\"root\"></div>");
            var assets = fixture.CreateSubdirectory("assets");
            File.WriteAllText(Path.Combine(assets.FullName, "index-test.js"), "export default true;");
            var api = fixture.CreateSubdirectory("api");
            File.WriteAllText(Path.Combine(api.FullName, "unmigrated.json"), "{}");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            await using var host = PatrolHost.Build(builder, new RouteCatalog([]), "test-token", 0, fixture.FullName);
            await host.StartAsync(timeout.Token);
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(host.Urls.Single()) };

            using var page = await http.GetAsync("/?t=test-token", timeout.Token);
            page.EnsureSuccessStatusCode();
            Assert.Contains("id=\"root\"", await page.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal("no-referrer", Assert.Single(page.Headers.GetValues("Referrer-Policy")));
            Assert.True(page.Headers.CacheControl?.NoStore);

            using var module = await http.GetAsync("/assets/index-test.js", timeout.Token);
            module.EnsureSuccessStatusCode();
            Assert.Contains("javascript", module.Content.Headers.ContentType!.MediaType);
            using var missing = await http.GetAsync("/api/unmigrated.json", timeout.Token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("application/json", missing.Content.Headers.ContentType?.MediaType);
            var unavailable = JsonNode.Parse(await missing.Content.ReadAsStringAsync(timeout.Token));
            Assert.False(unavailable!["ok"]!.GetValue<bool>());
            Assert.NotEmpty(unavailable["error"]!.GetValue<string>());

            using var layers = await http.GetAsync("/api/layers", timeout.Token);
            layers.EnsureSuccessStatusCode();
            var layerRows = JsonNode.Parse(await layers.Content.ReadAsStringAsync(timeout.Token))!["layers"]!.AsArray();
            Assert.Contains(layerRows, row => row?["key"]?.GetValue<string>() == "planned");

            using var badHost = new HttpRequestMessage(HttpMethod.Get, "/assets/index-test.js");
            badHost.Headers.Host = "remote.example";
            using var forbidden = await http.SendAsync(badHost, timeout.Token);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

            using var state = await http.GetAsync("/api/state", timeout.Token);
            var snapshot = JsonNode.Parse(await state.Content.ReadAsStringAsync(timeout.Token))!;
            Assert.False(snapshot["running"]!.GetValue<bool>());
            Assert.False(snapshot["enabled"]!.GetValue<bool>());

            using var health = await http.GetAsync("/api/health", timeout.Token);
            var workbench = JsonNode.Parse(await health.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(true, workbench?["workbench_preview"]?.GetValue<bool>());
            await host.StopAsync(timeout.Token);
        }
        finally
        {
            File.Delete(Path.Combine(fixture.FullName, "api", "unmigrated.json"));
            File.Delete(Path.Combine(fixture.FullName, "assets", "index-test.js"));
            File.Delete(Path.Combine(fixture.FullName, "index.html"));
            if (Directory.Exists(Path.Combine(fixture.FullName, "api")))
                Directory.Delete(Path.Combine(fixture.FullName, "api"));
            if (Directory.Exists(Path.Combine(fixture.FullName, "assets")))
                Directory.Delete(Path.Combine(fixture.FullName, "assets"));
            fixture.Delete();
        }
    }
}
