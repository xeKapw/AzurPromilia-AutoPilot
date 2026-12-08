using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Apap.Patrol;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Apap.Server.Tests;

public sealed class PatrolApiTests : IAsyncLifetime
{
    private const string Token = "offscreen-test-token";
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        var route = new RoutePlan("flight", "valley", 1, [new Waypoint("finish", 10, 20, 1)]);
        _app = PatrolHost.Build(builder, new RouteCatalog([route]), Token, port: 0);
        await _app.StartAsync(_timeout.Token);
        _http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        _timeout.Dispose();
    }

    [Fact]
    public async Task RunsOrdinaryPatrolThroughExistingCommandPaths()
    {
        _http.DefaultRequestHeaders.Add("X-Kibo-Token", Token);
        var body = new { route_ids = new[] { "flight" } };

        using var unselectedStart = await Post("/api/maps/valley/patrol/start", body);
        Assert.Equal(HttpStatusCode.BadRequest, unselectedStart.StatusCode);
        using var selection = await Post("/api/maps/valley/patrol/selection", body);
        selection.EnsureSuccessStatusCode();
        using var start = await Post("/api/maps/valley/patrol/start", body);
        start.EnsureSuccessStatusCode();
        var started = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("snapshot");
        var patrol = started.GetProperty("patrol");
        Assert.True(started.GetProperty("running").GetBoolean());
        Assert.Equal("flight", patrol.GetProperty("active_plan").GetProperty("route_id").GetString());
        Assert.Equal(10, patrol.GetProperty("current_target").GetProperty("x").GetDouble());

        using var pause = await Post("/api/engine/pause", new { });
        Assert.True((await pause.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("snapshot").GetProperty("paused").GetBoolean());
        using var resume = await Post("/api/engine/resume", new { });
        resume.EnsureSuccessStatusCode();
        using var stop = await Post("/api/engine/stop", new { });
        stop.EnsureSuccessStatusCode();
        var stopped = (await _http.GetFromJsonAsync<JsonElement>("/api/snapshot")).GetProperty("snapshot");
        Assert.False(stopped.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, stopped.GetProperty("patrol").ValueKind);
    }

    [Fact]
    public async Task GuardsHostTokenAndUnsupportedCommands()
    {
        using var unauthorized = await Post("/api/engine/start", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var foreignHost = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        foreignHost.Headers.Host = "example.test";
        using var forbidden = await _http.SendAsync(foreignHost, _timeout.Token);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        _http.DefaultRequestHeaders.Add("X-Kibo-Token", Token);
        using var wrongMap = await Post("/api/maps/other/patrol/selection", new { route_ids = new[] { "flight" } });
        Assert.Equal(HttpStatusCode.BadRequest, wrongMap.StatusCode);
        using var batch = await Post("/api/maps/valley/patrol/selection", new { route_ids = new[] { "flight", "extra" } });
        Assert.Equal(HttpStatusCode.BadRequest, batch.StatusCode);
        using var selection = await Post("/api/maps/valley/patrol/selection", new { route_ids = new[] { "flight" } });
        selection.EnsureSuccessStatusCode();
        using var follow = await Post("/api/engine/start", new { mode = "recorded_follow" });
        Assert.Equal(HttpStatusCode.BadRequest, follow.StatusCode);
        Assert.Equal(PatrolPhase.Ready, _app.Services.GetRequiredService<PatrolRuntime>().State.Patrol.Phase);
    }

    [Fact]
    public async Task ConfiguredKestrelEndpointsCannotAddAListener()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration["Kestrel:Endpoints:Extra:Url"] = "http://127.0.0.1:0";
        await using var app = PatrolHost.Build(builder, new RouteCatalog([]), Token, port: 0);

        await app.StartAsync(_timeout.Token);

        var address = Assert.Single(app.Urls);
        Assert.Equal("127.0.0.1", new Uri(address).Host);
        await app.StopAsync(_timeout.Token);
    }

    [Fact]
    public async Task WebSocketPublishesInitialAndCompletedSnapshots()
    {
        using var unauthenticated = new ClientWebSocket();
        unauthenticated.Options.Proxy = null;
        await Assert.ThrowsAsync<WebSocketException>(() => unauthenticated.ConnectAsync(StreamUrl("wrong"), _timeout.Token));

        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        await socket.ConnectAsync(StreamUrl(Token), _timeout.Token);
        Assert.False((await ReadState(socket)).GetProperty("enabled").GetBoolean());

        _http.DefaultRequestHeaders.Add("X-Kibo-Token", Token);
        using var selection = await Post("/api/maps/valley/patrol/selection", new { route_ids = new[] { "flight" } });
        selection.EnsureSuccessStatusCode();
        using var start = await Post("/api/engine/start", new { });
        start.EnsureSuccessStatusCode();
        Assert.True((await ReadState(socket)).GetProperty("running").GetBoolean());

        var runtime = _app.Services.GetRequiredService<PatrolRuntime>();
        Assert.True(runtime.Observe(Assert.IsType<ObservationScope>(runtime.CaptureScope), new VerifiedPose(1, 10, 20)));
        var completed = await ReadState(socket);
        Assert.False(completed.GetProperty("enabled").GetBoolean());
        Assert.Null(runtime.CaptureScope);
        Assert.Equal(PatrolPhase.Completed, runtime.State.Patrol.Phase);

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", _timeout.Token);
    }

    [Fact]
    public async Task HostShutdownEndsAnIdleWebSocket()
    {
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        await socket.ConnectAsync(StreamUrl(Token), _timeout.Token);
        await ReadState(socket);

        _app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var frame = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[64]), closeTimeout.Token);
            Assert.Equal(WebSocketMessageType.Close, frame.MessageType);
        }
        catch (WebSocketException)
        {
            Assert.False(closeTimeout.IsCancellationRequested);
        }
    }

    private Task<HttpResponseMessage> Post(string path, object body) => _http.PostAsJsonAsync(path, body, _timeout.Token);

    private Uri StreamUrl(string token) => new UriBuilder(_http.BaseAddress!)
        { Scheme = "ws", Path = "/api/ws", Query = $"t={token}" }.Uri;

    private async Task<JsonElement> ReadState(ClientWebSocket socket)
    {
        using var message = new MemoryStream();
        var buffer = new byte[2_048];
        WebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), _timeout.Token);
            Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
            message.Write(buffer, 0, frame.Count);
        } while (!frame.EndOfMessage);

        using var json = JsonDocument.Parse(message.ToArray());
        Assert.Equal("state", json.RootElement.GetProperty("type").GetString());
        return json.RootElement.GetProperty("data").Clone();
    }
}
