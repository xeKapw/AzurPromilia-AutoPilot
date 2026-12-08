using System.Text.RegularExpressions;

namespace Apap.Patrol;

public enum TravelMode { Flight, Ground }
public enum DepartureKind { Teleport, Boss }
public enum RouteActionKind { Takeoff, Land, Ascend, Descend, Dismount, Mount }
public enum AltitudeMode { Stop, Smooth }

public sealed record DepartureReference(DepartureKind Kind, double X, double Y);

public sealed record RouteAction(string Id, RouteActionKind Kind, double? Seconds = null, AltitudeMode? Mode = null)
{
    private static readonly Regex ValidId = new(@"\A[A-Za-z0-9_-]{1,80}\z");

    internal void Validate()
    {
        if (Id is null || !ValidId.IsMatch(Id))
            throw new ArgumentException("A route action must have a valid ID.");

        var valid = Kind switch
        {
            RouteActionKind.Takeoff or RouteActionKind.Dismount or RouteActionKind.Mount => Seconds is null && Mode is null,
            RouteActionKind.Land => Seconds is >= 0 and <= 10 && Mode is null,
            RouteActionKind.Ascend or RouteActionKind.Descend => Seconds is > 0 and <= 15
                && Mode is AltitudeMode.Stop or AltitudeMode.Smooth,
            _ => false,
        };

        if (!valid)
            throw new ArgumentException($"Invalid parameters for route action '{Id}' ({Kind}).");
    }
}
