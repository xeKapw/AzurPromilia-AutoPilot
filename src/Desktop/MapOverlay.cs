using System.Windows;
using System.Windows.Input;
using CaptureMode = Apap.Core.CaptureMode;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Apap.Windows;
using RoutePlan = Apap.Games.AzurPromilia.RoutePlan;
using WikiMap = Apap.Games.AzurPromilia.WikiMap;
using OverlayEdge = Apap.Games.AzurPromilia.OverlayEdge;
using OverlayPin = Apap.Games.AzurPromilia.OverlayPin;

namespace Apap.Desktop;

internal sealed partial class MapOverlay(Workbench workspace) : FrameworkElement
{
    private readonly Window _window = new()
    {
        AllowsTransparency = true, WindowStyle = WindowStyle.None, ShowActivated = false,
        Background = Brushes.Transparent, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
        Topmost = true, Width = 1, Height = 1, Focusable = false
    };
    private nint _handle;
    private bool _excluded;
    private bool _through;
    private OverlaySample? _sample;
    private PixelRect _area, _client;
    private Point? _grab;
    private Pixel? _drag;
    private sealed class Cluster
    {
        public Point Center;
        public readonly List<OverlayPin> Pins = [];
    }
    private readonly Stack<Cluster> _spare = [];
    private readonly Dictionary<(int, int), Cluster> _grid = [];
    private readonly List<Cluster> _hits = [];
    private (OverlaySample Sample, Rect Area, bool Through)? _layout;
    private DrawingGroup? _pinLayer;
    private readonly Dictionary<(int, int), (Point Center, double Distance, OverlayPin Pin)> _edgeBins = [];
    private readonly List<(Point Center, double Distance, OverlayPin Pin)> _edgeOrder = [];
    private readonly Cluster _edgeIcon = new();
    private Pen _trackRing = new(Green, 2);
    private OverlayPin? _selected, _pressed;
    private Rect _confirm = Rect.Empty;
    private double _hitRadius;
    internal Task PendingSave { get; private set; } = Task.CompletedTask;
    private readonly MapGesture _gesture = new();
    private HwndSource? _source;

    private nint OnInput(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (_gesture.Changed(message, lParam))
        {
            workspace.MapMoved(_gesture.Dragging);
            if (_window.IsVisible) _window.Hide();
        }
        return 0;
    }

    private void StopWatching()
    {
        if (_gesture.Dragging) workspace.MapMoved(false);
        _gesture.Watch(_handle, 0);
    }

    internal void Attach(CancellationToken closing)
    {
        _window.Content = this;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
        timer.Tick += (_, _) =>
        {
            try
            {
                UpdateWindow();
                int interval = !workspace.DisplayOptions.Enabled ? 400 : _sample == null || _sample.View.Large ? 100 : 32;
                if (timer.Interval.TotalMilliseconds != interval) timer.Interval = TimeSpan.FromMilliseconds(interval);
            }
            catch (Exception e) { timer.Stop(); StopWatching(); _window.Hide(); workspace.NoteFault(e); }
        };
        timer.Start();
        closing.Register(() =>
        {
            timer.Stop();
            StopWatching();
            _source?.RemoveHook(OnInput);
            _picker?.Close();
            _window.Close();
        });
    }

