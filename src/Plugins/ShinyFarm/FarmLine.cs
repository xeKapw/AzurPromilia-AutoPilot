using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Farm;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.ShinyFarm;

/// <summary>
/// One farm line, run as part of a <see cref="FarmBatch"/>. The first point of the route is where its
/// teleport lands. Every stop after it is cleared of mobs and every pass is flown over. With protection
/// enabled, a confirmed find holds the line until resolved or the next game day.
/// </summary>
internal sealed class FarmLine : IActivity
{
    private readonly GameSession _game;
    private readonly RunJournal _journal;
    private readonly Route _route;
    private readonly string _version;
    private readonly bool _held;
    private readonly FarmEngine? _engine;
    private readonly MixedLine? _mixed;
    private bool _checked, _missingPicture;
    private Func<bool>? _saveFind;
    private string? _savedOrigin;
    private Task<bool>? _saving;
    private Positioning? _returning;

    public string Label => _route.Name;
    public string MapId => _route.MapId;
    /// <summary>A held line has nothing to do, so it has no goals to count.</summary>
    public int Count => _held ? 0 : Goals(_route);
    internal static int Goals(Route route) => route.Purpose == RoutePurpose.Mixed
        ? route.Points.Length : Math.Max(0, route.Points.Length - 1);
    /// <summary>Goals the line dealt with. One that gave up leaves the rest uncounted.</summary>
    public int Reached => _mixed?.Reached ?? _engine?.Index ?? 0;
    public bool FindSaved { get; private set; }
    public bool RetryFromStart { get; private set; }
    public bool FlightFailed { get; private set; }
    public bool CombatStalled => _engine?.CombatStalled == true || _game.BattleError is "farmShiny.searchFrozen" or "farm.timeout";
    public int SkipStations => _mixed?.VisitedThrough ?? Reached;
    public string? PartialReason => _mixed is { UnverifiedBosses: > 0 } ? "farm.bossUnconfirmed"
        : _mixed is { Skipped: > 0 } ? "nav.gap" : null;
    public (WorldPoint Pin, int Slots)? HealingRetry { get; private set; }
    /// <summary>Whether the line left its start. One that gave up before that did nothing.</summary>
    public bool Departed => _mixed?.Departed ?? _engine is { Departed: true };

