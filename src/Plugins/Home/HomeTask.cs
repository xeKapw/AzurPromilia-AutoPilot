using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.Home;

public sealed partial class HomeTask(GameSession game, Job job, HomeSchedule schedule, HomeBuildings buildings,
    Action<int, DateTimeOffset, bool> armVisit) : IActivity
{
    public static bool Accepts(Job job) => string.IsNullOrEmpty(job.RouteId) && !job.Resume &&
        MillOrder.ValidMode(job) &&
        (job.Plugin == "hatch" && (!job.Loop || job.Rounds == 1) || job.Plugin == "mill" && job.Recipe is >= 0 and < 7 && job.Quantity is >= 0 and <= 99 &&
            job.IntervalSec is >= 0 and <= 86400 && (!job.Loop || job.Rounds == 1) &&
            (job.Recipes == null || job.Recipes.Length is >= 1 and <= 7 && job.Recipes.All(i => i is >= 0 and < 7) &&
                job.Recipes.Distinct().Count() == job.Recipes.Length));

    public int Actions => _hatch ? 0 : _completed;
    private readonly QueueTime _queue = new();
    private enum Phase { Search, Enter, Inspect, Select, Quality, Quantity, RefreshQuality, Card, Result, Verify, Leave, Return, Wait, SettleQueue, Measure, Sleep }
    private Phase _phase;
    private readonly HashSet<string> _visited = [];
    private readonly bool _hatch = job.Plugin == "hatch";
    private readonly MillOrder _order = new(job.Recipes ?? [job.Recipe]);
    private int _completed, _claimAttempts;
    private bool _monitoring;
    private long _nextBasketProbe;
    private bool _refreshRetry;
    private string? _originalQuality;
    private int _qualityClicks;
    private bool _probeMinimum, _probeTail, _tailBatch;
    private long? _shortageFrame;
    private int Recipe => _order.Current ?? throw new InvalidOperationException();
    private int _continuity, _buildings, _scrolls, _stationary, _egg, _idle, _change, _submits, _claims;
    private int _expected, _lastFree = -1;
    private long _lastObservation = -1;
    private string? _lastList;
    private int _topAttempts;
    private long _deadline;
    private bool _partial;
    public string Label => "ap." + job.Plugin;
    public int Count => _hatch ? 3 : 1;

    public void Reset(long releasedAt)
    {
        game.Reset();
        if (_phase == Phase.Sleep) return;
        Recheck();
        if (_phase != Phase.Wait) _deadline = 0;
    }

    private void Recheck()
    {
        _order.ResetEvidence();
        _shortageFrame = null;
        _lastObservation = _lastFree = -1;
        if (_phase == Phase.Card) _phase = Phase.Verify;
        // Re-read the slots before selecting again. Never replay a pending submission or card confirmation.
        if (_phase is Phase.Select or Phase.Quality or Phase.Quantity or Phase.Inspect or Phase.Measure)
        {
            _egg = 0;
            _phase = Phase.Enter;
        }
    }

    private void Next(Phase phase, RunContext run, int timeout = 9000)
    {
        _phase = phase;
        if (phase == Phase.RefreshQuality)
        {
            _refreshRetry = false;
            if (job.MillUntilEmpty) timeout = 3500;
        }
        _lastFree = -1;
        _deadline = run.NowMs + timeout;
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        if (!_started || _phase == Phase.Sleep)
        {
            if (_started && DateTimeOffset.UtcNow < _wake) return StepResult.Continue;
            BeginVisit(run);
            if (_phase == Phase.Sleep) return StepResult.Continue;
        }
        if (_deadline == 0) _deadline = run.NowMs + 60000;
        if (_phase == Phase.Wait)
        {
            if (run.NowMs < _deadline)
            {
                if (!job.MillUntilEmpty || frame == null || run.NowMs < _nextBasketProbe) return StepResult.Continue;
                _nextBasketProbe = run.NowMs + 400;
                // A basket only wakes normal two-frame verification. Never click on a template alone.
                if (!game.MillReady(frame)) return StepResult.Continue;
            }
            Next(Phase.Enter, run, 30000);
        }
        if (_phase == Phase.RefreshQuality && run.NowMs > _deadline && job.MillUntilEmpty && !_refreshRetry)
        {
            _refreshRetry = true;
            _order.ResetEvidence();
            _deadline = run.NowMs + 5000;
            run.Status("mill.recheck");
        }
        if (run.NowMs > _deadline)
        {
            if (_phase == Phase.RefreshQuality)
                return run.Unavailable("mill.refreshFailed");
            if (_phase == Phase.Measure) return SavePlan(run);
            if (!_hatch && _phase is Phase.Inspect or Phase.Select or Phase.Quality or Phase.Quantity)
                return StopMill(run, _phase switch
                {
                    Phase.Inspect => "mill.findTimeout",
                    Phase.Select => "mill.selectTimeout",
                    Phase.Quality => "mill.qualityTimeout",
                    _ => "mill.quantityTimeout"
                });
            if (!_hatch && _phase == Phase.Verify && _change < 0 && _lastFree == _idle)
                return StopMill(run, "home.noChange");
            if (!_hatch && _phase is Phase.Result or Phase.Verify && _change > 0 && _claimAttempts == 1)
            {
                Next(Phase.Enter, run);
                return StepResult.Continue;
            }
            return run.Unavailable("home.timeout", $"NO.{_number} / {_phase} / {run.Live.Page} / {run.Live.Overlay} / {run.Live.Status}");
        }
        var scene = await game.ObserveAsync(frame, run, cancel, awaitingReward: !_hatch && _phase == Phase.Result,
            homeTarget: Label, pendingCard: _phase == Phase.Card, pendingHatchResult: _hatch && _phase == Phase.Result,
            insideMill: !_hatch && _phase is not (Phase.Search or Phase.Return or Phase.Leave),
            insideHatch: _hatch && _phase is not (Phase.Search or Phase.Return or Phase.Leave),
            millLocal: job.MillUntilEmpty && ((_deadline - run.NowMs > 6000 && _phase is Phase.Enter or Phase.Inspect or Phase.Select or Phase.Quality or Phase.Quantity) ||
                _phase == Phase.RefreshQuality && !_refreshRetry))
            .ConfigureAwait(false);
        if (game.BlockedReason is { } blocked) return run.Unavailable(blocked);
        if (scene == null && run.Live.Status is "mill.recheck" or "hatch.recheck") _lastFree = -1;
        if (_continuity != game.Discontinuity)
        {
            _continuity = game.Discontinuity;
            if (_phase is not (Phase.Search or Phase.Return))
            {
                Recheck();
                if (scene != null) _deadline = run.NowMs + 9000;
            }
        }
        if (scene == null) return StepResult.Continue;
        bool Has(string key) => scene.Hits.ContainsKey(key);
        if (!_hatch && !job.MillUntilEmpty && job.Building == 0 && _phase == Phase.Search && scene.Page == Label && scene.Overlay == null) Next(Phase.Enter, run);
        if (_phase == Phase.Return)
        {
            var back = game.Navigation.Go(game, scene, "ap.world", run);
            if (back == NavigationState.Waiting) return StepResult.Continue;
            if (_buildings == 0) return run.Unavailable("home.missing");
            if (back == NavigationState.Unavailable && !_partial) run.Fail("nav.unavailable");
            if (_hatch && back == NavigationState.Ready && _visited.All(key => Plans.Any(p => key == "hatch." + p.Number)))
            {
                if (job.Building == 0 && (_targets == null || _surveyTargets) && _scanComplete)
                    schedule.Index = schedule.Index with { Scanned = DateTimeOffset.UtcNow,
                        Nests = Plans.Where(p => _visited.Contains("hatch." + p.Number)).ToArray() };
                if ((job.AutoVisit ? HomeSchedule.NextCompletion(Plans) : Plans.MinBy(p => p.Visit)) is { } next)
                {
                    var visit = job.AutoVisit ? next.Ends ?? next.Visit : next.Visit;
                    run.Submit(HomeHub.Spec, OutputField.Visit, visit);
                    if (next.Ends == null) run.Warn("hatch.unknown");
                    if (next.Ends is { } end)
                    {
                        run.Submit(HomeHub.Spec, OutputField.Completion, end);
                        run.Submit(HomeHub.Spec, OutputField.Remaining, Math.Max(0, (int)Math.Ceiling((end - DateTimeOffset.UtcNow).TotalSeconds)));
                    }
                }
                if (job.Loop && Plans.Length > 0 && (_targets != null || _scanComplete)) return Sleep(run);
            }
            if (_partial) run.Warn("home.partial");
            if (back == NavigationState.Unavailable) run.Warn("nav.unavailable");
            return _partial || back == NavigationState.Unavailable ? StepResult.Partial : StepResult.Done;
        }
        if (_phase is Phase.Search or Phase.Leave)
        {
            var state = game.Navigation.Go(game, scene, "ap.buildings", run);
            if (state == NavigationState.Unavailable) return run.Unavailable("nav.unavailable");
            if (state != NavigationState.Ready) return StepResult.Continue;
            if (_phase == Phase.Leave) Next(Phase.Search, run, 90000);
            return Search(scene, run);
        }
        if (_phase == Phase.Card && scene.Overlay == "ap.cost")
        {
            if (!game.Click(run, scene, "confirmCard", 1100)) return run.Unavailable("hatch.cardMissing");
            Next(Phase.Verify, run);
            return StepResult.Continue;
        }
        if (_phase == Phase.Result)
        {
            if (_hatch && Has("resultTools") && game.Click(run, scene, "resultClose", 1150) ||
                !_hatch && scene.Overlay == "ap.settlement" && game.Click(run, scene, "dismiss", 900))
            {
                Next(Phase.Verify, run);
                return StepResult.Continue;
            }
        }
        if (scene.Page != Label || scene.Overlay != null) return StepResult.Continue;
        int free = Enumerable.Range(0, 4).Count(i => Has("idleSlot" + i));
        // Idle slots form a suffix. Never interpret a missing middle label as a successful submission.
        if (Enumerable.Range(4 - free, free).Any(i => !Has("idleSlot" + i))) return StepResult.Continue;
        if (_phase is Phase.Enter or Phase.Verify or Phase.Card or Phase.Result or Phase.SettleQueue ||
            job.MillUntilEmpty && _phase == Phase.Inspect && _order.Current == null)
        {
            if (_lastObservation == scene.FrameId) return StepResult.Continue;
            _lastObservation = scene.FrameId;
            if (_lastFree != free)
            {
                _lastFree = free;
                return StepResult.Continue;
            }
        }
        if (_phase is Phase.Verify or Phase.Card or Phase.Result)
        {
            if (!_hatch && _change > 0 ? free <= _idle : free != _idle + _change) return StepResult.Continue;
            if (!_hatch && _change > 0)
            {
                _claimAttempts = 0;
                run.Stage("home.collected");
            }
            if (!_hatch && _change < 0)
            {
                _submits++;
                _probeMinimum = _tailBatch = false;
                run.Stage("recipe." + Recipe);
                run.Stage(run.Live with { CompletedActions = ++_completed, Status = "home.scheduled" }, $"actions={_completed}");
                if (_originalQuality != null)
                {
                    _qualityClicks = 0;
                    Next(Phase.RefreshQuality, run);
                    run.Status("mill.refresh");
                    return StepResult.Continue;
                }
            }
            _egg = 0;
            Next(Phase.Inspect, run);
        }
        if (_phase == Phase.RefreshQuality)
        {
            if (_qualityClicks == 0 && CheckGray(scene, run)) return StepResult.Continue;
            if (!Has("selectedRecipe" + Recipe) || Has("qualityLow") == Has("qualityHigh")) return StepResult.Continue;
            string current = Has("qualityLow") ? "qualityLow" : "qualityHigh";
            if (!MillOrder.CanRefresh(_qualityClicks, current == _originalQuality)) return StepResult.Continue;
            if (_qualityClicks < 2)
            {
                if (game.Click(run, scene, current, job.MillUntilEmpty ? 400 : 1000))
                {
                    _qualityClicks++;
                    if (job.MillUntilEmpty) _deadline = run.NowMs + (_refreshRetry ? 5000 : 3500);
                }
                return StepResult.Continue;
            }
            run.Stage("mill.refreshed");
            if (_probeMinimum && !Has("readySlot") && free == _idle)
            {
                if (!game.Click(run, scene, "minimum", 480)) return StepResult.Continue;
                _expected = 1;
                Next(Phase.Quantity, run);
                return StepResult.Continue;
            }
            Next(Phase.Inspect, run);
            return StepResult.Continue;
        }
        if (_phase == Phase.Enter)
        {
            if (!_hatch && _number > 0 && _scrolls > 0)
                schedule.Index = schedule.Index with { Mill = _number, MillScroll = _scrolls - 1, MillChecked = DateTimeOffset.UtcNow };
            if (_hatch && _targets != null && Plans.FirstOrDefault(p => p.Number == _number) is { } plan)
            {
                int done = Enumerable.Range(0, 4).Count(i => Has("readySlot" + i));
                if (!HomeSchedule.Matches(plan, 4 - free, done, Seconds(scene, "clock" + done + "."), DateTimeOffset.UtcNow))
                    return job.Building > 0 ? run.Unavailable("home.incompleteScan", $"NO.{_number}") : Rescan(run, true);
            }
            Next(Phase.Inspect, run);
        }
        if (_phase == Phase.SettleQueue)
        {
            if (free != _idle || Has("readySlot")) return RecheckNest(run);
            if (run.NowMs < _settleUntil) return StepResult.Continue;
            return StartMeasurement(scene, run, free);
        }
        if (_phase == Phase.Measure) return Measure(scene, run, free);
        if (_phase == Phase.Inspect)
        {
            if (job.MillUntilEmpty)
                run.Update(run.Live with { MillProgress = new(_order.Current, _order.Completed, job.Recipes!.Length, 4 - free) });
            if (_monitoring && free == _idle && !Has("readySlot")) return WaitForProduction(run);
            _monitoring = false;
            _idle = free;
            if (Has("readySlot"))
            {
                if ((!job.MillUntilEmpty && _claims >= 4) || _claimAttempts >= 2) return Finish(run, "home.claimPending");
                for (int i = 0; i < 4; i++)
                {
                    if (!Has("readySlot" + i)) continue;
                    if (!game.Click(run, scene, "basket" + i, _hatch ? 5000 : 2000)) return StepResult.Continue;
                    if (!_hatch) _claimAttempts++;
                    _claims++;
                    _change = 1;
                    Next(Phase.Result, run, 16000);
                    return StepResult.Continue;
                }
            }
            if (!_hatch)
            {
                _queue.Observe(scene, free);
                if (job.MillUntilEmpty && (free == 0 || _order.Current == null))
                {
                    armVisit(_number, _queue.End, _queue.Estimated);
                    return Finish(run);
                }
            }
            if (!_hatch && _order.Current == null)
                return job.Loop && free < 4 ? WaitForProduction(run) : Finish(run);
            if (!_hatch && CheckGray(scene, run)) return StepResult.Continue;
            if (!_hatch && job.Loop && (free == 0 || _submits >= 4)) return WaitForProduction(run);
            if (free == 0 || !job.MillUntilEmpty && _submits >= 4) return _hatch ? SettleQueue(run) : Finish(run);
            if (_hatch)
            {
                while (_egg < 25 && !Has("egg" + _egg)) _egg++;
                if (_egg == 25) return SettleQueue(run);
                game.Click(run, scene, "egg" + _egg, 600);
            }
            else
            {
                if (!game.Click(run, scene, "recipe" + Recipe, 600)) return StepResult.Continue;
                _probeMinimum = _tailBatch = false;
                _shortageFrame = null;
            }
            Next(Phase.Select, run);
            return StepResult.Continue;
        }
        if (free != _idle || Has("readySlot"))
        {
            if (_hatch) return RecheckNest(run);
            Next(Phase.Enter, run);
            return StepResult.Continue;
        }
        if (_hatch)
        {
            if (!Has("egg" + _egg) || !Has("selectedEgg" + _egg) || !Has("duration") || !Has("incubate") ||
                Has("activeEgg" + _egg) || Has("waitingEgg" + _egg))
            {
                _egg++;
                Next(Phase.Inspect, run);
                return StepResult.Continue;
            }
        }
        else
        {
            if (CheckGray(scene, run)) return StepResult.Continue;
            if (!Has("selectedRecipe" + Recipe) || Enumerable.Range(0, 7).Any(i => i != Recipe && Has("product" + i)))
                return StepResult.Continue;
            if (job.Recipes != null)
            {
                string wanted = job.PreferHighQuality ? "qualityHigh" : "qualityLow";
                string other = job.PreferHighQuality ? "qualityLow" : "qualityHigh";
                if (job.MillUntilEmpty && !Has(wanted) && !Has(other)) return StepResult.Continue;
                if (Has(other) || _phase == Phase.Quality && !Has(wanted))
                {
                    if (_phase == Phase.Select && Has(other) && !Has(wanted) && game.Click(run, scene, other, 600))
                        Next(Phase.Quality, run);
                    return StepResult.Continue;
                }
            }
            if (_probeMinimum && (!Has("amount.1") || scene.Hits.Keys.Any(k => k.StartsWith("amount.") && k != "amount.1")))
                return StepResult.Continue;
            if (Has("shortage"))
            {
                if (!job.MillUntilEmpty || _tailBatch) return StopMill(run, "home.shortage");
                if (!_probeMinimum)
                {
                    _originalQuality = Has("qualityLow") ? "qualityLow" : "qualityHigh";
                    _qualityClicks = 0;
                    _probeTail = job.Quantity == 0 || _phase == Phase.Quantity && _expected > 1;
                    _probeMinimum = true;
                    Next(Phase.RefreshQuality, run);
                    run.Status("mill.refresh");
                    return StepResult.Continue;
                }
                // Only red stock at one unit after a refresh proves exhaustion when all cards look alike.
                _shortageFrame ??= scene.FrameId;
                if (_shortageFrame != scene.FrameId)
                {
                    _order.Advance();
                    run.Stage("mill.exhausted");
                    Next(Phase.Inspect, run);
                }
                return StepResult.Continue;
            }
            if (_probeMinimum)
            {
                _shortageFrame = null;
                if (_probeTail) return SelectTail(scene, run);
                _probeMinimum = false;
            }
            if (_phase is Phase.Select or Phase.Quality)
            {
                if (!game.Click(run, scene, job.Quantity == 0 ? "maximum" : "minimum", 480)) return StepResult.Continue;
                _expected = 1;
                Next(Phase.Quantity, run);
                return StepResult.Continue;
            }
            if (_tailBatch && job.Quantity > 0)
            {
                if (scene.Hits.Keys.Count(k => k.StartsWith("amount.")) != 1 ||
                    !Enumerable.Range(1, job.Quantity).Any(n => Has("amount." + n))) return StepResult.Continue;
            }
            else if (job.Quantity > 0)
            {
                if (job.MillUntilEmpty && _expected > 1 && run.NowMs >= _deadline - 7000 &&
                    !Has("amount." + _expected) && Has("amount." + (_expected - 1)))
                    return SelectTail(scene, run);
                if (!Has("amount." + _expected)) return StepResult.Continue;
                if (_expected < job.Quantity)
                {
                    if (!game.Click(run, scene, "plus", 330)) return StepResult.Continue;
                    _expected++;
                    Next(Phase.Quantity, run);
                    return StepResult.Continue;
                }
            }
        }
        if (!game.Click(run, scene, _hatch ? "incubate" : "produce", 900)) return StepResult.Continue;
        if (!_hatch) _queue.Add(scene);
        if (_hatch) _submits++;
        else _originalQuality = Has("qualityLow") == Has("qualityHigh") ? null : Has("qualityLow") ? "qualityLow" : "qualityHigh";
        _change = -1;
        Next(_hatch ? Phase.Card : Phase.Verify, run);
        return StepResult.Continue;
    }

    private StepResult SelectTail(Scene scene, RunContext run)
    {
        if (game.Click(run, scene, "maximum", 480))
        {
            _probeMinimum = false;
            _tailBatch = true;
            Next(Phase.Quantity, run);
        }
        return StepResult.Continue;
    }

    private bool CheckGray(Scene scene, RunContext run)
    {
        int recipe = Recipe;
        bool gray = scene.Hits.ContainsKey("dimmed" + recipe);
        if (_order.ConfirmGray(scene.FrameId, gray))
        {
            run.Stage("recipe." + recipe);
            run.Stage("home.dimmed");
            Next(Phase.Inspect, run);
        }
        return gray;
    }

    private StepResult StopMill(RunContext run, string reason)
    {
        if (_order.Current is int recipe) run.Stage("recipe." + recipe);
        return Finish(run, reason);
    }

    private StepResult WaitForProduction(RunContext run)
    {
        _claims = _submits = 0;
        _monitoring = job.IntervalSec == 0 && _idle < 4;
        _nextBasketProbe = run.NowMs + 400;
        run.Status(job.MillUntilEmpty && _order.Current == null ? "mill.draining" : "mill.monitor");
        Next(Phase.Wait, run, job.IntervalSec == 0 ? 3000 : job.IntervalSec * 1000);
        return StepResult.Continue;
    }

    private StepResult Search(Scene scene, RunContext run)
    {
        var rows = scene.Hits.Where(h => h.Key.StartsWith("buildingNo.", StringComparison.Ordinal));
        string list = string.Join(',', rows.OrderBy(h => h.Key).Select(h => h.Key + "@" + h.Value.Center.Y / 12));
        if (_scrolls == 0 && !scene.Hits.ContainsKey("buildingTop"))
        {
            if (_topAttempts >= 4)
                return run.Unavailable("home.topMissing", list);
            game.Act(run, scene, new(InputKind.Scroll, From: scene.Hits["buildingList"].Center, Value: 2400), 1100);
            _topAttempts++;
            return StepResult.Continue;
        }
        _topAttempts = 0;
        if (_scrolls == 0) _scrolls = 1;
        int target = _targets?[_buildings] ?? 0;
        string cell = "cell." + target;
        if (target > 0 && _scrolls == 1 && !scene.Hits.ContainsKey(cell) && !scene.Hits.ContainsKey(job.Plugin + "." + target))
        {
            int steps = _surveyTargets ? buildings.Scroll(job.Plugin, target) :
                _hatch ? Plans.First(p => p.Number == target).Scroll : schedule.Index.MillScroll;
            if (steps > 0)
            {
                _scrolls += steps;
                game.Act(run, scene, new(InputKind.Scroll, From: scene.Hits["buildingList"].Center, Value: -240 * steps), 1200);
                return StepResult.Continue;
            }
        }
        foreach (var group in scene.Hits.Where(h => h.Key.StartsWith(job.Plugin + ".", StringComparison.Ordinal) ||
            target > 0 && h.Key == cell).GroupBy(h => h.Value))
        {
            if (group.Any(h => _visited.Contains(h.Key))) continue;
            _number = group.Select(h => int.TryParse(h.Key[(h.Key.IndexOf('.') + 1)..], out int n) ? n : 0).FirstOrDefault(n => n > 0);
            if (_number == 0 && (job.AutoVisit || job.MillUntilEmpty)) continue;
            if (target > 0 && target != _number) continue;
            if (!game.Click(run, scene, group.First().Key, 1000)) return StepResult.Continue;
            _visited.Add(job.Plugin + "." + _number);
            foreach (var hit in group) if (hit.Key != cell) _visited.Add(hit.Key);
            if (_hatch) run.Stage("hatch.enter", $"NO.{_number}");
            Next(Phase.Enter, run, _hatch ? 15000 : 9000);
            return StepResult.Continue;
        }
        if (target > 0 && job.Building == 0) return Rescan(run, false);
        _stationary = list == _lastList ? _stationary + 1 : 0;
        _lastList = list;
        if (_stationary >= 2 || _scrolls >= 36)
        {
            if (_scrolls >= 36 && _buildings > 0)
            {
                run.Fail("home.incompleteScan");
                _partial = true;
            }
            _scanComplete = _scrolls < 36 && list.Length > 0;
            Next(Phase.Return, run, 30000);
            return StepResult.Continue;
        }
        _scrolls++;
        game.Act(run, scene, new(InputKind.Scroll, From: scene.Hits["buildingList"].Center, Value: -240), 850);
        return StepResult.Continue;
    }

    private StepResult Finish(RunContext run, string? reason = null)
    {
        if (reason != null)
        {
            run.Fail(reason);
            _partial = true;
        }
        _claims = _submits = _egg = 0;
        run.Update(run.Live with { GoalIndex = ++_buildings, Status = reason ?? (job.MillUntilEmpty ? "mill.finished" : "home.checked") });
        if (_targets != null) _scrolls = 0;
        if (_buildings == Count || _surveyTargets && _buildings == _targets?.Length) _scanComplete = true;
        Next(_buildings >= (_targets?.Length ?? Count) ? Phase.Return : Phase.Leave, run, 30000);
        return StepResult.Continue;
    }

    public void Dispose() => game.Dispose();
}
