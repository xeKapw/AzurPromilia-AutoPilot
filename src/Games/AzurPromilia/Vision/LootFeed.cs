using System.Numerics;
using System.Text;
using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

public enum LootKind { Material, Currency, Essence }
public sealed record LootItem(string Name, int Count, LootKind Kind);

// Bounds and a coarse occupancy mask only. No pixels survive the current frame.
public readonly record struct LootRow(PixelRect Bounds, ulong Ink, ulong Tail)
{
    public bool Resembles(LootRow other) =>
        Math.Abs(Bounds.Width - other.Bounds.Width) <= Math.Max(3, Bounds.Height / 5) &&
        BitOperations.PopCount(Ink ^ other.Ink) <= 3 && BitOperations.PopCount(Tail ^ other.Tail) <= 4;

    public bool SettledSince(LootRow other) =>
        Math.Abs(Bounds.Center.Y - other.Bounds.Center.Y) <= Math.Max(1, Bounds.Height / 12) &&
        Math.Abs(Bounds.Width - other.Bounds.Width) <= Math.Max(3, Bounds.Height / 4) &&
        BitOperations.PopCount(Ink ^ other.Ink) <= 12;
}

public static class LootFeed
{
    public static PixelRect Band(PixelRect content)
    {
        int Px(int v) => (int)Math.Round(v * content.Height / 1080d);
        return new PixelRect(content.X + Px(74), content.Y + Px(638), Px(242), Px(128))
            .Intersect(content);
    }

    private static bool Bright(byte[] pixels, int p) =>
        Math.Max(Math.Max(pixels[p], pixels[p + 1]), pixels[p + 2]) >= 170;

    // Project the beginning of the name onto Y. Follow actual baselines through
    // the gaps between the three resting positions. Reject partial edge rows.
    public static int Rows(Frame frame, Span<LootRow> rows)
    {
        var area = Band(frame.Content);
        if (area.Height < 60 || area.Width < 110) return 0;
        int Px(int v) => (int)Math.Round(v * frame.Content.Height / 1080d);
        int start = -1, end = -1, count = 0;
        int left = area.X + Px(4), right = area.X + Px(50), gap = Px(4);
        int height = Px(24), min = Px(11), max = Px(23);
        for (int y = area.Y; y <= area.Bottom && count < Math.Min(3, rows.Length); y++)
        {
            if (y < area.Bottom)
            {
                int offset = y * frame.Stride;
                for (int x = left; x < right; x++)
                {
                    if (!Bright(frame.Pixels, offset + x * 4)) continue;
                    if (start < 0) start = y;
                    end = y;
                    break;
                }
            }
            if (start < 0 || y != area.Bottom && y - end <= gap) continue;
            int top = (start + end + 2) / 2 - height / 2;
            if (end - start + 1 >= min && end - start + 1 <= max &&
                top >= area.Y && top + height <= area.Bottom &&
                Find(frame, area with { Y = top, Height = height }) is { } row)
                rows[count++] = row;
            start = -1;
        }
        return count;
    }

    // A sliding count at the right edge has no item name at the left anchor.
    // Look for strokes, not particular glyphs. Trim background after the last digit.
    private static LootRow? Find(Frame frame, PixelRect slot)
    {
        int Px(int v) => (int)Math.Round(v * frame.Content.Height / 1080d);
        int first = -1, last = -1, count = 0, startInk = 0;
        int gap = Px(13), head = Px(26), margin = Px(6), lead = Px(12);
        ulong ink = 0, tail = 0;
        for (int x = 0; x < slot.Width; x++)
        {
            if (first < 0 ? x > lead : x - last > gap) break;
            int n = 0;
            for (int y = 0, p = slot.Y * frame.Stride + (slot.X + x) * 4; y < slot.Height; y++, p += frame.Stride)
            {
                if (!Bright(frame.Pixels, p)) continue;
                n++;
                if (x < 2 * slot.Height)
                    ink |= 1UL << (y * 8 / slot.Height * 8 + x * 4 / slot.Height);
                else if (x < 6 * slot.Height)
                    tail |= 1UL << (y * 4 / slot.Height * 16 + x * 4 / slot.Height - 8);
            }
            if (n == 0) continue;
            if (first < 0) first = x;
            if (x < head) startInk += n;
            count += n;
            last = x;
        }
        if (first < 0 || last < Px(45) || startInk < slot.Height ||
            startInk > head * slot.Height / 2 || count > (last + 1) * slot.Height * .45) return null;
        return new(slot with { Width = Math.Min(slot.Width, last + 1 + margin) }, ink, tail);
    }

