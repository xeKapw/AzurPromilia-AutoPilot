using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

public enum TeleportRead { None, Options, Boss, Marker, Challenges }

/// <summary>All detections use a single frame, with coordinates in physical client pixels.</summary>
public sealed partial record Scene(
    long FrameId, string Page, string? Overlay, IReadOnlyDictionary<string, PixelRect> Hits,
    double? HeadingDeg = null, double? CameraDeg = null)
{
    public IReadOnlyList<string> Layers { get; init; } = Overlay is null ? [] : [Overlay];
    public InteractionRow[] Interactions { get; init; } = [];
    public string[] PanelLabels { get; init; } = [];
    public BossChallenges? Challenges { get; init; }
    public string? CardReview { get; init; }
    public bool Transition => Page == "ap.loading";
    public bool InCombat => Hits.ContainsKey("combat");
    // Combat text can also set the combat hit without a visible health bar.
    internal bool EnemyBarVisible { get; init; }
    public bool HatchResult => Hits.ContainsKey("resultClose") && Hits.ContainsKey("resultTools");
    public int HomeFreeSlots => MillView.FreeSlots(Hits.ContainsKey("idleSlot0"), Hits.ContainsKey("idleSlot1"),
        Hits.ContainsKey("idleSlot2"), Hits.ContainsKey("idleSlot3"));
    public int HomeAmount() => HomeReading("amount.");
    // Conflicting readings also produce zero, but never qualify for a duration fallback.
    public bool AmountMissing => !Hits.Keys.Any(key => key.StartsWith("amount.", StringComparison.Ordinal));
    public int EggRows() => HomeReading("eggRows.");
    public int BatchSeconds() => HomeReading("eggTime.");
    public int QueueSeconds(int slot = 0) => HomeReading(slot == 0 ? "clock0." : $"clock{slot}.");

    private int HomeReading(string prefix)
    {
        int result = 0;
        foreach (string key in Hits.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (result != 0 || !int.TryParse(key.AsSpan(prefix.Length), out result) || result <= 0) return 0;
        }
        return result;
    }

    public bool Mounted => Hits.ContainsKey("mounted") || Flying;
    public bool Flying => Hits.ContainsKey("flying");
    public PixelRect? MiniMap => Hits.TryGetValue("minimap", out var rect) ? rect : null;
}

/// <summary>Position is absent for an ambiguous match, even when the highest peak is strong.</summary>
public sealed record MiniFix(WorldPoint? Position, double Score, double RunnerUp, bool Ambiguous);

/// <summary>For one map view only. World coordinates are metres east and south of the map image origin.</summary>
public sealed class MapFix
{
    private readonly double a, b, tx, ty, det;

    internal MapFix(double a, double b, double tx, double ty, PixelRect viewport,
        Pixel? marker, double score, int inliers)
    {
        (this.a, this.b, this.tx, this.ty) = (a, b, tx, ty);
        det = a * a + b * b;
        Viewport = viewport;
        Position = marker is { } p ? Unproject(p) : null;
        Score = score;
        Inliers = inliers;
    }

    public PixelRect Viewport { get; }
    internal double WorldUnitsPerPixel => Math.Sqrt(det);
    public WorldPoint? Position { get; }
    public double Score { get; }
    public int Inliers { get; }

    public Pixel Project(WorldPoint point)
    {
        double x = point.X - tx, y = point.Y - ty;
        return new((int)Math.Round((a * x + b * y) / det), (int)Math.Round((-b * x + a * y) / det));
    }

    public WorldPoint Unproject(Pixel pixel) =>
        new(a * pixel.X - b * pixel.Y + tx, b * pixel.X + a * pixel.Y + ty);
}
