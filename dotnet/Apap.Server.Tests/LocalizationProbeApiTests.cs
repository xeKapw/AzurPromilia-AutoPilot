using System.Net;
using System.Net.Http.Json;
using Apap.Patrol;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

namespace Apap.Server.Tests;

public sealed class LocalizationProbeApiTests
{
    [Fact]
    public async Task UsesTheSelectedRouteAndRequiresAuthenticationForProbeCommands()
    {
        var route = new RoutePlan("route", "map", 1, [new("start", 42, 13, 1)]);
        var probe = new TestProbe();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        await using var host = PatrolHost.Build(builder, new RouteCatalog([route]), "probe-test", port: 0, localization: probe);
        await host.StartAsync();
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(host.Urls.Single()) };

        using var withoutToken = await http.PostAsJsonAsync("/api/maps/map/localization-probe/start", new { route_id = "route" });
        Assert.Equal(HttpStatusCode.Unauthorized, withoutToken.StatusCode);
        Assert.Null(probe.Selected);

        http.DefaultRequestHeaders.Add("X-Kibo-Token", "probe-test");
        using var missingRoute = await http.PostAsJsonAsync("/api/maps/other/localization-probe/start", new { route_id = "route" });
        Assert.Equal(HttpStatusCode.BadRequest, missingRoute.StatusCode);
        Assert.Null(probe.Selected);

        using var start = await http.PostAsJsonAsync("/api/maps/map/localization-probe/start", new { route_id = "route", camera_up = true });
        start.EnsureSuccessStatusCode();
        Assert.Same(route, probe.Selected);
        Assert.True(probe.Status.CameraUp);
        var status = await http.GetFromJsonAsync<LocalizationProbeStatus>("/api/localization-probe/status");
        Assert.Equal("scanning", status?.Phase);

        using var duplicate = await http.PostAsJsonAsync("/api/maps/map/localization-probe/start", new { route_id = "route" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var stop = await http.PostAsJsonAsync("/api/localization-probe/stop", new { });
        stop.EnsureSuccessStatusCode();
        Assert.Equal("stopped", probe.Status.Phase);
    }

    private sealed class TestProbe : ILocalizationProbe
    {
        public RoutePlan? Selected { get; private set; }
        public LocalizationProbeStatus Status { get; private set; } = new("idle");

        public bool TryStart(RoutePlan route, bool cameraUp)
        {
            if (Selected is not null)
                return false;
            Selected = route;
            Status = new("scanning", route.MapId, route.Id, CameraUp: cameraUp);
            return true;
        }

        public void RequestStop() => Status = Status with { Phase = "stopped" };
    }
}
