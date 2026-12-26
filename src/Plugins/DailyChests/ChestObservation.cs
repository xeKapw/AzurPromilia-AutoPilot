using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.DailyChests;

public sealed partial class ChestHandoffController
{
    // Survives loss of the target while walking, dismounting or retrying an interaction.
    private bool _chestDetected;
    private readonly ChestSweepWindow _window = new();
    private readonly MouseCourse _course = new();
    private bool _courseSeeded;
    private double? _stationaryHeadingDeg;
    private long _stationaryHeadingAnchorMs;
    private double _untrackedBlindYawDeg;
    private int _blindUnwindTurns;
    private (double Heading, double Score)? _suspect;
    private double? _recheckHeading;
    private double? _lastBearing;
    private long _lostAt, _confirmedAtMs, _visualCenteredAtMs;
    private bool _mapDashUsed, _preDashDropped, _bodyAligned, _bodyAlignReadyForDash;
    private int _searchSide, _searchTurns, _aimTurns;

    private double SweepHeading => _recheckHeading ?? _angles[_angle];

    private void ResetCameraCourse()
    {
        _viewSettled = false;
        _course.Reset(keep: false);
        _courseSeeded = false;
        _stationaryHeadingDeg = null;
        _stationaryHeadingAnchorMs = 0;
        _untrackedBlindYawDeg = 0;
        _blindUnwindTurns = 0;
    }

    private double? ObserveFusedCamera(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        bool stationary = _stage == HandoffStage.CaptureViews || scene.Flying && !_dashing;
        if (!_courseSeeded)
        {
            _courseSeeded = true;
            if (run.Live.Steering is { Degrees: { } deg, Source: not "lost", CaptureId: var cid, CapturedMs: var ms } &&
                cid == frame.CaptureId && frame.CapturedMs >= ms && frame.CapturedMs - ms <= _options.ConfirmedBearingTtlMs)
            {
                // Preserve known transit heading across arrival vertical settle so multi-turn sweeps do not expire mid-turn.
                _course.Seed(deg, stationary ? frame.CapturedMs : ms);
                if (stationary)
                {
                    _stationaryHeadingDeg = ChestFlightMath.NormalizeHeading(deg);
                    _stationaryHeadingAnchorMs = frame.CapturedMs;
                }
            }
        }
        if (run.Live.Confidence < 0.46)
            Locate(frame, scene, run, cancel);
        var mapCam = _game.Locator?.ReadCamera(frame, scene, _position, run.Live.Confidence);
        double? initialArrow = !stationary ? scene.HeadingDeg : null;
        double? facing = _course.Observe(mapCam, null, initialArrow, frame.CapturedMs, stationaryFlight: stationary);
        // The player arrow can stay fixed while the camera turns after dismounting.
        if (_stage == HandoffStage.CaptureViews && !_course.Visual && scene.CameraDeg is double cone &&
            double.IsFinite(cone) && (facing == null || Math.Abs(Geometry.Turn(facing.Value, cone)) <= _options.SweepAimToleranceDeg))
        {
            _course.Seed(cone, frame.CapturedMs);
            facing = cone;
        }
        if (facing is { } liveFacing)
        {
            _untrackedBlindYawDeg = 0;
            _blindUnwindTurns = 0;
            if (stationary)
            {
                _stationaryHeadingDeg = ChestFlightMath.NormalizeHeading(liveFacing);
                if (_course.Visual || _course.Source == "arrow" || _stationaryHeadingAnchorMs == 0)
                    _stationaryHeadingAnchorMs = frame.CapturedMs;
            }
            else
            {
                _stationaryHeadingDeg = null;
                _stationaryHeadingAnchorMs = 0;
            }
        }
        else if (stationary && _stationaryHeadingDeg is { } held &&
            ChestFlightMath.CanHoldStationaryHeading(_stationaryHeadingAnchorMs, frame.CapturedMs, _options.StationaryHeadingHoldMs))
        {
            // Keep mouse-integrated camera bearing alive while hovering in minimap-icon blind zones.
            _course.Seed(held, frame.CapturedMs);
            facing = held;
        }
        else if (!stationary)
        {
            _stationaryHeadingDeg = null;
            _stationaryHeadingAnchorMs = 0;
        }
        run.Update(run.Live with
        {
            Steering = new SteeringView(facing, facing.HasValue ? _course.Source : "lost", frame.CaptureId, frame.CapturedMs)
        });
        return facing;
    }

    private void ResetSweepEvidence()
    {
        _window.Reset();
        _suspect = null;
        _recheckHeading = null;
    }

    private void ResetAim()
    {
        _lastBearing = null;
        _confirmedAtMs = _visualCenteredAtMs = 0;
        _lostAt = _searchTurns = _searchSide = _aimTurns = 0;
        _bodyAlignReadyForDash = false;
        _window.Reset();
    }

