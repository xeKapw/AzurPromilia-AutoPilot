using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

// Owned by one visit to one catalogue site. A confirmed post-fight read
// becomes the next baseline only while camping at that same site.
public sealed class BossMapCheck(KiboSite site)
{
    private enum Phase { Open, Select, Detail, Close, Idle }
    private Phase _phase;
    private readonly DateOnly _day = GameDay.Today;
    private int? _before, _sample;
    private int _attempt, _closes, _pan, _inputRevision;
    private long _started, _sent, _lastFrame = -1, _capture, _nextRead;
    private Pixel? _projection;
    private bool _matched, _conflict, _option;
    public long DurationMs { get; private set; }
    public bool Pending => _phase != Phase.Idle;
    public bool Reviewing { get; private set; }
    public bool Exhausted => _day == GameDay.Today && _before == 0;
    public bool HasBaseline => _before > 0;
    public bool Conflicting { get; private set; }

    internal void Review()
    {
        Reviewing = true;
        _phase = Phase.Open;
        _started = _sent = _nextRead = DurationMs = 0;
        _attempt = _closes = _pan = 0;
        _projection = null;
        _sample = null;
        _matched = _conflict = _option = false;
    }

    private ChallengeResult Finish(RunContext run, string reason, bool interrupted = false)
    {
        int? value = _matched ? _sample : null;
        DurationMs = _started == 0 ? 0 : run.NowMs - _started;
        var today = GameDay.Today;
        var result = interrupted ? ChallengeResult.Interrupted :
            _conflict || today != _day ? ChallengeResult.Conflict :
            Reviewing ? BossChallenges.Compare(_before, value, _day, today) :
            value == 0 ? ChallengeResult.Exhausted : value.HasValue ? ChallengeResult.Ready : ChallengeResult.Unreadable;
        Conflicting = result == ChallengeResult.Conflict;
        run.Log.Add("farm.bossMapResult",
            $"{site.Label} before={_before} read={value} result={result} reason={reason} elapsed={DurationMs}ms");
        if (interrupted) run.Status("farm.bossMapInterrupted");
        _before = result is ChallengeResult.Ready or ChallengeResult.Exhausted or ChallengeResult.Kill or
            ChallengeResult.Unchanged ? value : null;
        _phase = Phase.Idle;
        Reviewing = false;
        return result;
    }

