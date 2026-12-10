using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Apap.Maps;
using Apap.Patrol;
using Microsoft.Extensions.FileProviders;

namespace Apap.Server;

public static class PatrolHost
{
    private const string TokenHeader = "X-Kibo-Token";

    public static WebApplication Build(WebApplicationBuilder builder, RouteCatalog routes, string token, int port,
        string? frontendDirectory = null, MapOverviewCatalog? maps = null, ILocalizationProbe? localization = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var expectedToken = SHA256.HashData(Encoding.UTF8.GetBytes(token));

        builder.WebHost.ConfigureKestrel(options =>
        {
            // A local desktop service owns its listener rather than loading extra Kestrel endpoints.
            options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            options.Listen(IPAddress.Loopback, port);
        });
        // Hosting diagnostics can include WebSocket query strings, including the token.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            options.SerializerOptions.AllowDuplicateProperties = false;
        });
        builder.Services.AddSingleton(routes);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<PatrolRuntime>();

        var app = builder.Build();
        app.Use((context, next) =>
        {
            if (!IsLocalHost(context.Request.Host.Host))
                return Error("forbidden host", 403).ExecuteAsync(context);

            var request = context.Request;
            if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)
                && !HttpMethods.IsOptions(request.Method)
                && !TokenMatches(request.Headers[TokenHeader], expectedToken))
                return Error("missing or invalid token", 401).ExecuteAsync(context);

            return next(context);
        });
        if (frontendDirectory is not null)
            ServeWorkbench(app, frontendDirectory);
        app.UseWebSockets();

        app.MapGet("/api/health", (PatrolRuntime runtime) =>
            Results.Ok(new { ok = true, @readonly = false, simulate = true, clients = runtime.SubscriberCount,
                workbench_preview = frontendDirectory is not null, localization_probe = localization is not null }));
        app.MapGet("/api/snapshot", (PatrolRuntime runtime) =>
            Results.Ok(new { ok = true, snapshot = PatrolApiSnapshot.From(runtime.State) }));
        app.MapGet("/api/state", (PatrolRuntime runtime) => Results.Ok(PatrolApiSnapshot.From(runtime.State)));
        WorkbenchCatalog.MapEndpoints(app, maps);
        if (localization is not null)
            LocalizationProbeEndpoints.Map(app, localization);
        app.MapPost("/api/maps/{mapId}/patrol/selection", Select);
        app.MapPost("/api/maps/{mapId}/patrol/start", Start);
        app.MapPost("/api/engine/{action}", Command);
        app.MapGet("/api/ws", (HttpContext context, PatrolRuntime runtime) =>
            TokenMatches(context.Request.Query["t"], expectedToken)
                ? PatrolStateStream.SendAsync(context, runtime)
                : Error("missing or invalid token", 401).ExecuteAsync(context));
        app.MapFallback("/api/{**path}", () => Error("该功能尚未接入 C# 桌面预览。", 404));

        return app;
    }

    private static void ServeWorkbench(WebApplication app, string directory)
    {
        var root = Path.GetFullPath(directory);
        if (!File.Exists(Path.Combine(root, "index.html")))
            throw new FileNotFoundException("React 前端构建目录缺少 index.html。", Path.Combine(root, "index.html"));

        var files = new PhysicalFileProvider(root);
        app.Lifetime.ApplicationStopped.Register(files.Dispose);
        app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase), branch =>
        {
            branch.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            branch.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = files,
                OnPrepareResponse = context =>
                {
                    if (context.File.Name == "index.html")
                    {
                        context.Context.Response.Headers.CacheControl = "no-store";
                        context.Context.Response.Headers["Referrer-Policy"] = "no-referrer";
                    }
                },
            });
        });
    }

    private static IResult Select(string mapId, RouteSelection body, RouteCatalog catalog, PatrolRuntime runtime)
    {
        if (body.RouteIds is not [string routeId] || string.IsNullOrWhiteSpace(routeId))
            return Error("请选择一条普通航线。", 400);

        if (catalog.Find(mapId, routeId) is not { } route)
            return Error("该地图没有找到指定航线。", 400);
        if (MapCatalog.Official.Find(mapId) is { } map && Math.Abs(route.UnitsPerMeter - map.UnitsPerMeter) > 0.000001)
            return Error("航线坐标比例与该地图标定不一致，请从原航线库重新转换。", 400);

        return CommandResponse(runtime.Select(route));
    }

    private static IResult Start(string mapId, RouteSelection body, PatrolRuntime runtime)
    {
        if (body.RouteIds is not [string routeId] || string.IsNullOrWhiteSpace(routeId))
            return Error("请选择一条普通航线。", 400);

        return CommandResponse(runtime.Start(mapId, routeId));
    }

    private static IResult Command(string action, JsonElement? body, PatrolRuntime runtime)
    {
        if (body is { } json && (json.ValueKind != JsonValueKind.Object || json.EnumerateObject().Any()))
            return Error("本阶段只支持普通航线命令。", 400);

        return action switch
        {
            "start" => CommandResponse(runtime.Start()),
            "pause" => CommandResponse(runtime.Pause()),
            "resume" => CommandResponse(runtime.Resume()),
            "stop" => CommandResponse(runtime.Stop()),
            _ => Error("未知的巡航命令。", 400),
        };
    }

    private static bool IsLocalHost(string host) => host == "127.0.0.1" || host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    private static bool TokenMatches(Microsoft.Extensions.Primitives.StringValues values, byte[] expected) =>
        values.Count == 1 && values[0] is { } provided
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(provided)), expected);

    private static IResult CommandResponse(PatrolCommandResult result) => Results.Json(
        new { ok = result.Ok, snapshot = PatrolApiSnapshot.From(result.State), error = result.Error },
        statusCode: result.Ok ? 200 : 400);

    private static IResult Error(string error, int statusCode) => Results.Json(new { ok = false, error }, statusCode: statusCode);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record RouteSelection(string?[]? RouteIds);
}
