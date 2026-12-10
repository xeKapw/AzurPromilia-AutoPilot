using Apap.Patrol;

namespace Apap.Server;

internal sealed record PatrolApiSnapshot(string Phase, bool Running, bool Paused, bool Enabled,
    bool Preparing, bool RecordingActive, PatrolApiPlan? Patrol, IReadOnlyDictionary<string, object> Info,
    double Elapsed, string BootError)
{
    public static PatrolApiSnapshot From(PatrolRuntimeState state)
    {
        var phase = state.Patrol.Phase;
        var running = phase == PatrolPhase.Running;
        var paused = phase == PatrolPhase.Paused;
        var info = new Dictionary<string, object>();
        PatrolApiPlan? patrol = null;

        if (state.Route is { } route)
        {
            info["当前航线"] = route.Id;
            info["已到达航点"] = state.Patrol.ReachedWaypoints;
            if (state.Patrol.TargetWaypointId is { } waypointId)
                info["当前航点"] = waypointId;

            if ((running || paused) && state.RunId is Guid runId)
            {
                var points = route.Waypoints.Select(point => new PatrolApiPoint(point.X, point.Y)).ToArray();
                var target = points[state.Patrol.ReachedWaypoints];
                patrol = new PatrolApiPlan(new PatrolApiActivePlan(runId, route.MapId, route.Id, route.Name, points, null), target);
            }
        }

        var label = phase switch
        {
            PatrolPhase.Running => "巡航中",
            PatrolPhase.Paused => "已暂停",
            PatrolPhase.Completed => "已完成",
            PatrolPhase.Stopped => "已停止",
            _ => "待机",
        };

        return new PatrolApiSnapshot(label, running, paused, running || paused, false, false, patrol, info,
            state.Elapsed.TotalSeconds, "");
    }
}

internal sealed record PatrolApiPoint(double X, double Y);
internal sealed record PatrolApiActivePlan(Guid RunId, string MapId, string RouteId, string Name,
    PatrolApiPoint[] Waypoints, double? CoverageRadiusUnits);
internal sealed record PatrolApiPlan(PatrolApiActivePlan ActivePlan, PatrolApiPoint CurrentTarget);