    private void UpdateWindow()
    {
        var next = workspace.Sample;
        var options = workspace.DisplayOptions;
        bool? pickerAutomating = _picker != null && options.Enabled ? workspace.Automating : null;
        if (_picker != null && (!options.Enabled || pickerAutomating == true)) _picker.Close();
        if (!options.Enabled || next == null || next.Capture != workspace.Capture ||
            next.Options.IsSusuProfile != options.IsSusuProfile || (next.View.Large && workspace.Patrolling) ||
            OverlayWindow.Bounds(next.Window) is not { } client || client.Width != next.Width || client.Height != next.Height ||
            Math.Min(client.Width, client.Height) < 120 || (!next.View.Large && !options.Mini))
        {
            StopWatching();
            if (_window.IsVisible) _window.Hide();
            ClearCommunity();
            _layout = null;
            _pinLayer = null;
            if (!options.Enabled && (_spriteSource != null || _hits.Count != 0))
            {
                _settingsDrawing = null;
                _settingsKey = default;
                _controls.Clear();
                _sprites.Clear();
                _spriteSource = null;
                _hits.Clear();
                _grid.Clear();
            }
            _selected = _pressed = null;
            _drawer = false;
            _sample = null;
            return;
        }
        if (_handle == 0)
        {
            _handle = new WindowInteropHelper(_window).EnsureHandle();
            _source = HwndSource.FromHwnd(_handle);
            _source?.AddHook(OnInput);
            _excluded = OverlayWindow.Prepare(_handle);
        }
        if (!_excluded && next.Source == CaptureMode.Dxgi) { StopWatching(); _window.Hide(); return; }
        _client = client;
        bool large = next.View.Large;
        bool automating = pickerAutomating ?? workspace.Automating;
        bool through = automating || (!large && options.Locked);
        if (large && options.Large && !through)
        {
            bool wasDragging = _gesture.Dragging;
            _gesture.Watch(_handle, next.Window);
            if (wasDragging != _gesture.Dragging) workspace.MapMoved(_gesture.Dragging);
        }
        else StopWatching();
        if (_gesture.Released()) workspace.MapMoved(false);
        if (large && (_gesture.Dragging || next.Gesture != workspace.GestureUntil))
        {
            if (_window.IsVisible) _window.Hide();
            return;
        }
        if (!large || through) { _selected = _pressed = null; _drawer = false; }
        if (IsMouseCaptured && (large != (_sample?.View.Large == true) || through)) ReleaseMouseCapture();
        // Keep the compass inside the overlay even on small game windows.
        int inset = Math.Min(40, next.Content.Height * 40 / 1080);
        var area = new PixelRect(client.X + inset, client.Y + inset, client.Width - 2 * inset, client.Height - 2 * inset);
        if (!large)
        {
            int size = Math.Min(options.Size, Math.Min(client.Width, client.Height) - 40);
            int left = Math.Clamp(_drag?.X ?? options.Left, 0, client.Width - size);
            int bottom = Math.Clamp(_drag?.Y ?? options.Bottom, 0, client.Height - size);
            area = new(client.X + left, client.Bottom - bottom - size, size, size);
        }
        if (!_window.IsVisible || area != _area || _through != through || (_sample?.View.Large == true) != large)
        {
            _area = area;
            // Layered windows pass zero-alpha pixels through; only the painted map pins are interactive.
            _through = through;
            OverlayWindow.Place(_handle, area, through);
            if (!_window.IsVisible) { _window.Show(); OverlayWindow.Place(_handle, area, through); }
            Cursor = through ? null : large ? Cursors.Hand : Cursors.SizeAll;
            InvalidateVisual();
        }
        if (Edge.Brush != DesktopTheme.Brush("Stroke"))
        {
            Edge = new(DesktopTheme.Brush("Stroke"), 1);
            _trackRing = new(Green, 2);
            _settingsDrawing = null;
            _glyphs.Clear();
            InvalidateVisual();
        }
        if (UpdateCommunity(next, large || automating)) InvalidateVisual();
        if (ReferenceEquals(_sample, next)) return;
        if (_sample?.Japanese != next.Japanese || _selected?.Wiki is { } point &&
            _sample?.WikiMarks != next.WikiMarks && next.WikiMarks?.Contains(point.Id) != _selected.Done)
            _selected = _pressed = null;
        _sample = next;
        InvalidateVisual();
    }

    private Point Local(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        return new(p.X * _area.Width / ActualWidth, p.Y * _area.Height / ActualHeight);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (workspace.Automating) return;
        if (_sample?.View.Large == true)
        {
            e.Handled = true;
            if (!PendingSave.IsCompleted) return;
            var p = Local(e);
            if (ClickSettings(p)) return;
            if (_selected != null && _confirm.Contains(p))
            {
                if (CaptureMouse()) _pressed = _selected;
                return;
            }
            var hit = _hits.FindLast(h => (h.Center - p).Length <= _hitRadius);
            int index = hit == null || _selected == null ? 0 : hit.Pins.IndexOf(_selected) + 1;
            _selected = hit != null && index < hit.Pins.Count ? hit.Pins[index] : null;
            _confirm = Rect.Empty;
            InvalidateVisual();
            return;
        }
        if (_sample?.View.Large == false && !workspace.DisplayOptions.Locked && CaptureMouse())
        {
            var p = PointToScreen(e.GetPosition(this));
            _grab = new(p.X - _area.X, p.Y - _area.Y);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_grab is not { } grab || !IsMouseCaptured) return;
        var p = PointToScreen(e.GetPosition(this));
        _drag = new((int)(p.X - grab.X - _client.X), (int)(_client.Bottom - p.Y + grab.Y - _area.Height));
        UpdateWindow();
    }

