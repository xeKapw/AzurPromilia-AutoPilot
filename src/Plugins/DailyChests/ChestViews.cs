using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.DailyChests;

public sealed partial class ChestHandoffController
{
    internal Func<Guid, int, Frame, bool>? CaptureView { get; init; }
    private ChestViewSet? _viewSet;
    private bool _missedSweep, _viewSettled;
    private int _viewIndex, _viewTurns, _viewCount;
    private long _viewsUntil;

    private HandoffStepResult BeginViews(RunContext run, ChestOutcome outcome)
    {
        run.Release();
        ClearWait();
        ResetTouchdownState();
        _dashing = false;
        _outcome = outcome;
        _stage = HandoffStage.CaptureViews;
        _viewSet = new(Guid.NewGuid(), 0);
        _viewIndex = _viewTurns = _viewCount = 0;
        _viewSettled = false;
        _ready = run.NowMs + _options.SweepWindowSettleMs;
        _viewsUntil = run.NowMs + 18000;
        run.Stage("dailyChests.viewsBegin", _spec.ChestId);
        return Pending;
    }

    // Only reached after the handoff's foreground-world, capture freshness and boss checks.
    // A missing view never changes the verdict or skips normal flight recovery.
    private HandoffStepResult Photograph(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        if (scene.InCombat) return EndViews(run);
        if (!_game.Foreground || !_game.IsCurrent(frame)) return Pending;
        if (scene.CameraDeg is not double heading || !double.IsFinite(heading))
        {
            Locate(frame, scene, run, cancel);
            _viewSettled = false;
            _ready = run.NowMs + _options.TurnSettleMs;
            return Pending;
        }

        // Atlas angles are clockwise from north. Visit E, S, W, N.
        int direction = (_viewIndex + 1) % 4;
        double delta = Geometry.Turn(heading, direction * 90);
        if (Math.Abs(delta) > _options.AimToleranceDeg)
        {
            _viewSettled = false;
            int limit = ChestFlightMath.EffectiveTurnBudget(_options.InitialSweepMaxTurns,
                _viewIndex == 0 ? 180 : 90, _turn.PixelsPerDegree);
            if (_viewTurns++ < limit)
                return Turn(run, delta, _options.SweepWindowSettleMs);
        }
        else if (!_viewSettled)
        {
            // The first reading can be mouse integration while the camera is still turning.
            _viewSettled = true;
            _ready = run.NowMs + _options.TurnSettleMs;
            return Pending;
        }
        else
        {
            cancel.ThrowIfCancellationRequested();
            var views = _viewSet!;
            if (CaptureView!(views.Id, direction, frame))
            {
                if (!_course.Visual) _viewSet = views with { Estimated = views.Estimated | (1 << direction) };
                _viewCount++;
            }
        }
        _viewTurns = 0;
        _viewSettled = false;
        if (++_viewIndex == 4) return EndViews(run);
        return Pending;
    }

    private HandoffStepResult EndViews(RunContext run)
    {
        run.Stage("dailyChests.viewsEnd", $"{_spec.ChestId} {_viewCount}/4");
        return Exit(run, _outcome! with
        {
            Views = _viewCount == 0 ? null : _viewSet,
            ElapsedSeconds = (run.NowMs - _start) / 1000.0
        });
    }
}