    /// <param name="onCleared">Centre and monotonic deadline for the map overlay.</param>
    /// <param name="goalOffset">Where this line's goals start counting among the lines of a batch.</param>
    /// <exception cref="DataError">The route needs its start and at least one point after it.</exception>
    public FarmLine(Route route, string version, GameSession game, RunJournal journal, FarmShots shots,
        AtlasInfo atlas, Func<GameSession, Route, int, GroundTravel, SweepCircuit?, IActivity> station,
        StationCooldowns cooldowns, Action<WorldPoint, long> onCleared,
        int goalOffset = 0, (WorldPoint Pin, int Slots)? healing = null, bool lastLine = false, int skipStations = 0)
    {
        _route = route;
        _version = version;
        _game = game;
        _journal = journal;
        // A held line is skipped every time. Its engine is never built.
        if (route.FindAction != "off" && journal.OpenLines(FarmBatch.Id).Contains(route.Id))
        {
            _held = true;
            return;
        }
        var position = route.Purpose == RoutePurpose.Mixed ? new Positioning(game) : null;
        var engine = _engine = new FarmEngine(game, route, position)
        { GoalOffset = goalOffset, SkipStations = skipStations };
        if (position != null)
        {
            try { _mixed = new(game, route, atlas, position, engine, station, cooldowns, onCleared, healing, lastLine); }
            catch { engine.Dispose(); throw; }
        }
        engine.SpecialFound += (frame, hit, at) =>
        {
            // Input is already released. AdvanceAsync keeps the frame alive until this write finishes.
            _saving = Task.Run(() =>
            {
                string picture = shots.Keep(frame, FarmShots.Found);
                _missingPicture = picture.Length == 0;
                _saveFind = () => _journal.FoundSpecial(FarmBatch.Id, route.Id, DiscoveryVision.Special,
                    hit.Channel, at, picture, route.MapId, (origin, id) =>
                    {
                        _savedOrigin = origin;
                        game.OnFarmFind?.Invoke(new(id, route.MapId, route.FindAction,
                            hit.Channel == "farmShiny.hit.screen" ? "screen" : "minimap"));
                    });
                return _saveFind();
            });
        };
        // A failed mount is only worth a picture while the developer option is on.
        engine.MountFailure += frame =>
        {
            if (game.Settings.Developer) shots.Keep(frame, FarmShots.Mount);
        };
        // A mixed station may have many search vertices. MixedLine publishes
        // its single centre event only after the corresponding evidence passes.
        if (_mixed == null) engine.SpotCleared += at =>
        {
            _journal.NoteCleared(FarmBatch.Id, route.Id, at, game.Farming.RunId);
            if (cooldowns.IntervalSec > 0)
                onCleared(at, Environment.TickCount64 + cooldowns.IntervalSec * 1000L);
        };
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (_returning != null) return await ReturnAsync(_returning, frame, run, cancel).ConfigureAwait(false);
        // Continuing a find review advances the batch without reopening this station.
        if (FindSaved) return StepResult.Done;
        if (!_checked)
        {
            _checked = true;
            if (_held)
            {
                run.Stage(run.Live with { Status = "farmShiny.avoided" }, _route.Name);
                return StepResult.Done;
            }
            _game.Farming.Start(run, _route, _version);
        }
        FarmStep step = FarmStep.Shiny;
        if (_saving == null && _saveFind == null)
        {
            try
            {
                step = _mixed != null ? await _mixed.Step(frame, run, cancel).ConfigureAwait(false)
                    : await _engine!.Step(frame, run, cancel).ConfigureAwait(false);
            }
            catch
            {
                if (_saving != null) await _saving.ConfigureAwait(false);
                throw;
            }
            // The session can report a find during ordinary combat or a movement command.
            // Keep this frame alive until its picture and hold are durably recorded.
            if (_saving != null) step = FarmStep.Shiny;
        }
        switch (step)
        {
            case FarmStep.FlightFailed:
                run.Release();
                FlightFailed = true;
                return StepResult.Unavailable;
            case FarmStep.RestartLine:
                if (_game.FallenParty != 0)
                {
                    var here = _game.FallenAt ?? _route.Points[Reached].Position;
                    if (_game.HealingPin(_route, here) is not { } pin) return run.Unavailable("farm.noHealingPin");
                    HealingRetry = (pin, _game.FallenParty);
                }
                RetryFromStart = true;
                return StepResult.Continue;
            case FarmStep.Running:
                return StepResult.Continue;
            case FarmStep.Review:
                if (run.Live.Status is not ("farmRecord.teamStuck" or "farm.bossMapInterrupted") &&
                    !run.Live.Status.StartsWith("nav.returnManual", StringComparison.Ordinal))
                    run.Status("farmShiny.reviewHud");
                return StepResult.Review;
            case FarmStep.Shiny:
                bool saved = await (_saving ?? Task.Run(_saveFind!)).ConfigureAwait(false);
                _saving = null;
                if (_missingPicture) run.Warn("farmShiny.pictureFailed");
                if (!saved)
                {
                    run.Status("storage.writeFailed");
                    return StepResult.Review;
                }
                FindSaved = true;
                if (_savedOrigin != null) _game.Farming.Found(_savedOrigin);
                _saveFind = null;
                run.Release();
                run.Stage(run.Live with { Status = "farmShiny.lineHeld", WaitUntilMs = 0, Target = null,
                    Prediction = null, Rejoin = null }, _route.Name);
                if (_route.FindAction != "pause") return StepResult.Done;
                var start = _route.Points[0];
                if (start.Teleport == null) return ReviewFind(run, "farmShiny.findManual");
                // Only the teleport owns input from here on. Never run the start's station actions.
                _game.EndStation();
                _game.Reset();
                _returning = new Positioning(_game);
                _returning.Reset(start.Teleport, departure: start, requireTeleport: true,
                    landingToleranceM: Math.Max(start.Radius, 24));
                run.Stage(run.Live with { Status = "farmShiny.findReturn", Target = start.Position }, _route.Name);
                return StepResult.Continue;
            case FarmStep.Done:
                if (PartialReason is { } incomplete)
                {
                    run.Fail(incomplete, $"boss={_mixed?.UnverifiedBosses} skipped={_mixed?.Skipped}");
                    return StepResult.Partial;
                }
                if (_mixed == null) run.Stage("farmShiny.summary", $"{_engine!.SpotsCleared}/{_engine.SpotsSkipped}");
                else run.Stage("farmShiny.mixedDone", $"{Reached}/{Count}");
                return StepResult.Done;
            default:
                run.Release();
                run.Warn("farmShiny.lineFailed");
                return StepResult.Unavailable;
        }
    }

    private async ValueTask<StepResult> ReturnAsync(Positioning position, Frame? frame, RunContext run, CancellationToken cancel)
    {
        var scene = await _game.ObserveAsync(frame, run, cancel, position: position).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (_game.BlockedReason is { } blocked)
            return ReviewFind(run, "farmShiny.findReturnFailed", blocked);
        if (scene == null || frame == null || !_game.IsCurrent(frame)) return StepResult.Continue;
        var state = position.Observe(frame, scene, run, cancel);
        if (state == LocationState.Observing) return StepResult.Continue;
        return state == LocationState.Measured && position.Teleported
            ? ReviewFind(run, "farmShiny.findReview")
            : ReviewFind(run, "farmShiny.findReturnFailed", position.AnchorAttempts);
    }

    private StepResult ReviewFind(RunContext run, string status, string detail = "")
    {
        _returning = null;
        run.Release();
        run.Stage(run.Live with { Status = status, Target = null }, detail);
        return StepResult.Review;
    }

    public void Reset(long releasedAt) => Interrupt(releasedAt, false);
    public void Resume(long releasedAt) => Interrupt(releasedAt, true);

    private void Interrupt(long releasedAt, bool resume)
    {
        if (FindSaved)
        {
            _game.Reset();
            return;
        }
        _engine?.Interrupt(releasedAt);
        if (_mixed != null) _mixed.Reset(releasedAt, resume);
        else _game.Reset();
    }

    public void Finish(string outcome) => _game.Farming.End(outcome);

    public void Dispose()
    {
        _mixed?.Dispose();
        _engine?.Dispose();
        _game.Dispose();
    }
}
