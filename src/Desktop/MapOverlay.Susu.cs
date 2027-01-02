using System.Windows;
using System.Windows.Media;
using Apap.Games.AzurPromilia;

namespace Apap.Desktop;

internal sealed partial class MapOverlay
{
    private readonly Dictionary<string, (Pen Solid, Pen Dashed)> _susuStrokes = [];
    private readonly Pen _susuDashShadow = SusuDash(Ink, 4.5);
    private readonly Pen _dotBorder = new(Ink, 1.5);
    private readonly List<(Point At, bool Transfer, Pen Stroke)> _routeDots = [];

    private void DrawSusuLines(DrawingContext dc, SusuLayer layer, WorldPoint center, double width, double scale)
    {
        _routeDots.Clear();
        double half = width / 2;
        bool targetVisible = false;
        double nearest = double.MaxValue;
        Point bearing = default;
        Brush? direction = null;
        foreach (var (leg, color) in layer.Legs)
        {
            if (!_susuStrokes.TryGetValue(color, out var strokes))
            {
                var brush = (Brush)new BrushConverter().ConvertFromInvariantString(color)!;
                strokes = (new Pen(brush, 2.5), SusuDash(brush, 2.5));
                strokes.Solid.Freeze();
                _susuStrokes.Add(color, strokes);
            }
            Point previous = default;
            for (int i = 0; i < leg.Length; i++)
            {
                var point = leg[i];
                var pos = point.Position(layer.Atlas);
                double dx = (pos.X - center.X) * scale, dy = (pos.Y - center.Y) * scale;
                var at = new Point(half + dx, half + dy);
                if (i > 0) DrawSusuLine(dc, previous, at, strokes.Solid, width);
                previous = at;
                if (point.Exit is { } exit)
                {
                    previous = Screen(exit);
                    DrawSusuLine(dc, at, previous, strokes.Dashed, width, dashed: true);
                }
                if (point.Branches is { } branches)
                    foreach (var branch in branches)
                        DrawSusuLine(dc, at, Screen(branch), strokes.Dashed, width, dashed: true);
                bool transfer = point.Number == 0;
                if (!transfer && dx * dx + dy * dy < nearest)
                {
                    nearest = dx * dx + dy * dy;
                    bearing = new(dx, dy);
                    direction = strokes.Solid.Brush;
                }
                if (OverlayEdge.Project(dx, dy, width, 7, 24) != null) continue;
                if (!transfer) targetVisible = true;
                _routeDots.Add((at, transfer, strokes.Solid));
            }
        }
        // A visible transfer is a departure point. Keep the bearing until a target comes into view.
        if (!targetVisible && direction != null && OverlayEdge.Project(bearing.X, bearing.Y, width, 14, 24) is { } edge)
        {
            var tip = new Point(half + edge.X, half + edge.Y);
            dc.DrawEllipse(Ink, Outline, tip, 9, 9);
            dc.DrawEllipse(direction, null, tip, 6, 6);
        }

        Point Screen(SusuPosition p)
        {
            var pos = p.Position(layer.Atlas);
            return new(half + (pos.X - center.X) * scale, half + (pos.Y - center.Y) * scale);
        }
    }

    private void DrawSusuMarkers(DrawingContext dc, double pinSize)
    {
        foreach (var (at, transfer, stroke) in _routeDots)
        {
            if (transfer)
            {
                dc.DrawEllipse(TeleportBlue, Outline, at, 6, 6);
                dc.DrawEllipse(Brushes.White, null, at, 2, 2);
            }
            else if (SusuPinAt(at) is { } pin)
            {
                double radius = pinSize / 2 + 1.5;
                dc.DrawEllipse(null, Shadow, pin, radius, radius);
                dc.DrawEllipse(null, stroke, pin, radius, radius);
            }
            else dc.DrawEllipse(stroke.Brush, _dotBorder, at, 4, 4);
        }
    }

    private Point? SusuPinAt(Point at)
    {
        foreach (var group in _hits)
            if ((group.Center - at).LengthSquared <= 16) return group.Center;
        return null;
    }

    private static Pen SusuDash(Brush brush, double width)
    {
        // WPF scales the dash lengths by the pen width. Keep both strokes aligned.
        var pen = new Pen(brush, width) { DashStyle = new DashStyle([8 / width, 5 / width], 0) };
        pen.Freeze();
        return pen;
    }

    private void DrawSusuLine(DrawingContext dc, Point start, Point end, Pen pen, double width, bool dashed = false)
    {
        if (Math.Max(start.X, end.X) < 0 || Math.Min(start.X, end.X) > width ||
            Math.Max(start.Y, end.Y) < 0 || Math.Min(start.Y, end.Y) > width) return;
        dc.DrawLine(dashed ? _susuDashShadow : Shadow, start, end);
        dc.DrawLine(pen, start, end);
        if (dashed) return;
        var line = end - start;
        // Place the chevron on the visible part of long legs, inside the rounded border.
        double first = 0, last = 1;
        void Clip(double origin, double delta)
        {
            const double inset = 12;
            if (delta == 0) return;
            double a = (inset - origin) / delta, b = (width - inset - origin) / delta;
            first = Math.Max(first, Math.Min(a, b));
            last = Math.Min(last, Math.Max(a, b));
        }
        Clip(start.X, line.X);
        Clip(start.Y, line.Y);
        if ((last - first) * line.Length < 30) return;
        var tip = start + line * (first + (last - first) * .65);
        line.Normalize();
        var normal = new Vector(-line.Y, line.X);
        var left = tip - line * 7 + normal * 5;
        var right = tip - line * 7 - normal * 5;
        dc.DrawLine(Shadow, left, tip);
        dc.DrawLine(Shadow, right, tip);
        dc.DrawLine(pen, left, tip);
        dc.DrawLine(pen, right, tip);
    }
}