    private bool HasFreshConfirmedBearing(long nowMs) =>
        _lastBearing.HasValue && _confirmedAtMs > 0 && nowMs - _confirmedAtMs <= _options.ConfirmedBearingTtlMs;

    private void RememberChest(ChestDetectionBox box, double? facing, long nowMs, bool resetAimTurns = true)
    {
        _chestDetected = true;
        int prevAimTurns = _aimTurns;
        ResetAim();
        if (!resetAimTurns) _aimTurns = prevAimTurns;
        _lastChestCenterX = box.CenterX;
        if (Math.Abs((box.CenterX - .5) * _options.HorizontalFovDeg) <= _options.DashAimToleranceDeg)
            _visualCenteredAtMs = nowMs;
        if (facing is double yaw && double.IsFinite(yaw))
        {
            _lastBearing = yaw + (box.CenterX - .5) * _options.HorizontalFovDeg;
            _confirmedAtMs = nowMs;
        }
    }

    // After confirming a chest from an elevated outdoor viewpoint (e.g. +1.6m), drop 1.0m to +0.6m
    // before dashing so the mount triggers F cleanly instead of flying over the chest's head.
    // Updates _z while preserving _returnZ so RecoverFlight restores the planned cruise reference.
    private HandoffStepResult? TryPreDashDrop(RunContext run, Scene scene)
    {
        if (_preDashDropped || _dashSegmentsDone > 0 || !scene.Flying ||
            _options.PreDashDropMeters <= 0 ||
            _segment.WalkApproach != null || _segment.TouchdownResetsByWaypointIndex != null ||
            _spec.ViewpointAltitudeAboveChestMeters < _options.PreDashMinViewpointAltMeters)
            return null;
        _preDashDropped = true;
        double targetDropZ = Chest.Z + Math.Max(0.4, _spec.ViewpointAltitudeAboveChestMeters - _options.PreDashDropMeters);
        double delta = targetDropZ - _z;
        if (!double.IsFinite(delta) || delta >= -_options.AltitudeToleranceMeters) return null;
        long now = run.NowMs;
        var panel = EffectiveFlightSpeed(now);
        var (ms, meters) = ChestFlightMath.StationaryAdjustment(
            delta, _options.MaxVerticalHoldMs, _options.Flight, panel);
        if (ms <= 0) return null;
        double before = _z;
        _z = Math.Max(Chest.Z, _z + meters);
        ClearWait();
        run.Log.Add("dailyChests.dash",
            $"{_spec.ChestId} pre_drop z={before:F2}->{_z:F2} targetZ={targetDropZ:F2} returnZ={_returnZ:F2} ms={ms}");
        long issued = run.NowMs;
        var step = Key(run, "descend", ms, _options.PreDashSettleMs);
        ObserveAction(run, "preDrop", issued, ms, targetDropZ, before, _z - before, panel, "descend");
        return step;
    }

    private HandoffStepResult? TryAlignMountBody(Scene scene, double? camOpt, double distance, RunContext run)
    {
        if (_bodyAligned || _dashSegmentsDone > 0 || !scene.Flying ||
            distance <= _options.DashStopRadiusMeters + 1.5 ||
            camOpt is not double cam || scene.HeadingDeg is not double body || !double.IsFinite(body))
            return null;
        double misalign = Math.Abs(Geometry.Turn(body, cam));
        if (misalign <= _options.BodyAlignToleranceDeg)
        {
            _bodyAligned = true;
            return null;
        }
        _bodyAligned = true;
        ClearWait();
        run.Log.Add("dailyChests.dash",
            $"{_spec.ChestId} align_body body={body:F0} cam={cam:F0} diff={misalign:F0} ms={_options.BodyAlignTapMs}");
        return Key(run, "forward", _options.BodyAlignTapMs, _options.BodyAlignSettleMs);
    }

    private ChestDetectionBox? FinishSweepWindow(Scene scene, RunContext run, bool arrivalView)
    {
        var best = _window.Best;
        double heading = _window.BestHeading ?? scene.CameraDeg ?? SweepHeading;
        if (!_window.Confirmed && best != null && !_recheckHeading.HasValue &&
            (!arrivalView || scene.CameraDeg.HasValue) && best.Confidence > (_suspect?.Score ?? 0))
            _suspect = (heading, best.Confidence);
        run.Log.Add("dailyChests.sweep",
            $"{_spec.ChestId} yaw={heading:F1} frames={_window.Frames} hits={_window.Hits} confirmed={_window.Confirmed} recheck={_recheckHeading.HasValue}");
        var confirmed = _window.Confirmed ? best : null;
        if (confirmed != null)
            RememberChest(confirmed, heading, run.NowMs);
        else _window.Reset();
        return confirmed;
    }

