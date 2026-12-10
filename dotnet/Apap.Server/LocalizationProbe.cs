using Apap.Patrol;

namespace Apap.Server;

public interface ILocalizationProbe
{
    LocalizationProbeStatus Status { get; }
    bool TryStart(RoutePlan route, bool cameraUp);
    void RequestStop();
}

public sealed record LocalizationProbeSample(ulong FrameSequence, double SourceAgeMs, string FlightHud,
    double? X, double? Y, double? CharacterHeadingDegrees, double? CameraHeadingDegrees,
    string? PositionRejection, string? HeadingRejection);

public sealed record LocalizationProbeStatus(string Phase, string? MapId = null, string? RouteId = null,
    LocalizationProbeSample? Sample = null, string? Error = null, bool CameraUp = false,
    string? MapName = null, string? RouteName = null);

internal static class LocalizationProbeEndpoints
{
    public static void Map(WebApplication app, ILocalizationProbe probe)
    {
        app.MapGet("/api/localization-probe/status", () => Results.Ok(probe.Status));
        app.MapPost("/api/maps/{mapId}/localization-probe/start", (string mapId, ProbeSelection body, RouteCatalog routes) =>
        {
            if (string.IsNullOrWhiteSpace(body.RouteId) || routes.Find(mapId, body.RouteId) is not { } route)
                return Results.BadRequest(new { ok = false, error = "请先选择当前地图的一条航线。" });
            return probe.TryStart(route, body.CameraUp)
                ? Results.Ok(probe.Status)
                : Results.Conflict(new { ok = false, error = "已有定位诊断在运行或正在结束。" });
        });
        app.MapPost("/api/localization-probe/stop", () =>
        {
            probe.RequestStop();
            return Results.Ok(probe.Status);
        });
    }

    private sealed record ProbeSelection(string? RouteId, bool CameraUp);
}
