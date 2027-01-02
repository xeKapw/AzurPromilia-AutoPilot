using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.KiboDuel;

public sealed partial class DuelActivity
{
    private (long Capture, long Frame) _lastObserved;
    private (string Page, string? Overlay, DuelObservation? Values)? _lastObservation;
    private long _nextSample, _nextSummary;

    private async ValueTask<StepResult> ObserveAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        if (frame == null || !game.IsCurrent(frame))
        {
            if (run.Live.Status != "duel.observeWait") run.Update(new("duel.observeWait"));
            return StepResult.Continue;
        }
        if (_lastObserved == (frame.CaptureId, frame.Sequence) || run.NowMs < _nextSample) return StepResult.Continue;
        _lastObserved = (frame.CaptureId, frame.Sequence);
        _nextSample = run.NowMs + 250;
        var scene = await game.ReadDuelAsync(frame, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (scene == null) return StepResult.Continue;

        var values = scene.Overlay == null ? ObserveField(scene) : null;
        var live = new ProgressView("duel.observe", scene.Page, scene.Overlay ?? "", PageCapture: frame.CaptureId,
            PageMs: frame.CapturedMs, PageSource: frame.Source, DuelObservation: values);
        var summary = (scene.Page, scene.Overlay, values);
        if (_lastObservation != summary && run.NowMs >= _nextSummary)
        {
            _lastObservation = summary;
            _nextSummary = run.NowMs + 1000;
            string detail = scene.Battle is { } battle ? BattleDetail(battle) : $"slot={scene.DuelFirstSlot}";
            run.Stage(live, $"page={scene.Page} overlay={scene.Overlay} {detail} card={values?.Card} reason={values?.Reason}");
        }
        else run.Update(live);
        return StepResult.Continue;
    }

    private static DuelObservation? ObserveField(Scene scene)
    {
        if (scene.Page == "ap.duelFirst")
        {
            string reason = scene.Hits.ContainsKey("duelFirst") ? "duel.confirm" :
                scene.Hits.ContainsKey("duelFirstCard") ? "duel.pick" : "duel.waitFirst";
            return new(-1, -1, -1, -1, -1, -1, -1, 0, 0, scene.DuelFirstRule, reason);
        }
        if (scene.Battle is not { } battle) return null;
        string? card = battle.Card == null ? null : battle.CardRule ?? "auto";
        return new(battle.Active, battle.ReplacementOpen ? -1 : battle.Energy,
            battle.ReplacementOpen ? -1 : battle.HandCount, battle.BarCount, battle.ReserveActive, battle.RingCount,
            battle.MinHealthPercent, battle.ScoreDelta, battle.WeakSlot, card, FieldDecision(battle, replace: true));
    }
}