    // Re-verifies target bearing before authorizing each bounded short-pulse W dash segment.
    // Visual box centering always takes precedence even when minimap CameraDeg is temporarily unavailable.
    private HandoffStepResult? AimForDash(Scene scene, ChestPerceptionSnapshot snap, RunContext run, double distance)
    {
        if (_lostAt == 0) _lostAt = run.NowMs;
        double? camOpt = scene.CameraDeg is double c && double.IsFinite(c) ? c : null;
        int aimCap = ChestFlightMath.EffectiveTurnBudget(5, 90.0, _turn.PixelsPerDegree, maxCap: 8);
        int searchCap = ChestFlightMath.EffectiveTurnBudget(5, 180.0, _turn.PixelsPerDegree, maxCap: 10);

        // 1. Visual box in frame: center tightly (<= DashAimToleranceDeg) without requiring minimap CameraDeg.
        if (snap.BestChest is { } visible &&
            (!camOpt.HasValue || ChestFlightMath.MatchesSearchBearing(_position, Chest.ToWorld2D(), camOpt.Value, visible, _options)))
        {
            double visibleOffset = (visible.CenterX - .5) * _options.HorizontalFovDeg;
            _noCameraSince = 0;
            RememberChest(visible, camOpt, run.NowMs, resetAimTurns: false);
            if (Math.Abs(visibleOffset) > _options.DashAimToleranceDeg && _aimTurns < aimCap)
            {
                _aimTurns++;
                _visualCenteredAtMs = run.NowMs;
                ClearWait();
                return Turn(run, visibleOffset);
            }
            if (TryAlignMountBody(scene, camOpt, distance, run) is { } aligning)
            {
                _aimTurns = 0;
                _bodyAlignReadyForDash = true;
                return aligning;
            }
            _aimTurns = 0;
            _visualCenteredAtMs = 0;
            return null;
        }

        // 1b. Body alignment only taps W without moving the camera; if the mount/character now
        // occludes the already-centered chest, launch dash instead of blind-chasing a drifted bearing.
        if (_bodyAlignReadyForDash && _dashSegmentsDone == 0)
        {
            _bodyAlignReadyForDash = false;
            _aimTurns = 0;
            _visualCenteredAtMs = 0;
            run.Log.Add("dailyChests.dash",
                $"{_spec.ChestId} dash_after_body_align cam={(camOpt is double ac ? $"{ac:F0}" : "null")} dist={distance:F1}m ppd={_turn.PixelsPerDegree:F2}");
            return null;
        }

        // 2. Freshly confirmed bearing from SweepVisual / AimForDash (survives Turn / BodyAlign / center-screen occlusion).
        if (HasFreshConfirmedBearing(run.NowMs) && _lastBearing is double bearing && camOpt is double camNow)
        {
            double offset = Geometry.Turn(camNow, bearing);
            if (Math.Abs(offset) > _options.DashAimToleranceDeg)
            {
                if (++_aimTurns > aimCap)
                {
                    if (ChestFlightMath.CanDashAfterBearingTurnCap(offset, _options.SweepAimToleranceDeg))
                    {
                        run.Log.Add("dailyChests.dash",
                            $"{_spec.ChestId} dash_on_bearing_cap cam={camNow:F1} goal={bearing:F1} offset={offset:F1} turns={_aimTurns} ppd={_turn.PixelsPerDegree:F2} dist={distance:F1}m");
                        if (TryAlignMountBody(scene, camOpt, distance, run) is { } capAligning)
                        {
                            _aimTurns = 0;
                            _bodyAlignReadyForDash = true;
                            _visualCenteredAtMs = run.NowMs;
                            return capAligning;
                        }
                        _aimTurns = 0;
                        _visualCenteredAtMs = 0;
                        return null;
                    }
                    run.Log.Add("dailyChests.dash",
                        $"{_spec.ChestId} turn_failed branch=bearing cam={camNow:F1} goal={bearing:F1} offset={offset:F1} turns={_aimTurns}/{aimCap} ppd={_turn.PixelsPerDegree:F2} dist={distance:F1}m");
                    _confirmedAtMs = 0;
                    _aimTurns = 0;
                    if (_dashSegmentsDone > 0) return TryOverheadRepositionOrDismount(scene, run, "aim_turn_cap");
                    return Exit(run, Review("approach_turn_failed", run.NowMs));
                }
                ClearWait();
                _visualCenteredAtMs = run.NowMs;
                return Turn(run, offset);
            }
            if (TryAlignMountBody(scene, camOpt, distance, run) is { } aligning)
            {
                _aimTurns = 0;
                _bodyAlignReadyForDash = true;
                _visualCenteredAtMs = run.NowMs;
                return aligning;
            }
            _aimTurns = 0;
            _visualCenteredAtMs = 0;
            return null;
        }

        // 3. No visual box right now and no CameraDeg: wait briefly for camera/vision, then reuse a fresh visual centering turn if available.
        if (camOpt is not double camera)
        {
            _window.Reset();
            long lostElapsed = run.NowMs - _lostAt;
            if (lostElapsed < _options.CameraMissingFallbackMs)
            {
                LogWait(run, run.NowMs, "approach_no_camera", scene, snap);
                return Pending;
            }
            if (ChestFlightMath.CanDashOnFreshVisualCenter(
                _visualCenteredAtMs, run.NowMs, _options.ConfirmedBearingTtlMs, hasCamera: false,
                lostElapsed, _options.CameraMissingFallbackMs))
            {
                _visualCenteredAtMs = 0;
                _aimTurns = 0;
                run.Log.Add("dailyChests.dash", $"{_spec.ChestId} visual_center_dash_no_camera dist={distance:F1}m");
                return null;
            }
            if (_dashSegmentsDone > 0) return TrySafeDismount(run, "no_camera_after_dash");
            return Exit(run, Review("approach_no_heading", run.NowMs));
        }

        bool waiting = run.NowMs - _lostAt < 1200 && !(_spec.ForceApproach && !_lastBearing.HasValue);
        bool side = _lastBearing.HasValue && _searchSide < 2;
        double map = Geometry.Bearing(_position, Chest.ToWorld2D());
        double goal = ChestFlightMath.ReacquireHeading(_lastBearing, _searchSide, map);
        double yaw = Geometry.Turn(camera, goal);
        if (!waiting && Math.Abs(yaw) > _options.AimToleranceDeg && _window.Frames == 0)
        {
            if (++_searchTurns > searchCap)
            {
                run.Log.Add("dailyChests.dash",
                    $"{_spec.ChestId} turn_failed branch=search cam={camera:F1} goal={goal:F1} offset={yaw:F1} turns={_searchTurns}/{searchCap} side={_searchSide} ppd={_turn.PixelsPerDegree:F2} dist={distance:F1}m");
                if (_dashSegmentsDone > 0) return TryOverheadRepositionOrDismount(scene, run, "aim_turn_cap");
                return Exit(run, Review("approach_turn_failed", run.NowMs));
            }
            ClearWait();
            return Turn(run, yaw, _options.SweepWindowSettleMs);
        }
        if (_window.Drifted(camera, _options.AimToleranceDeg))
        {
            _window.Reset();
            _ready = run.NowMs + _options.SweepWindowSettleMs;
            return Pending;
        }
        var box = snap.BestChest is { } b &&
            ChestFlightMath.MatchesSearchBearing(_position, Chest.ToWorld2D(), camera, b, _options) ? b : null;
        _ready = snap.CapturedMs + ChestSweepWindow.IntervalMs;
        if (!_window.Add(box, camera)) return Pending;
        if (_window.Confirmed && _window.Best is { } hit)
        {
            RememberChest(hit, _window.BestHeading ?? camera, run.NowMs, resetAimTurns: false);
            double offset = Geometry.Turn(camera, _lastBearing!.Value);
            if (Math.Abs(offset) > _options.DashAimToleranceDeg && _aimTurns < aimCap)
            {
                _aimTurns++;
                return Turn(run, offset);
            }
            if (TryAlignMountBody(scene, camOpt, distance, run) is { } aligning)
            {
                _aimTurns = 0;
                _bodyAlignReadyForDash = true;
                return aligning;
            }
            _aimTurns = 0;
            return null;
        }
        _window.Reset();
        if (waiting || Math.Abs(yaw) > _options.AimToleranceDeg) return Pending;
        if (side)
        {
            _searchTurns = 0;
            run.Log.Add("dailyChests.dash", $"{_spec.ChestId} reacquire yaw={goal:F1}");
            _searchSide++;
            return Pending;
        }
        // Only authorize a bounded map-bearing dash when aligned directly toward the chest's true map bearing.
        if (distance <= 12.0 && !_mapDashUsed)
        {
            double mapYaw = Geometry.Turn(camera, map);
            if (Math.Abs(mapYaw) > _options.AimToleranceDeg)
            {
                ClearWait();
                return Turn(run, mapYaw);
            }
            _mapDashUsed = true;
            run.Log.Add("dailyChests.dash", $"{_spec.ChestId} map_aim yaw={map:F1} dist={distance:F1}");
            return null;
        }
        if (_dashSegmentsDone > 0) return TryOverheadRepositionOrDismount(scene, run, "aim_lost_after_dash");
        return Exit(run, Review("approach_lost_target", run.NowMs));
    }
}