    public async ValueTask<ChallengeResult> StepAsync(GameSession game, Frame? frame, RunContext run, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Pending) throw new InvalidOperationException("farm.bossMap");
        if (game.Locator == null || game.Settings.GameLocale is not ("zh-CN" or "zh-TW"))
            return Finish(run, "unsupported");
        if (_phase == Phase.Open && GameDay.Today != _day) return Finish(run, "day");
        if (_started == 0)
        {
            _started = run.NowMs;
            _inputRevision = run.InputRevision;
            run.Release();
            run.Stage(run.Live with { Status = "farm.bossMap" },
                $"{site.Label} after={Reviewing} x={site.X:F1} y={site.Y:F1}");
        }
        if (_inputRevision != run.InputRevision) return Finish(run, "input", interrupted: true);
        if (run.NowMs - _started > 14000) return Finish(run, "timeout", interrupted: true);
        if (frame != null && (frame.Sequence == _lastFrame || frame.CapturedMs < _nextRead)) return ChallengeResult.Waiting;
        int continuity = game.Discontinuity;
        var scene = await game.ObserveAsync(frame, run, token, bossMapDetail: _phase == Phase.Detail).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (game.Discontinuity != continuity) return Finish(run, "interrupted", interrupted: true);
        if (scene == null || frame == null || !game.IsCurrent(frame) || scene.FrameId != frame.Sequence ||
            frame.CapturedMs < _sent) return ChallengeResult.Waiting;
        if (!game.Foreground && game.Settings.Device.Input?.Click == InputChannel.SendInput)
            return Finish(run, "focus", interrupted: true);
        if (_capture != 0 && _capture != frame.CaptureId) return Finish(run, "capture", interrupted: true);
        _capture = frame.CaptureId;
        _lastFrame = frame.Sequence;
        long now = run.NowMs;
        if (scene.Hits.ContainsKey("danger") || scene.Layers.Any(x => x is not ("ap.teleport" or "ap.marker")))
            return scene.Overlay == "ap.unknown" ? ChallengeResult.Waiting : Finish(run, "overlay", interrupted: true);
        if (scene is { Page: "ap.world", MiniMap: not null, Overlay: null })
        {
            if (_phase == Phase.Close) return Finish(run, "world");
            if (_phase != Phase.Open)
                return now - _sent < 2200 ? ChallengeResult.Waiting : Finish(run, "not-open");
            game.Key(run, scene, "map", 800);
            _sent = run.NowMs;
            _phase = Phase.Select;
            return ChallengeResult.Waiting;
        }
        if (scene.Page is not ("ap.map" or "ap.region") || scene.MiniMap != null)
            return ChallengeResult.Waiting;
        if (_phase == Phase.Open) return Finish(run, "unexpected-map", interrupted: true);
        if (OverlayRegion.Overview(scene.Hits.Keys) || OverlayRegion.WrongRegion(scene.Hits.Keys, game.TargetMap))
        {
            _conflict = true;
            _phase = Phase.Close;
        }
        if (now - _started > 10000) _phase = Phase.Close;
        if (_phase == Phase.Detail)
        {
            _nextRead = frame.CapturedMs + 180;
            if (scene.Challenges is { } row)
            {
                if (!row.Matches(site.Label))
                {
                    run.Log.Add("farm.bossMapMismatch", $"{site.Label} read={row.Name}");
                    _conflict = true;
                    _phase = Phase.Close;
                }
                else if (_sample == row.Remaining)
                {
                    _matched = true;
                    _phase = Phase.Close;
                }
                else
                {
                    _sample = row.Remaining;
                    return ChallengeResult.Waiting;
                }
            }
            else if (!_option && scene.Overlay == null &&
                BossChallenges.Option(scene.Interactions, site.Label) is { } option)
            {
                game.Act(run, scene, new(InputKind.Click, From: option.Bounds.Center), 550);
                _sent = run.NowMs;
                _option = true;
                return ChallengeResult.Waiting;
            }
            else if (now - _sent < 1600) return ChallengeResult.Waiting;
            else
            {
                _sample = null;
                _phase = _attempt < 3 && scene.Interactions.Length == 0 && !_option ? Phase.Select : Phase.Close;
                if (_phase == Phase.Select && (scene.Overlay != null || scene.Hits.ContainsKey("customMarker")))
                {
                    game.Key(run, scene, "menu", 650);
                    _sent = run.NowMs;
                    return ChallengeResult.Waiting;
                }
            }
        }
        if (_phase == Phase.Select && scene.Overlay == null && !scene.Hits.ContainsKey("customMarker"))
            return Select(game, frame, scene, run, token);
        _phase = Phase.Close;
        if (++_closes > 3) return Finish(run, "close", interrupted: true);
        game.Key(run, scene, "menu", 650);
        _sent = run.NowMs;
        return ChallengeResult.Waiting;
    }

    private ChallengeResult Select(GameSession game, Frame frame, Scene scene, RunContext run, CancellationToken token)
    {
        var fix = game.ReadMap(frame, scene, token);
        token.ThrowIfCancellationRequested();
        if (fix is not { Inliers: >= 10 } || !game.IsCurrent(frame))
        {
            _projection = null;
            return ChallengeResult.Waiting;
        }
        var target = fix.Project(new(site.X, site.Y));
        var box = frame.Content;
        int margin = box.Height / 5;
        // Stay clear of map tools, zoom slider and the entire right panel.
        var safe = new PixelRect(box.X + margin, box.Y + margin, box.Width - margin - box.Height / 2,
            box.Height - 2 * margin).Intersect(fix.Viewport);
        if (!safe.Contains(target))
        {
            _projection = null;
            if (safe.Width < 80 || safe.Height < 80 || ++_pan > 2) _phase = Phase.Close;
            else
            {
                var (start, end) = Geometry.MapPan(safe, target);
                game.Act(run, scene, new(InputKind.Drag, DurationMs: 320, From: start, To: end), 900);
                _sent = run.NowMs;
            }
            return ChallengeResult.Waiting;
        }
        var previous = _projection;
        _projection = target;
        if (previous is not { } prior || !Geometry.Settled(prior, target, box.Height)) return ChallengeResult.Waiting;
        if (Geometry.MapSelection(target, safe, box.Height, _attempt) is not { } hit)
        {
            _phase = Phase.Close;
            return ChallengeResult.Waiting;
        }
        game.Act(run, scene, new(InputKind.Click, From: hit), 550);
        _sent = run.NowMs;
        _attempt++;
        _phase = Phase.Detail;
        _projection = null;
        run.Log.Add("farm.bossMapSelect", $"{site.Label} try={_attempt} click={hit.X},{hit.Y} inliers={fix.Inliers}");
        return ChallengeResult.Waiting;
    }
}
