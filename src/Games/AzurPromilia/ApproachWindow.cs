using Apap.Core;

namespace Apap.Games.AzurPromilia;

// Each caller owns the lifetime of the window and resets it after a movement command.
public static class ApproachWindow
{
    private static readonly string[][] Directions = [
        ["forward"], ["forward", "right"], ["right"], ["backward", "right"],
        ["backward"], ["backward", "left"], ["left"], ["forward", "left"]
    ];

    // Movement is relative to the view. The arrow measures the result, not the key axes.
    public static int Eighth(double camera, double bearing) =>
        (int)Math.Round(Geometry.Turn(camera, bearing) / 45);

    public static string[] Keys(int eighth) => Directions[(eighth % 8 + 8) % 8];

    public static WorldPoint? Add(Queue<(WorldPoint At, long Time, double? Heading)> samples,
        WorldPoint p, long time, double? heading, double unitsPerMeter, double spread)
    {
        samples.Enqueue((p, time, heading));
        if (samples.Count > 3) samples.Dequeue();
        if (samples.Count != 3 || time - samples.Peek().Time < 85) return null;
        double Median(IEnumerable<double> values) => values.Order().ElementAt(1);
        var center = new WorldPoint(Median(samples.Select(i => i.At.X)), Median(samples.Select(i => i.At.Y)));
        if (samples.Any(i => i.At.DistanceTo(center) > spread * unitsPerMeter)) return null;
        return center;
    }
}
