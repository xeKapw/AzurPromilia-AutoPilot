using Apap.Core;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia.Vision;

public sealed partial record DuelBattle(int Active, int Energy, Pixel? Card, Pixel Target, int WeakSlot, Pixel? ReplaceAt, bool Placing,
    bool ShouldReplace = false)
{
    public int HandCount { get; init; }
    public bool Advantage { get; init; }
    public bool ReplacementOpen { get; init; }
    public string? CardRule { get; init; }
    public int BarCount { get; init; }
    public int ReserveActive { get; init; } = -1;
    public int RingCount { get; init; }
    public int MinHealthPercent { get; init; } = -1;
    public int ScoreDelta { get; init; }

    // The score is pinned to the top, the meter to the middle and the cards to the bottom.
    // Keep the measured interface scale independent of the size of the play field.
    internal readonly struct Hud(Frame frame, double scale, int centerX, double top)
    {
        public double Scale => scale;
        public Pixel Point(double x, double y) => new(centerX + (int)Math.Round((x - 640) * scale),
            (int)Math.Round(top + y * scale));

        public (double X, double Y) Position(TextHit hit) =>
            (640 + (hit.Bounds.Center.X - centerX) / scale, (hit.Bounds.Center.Y - top) / scale);

        public PixelRect Region(double x, double y, double width, double height)
        {
            var start = Point(x, y);
            var end = Point(x + width, y + height);
            return new PixelRect(start.X, start.Y, end.X - start.X, end.Y - start.Y).Intersect(frame.Content);
        }

        public (int R, int G, int B) Color(double x, double y)
        {
            var point = Point(x, y);
            if (!frame.Content.Contains(point)) return default;
            int index = point.Y * frame.Stride + point.X * 4;
            return (frame.Pixels[index + 2], frame.Pixels[index + 1], frame.Pixels[index]);
        }

        public bool ScoreVisible(int right)
        {
            // Both score bars drain towards the central timer. The pause glyph stays at the right edge.
            bool bars = false;
            for (int x = 538; x <= 552; x += 7)
            {
                var ally = Color(x, 43);
                var enemy = Color(1280 - x, 43);
                if (ally.B - ally.R > 60 && enemy.R - enemy.B > 42) bars = true;
            }
            if (!bars) return false;
            double pause = 640 + (right - centerX) / scale - 31;
            int strokes = 0;
            for (int y = 30; y <= 42; y += 2)
            {
                int gap = Color(pause, y).G;
                if (Color(pause - 5, y).G > gap + 45 && Color(pause + 5, y).G > gap + 45) strokes++;
            }
            return strokes >= 4;
        }

        public bool MeterVisible()
        {
            // Thin underline below all three pips, including empty ones. Search native rows
            // so the one-pixel line survives fractional UI scaling.
            for (int row = -3; row <= 3; row++)
            {
                double y = 418 + row / scale;
                int lit = 0;
                for (int x = 767; x <= 836; x += 3)
                    if (Color(x, y).G > Math.Max(Color(x, y - 2).G, Color(x, y + 2).G) + 26) lit++;
                if (lit >= 18) return true;
            }
            return false;
        }

        // Both score bars drain towards the timer. Use their inner ends to calibrate
        // the brightness even when the replacement panel has dimmed the field.
        public int ScoreLead()
        {
            var blue = Color(545, 43);
            var red = Color(735, 43);
            if (blue.B - blue.R < 55 || red.R - red.B < 45) return 0;
            int delta = 0;
            for (int x = 190; x <= 560; x += 4)
            {
                var ally = Color(x, 43);
                var enemy = Color(1280 - x, 43);
                if (ally.B > .7 * blue.B && ally.B - ally.R > .35 * blue.B) delta++;
                if (enemy.R > .7 * red.R && enemy.R - enemy.B > .35 * red.R) delta--;
            }
            // Allow a few samples for diagonal edges and the moving damage flash.
            return Math.Abs(delta) <= 3 ? 0 : Math.Sign(delta);
        }

        // A fan shifts half a pitch when a card leaves. Pick the better supported alignment,
        // keeping only visible cards even if a raised card obscures its neighbours.
        public int[] CardOffsets()
        {
            Span<int> centered = stackalloc int[7];
            Span<int> split = stackalloc int[6];
            int odd = 0, even = 0;
            for (int offset = -6; offset <= 6; offset++)
            {
                if (!HasDrop(offset)) continue;
                if (offset % 2 == 0) centered[odd++] = offset;
                else split[even++] = offset;
            }
            if (odd == even) return [];
            return odd > even ? centered[..odd].ToArray() : split[..even].ToArray();
        }

        private bool HasDrop(int offset)
        {
            double x = 591 + 55 * offset, y = MarkerY(offset);
            int red = 0;
            for (int dx = -9; dx <= 9; dx += 2)
            for (int dy = -9; dy <= 9; dy += 2)
            {
                var (r, g, b) = Color(x + dx, y + dy);
                if (r > 195 && r - g > 60 && r - b > 60) red++;
            }
            return red >= 38;
        }
    }

    private static double MarkerY(int offset) => 535 + 1.37 * offset * offset - 2.4 * offset;

    internal readonly record struct Layout(Hud Field, Hud Meter, Hud Hand, int[] Offsets, bool HasMeter);

    private static ReadOnlySpan<int> ReferenceHeights => [720, 900];

    public static bool Visible(Frame frame) => Locate(frame) != null;

    internal static Layout? Locate(Frame frame)
    {
        var viewport = frame.Content;
        if (viewport.Height < 2 || viewport.Width < 2) return null;
        int center = viewport.Center.X;
        Layout? header = null, opening = null;
        // Mobile and desktop use different reference heights even at the same capture size.
        foreach (int height in ReferenceHeights)
        {
            double scale = viewport.Height / (double)height;
            var field = new Hud(frame, scale, center, viewport.Y);
            var meter = new Hud(frame, scale, center, viewport.Center.Y - 360 * scale);
            var hand = new Hud(frame, scale, center, viewport.Bottom - 720 * scale);
            int[] offsets = hand.CardOffsets();
            bool score = field.ScoreVisible(viewport.Right);
            if (!score && offsets.Length == 0) continue;
            bool hasMeter = meter.MeterVisible();
            var layout = new Layout(field, meter, hand, offsets, hasMeter);
            if (hasMeter && (offsets.Length >= 2 || offsets is [0])) return layout;
            // At the opening the score strip and the thin meter line can both fade into
            // the background. A full row of six or seven drops still anchors the counter.
            if (offsets.Length >= 6 && offsets[^1] - offsets[0] == 2 * (offsets.Length - 1)) opening = layout;
            if (score) header = layout;
        }
        return opening ?? header ?? LocateFan(frame);
    }

    // The window or a capture crop may not share the HUD's center or scale. Measure the
    // fan directly from the red drops, then verify the energy underline independently.
    private static Layout? LocateFan(Frame frame)
    {
        var content = frame.Content;
        int height = content.Height * 2 / 5;
        if (height < 2) return null;
        int top = content.Bottom - height;
        using var image = frame.View();
        using var strip = image.Crop(new(content.X, top, content.Width, height));
        using var red = new Mat();
        Cv2.InRange(strip, new Scalar(0, 0, 196, 0), new Scalar(175, 177, 255, 255), red);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        int components = Cv2.ConnectedComponentsWithStats(red, labels, stats, centers);
        List<Pixel> drops = [];
        for (int i = 1; i < components; i++)
        {
            int w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
            double fill = stats.At<int>(i, 4) / (double)(w * h);
            if (w < content.Height * .015 || (double)h / w is < 1.35 or > 1.9 || fill is < .41 or > .8) continue;
            drops.Add(new(content.X + (int)Math.Round(centers.At<double>(i, 0)),
                top + (int)Math.Round(centers.At<double>(i, 1))));
        }
        if (drops.Count is < 3 or > 7) return null;
        drops.Sort((a, b) => a.X.CompareTo(b.X));
        double pitch = (drops[^1].X - drops[0].X) / (double)(drops.Count - 1);
        if (pitch < 1) return null;
        double scale = pitch / 110;
        int center = (int)Math.Round(drops.Average(p => p.X) + 49 * scale);
        double bottom = 0;
        for (int i = 0; i < drops.Count; i++)
        {
            if (Math.Abs(drops[i].X - drops[0].X - i * pitch) > pitch * .1) return null;
            bottom += drops[i].Y + (720 - MarkerY(1 - drops.Count + 2 * i)) * scale;
        }
        bottom /= drops.Count;
        var hand = new Hud(frame, scale, center, bottom - 720 * scale);
        int[] offsets = hand.CardOffsets();
        if (offsets.Length != drops.Count) return null;
        foreach (int reference in ReferenceHeights)
        {
            var meter = new Hud(frame, scale, center, bottom - (reference / 2 + 360) * scale);
            if (meter.MeterVisible())
                return new(new Hud(frame, scale, center, bottom - reference * scale), meter, hand, offsets, true);
        }
        return null;
    }

    internal static DuelBattle Read(Frame frame, Layout layout, IReadOnlyList<TextHit> words,
        Func<string, string, bool> matches, LineReader? reader, CancellationToken token)
    {
        var hud = layout.Hand;
        if (ReadReplacement(frame, words, matches, layout) is { } panel) return panel;
        bool placing = words.Any(w => matches("duelPlacing", w.Text));
        int count = layout.Offsets.Length;
        int lead = layout.Field.ScoreLead();
        var (field, reserve) = TeamStrip(frame, layout.Field, count);
        var (lastSlot, bars, weakSlot, minimum) = FieldSlots(field);
        int active = DuelField.Count(count, reserve, lastSlot);
        if (active != bars || lastSlot != bars) weakSlot = 0;
        using var image = reader == null ? null : frame.View();
        int energy = layout.HasMeter || count >= 6 ? EnergyCount(layout, image, reader, token) : -1;
        bool weak = active == 3 && weakSlot > 0 && DuelField.Vulnerable(lead, minimum, 52);
        bool choose = !placing && energy > 0 && count > 0 && (active is >= 0 and < 3 || count >= 6 || weak);
        var choice = choose ? Hand(hud, layout.Offsets, words, matches, image, reader, token) : default;
        var target = choice.Ranged ? layout.Meter.Point(453, 456) : layout.Meter.Point(549, 382);
        return new(active, energy, choice.Card, choose ? target : default, weakSlot, null, placing, weak && choice.Card != null)
        {
            HandCount = count, Advantage = lead > 0, ScoreDelta = lead, CardRule = choice.Rule,
            VisibleCards = choose ? choice.Visible : null, BarCount = bars, ReserveActive = reserve,
            MinHealthPercent = bars > 0 ? (int)Math.Round(minimum * 100d / 52) : -1
        };
    }

    private static (int LastSlot, int Count, int WeakSlot, int Minimum) FieldSlots(Hud hud)
    {
        int active = 0, observed = 0, weakSlot = 0, minimum = int.MaxValue;
        for (int slot = 1; slot <= 3; slot++)
        {
            int health = Health(hud, slot);
            if (health < 0) continue;
            active = slot;
            observed++;
            if (health < minimum) (weakSlot, minimum) = (slot, health);
        }

        return (active == 0 ? -1 : active, observed, weakSlot, minimum);
    }

    // A single bright patch on a portrait can resemble the first diamond. Compare
    // the whole row on both desktop anchors, using the number of visible cards.
    private static (Hud Field, int Active) TeamStrip(Frame frame, Hud field, int hand)
    {
        Hud best = field;
        int active = -1, matched = 0;
        Check(field);
        if (frame.Content.Width > 1280 * field.Scale + 1)
        {
            int origin = frame.Content.X + (int)Math.Round(640 * field.Scale);
            Check(new Hud(frame, field.Scale, origin, frame.Content.Y));
        }
        return (best, active);

        void Check(Hud hud)
        {
            for (int occupied = 0; occupied <= 3; occupied++)
            {
                int hits = 0;
                for (int i = 0; i < hand; i++)
                    if (ReserveDiamond(hud, 228 + 66.5 * occupied + 29.5 * i)) hits++;
                if (hits <= hand / 2 || hits < matched) continue;
                if (hits == matched && active != occupied) active = -1;
                else (best, active, matched) = (hud, occupied, hits);
            }
        }
    }

    private static bool ReserveDiamond(Hud hud, double center)
    {
        int white = 0, blue = 0;
        for (int y = 70; y <= 72; y++)
        for (int dx = -8; dx <= 8; dx++)
        {
            var (r, g, b) = hud.Color(center + dx, y);
            if (Math.Abs(dx) <= 3 && Math.Min(r, g) > 173 && b > 207) white++;
            if (Math.Abs(dx) >= 7 && g < 154 && b - r > 32) blue++;
        }
        return white >= 13 && blue >= 6;
    }

    private static int EnergyCount(Layout layout, Mat? image, LineReader? reader, CancellationToken token)
    {
        var hud = layout.Meter;
        var area = hud.Region(735, 390, 20, 27);
        if (image != null && area.Width > 0 && area.Height > 0)
        {
            var line = reader!.Read(image, area, token, singleLine: true);
            if (line is [var count] && (layout.HasMeter || count.Score >= .85) &&
                int.TryParse(count.Text, out int pips) && pips is >= 0 and <= 3)
                return pips;
        }
        if (!layout.HasMeter) return -1;
        int energy = 0;
        while (energy < 3 && Charged(hud, energy)) energy++;
        return energy;
    }

    // A partly filled strip still has a neutral gray track to its right. The
    // reserve diamonds can be blue too, but never span a whole strip.
    private static int Health(Hud hud, int slot)
    {
        int best = -1;
        for (int y = 74; y <= 77; y++)
        {
            int filled = 0, empty = 0;
            for (int x = 223; x < 275; x++)
            {
                var (r, g, b) = hud.Color(x + 66 * (slot - 1), y);
                if (b > 160 && b - r > 52 && b - g > 20 && g > 105) filled++;
                else if (g is >= 65 and <= 110 && Math.Abs(r - g) < 20 && Math.Abs(b - g) < 20) empty++;
            }
            if (filled + empty >= 45) best = Math.Max(best, filled);
        }
        return best;
    }

    private static bool Charged(Hud hud, int index)
    {
        // Each pip fades in from the bottom. Read only the top of the emblem.
        int light = 0;
        for (int x = 770; x <= 788; x++)
        for (int y = 386; y <= 391; y++)
        {
            var (r, g, b) = hud.Color(x + 26 * index, y);
            int low = Math.Min(r, Math.Min(g, b));
            if (low > 166 && Math.Max(r, Math.Max(g, b)) - low < 38) light++;
        }
        return light >= 18;
    }

    private static int PortraitX(int slot) => 498 + 148 * (slot - 1);

    internal static DuelBattle? ReadReplacement(Frame frame, IReadOnlyList<TextHit> words,
        Func<string, string, bool> matches, Layout? layout = null)
    {
        var labels = words.Where(word => matches("duelReplace", word.Text)).ToArray();
        if (layout is { } battle && (battle.Offsets.Length == 0 || labels.Length > 0) &&
            Replacement(battle.Hand, battle.Field.ScoreLead()) is { } panel) return panel;
        if (labels.Length == 0) return null;

        // The two instructions above and below the portraits are 260 HUD units apart.
        // They survive even if the hand and score strip are hidden or cropped out.
        if (labels.Length >= 2)
        {
            var upper = labels.MinBy(hit => hit.Bounds.Y)!.Bounds.Center;
            var lower = labels.MaxBy(hit => hit.Bounds.Y)!.Bounds.Center;
            double scale = (lower.Y - upper.Y) / 260d;
            int center = (upper.X + lower.X) / 2;
            if (scale > 0 && Math.Abs(upper.X - lower.X) < 25 * scale)
            {
                var hand = new Hud(frame, scale, center, upper.Y - 413 * scale);
                foreach (int height in ReferenceHeights)
                {
                    var field = new Hud(frame, scale, center, upper.Y + (307 - height) * scale);
                    if (field.ScoreVisible(frame.Content.Right)) return Replacement(hand, field.ScoreLead());
                }
                if (Replacement(hand, 0) is { } cropped) return cropped;
            }
        }
        foreach (int height in ReferenceHeights)
        {
            double scale = frame.Content.Height / (double)height;
            var field = new Hud(frame, scale, frame.Content.Center.X, frame.Content.Y);
            var hand = new Hud(frame, scale, frame.Content.Center.X, frame.Content.Bottom - 720 * scale);
            if (Replacement(hand, field.ScoreLead()) is { } found) return found;
        }
        return null;
    }

    private static DuelBattle? Replacement(Hud hand, int lead)
    {
        int visible = 0, slot = 0, lowest = int.MaxValue;
        for (int i = 1; i <= 3; i++)
        {
            int health = Ring(hand, i);
            if (health <= 0) continue;
            visible++;
            if (health < lowest) (slot, lowest) = (i, health);
        }
        if (visible < 2) return null;
        if (visible != 3) slot = 0;
        Pixel? point = slot > 0 && DuelField.Vulnerable(lead, lowest, 36) ? hand.Point(PortraitX(slot), 561) : null;
        return new(3, 0, null, default, slot, point, false)
        {
            ReplacementOpen = true, Advantage = lead > 0, ScoreDelta = lead, RingCount = visible,
            MinHealthPercent = (int)Math.Round(lowest * 100d / 36)
        };
    }

    private static int Ring(Hud hud, int slot)
    {
        int arcs = 0, track = 0;
        for (int i = 0; i < 36; i++)
        {
            double angle = i * Math.PI / 18;
            var (r, g, b) = hud.Color(PortraitX(slot) + 59 * Math.Sin(angle), 561 - 59 * Math.Cos(angle));
            if (b > 50 && b > 1.5 * r && b > 1.16 * g && g > 1.3 * r) arcs++;
            else if (r is > 12 and < 100 && Math.Abs(r - g) < 20 && Math.Abs(r - b) < 25) track++;
        }
        return arcs + track >= 30 ? arcs : 0;
    }
}