    private async Task CollectPin(OverlayPin pin)
    {
        try
        {
            if (_sample is not { } sample) return;
            if (await Task.Run(() => workspace.CollectPin(pin, sample))) _selected = null;
        }
        catch (Exception error) { workspace.NoteFault(error); }
        finally { InvalidateVisual(); }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_pressed is { } pin)
        {
            e.Handled = true;
            ReleaseMouseCapture();
            if (_selected != pin || !_confirm.Contains(Local(e))) return;
            PendingSave = CollectPin(pin);
            return;
        }
        if (_drag != null)
        {
            try { workspace.SaveOverlay(workspace.DisplayOptions, offset: new(_area.X - _client.X, _client.Bottom - _area.Bottom)); }
            catch (Exception error) { workspace.NoteFault(error); }
        }
        ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { _grab = null; _drag = null; _pressed = null; }

    private readonly Dictionary<string, BitmapSource?> _icons = [];

    private BitmapSource? DiscoveryIcon(string name)
    {
        if (_icons.TryGetValue(name, out var cached)) return cached;
        try
        {
            if (workspace.IconPath(name) is { } path)
            {
                using var image = OpenCvSharp.Cv2.ImDecode(File.ReadAllBytes(path), OpenCvSharp.ImreadModes.Unchanged);
                if (!image.Empty() && image.Channels() is 3 or 4)
                {
                    var format = image.Channels() == 4 ? PixelFormats.Bgra32 : PixelFormats.Bgr24;
                    int stride = (int)image.Step();
                    var icon = BitmapSource.Create(image.Width, image.Height, 96, 96, format, null,
                        image.Data, stride * image.Height, stride);
                    icon.Freeze();
                    return _icons[name] = icon;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OpenCvSharp.OpenCVException)
        {
            workspace.NoteFault(e);
        }
        return _icons[name] = null;
    }
    private static readonly Geometry Arrow = Geometry.Parse("M0,-14 L10,10 0,6 -10,10Z");
    private static readonly Pen Outline = new(Brushes.White, 1.5);
    private static readonly Brush EggEdge = new SolidColorBrush(Color.FromRgb(17, 179, 167));
    private static readonly Brush SpecialEdge = new SolidColorBrush(Color.FromRgb(244, 157, 36));
    private static readonly Brush Ink = new SolidColorBrush(Color.FromArgb(224, 18, 38, 48));
    private static readonly Brush RejoinArea = new SolidColorBrush(Color.FromArgb(100, 255, 255, 255));
    private static readonly Brush Play = new SolidColorBrush(Color.FromRgb(128, 83, 193));
    private static readonly Brush Creature = new SolidColorBrush(Color.FromRgb(202, 62, 115));
    private static readonly Typeface Font = new("Microsoft YaHei UI");
    private readonly Dictionary<(string, double, Brush), DrawingImage> _glyphs = [];
    private readonly Dictionary<(Brush, double), Pen> _borders = [];

    private FormattedText Text(string text, double size, Brush color) => new(text,
        System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Font, size, color,
        VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void Glyph(DrawingContext dc, Point center, string value, double size, Brush color)
    {
        var key = (value, size, color);
        if (!_glyphs.TryGetValue(key, out var image))
        {
            if (_glyphs.Count > 256) _glyphs.Clear();
            var drawing = new DrawingGroup();
            using (var ctx = drawing.Open()) ctx.DrawText(Text(value, size, color), default);
            image = new(drawing);
            image.Freeze();
            _glyphs[key] = image;
        }
        dc.DrawImage(image, new Rect(center.X - image.Width / 2, center.Y - image.Height / 2, image.Width, image.Height));
    }

    private static Brush Category(string layer) => layer switch
    {
        "discovery.egg" => EggEdge,
        "kibo" or "refresh_egg" or "fixed_egg" => Creature,
        "challenge" or "kibo_puzzle" or "repair" or "altar_part" or "other_play" => Play,
        _ => SpecialEdge
    };

    private readonly Dictionary<(string Layer, bool Done, string[]? Pets), DrawingImage> _sprites = [];
    private object? _spriteSource;
    private double _spriteSize;

    private void DrawCluster(DrawingContext dc, Cluster group, double size, bool mini)
    {
        var item = _selected != null && group.Pins.Contains(_selected) ? _selected : group.Pins[0];
        var center = group.Center;
        var key = (item.Layer, item.Done, item.Wiki?.Pets);
        if (!_sprites.TryGetValue(key, out var sprite))
        {
            if (_sprites.Count >= 512) _sprites.Clear();
            var drawing = new DrawingGroup();
            using (var ctx = drawing.Open()) DrawPin(ctx, item, size);
            sprite = new(drawing);
            sprite.Freeze();
            _sprites[key] = sprite;
        }
        dc.DrawImage(sprite, new Rect(center.X - size / 2, center.Y - size / 2, size, size));
        if (item.Scan is { } scan && (scan.Detail.StartsWith("discovery.estimate|", StringComparison.Ordinal) ||
            scan.Detail.StartsWith("discovery.patrolSite|", StringComparison.Ordinal)))
            dc.DrawEllipse(null, EstimateRing, center, size / 2 + 2, size / 2 + 2);
        if (!mini && group.Pins.Count > 1)
        {
            double r = (size - Math.Max(1.5, size / 14)) / 2;
            var badge = new Point(center.X + r * .62, center.Y - r * .62);
            double b = Math.Max(7, size * .27);
            dc.DrawEllipse(Ink, null, badge, b, b);
            Glyph(dc, badge, group.Pins.Count > 99 ? "99+" : group.Pins.Count.ToString(), b * 1.12, Brushes.White);
        }
    }

    private void DrawPin(DrawingContext dc, OverlayPin item, double size)
    {
        var center = new Point(size / 2, size / 2);
        bool egg = item.Layer is "discovery.egg" or "refresh_egg" or "fixed_egg";
        var edge = item.Done ? Brushes.Gray : Category(item.Layer);
        if (!_borders.TryGetValue((edge, size), out var border))
        {
            if (_borders.Count > 64) _borders.Clear();
            border = new Pen(edge, Math.Max(1.5, size / 14));
            border.Freeze();
            _borders[(edge, size)] = border;
        }
        double r = (size - border.Thickness) / 2;
        dc.DrawEllipse(Brushes.White, border, center, r, r);
        if (item.Wiki != null && _sample?.Icons is { } icons && icons.TryGetValue(WikiMap.Icon(item.Layer), out var original))
        {
            double d = size * .61;
            dc.DrawEllipse(edge, null, center, r, r);
            if (item.Done) dc.PushOpacity(.45);
            if (item.Wiki.Pets is { Length: > 0 } pets)
            {
                d = 2 * r - border.Thickness;
                dc.PushClip(new EllipseGeometry(center, d / 2, d / 2));
                for (int i = 0; i < pets.Length; i++)
                {
                    int columns = pets.Length == 3 && i == 2 ? 1 : Math.Min(pets.Length, 2);
                    double width = d / columns, height = pets.Length > 2 ? d / 2 : d;
                    var tile = new Rect(center.X - d / 2 + i % columns * width, center.Y - d / 2 + i / 2 * height, width, height);
                    dc.PushClip(new RectangleGeometry(tile));
                    double side = Math.Max(width, height);
                    dc.DrawImage(icons.GetValueOrDefault(pets[i], original), new Rect(tile.X + (width - side) / 2, tile.Y + (height - side) / 2, side, side));
                    dc.Pop();
                }
                dc.Pop();
            }
            else
            {
                double scale = d / Math.Max(original.PixelWidth, original.PixelHeight);
                double width = original.PixelWidth * scale, height = original.PixelHeight * scale;
                dc.DrawImage(original, new Rect(center.X - width / 2, center.Y - height / 2, width, height));
            }
            if (item.Done) { dc.Pop(); Glyph(dc, center, "✓", size * .56, Ink); }
        }
        else if (item.Scan != null || item.Egg || item.Layer == "discovery.special")
        {
            if (DiscoveryIcon(egg ? "egg.webp" : "special.webp") is { } icon)
            {
                double height = size * .72, width = height * icon.PixelWidth / icon.PixelHeight;
                dc.DrawImage(icon, new Rect(center.X - width / 2, center.Y - height / 2, width, height));
            }
        }
    }

    private static readonly Pen EstimateRing = new(Brushes.Gold, 2) { DashStyle = DashStyles.Dash };
    private static readonly Pen PlannedLine = new(Brushes.Gold, 2.5) { DashStyle = DashStyles.Dash };
    private static readonly Pen ActualLine = new(Brushes.Cyan, 2.5);
    private static readonly Pen LeashRing = new(Brushes.Orange, 1.5);
    private static readonly Apap.Games.AzurPromilia.Farm.FarmSettings FightRanges = new();
    private static readonly Pen Shadow = new(Ink, 4.5);

    private readonly StrokeCache _planStroke = new(), _trailStroke = new();
    private sealed class StrokeCache
    {
        private object? _source;
        private double _scale, _width;
        private WorldPoint _origin;
        private StreamGeometry? _geometry;

        public void Draw(DrawingContext dc, object source, Pen pen, WorldPoint center, double width, double scale)
        {
            double dx = (center.X - _origin.X) * scale, dy = (center.Y - _origin.Y) * scale;
            if (!ReferenceEquals(_source, source) || scale != _scale || width != _width || Math.Max(Math.Abs(dx), Math.Abs(dy)) > width / 4)
            {
                _origin = center;
                _scale = scale;
                _width = width;
                _source = source;
                _geometry = Build(source, center, width, scale);
                dx = dy = 0;
            }
            if (_geometry == null) return;
            dc.PushTransform(new TranslateTransform(width / 2 - dx, width / 2 - dy));
            dc.DrawGeometry(null, Shadow, _geometry);
            dc.DrawGeometry(null, pen, _geometry);
            dc.Pop();
        }

        private static StreamGeometry? Build(object source, WorldPoint center, double width, double scale)
        {
            var geometry = new StreamGeometry();
            double limit = (width * .75 + 6) / scale;
            bool any = false;
            Point LocalPoint(WorldPoint p) => new((p.X - center.X) * scale, (p.Y - center.Y) * scale);
            void Stroke(StreamGeometryContext path, WorldPoint[] points, bool measured)
            {
                bool start = true;
                for (int i = 1; i < points.Length; i++)
                {
                    var a = points[i - 1];
                    var b = points[i];
                    if (Math.Min(a.X, b.X) > center.X + limit || Math.Max(a.X, b.X) < center.X - limit ||
                        Math.Min(a.Y, b.Y) > center.Y + limit || Math.Max(a.Y, b.Y) < center.Y - limit ||
                        measured && a.DistanceTo(b) > 40) { start = true; continue; }
                    if (start) path.BeginFigure(LocalPoint(a), false, false);
                    path.LineTo(LocalPoint(b), true, true);
                    any = true;
                    start = false;
                }
            }
            using (var path = geometry.Open())
            {
                if (source is RoutePlan plan)
                {
                    foreach (var leg in plan.Legs)
                        if (!leg.Gap) Stroke(path, leg.Path, false);
                }
                else Stroke(path, (WorldPoint[])source, true);
            }
            if (!any) return null;
            geometry.Freeze();
            return geometry;
        }
    }

    private void DrawLines(DrawingContext dc, OverlaySample s, WorldPoint center, double width)
    {
        double scale = width / s.Options.Range;
        if (s.Susu is { } layer) DrawSusuLines(dc, layer, center, width, scale);
        if (s.RejoinAreas is { Length: > 0 } areas)
        {
            Point Local(WorldPoint p) => new(width / 2 + (p.X - center.X) * scale, width / 2 + (p.Y - center.Y) * scale);
            for (int i = 1; i < areas.Length; i += 2)
                dc.DrawRectangle(RejoinArea, null, new Rect(Local(areas[i - 1]), Local(areas[i])));
        }
        if (s.Plan != null) _planStroke.Draw(dc, s.Plan, PlannedLine, center, width, scale);
        if (s.CombatStops is { } stops)
        {
            double radius = FightRanges.MaxLeashM * scale;
            foreach (var stop in stops)
            {
                var point = new Point(width / 2 + (stop.X - center.X) * scale, width / 2 + (stop.Y - center.Y) * scale);
                if (point.X < -radius || point.X > width + radius || point.Y < -radius || point.Y > width + radius) continue;
                dc.DrawEllipse(null, LeashRing, point, radius, radius);
                dc.DrawEllipse(Brushes.Orange, Outline, point, 3, 3);
            }
        }
        if (s.Trail != null) _trailStroke.Draw(dc, s.Trail, ActualLine, center, width, scale);
        if (s.Target is { } target) dc.DrawEllipse(Brushes.Gold, Outline,
            new(width / 2 + (target.X - center.X) * scale, width / 2 + (target.Y - center.Y) * scale), 5, 5);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_sample is not { } s || _area.Width == 0) return;
        double w = _area.Width, h = _area.Height;
        var rect = new Rect(0, 0, w, h);
        var view = s.View;
        bool mini = !view.Large;
        double radius = mini ? 24 : 32;
        dc.PushTransform(new ScaleTransform(ActualWidth / w, ActualHeight / h));
        dc.PushClip(new RectangleGeometry(rect, radius, radius));
        if (mini && view.Dim) dc.PushOpacity(.6);
        if (mini)
        {
            dc.PushOpacity(s.Options.Opacity / 100.0);
            dc.DrawRectangle(Ink, null, rect);
            if (s.Terrain != null && view.Player is { } playerCenter)
            {
                var origin = s.TerrainCenter ?? playerCenter;
                double edge = w * s.Terrain.PixelWidth / s.Options.Size;
                double x = (w - edge) / 2 + (origin.X - playerCenter.X) * w / s.Options.Range;
                double y = (h - edge) / 2 + (origin.Y - playerCenter.Y) * h / s.Options.Range;
                dc.DrawImage(s.Terrain, new Rect(x, y, edge, edge));
            }
            dc.Pop();
            if (view.Player is { } here)
            {
                DrawCommunity(dc, here, (int)w, s.Options.Range);
                DrawLines(dc, s, here, w);
            }
            dc.DrawRoundedRectangle(null, new Pen(Ink, 6), rect, radius, radius);
            dc.DrawRoundedRectangle(null, Outline, new Rect(2, 2, w - 4, h - 4), radius, radius);
        }
        double right = view.Detail ? Math.Clamp(view.Map!.Viewport.Right - (_area.X - _client.X), 0, w) : w;
        if (view.Detail) dc.PushClip(new RectangleGeometry(new Rect(0, 0, right, h)));
        double size = mini ? 32 * Math.Clamp(w / 420, .6, 1) : s.Options.Icon;
        _hitRadius = size / 2;
        if (_spriteSize != size || !ReferenceEquals(_spriteSource, s.Icons))
        {
            _sprites.Clear();
            _spriteSize = size;
            _spriteSource = s.Icons;
        }
        _confirm = Rect.Empty;
        bool showPins = mini || !view.SettingsOnly && workspace.DisplayOptions.Large;
        if (!showPins) _selected = null;
        if (mini || !showPins || _layout is not { } cached || !ReferenceEquals(cached.Sample, s) ||
            cached.Area != rect || cached.Through != _through)
        {
            LayoutPins(s, rect, size, right, radius, mini, showPins);
            _layout = !mini && showPins ? (s, rect, _through) : null;
            _pinLayer = null;
        }
        // Keep the projected hit list on selection. Only a selected cluster can change its representative.
        if (!mini && showPins && _selected == null)
        {
            if (_pinLayer == null)
            {
                var layer = new DrawingGroup();
                using (var ctx = layer.Open())
                    foreach (var group in _hits) DrawCluster(ctx, group, size, false);
                layer.Freeze();
                _pinLayer = layer;
            }
            dc.DrawDrawing(_pinLayer);
        }
        else foreach (var group in _hits) DrawCluster(dc, group, size, mini);
        if (_edgeBins.Count > 0) DrawTracked(dc, size);
        if (mini) DrawNearest(dc, s, w, size);
        if (mini && s.Susu != null && view.Player != null) DrawSusuMarkers(dc, size);
        DrawDetails(dc, s, w, h, right);
        if (view.Detail) dc.Pop();
        if (!mini && !_through) DrawSettings(dc, w, h, s);
        if (mini && view.Dim) dc.Pop();
        dc.Pop(); dc.Pop();
    }

    private void LayoutPins(OverlaySample s, Rect rect, double size, double right, double radius, bool mini, bool showPins)
    {
        var view = s.View;
        double w = rect.Width, h = rect.Height;
        foreach (var old in _hits)
        {
            old.Pins.Clear();
            if (_spare.Count < 2048) _spare.Push(old);
        }
        _hits.Clear();
        _grid.Clear();
        _edgeBins.Clear();
        _edgeOrder.Clear();
        var gear = mini ? default : GearCenter(s.Content);
        double gearRadius = 28 + size * .65, spacing = size * .92;
        if (!showPins) return;
        foreach (var item in s.Pins)
        {
            double x, y;
            if (view.Map != null)
            {
                var p = view.Map.Project(item.Position);
                x = p.X - (_area.X - _client.X);
                y = p.Y - (_area.Y - _client.Y);
            }
            else if (view.Player is { } player)
            {
                x = w / 2 + (item.Position.X - player.X) * w / s.Options.Range;
                y = h / 2 + (item.Position.Y - player.Y) * h / s.Options.Range;
                if (mini && !item.Done && s.Options.TrackedLayers is { Length: > 0 } tracked && Array.IndexOf(tracked, item.Layer) >= 0 &&
                    OverlayEdge.Project(x - w / 2, y - h / 2, w, size / 2 + 7, radius) is { } edge)
                {
                    var at = new Point(w / 2 + edge.X, h / 2 + edge.Y);
                    var bin = ((int)(at.X / size), (int)(at.Y / size));
                    double distance = (x - w / 2) * (x - w / 2) + (y - h / 2) * (y - h / 2);
                    if (!_edgeBins.TryGetValue(bin, out var prior) || distance < prior.Distance)
                        _edgeBins[bin] = (at, distance, item);
                    continue;
                }
            }
            else break;
            if (!rect.Contains(x, y) || x >= right) continue;
            var center = new Point(x, y);
            if (!mini && !_through && (center - gear).LengthSquared < gearRadius * gearRadius) continue;
            int col = (int)(x / size), row = (int)(y / size);
            Cluster? nearby = null;
            for (int i = col - 1; i <= col + 1 && nearby == null; i++)
                for (int j = row - 1; j <= row + 1; j++)
                    if (_grid.TryGetValue((i, j), out var group) && (group.Center - center).LengthSquared < spacing * spacing)
                    { nearby = group; break; }
            if (nearby != null)
            {
                if (!mini) nearby.Pins.Add(item);
                continue;
            }
            var cluster = _spare.Count == 0 ? new Cluster() : _spare.Pop();
            cluster.Center = center;
            cluster.Pins.Add(item);
            _hits.Add(_grid[(col, row)] = cluster);
        }
    }

    private void DrawDetails(DrawingContext dc, OverlaySample s, double w, double h, double right)
    {
        var view = s.View;
        bool mini = !view.Large;
        if (!mini && _selected != null)
        {
            int index = _hits.FindIndex(hit => hit.Pins.Contains(_selected));
            if (index < 0 || right < 120 || h < 100) _selected = null;
            else
            {
                var group = _hits[index];
                var p = group.Center;
                var wiki = _selected.Wiki;
                string title = wiki?.Name ?? Program.Text(_selected.Layer == "discovery.egg" ? "hud.egg" : "hud.special");
                string detail = wiki == null ? Program.Text("hud.scans") : Program.Text("hud.layer." + wiki.Layer) + " · Wiki";
                if (group.Pins.Count > 1) detail += $"  {group.Pins.IndexOf(_selected) + 1}/{group.Pins.Count} " + Program.Text("hud.next");
                bool hint = !string.IsNullOrWhiteSpace(wiki?.Hint) && h > 320;
                double width = Math.Min(252, right - 16), height = hint ? 134 : 96;
                double left = Math.Clamp(p.X - width / 2, 8, right - width - 8);
                double top = p.Y - _hitRadius - height - 8;
                if (top < 8) top = Math.Min(h - height, p.Y + _hitRadius + 8);
                dc.DrawRoundedRectangle(Paper, Edge, new(left, top, width, height), 12, 12);
                void Line(string value, double offset, double font, int lines = 1)
                {
                    var text = Text(value, font, Fore);
                    text.MaxTextWidth = width - 24;
                    text.MaxLineCount = lines;
                    text.Trimming = TextTrimming.CharacterEllipsis;
                    dc.DrawText(text, new(left + 12, top + offset));
                }
                Line(title, 7, 15);
                Line(detail, 31, 12);
                if (hint) Line(wiki!.Hint, 50, 12, 2);
                _confirm = new(left + 8, top + height - 40, width - 16, 32);
                dc.DrawRoundedRectangle(Primary, null, _confirm, 8, 8);
                Glyph(dc, new(left + width / 2, _confirm.Y + 16), Program.Text(_selected.Done ? "hud.undo" : "hud.collected"), 14, OnPrimary);
            }
        }
        if (mini)
        {
            dc.PushTransform(new TranslateTransform(w / 2, h / 2));
            if (view.Player == null)
            {
                var label = new FormattedText(Program.Text("nav.searching"), System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), 14, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(label, new Point(-label.Width / 2, -label.Height / 2));
            }
            else if (view.Heading is { } angle)
            {
                dc.PushTransform(new RotateTransform(angle));
                dc.DrawGeometry(Brushes.White, new Pen(Ink, 2), Arrow);
                dc.Pop();
            }
            else dc.DrawEllipse(Brushes.DeepSkyBlue, Outline, default, 6, 6);
            dc.Pop();
        }
    }

    private static readonly Pen NearestLine = new(Brushes.White, 2) { DashStyle = DashStyles.Dash };
    private static readonly Pen NearestShadow = new(Ink, 4) { DashStyle = DashStyles.Dash };
    private static readonly Brush TeleportBlue = new SolidColorBrush(Color.FromRgb(71, 173, 255));

    private void DrawNearest(DrawingContext dc, OverlaySample sample, double width, double size)
    {
        if (sample.View is not { Player: { } player, Located: true, Dim: false }) return;
        var mode = Text(Program.Text("hud.target." + sample.Options.TargetMode), 12, Brushes.White);
        dc.DrawRoundedRectangle(Ink, null, new Rect(8, 8, mode.Width + 12, mode.Height + 4), 5, 5);
        dc.DrawText(mode, new Point(14, 10));
        if (sample.Nearest is not { } pin) return;
        double dx = (pin.Position.X - player.X) * width / sample.Options.Range;
        double dy = (pin.Position.Y - player.Y) * width / sample.Options.Range;
        var edge = OverlayEdge.Project(dx, dy, width, size / 2 + 7, 24);
        var center = new Point(width / 2, width / 2);
        var end = new Point(center.X + (edge?.X ?? dx), center.Y + (edge?.Y ?? dy));
        dc.DrawLine(NearestShadow, center, end);
        dc.DrawLine(NearestLine, center, end);
        _edgeIcon.Center = end;
        _edgeIcon.Pins.Add(pin);
        dc.DrawEllipse(Brushes.White, _trackRing, end, size / 2 + 2, size / 2 + 2);
        DrawCluster(dc, _edgeIcon, size, true);
        _edgeIcon.Pins.Clear();
        if (edge == null && !sample.PreferTeleport) return;
        string distance = edge != null ? player.DistanceTo(pin.Position).ToString("0") + Program.Text("hud.meters") : "";
        string hint = sample.PreferTeleport ? Program.Text("hud.teleportHint") : "";
        var label = Text(distance + hint, 12, Brushes.White);
        if (hint.Length > 0)
        {
            label.SetForegroundBrush(TeleportBlue, distance.Length, hint.Length);
            label.SetFontWeight(FontWeights.Bold, distance.Length, hint.Length);
        }
        var at = center + (end - center) * .58;
        double left = Math.Clamp(at.X - label.Width / 2, 8, width - label.Width - 8);
        double top = Math.Clamp(at.Y - label.Height / 2, 8, width - label.Height - 8);
        dc.DrawRoundedRectangle(Ink, null, new Rect(left - 3, top - 2, label.Width + 6, label.Height + 4), 4, 4);
        dc.DrawText(label, new Point(left, top));
    }

    private void DrawTracked(DrawingContext dc, double size)
    {
        foreach (var candidate in _edgeBins.Values) _edgeOrder.Add(candidate);
        _edgeOrder.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        double spacing = size + 5;
        int used = 0;
        for (int i = 0; i < _edgeOrder.Count; i++)
        {
            var candidate = _edgeOrder[i];
            var p = candidate.Center;
            bool overlap = false;
            for (int j = 0; j < used; j++)
                if ((_edgeOrder[j].Center - p).LengthSquared < spacing * spacing) { overlap = true; break; }
            int col = (int)(p.X / size), row = (int)(p.Y / size);
            for (int x = col - 2; x <= col + 2 && !overlap; x++)
                for (int y = row - 2; y <= row + 2; y++)
                    if (_grid.TryGetValue((x, y), out var pin) && (pin.Center - p).LengthSquared < spacing * spacing)
                    { overlap = true; break; }
            if (overlap) continue;
            _edgeOrder[used++] = candidate;
            _edgeIcon.Center = p;
            _edgeIcon.Pins.Add(candidate.Pin);
            dc.DrawEllipse(Brushes.White, _trackRing, p, size / 2 + 2, size / 2 + 2);
            DrawCluster(dc, _edgeIcon, size, true);
            _edgeIcon.Pins.Clear();
        }
    }
}