    public static LootItem? Parse(TextHit hit, string[] currency, string[] essence)
    {
        if (!(hit.Score >= .90) || hit.Text.Length > 48) return null;
        string text = TextMatch.Compact(hit.Text.Normalize(NormalizationForm.FormKC));
        int marker = text.AsSpan().LastIndexOfAny('×', 'x', 'X');
        if (marker is < 2 or > 16 || text.Length - marker is < 2 or > 7) return null;
        string name = text[..marker];
        if (!name.All(c => c is >= '\u3400' and <= '\u9fff' or '·')) return null;
        int count = 0;
        foreach (char digit in text.AsSpan(marker + 1))
        {
            if (!char.IsAsciiDigit(digit)) return null;
            count = count * 10 + digit - '0';
        }
        if (count == 0) return null;
        return new(name, count, currency.Contains(name) ? LootKind.Currency :
            essence.Contains(name) ? LootKind.Essence : LootKind.Material);
    }
}

// One reader per pickup. Only inspect fresh frames, with no polling or catch-up loop.
public sealed class LootWindow
{
    private readonly List<LootRow> _before = [], _read = [];
    private readonly List<LootItem> _items = [];
    private readonly LootRow[] _previous = new LootRow[3];
    private long _next, _nextRead, _burstUntil, _lastContent, _priorAt, _source;
    private int _priorCount;
    private LootRow? _failed;
    private int _failures;
    private int _slow;
    public int Samples { get; private set; }
    public int Reads { get; private set; }
    public int Bursts { get; private set; }
    public int MaxReadMs { get; private set; }
    public int TotalReadMs { get; private set; }
    public int Limit => _slow >= 2 ? Math.Max(6, Reads) : 10;
    public IReadOnlyList<LootItem> Items => _items;

    public void Baseline(Frame frame)
    {
        _lastContent = frame.CapturedMs;
        Span<LootRow> rows = stackalloc LootRow[3];
        int count = LootFeed.Rows(frame, rows);
        for (int i = 0; i < count; i++) _before.Add(rows[i]);
    }

    public int Interval(long sinceAction, bool burst) =>
        burst ? (_slow >= 2 ? 90 : 60) : sinceAction is >= 2350 and <= 5800 ? (_slow >= 2 ? 220 : 180) : 360;

    public int Cooldown(int elapsed) => _slow >= 2
        ? Math.Clamp(6 * elapsed, 240, 1200)
        : Math.Clamp(4 * elapsed, 160, 900);

    private bool Stable(LootRow row)
    {
        for (int i = 0; i < _priorCount; i++)
            if (row.SettledSince(_previous[i])) return true;
        return false;
    }

    private static bool Seen(List<LootRow> entries, LootRow row)
    {
        foreach (var entry in entries)
            if (row.Resembles(entry)) return true;
        return false;
    }

    public LootRow? Next(Frame frame, long sinceAction)
    {
        long now = frame.CapturedMs;
        if (now < _next || Reads >= Limit) return null;
        Samples++;
        LootRow? best = null;
        double priority = double.MaxValue;
        Span<LootRow> rows = stackalloc LootRow[3];
        int count = LootFeed.Rows(frame, rows);
        bool pending = false;
        for (int i = 0; i < count; i++)
        {
            var row = rows[i];
            if (Seen(_before, row) || Seen(_read, row)) continue;
            // Reserve the last few calls for compact currency/essence lines.
            double width = row.Bounds.Width * 1080d / frame.Content.Height;
            if (Reads >= Limit - 2 && width > 112) continue;
            pending = true;
            if (now < _nextRead || frame.CaptureId != _source || now - _priorAt is < 40 or > 900 ||
                !Stable(row)) continue;
            // Prefer a short label with a three-digit quantity. Only OCR determines its identity.
            double rank = Math.Abs(width - 92);
            if (_failed is { } prior && row.Resembles(prior)) rank += 40;
            if (rank >= priority) continue;
            best = row;
            priority = rank;
        }
        _source = frame.CaptureId;
        _priorAt = now;
        rows[..count].CopyTo(_previous);
        _priorCount = count;
        if (count == 0 && now - _lastContent >= 600) _before.Clear();
        if (count > 0) _lastContent = now;
        if (pending && (_burstUntil == 0 || now >= _burstUntil + 400))
        {
            Bursts++;
            _burstUntil = now + 900;
        }
        _next = now + Interval(sinceAction, now < _burstUntil);
        return best;
    }

    public void Record(LootRow row, LootItem? item, long finished, int elapsed)
    {
        Reads++;
        MaxReadMs = Math.Max(MaxReadMs, elapsed);
        TotalReadMs += elapsed;
        // A single model cold start should not penalize subsequent warm reads.
        if (elapsed >= 40) _slow++;
        _nextRead = finished + Cooldown(elapsed);
        if (item == null)
        {
            _failures = _failed is { } prior && row.Resembles(prior) ? _failures + 1 : 1;
            _failed = row;
            if (_failures >= 3) _read.Add(row);
            return;
        }
        _read.Add(row);
        if (!_items.Exists(entry => entry.Name == item.Name)) _items.Add(item);
    }
}
