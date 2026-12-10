namespace Apap.Navigation;

/// <summary>Single-leg pursuit geometry from src/autopilot/guidance.py.</summary>
internal static class StraightLegCourse
{
    internal static double? Find(GroundPoint start, GroundPoint end, GroundPoint position,
        double unitsPerMeter, double speedMetersPerSecond, bool precise)
    {
        var legX = end.X - start.X;
        var legY = end.Y - start.Y;
        var length = double.Hypot(legX, legY);
        var targetX = end.X - position.X;
        var targetY = end.Y - position.Y;
        if (!double.IsFinite(length) || !double.IsFinite(double.Hypot(targetX, targetY)))
            return null;
        if (length < 1e-9)
            return double.Hypot(targetX, targetY) > 1e-6 ? Bearing(targetX, targetY) : 0.0;

        var directionX = legX / length;
        var directionY = legY / length;
        var offsetX = position.X - start.X;
        var offsetY = position.Y - start.Y;
        var along = directionX * offsetX + directionY * offsetY;
        var lateral = directionX * offsetY - directionY * offsetX;
        if (!double.IsFinite(along) || !double.IsFinite(lateral))
            return null;

        var projected = Math.Clamp(along, 0.0, length);
        var remaining = length - projected;
        var crossTrack = double.Hypot(along - projected, lateral);
        var radiusMeters = Math.Clamp((precise ? 0.72 : 1.65) * speedMetersPerSecond, precise ? 2.0 : 9.0, 22.0);
        // Keep a forward circle intersection as the cross-track error passes through the base radius.
        var lookAhead = Math.Max(radiusMeters * unitsPerMeter, Math.Min(38.0 * unitsPerMeter, 1.45 * crossTrack));
        if (!double.IsFinite(lookAhead))
            return null;

        double course;
        if (remaining <= lookAhead)
        {
            course = double.Hypot(targetX, targetY) < (precise ? 0.8 : 2.0) * unitsPerMeter
                ? Bearing(directionX, directionY)
                : Bearing(targetX, targetY);
        }
        else
        {
            var aim = ForwardIntersection(along, lateral, lookAhead, projected, length);
            course = Bearing((directionX * aim) - offsetX, (directionY * aim) - offsetY);
        }

        var lateralMeters = lateral / unitsPerMeter;
        if (Math.Abs(lateralMeters) <= 0.25 || remaining / unitsPerMeter <= 1.5)
            return course;

        var fade = Math.Clamp((12.0 - Math.Abs(lateralMeters)) / 4.0, 0.0, 1.0);
        var correction = -double.RadiansToDegrees(Math.Atan2(0.85 * lateralMeters, speedMetersPerSecond + 1.5));
        return WrapDegrees(course + Math.Clamp(correction * (precise ? 0.35 : 0.12) * fade, -14.0, 14.0));
    }

    internal static double AngleDifference(double desired, double observed)
    {
        var difference = desired - WrapDegrees(observed);
        return difference switch
        {
            < -180.0 => difference + 360.0,
            >= 180.0 => difference - 360.0,
            _ => difference
        };
    }

    private static double ForwardIntersection(double along, double lateral, double radius, double projected, double length)
    {
        var ratio = Math.Abs(lateral) / radius;
        if (ratio <= 1.0)
        {
            var intersection = along + radius * Math.Sqrt((1.0 - ratio) * (1.0 + ratio));
            if (intersection >= projected && intersection <= length)
                return intersection;
        }

        return projected + radius;
    }

    private static double Bearing(double east, double north) => WrapDegrees(double.RadiansToDegrees(Math.Atan2(north, east)));

    private static double WrapDegrees(double angle)
    {
        var wrapped = angle % 360.0;
        if (wrapped < 0.0)
            wrapped += 360.0;
        return wrapped == 360.0 ? 0.0 : wrapped;
    }
}
