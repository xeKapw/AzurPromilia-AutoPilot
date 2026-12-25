using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.Patrol;

public sealed record ExploreOptions(bool Locate, bool Scan, bool Rotate, int Radius = 60);

// Interactive map controls share the engine lease. This activity has no scheduled completion
// and must never drive page navigation, close overlays, or restart the game.
public sealed class Exploration(Settings settings, GameAssets assets, ReadText readText,
    Func<DeviceStatus> device, ExploreOptions initial) : IActivity
{
    public static readonly PluginSpec Spec = new("explore", "task.explore", "1.0.0", ["locate", "scan", "rotate"]);
    public string Label => Spec.NameKey;
    public string MapId => assets.Atlas.Id;
    public int Count => 0;
    public volatile ExploreOptions Options = initial;

    private readonly PositionContinuity _position = new();
    private readonly PatrolRotation _rotation = new(true, settings.SwitchSeconds, settings.PartyKeys);
    private readonly Queue<WorldPoint> _coverage = new();
    private WorldPoint[]? _coverageSnapshot;
    private WorldPoint? _lastScan;
    private DateOnly _scanDay;
    private int _scanRadius;
    private GameVision? _vision;
    private MapLocator? _locator;
    private PatrolScanner? _scanner;
    private long _capture, _sequence = -1;
    private string? _previousPage;

    public WorldPoint[] Coverage()
    {
        lock (_coverage) return _coverageSnapshot ??= _coverage.ToArray();
    }

    public void Reset(long releasedAt)
    {
        _position.Reset();
        _scanner?.Reset();
        _sequence = -1;
        _previousPage = null;
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        var mode = Options;
        int radius = mode.Radius == 90 ? 90 : 60;
        var status = device();
        if (frame == null || status.CaptureId != frame.CaptureId)
        {
            if (_sequence != -1) Reset(run.NowMs);
            run.Update(new(status.State));
            return StepResult.Continue;
        }
        if (frame.CaptureId != _capture)
        {
            Reset(run.NowMs);
            _capture = frame.CaptureId;
            run.Stage("task.explore", $"locate={mode.Locate} scan={mode.Scan} rotate={mode.Rotate}");
        }
        if (_sequence == frame.Sequence) return StepResult.Continue;
        _sequence = frame.Sequence;
        _vision ??= new GameVision(assets.VisualRoot, settings.GameLocale, readText, assets.ModelRoot,
            assets.Pages, settings.OcrEngine);
        var scene = await _vision.ObserveAsync(frame, _previousPage, null, cancel).ConfigureAwait(false);
        _previousPage = scene.Page;
        cancel.ThrowIfCancellationRequested();
        if (scene is not { Page: "ap.world", Overlay: null, MiniMap: not null, InCombat: false })
        {
            if (_position.Position != null)
            {
                _position.Reset();
                _scanner?.Reset();
            }
            run.Update(new("explore.world", scene.Page, scene.Overlay ?? "",
                PageCapture: frame.CaptureId, PageMs: frame.CapturedMs, PageSource: frame.Source));
            return StepResult.Continue;
        }

        MiniFix? fix = null;
        if (mode.Locate || mode.Scan)
        {
            _locator ??= assets.OpenLocator(settings);
            fix = _locator.LocateMini(frame, scene, _position.Position, _position.Wide, cancel);
        }
        cancel.ThrowIfCancellationRequested();
        status = device();
        if (status.CaptureId != frame.CaptureId) return StepResult.Continue;
        var live = new ProgressView("task.explore", scene.Page, HeadingDeg: scene.HeadingDeg, CameraDeg: scene.CameraDeg,
            Mounted: scene.Mounted, Flying: scene.Flying, PageCapture: frame.CaptureId, PageMs: frame.CapturedMs,
            PageSource: frame.Source);
        if (mode.Locate || mode.Scan)
        {
            var check = _position.Check(scene, frame.CapturedMs, _capture, 0, fix,
                settings.MoveMetersPerSecond, _rotation.MapGrace(run.NowMs));
            if (check == PositionCheck.Accept && _position.Position is { } point)
            {
                if (mode.Scan && _scanner?.Disabled == true) live = live with { Status = "discovery.disabled" };
                var score = fix!.Score;
                bool scanned = mode.Scan && !_rotation.LightEffect(frame.CapturedMs) && Scan(frame, scene, point, run, score, radius);
                run.Measure(point, score, live, scanned ? radius : 0);
            }
            else
            {
                run.Update(live with { Status = fix?.Ambiguous == true ? "nav.ambiguous" : "nav.searching" });
                if (check == PositionCheck.Relocate)
                {
                    _position.RecheckAfterMap();
                    _scanner?.Reset();
                }
            }
        }
        else run.Update(live with { Status = status.Foreground ? "task.explore" : "device.focus" });

        cancel.ThrowIfCancellationRequested();
        if (mode.Rotate && device().Foreground)
            _rotation.Refresh(run, scene.FrameId, mode.Scan && _scanner is { Disabled: false } ? radius : 0);
        return StepResult.Continue;
    }

    private bool Scan(Frame frame, Scene scene, WorldPoint point, RunContext run, double score, int radius)
    {
        _scanner ??= new PatrolScanner(assets.Atlas, 1 / settings.MiniPixelsPerMeter,
            assets.ModelRoot, settings.ReviewMeters, exploring: true, read: readText, locale: settings.GameLocale);
        _scanner.Scan(frame, scene, point, run, score);
        if (_scanner.ScannedFrame != frame.Sequence) return false;
        var day = GameDay.Today;
        if (_scanDay == day && _scanRadius == radius && _lastScan is { } last && point.DistanceTo(last) < 6) return false;
        lock (_coverage)
        {
            if (_scanDay != day || _scanRadius != radius) _coverage.Clear();
            if (_coverage.Count >= 1024) _coverage.Dequeue();
            _coverage.Enqueue(point);
            _coverageSnapshot = null;
        }
        (_lastScan, _scanDay, _scanRadius) = (point, day, radius);
        return true;
    }

    public void Dispose()
    {
        try { _scanner?.Dispose(); }
        finally
        {
            _locator?.Dispose();
            _vision?.Dispose();
        }
    }
}
