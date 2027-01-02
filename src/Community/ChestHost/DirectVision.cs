using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Community.ChestHost;

public sealed partial class DirectChests
{
    private int _boxSamples;
    private bool _sawChest, _boxProbe;
    private double? _boxOffset;
    private (int Depth, int Fan, bool Aligned)? _lastBoxView;

    private void ResetBox()
    {
        _boxSamples = 0;
        _boxOffset = null;
        _sawChest = _boxProbe = false;
        _lastBoxView = null;
    }

    // Upgrade the current HUD pass only. Recognition does not pause for another
    // frame, drive combat, or turn an object detection into reward evidence.
    private void InspectBox(Frame frame, Scene scene, RunContext run, double? camera)
    {
        _boxOffset = null;
        int threshold = tour.Limit("chestScorePct", 0);
        if (threshold == 0 || _boxSamples >= 3 || !_aimed || _ground || _interacting || _fighting || _seekLanding ||
            scene.InCombat || !scene.Mounted || camera is not double view || _distance is < .85 or > 2.4 ||
            !_approachConfirmed || Math.Abs(_z - _spec.ChestPosition.Z) > 2) return;
        // The normal turn, first F and a scheduled retry need only the small menu crop.
        // Save inference for a missed interaction, blocked turn or ambiguous menu.
        if (_fan == 0 && !_otherRows && (_retryProbe || _blindAttempts == 0 &&
            (_lastSkip == null || FacingConfirmed))) return;
        double bearing = Geometry.Bearing(_position, Target);
        var phase = (_descents, _fan, FacingConfirmed);
        // Do not spend a sample while panning between two scan directions.
        if (_lastBoxView == phase || Math.Abs(Geometry.Turn(view, bearing)) > 50) return;
        if (_lastBlind != 0 && run.NowMs - _lastBlind <= 1200) return;
        if ((_fan > 0 || _turns > 0 || FacingConfirmed && _blindAttempts > 0) &&
            Math.Abs(Geometry.Turn(view, bearing + request.FanOffset(_fan))) > 10) return;
        _lastBoxView = phase;
        _boxSamples++;
        long start = run.NowMs;
        var snap = vision.Inspect(frame, scene, start, detectObjects: true);
        if (snap.FrameSequence != frame.Sequence || !game.IsCurrent(frame)) return;
        double score = 0;
        foreach (var (mimic, box) in vision.Detections)
        {
            if (mimic || box.Confidence * 100 < threshold || box.Confidence <= score) continue;
            if (ChestRequest.BoxOffset(view, bearing, box.CenterX, options.HorizontalFovDeg) is not double offset)
                continue;
            _boxOffset = offset;
            score = box.Confidence;
        }
        _sawChest |= _boxOffset.HasValue;
        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} box={_boxOffset.HasValue} sample={_boxSamples} score={score:F2} offset={_boxOffset:F1} bearing={bearing:F1} camera={view:F1} dist={_distance:F2} fan={_fan} inferenceMs={run.NowMs - start}");
    }
}
