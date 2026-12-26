using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

/// <summary>Shared page observation and interruption handling. No plugin owns capture or physical input.</summary>
public sealed partial class GameSession : IDisposable
{
    private readonly string? _modelRoot;
    private readonly GameVision _vision;
    private readonly DeliveryPopup _delivery = new();
    private readonly HatchCard _card = new();
    private readonly MenuReturn _menu = new();
    private readonly PageRecovery _pageRecovery = new();
    private readonly Func<DeviceStatus> _device;
    private readonly Action<string> _startClient;
    private readonly bool _fight;
    private readonly Func<Scene, InputAction?>? _combat;
    private long _afterFrame = -1;
    private long _waitUntil;
    private long _missingSince;
    private long _lastLaunch;
    private long _obscuredAt;
    private long _lastBlackAt;
    private int _escapeStep;
    private long _lastWindow;
    private long _captureId;
    private bool _lostFocus;
    private string? _previousPage;
    private string? _block;
    private bool _disengaged;
    private bool _recovering;
    internal int MinimumSettleMs { get; private set; }

    public Settings Settings { get; }
    internal TurnCalibration Calibration { get; }
    internal FlightSpeed Speed { get; }
    public double? EffectiveFlightSpeed(long at) => Speed.Estimate == null ? null : Speed.Effective(at);
    public (int Milliseconds, double Meters) StationaryAdjustment(long now, double delta, int limitMs) =>
        VerticalMotion.Adjustment(Speed, now, delta, limitMs, Hud.Sprinting);
    public double StationaryRise(long start, int milliseconds) =>
        Speed.ChestDelta(start, milliseconds, true, Hud.Sprinting);
    public void ConfirmLaunch(long at) => Speed.Launch(at);
    public SpatialTrack Spatial { get; }
    internal FlightHud Hud { get; }
    private long _nextTravelSprint;

    internal void TryTravelSprint(RunContext run, Scene scene, Waypoint target, WorldPoint here,
        Movement movement, PatrolRotation rotation)
    {
        long now = run.NowMs;
        if (!Settings.TravelSprint || now < _nextTravelSprint || !movement.SprintReady ||
            scene.Page != "ap.world" || scene.Overlay != null || scene.InCombat || WatchingStation ||
            ReturningFromMob || scene.Flying != (target.Travel == Travel.Air) ||
            !rotation.SprintWindow(now, scene.Flying, here, movement.Speed)) return;

        run.Send(new(InputKind.Tap, Settings.Bindings["sprint"], 80, ForegroundOnly: true));
        _nextTravelSprint = now + 6000;
        Hud.BlockSprintSamples(now);
        run.Log.Add("nav.travelSprint", $"air={scene.Flying} remaining={here.DistanceTo(target.Position):F1}");
    }

    public string TargetMap { get; }
    internal Func<string, RegionDecision?>? NavigationPolicy { get; }
    public ReadText ReadHudText => _vision.ReadHudText;
    internal IReadOnlyList<TextHit> RecheckText(Frame frame, PixelRect area, CancellationToken token) =>
        _vision.RecheckText(frame, area, token);
    private readonly KiboSite[] _teleports;
    private readonly KiboSite[] _bossStarts;
    private readonly double _metersPerPixel;

    internal KiboSite? TeleportAt(WorldPoint point) => _teleports.FirstOrDefault(n =>
        point.DistanceTo(new(n.X * _metersPerPixel, n.Y * _metersPerPixel)) <= 1);

    internal FlightTerrain? FlightTerrainFor(AtlasInfo atlas) =>
        NavMesh is { Layers: { } layers } mesh && mesh.MapId == atlas.Id && layers.Matches(atlas)
            ? new(atlas, mesh, layers, _teleports, _bossStarts) : null;

    internal double? LaunchGround(WorldPoint here, Waypoint? departure)
    {
        double? landing = null;
        if (departure is { BossName: null, Teleport: { } tp } && TeleportAt(tp) is { } site)
        {
            if (site.Landing is { } pad && site.LandingAltitude is double z && double.IsFinite(z) &&
                Spatial.DistanceMeters(here, new(pad.X * _metersPerPixel, pad.Y * _metersPerPixel)) <= 2)
                landing = z;
            else if (Spatial.DistanceMeters(here, tp) <= 2)
                landing = site.Altitude;
        }
        return Spatial.LaunchGround(here, landing);
    }

    public PageNavigation Navigation { get; }
    internal PinVision? Pin { get; }
    public NavMeshPack? NavMesh { get; }
    public MapLocator? Locator { get; }
    internal PatrolScanner? Scanner { get; }
    private bool _patrolling;
    private long? _landingConfirmed;
    private byte[]? _landingHealth;

    public void EnablePatrolSurvey(KiboMap? catalog)
    {
        _patrolling = true;
        Scanner?.EnablePatrolSurvey(catalog);
    }

    internal void PatrolLanded(long now)
    {
        if (!_patrolling) return;
        Scanner?.Reset();
        _landingConfirmed = now;
        _landingHealth = null;
    }

    internal bool WaitForArrivalSwitch(PatrolRotation rotation, Frame frame, Scene scene, RunContext run)
    {
        if (_landingConfirmed is long at)
        {
            rotation.BeginTeleport(at);
            _landingConfirmed = null;
            run.Status(Settings.SwitchParty ? "nav.teleportDelay" : "nav.teleportManual");
        }
        if (!rotation.Arriving) return false;
        bool current = Settings.SwitchParty && scene.Page == "ap.world" && scene.Overlay == null &&
            !scene.InCombat && scene.MiniMap != null && frame.Sequence == scene.FrameId &&
            IsCurrent(frame) && run.Live.PoseMs == frame.CapturedMs && run.Live.PoseCapture == frame.CaptureId;
        int active = current ? PartyHealth.Active(frame) : 0;
        bool changed = current && PartyHealth.MaxHealthChanged(frame, ref _landingHealth);
        // Always advance the deadline, including on an unreadable HUD or a stale capture.
        var state = rotation.RefreshArrival(run.NowMs, frame.CapturedMs, frame.Sequence, active,
            out var tap, current && Foreground, changed);
        if (tap is { } change)
        {
            rotation.SendFlight(run, change, active);
            run.Status("nav.teleportRefresh");
        }
        if (state == RefreshState.Wait) return true;
        _landingHealth = null;
        if (state == RefreshState.Ready)
        {
            run.MarkPulse();
            run.Log.Add("nav.teleportFresh", $"slot={active}");
        }
        else if (Settings.SwitchParty) run.Log.Add("nav.teleportSkipped", $"slot={active}");
        return false;
    }

    internal Func<Frame, Scene, RunContext, bool>? FarmScan { get; set; }
    private Farm.FarmVision? _farmView;
    internal Farm.FarmVision FarmView => _farmView ??= new(Settings.GameLocale);
    public MapFix? CurrentMap { get; private set; }
    private long _mapFrame = -1;
    private MapFix? _mapResult;

    internal MapFix? ReadMap(Frame frame, Scene scene, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (_mapFrame != frame.Sequence)
        {
            _mapResult = Locator!.LocateMap(frame, scene, cancel);
            _mapFrame = frame.Sequence;
        }
        return _mapResult;
    }
    public int Discontinuity { get; private set; }
    internal bool CombatViewMissing { get; private set; }
    public string? BlockedReason { get; private set; }
    // The observation owns the frame; asynchronous consumers must retain it.
    public Action<RunContext, Frame>? OnBlockedFrame { get; init; }
    public bool Foreground => _device().Foreground;
    /// <summary>The owner clears battles itself: positions stay valid and controls are kept while fighting.</summary>
    internal bool Fights => _fight;
    public bool IsCurrent(Frame frame) => _device().CaptureId == frame.CaptureId;

    /// <param name="fight">The owner clears battles itself and must keep observing and controlling during them.</param>
    public GameSession(Settings settings, GameAssets assets, ReadText text,
        Func<DeviceStatus> device, Action<string> startClient, bool needMap,
        Func<Scene, InputAction?>? combat = null, TurnCalibration? calibration = null,
        FlightSpeed? speed = null, Func<bool>? sprint = null, bool fight = false, bool enableScanner = true,
        Func<string, RegionDecision?>? navigation = null)
    {
        _modelRoot = assets.ModelRoot;
        Settings = settings;
        Calibration = calibration ?? new(settings.TurnProfile());
        Speed = speed ?? new();
        Hud = new(text, settings.GameLocale, sprint);
        Spatial = new(assets.Relief, assets.Atlas, assets.NavMesh) { ClearPanel = Hud.ClearPanel };
        TargetMap = assets.Atlas.Id;
        NavigationPolicy = navigation;
        _teleports = assets.Teleports;
        _bossStarts = assets.BossStarts;
        _metersPerPixel = assets.Atlas.MetersPerPixel;
        _device = device;
        _startClient = startClient;
        _fight = fight;
        _combat = combat;
        NavMesh = assets.NavMesh;
        Navigation = new(assets.Pages, settings);
        _vision = new GameVision(assets.VisualRoot, settings.GameLocale, text, assets.ModelRoot, assets.Pages, settings.OcrEngine);
        if ((settings.RejoinFlight || settings.CalibrateFlight) && NavMesh?.Layers != null) Pin = PinVision.Open(assets.ModelRoot, _vision, settings.GameLocale);
        if (needMap && assets.MapPath != null)
        {
            Locator = assets.OpenLocator(settings);
            if (enableScanner)
                Scanner = new PatrolScanner(assets.Atlas, 1 / settings.MiniPixelsPerMeter, assets.ModelRoot, settings.ReviewMeters,
                    read: text, locale: settings.GameLocale);
        }
    }

    public void Reset()
    {
        Spatial.Reset();
        _mapFrame = -1;
        _mapResult = CurrentMap = null;
        ClearBossEvidence();
        _party = default;
        _wipeUntil = _reviveUntil = 0;
        SpecialSeen = false;
        _mobClearedAt = null;
        _lastWatch = -1;
        _farmView?.ResetConfirm();
        _battleStart = 0;
        ResetApproach();
        _lastDecision = -1;
        _relock.Reset(clearCooldown: true);
        ResetWalkingLock();
        _lookStep = 0;
        _probeAfter = _lookAt = 0;
        Scanner?.Reset();
        _delivery.Reset();
        _card.Reset();
        _menu.Reset();
        _pageRecovery.Reset();
        _waitUntil = _missingSince = _obscuredAt = _lastWindow = 0;
        _afterFrame = -1;
        _escapeStep = 0;
        _previousPage = _block = null;
        CombatViewMissing = false;
        BlockedReason = null;
        _disengaged = _recovering = false;
        Navigation.Reset();
        Discontinuity++;
    }

    public void Act(RunContext run, Scene scene, InputAction action, int settleMs)
    {
        if (action.Kind is InputKind.Click or InputKind.Scroll)
            settleMs = Math.Max(MinimumSettleMs, settleMs);
        run.Send(action);
        _afterFrame = scene.FrameId;
        _waitUntil = run.NowMs + settleMs;
    }

    public void Key(RunContext run, Scene scene, string binding, int settleMs = 320) =>
        Act(run, scene, new(InputKind.Tap, Settings.Bindings[binding], 60), settleMs);

    public void TurnToward(RunContext run, Scene scene, double yaw, int settleMs) =>
        TurnToward(run, scene, yaw, settleMs, null);

    public void TurnToward(RunContext run, Scene scene, double yaw, int settleMs, MouseCourse? course)
    {
        double scale = Calibration.PixelsPerDegree;
        int pixels = Geometry.TurnPixels(yaw, scale);
        Act(run, scene, new(InputKind.Turn, Value: pixels), settleMs);
        course?.Turn(pixels, scale);
    }

    public void QueueSearchTurn(Base.ActionScript script)
    {
        int step = (int)Math.Round(Math.Clamp(60 * Calibration.PixelsPerDegree, 360, 1400));
        QueueTurn(script, step, 6, 115);
    }

    private static void QueueTurn(Base.ActionScript script, int dx, int parts, int settleMs)
    {
        for (int i = 0; i < parts; i++)
            script.Add(new(InputKind.Turn, Value: dx / parts + (i == parts - 1 ? dx % parts : 0)),
                i < parts - 1 ? 8 : settleMs);
    }

    public bool Click(RunContext run, Scene scene, string hit, int settleMs = 320)
    {
        if (!scene.Hits.TryGetValue(hit, out var area)) return false;
        Act(run, scene, new(InputKind.Click, From: area.Center), settleMs);
        return true;
    }

    private void Interrupt(RunContext run, string reason)
    {
        _card.Reset();
        if (reason != "farm.fighting")
        {
            if (_disengaged && InStationBattle) run.Release();
            if (_station != null) ResetApproach();
            _party.CancelPartial();
            ClearBossEvidence();
        }
        if (!_disengaged)
        {
            run.Release();
            Spatial.Reset();
            Discontinuity++;
            _disengaged = true;
        }
        run.Update(run.Live with { Status = reason, Pose = null, Spatial = null, HeadingDeg = null, CameraDeg = null,
            Confidence = 0, Prediction = null, Rejoin = null, Steering = null });
    }

    private void Lost(RunContext run, CancellationToken cancel)
    {
        var device = _device();
        Interrupt(run, device.State);
        _missingSince = _missingSince == 0 ? run.NowMs : _missingSince;
        _afterFrame = -1;
        _waitUntil = 0;
        _previousPage = null;
        if (Settings.AutoRestart && device.State == "device.missing" && Settings.GameExe.Length > 0 &&
            run.NowMs - _missingSince >= 15000 && (_lastLaunch == 0 || run.NowMs - _lastLaunch > 120000))
        {
            cancel.ThrowIfCancellationRequested();
            _lastLaunch = run.NowMs;
            try
            {
                _startClient(Settings.GameExe);
                run.Log.Add("session.restart");
            }
            catch (InvalidOperationException ex) when (ex.Message == "device.clientRunning")
            {
                run.Log.Add("device.clientRunning");
            }
            catch (Exception ex)
            {
                run.Log.Add("session.restartFailed", ex.GetType().Name);
            }
        }
    }

    // Passive observation for a caller that owns the active dialog. Never issue recovery input.
    public async ValueTask<Scene?> ReadWorldAsync(Frame frame, CancellationToken token)
    {
        if (!IsCurrent(frame)) return null;
        var scene = await _vision.ObserveAsync(frame, null, "ap.world", token).ConfigureAwait(false);
        return IsCurrent(frame) && scene is { Page: "ap.world", Overlay: null, MiniMap: not null } ? scene : null;
    }

    public bool MillReady(Frame frame) => IsCurrent(frame) && _vision.MillReady(frame);

    private bool ReadyFrame(Frame? frame, RunContext run, CancellationToken cancel, bool keyboard)
    {
        if (frame == null)
        {
            Lost(run, cancel);
            return false;
        }
        var device = _device();
        // Navigation requires the keyboard even if clicks and turns use background messages.
        if (!device.Foreground && Settings.Device.Input is { Keyboard: InputChannel.SendInput } &&
            (keyboard || Settings.Device.Input is { Click: InputChannel.SendInput, Turn: InputChannel.SendInput }))
        {
            _lostFocus = true;
            Interrupt(run, "device.focus");
            return false;
        }
        if (_lostFocus || _lastWindow != frame.WindowId || _captureId != frame.CaptureId || _missingSince != 0)
        {
            bool resumed = _missingSince != 0 || _lastWindow != 0;
            Reset();
            _lastWindow = frame.WindowId;
            _captureId = frame.CaptureId;
            _lostFocus = false;
            if (resumed) _pageRecovery.Begin(run.NowMs, frame.Sequence);
        }
        long now = run.NowMs;
        if (now < _waitUntil) return false;
        if (_pageRecovery.Waiting(now, frame.Sequence))
        {
            Interrupt(run, "session.waitCapture");
            _waitUntil = now + 120;
            return false;
        }
        // A static window is a valid observation. It cannot confirm a change caused by a later command.
        return frame.Sequence != _afterFrame || now - _waitUntil >= 800;
    }

    public async ValueTask<Scene?> ObserveAsync(Frame? frame, RunContext run, CancellationToken cancel,
        bool awaitingReward = false, bool acceptTeleport = false, bool lookForInteraction = false, bool seekMap = false,
        bool bossDetail = false, string? homeTarget = null, bool pendingCard = false,
        bool pendingHatchResult = false, bool insideMill = false, bool insideHatch = false, bool returningFromHarvest = false,
        bool identifyingBuilding = false, Positioning? position = null, bool fighting = false, bool millLocal = false,
        bool checkParty = false, bool readingPin = false, bool waitingPin = false, bool worldLevel = false)
    {
        CombatViewMissing = false;
        BlockedReason = null;
        if (position?.Teleport?.Expired(run.NowMs) == true)
        {
            BlockedReason = "nav.locationFailed";
            return null;
        }
        if (!pendingCard) _card.Reset();
        MinimumSettleMs = homeTarget is "ap.mill" or "ap.hatch" ? 1000 : 0;
        if (!ReadyFrame(frame, run, cancel, position != null) || frame == null) return null;
        long now = run.NowMs;
        bool crestChecked = false;
        if (position?.Teleport is { Locating: false, NextCrestAt: long due } loadingTrip)
        {
            cancel.ThrowIfCancellationRequested();
            if (now < due || !IsCurrent(frame)) return null;
            bool visible = _vision.TeleportCrest(frame);
            loadingTrip.ObserveCrest(now, visible);
            if (visible)
            {
                Interrupt(run, "nav.teleporting");
                return null;
            }
            // Resume full recognition on this same frame, without matching the crest twice.
            crestChecked = true;
        }
        seekMap |= readingPin || position?.InMap == true;
        acceptTeleport |= readingPin || position?.AwaitingDetail == true;
        string? target = worldLevel ? "ap.worldLevel" : homeTarget ?? (lookForInteraction ? "ap.interact" : Navigation.Goal ?? (seekMap ? "ap.map" : null));
        var scene = await _vision.ObserveAsync(frame, _previousPage, target, cancel,
            readingPin ? TeleportRead.Marker : position?.ReadDetail ?? (bossDetail ? TeleportRead.Boss : acceptTeleport ? TeleportRead.Options : TeleportRead.None),
            _wipeUntil > now || _reviveClicks > 0, millLocal, pendingCard).ConfigureAwait(false);
        if (millLocal && scene is { Page: "ap.mill", Overlay: null }) MinimumSettleMs = 330;
        CurrentMap = null;
        bool inTransit = position?.InTransit == true;
        if (seekMap && scene is { Page: "ap.unknown", Overlay: null } && Locator != null && !inTransit)
        {
            CurrentMap = ReadMap(frame, scene, cancel);
            if (CurrentMap != null) scene = scene with { Page = "ap.map" };
        }
        cancel.ThrowIfCancellationRequested();
        if (!IsCurrent(frame)) return null;
        if ((waitingPin || readingPin && now - _waitUntil < 1050) && scene is { Page: "ap.unknown", Overlay: null }) return null;
        _previousPage = scene.Page;
        if (_block != (scene.Overlay ?? scene.Page) || scene.InCombat) _block = null;
        run.Update(run.Live with { Page = scene.Page, Overlay = scene.Overlay ?? "",
            PageCapture = frame.CaptureId, PageMs = frame.CapturedMs, PageSource = frame.Source,
            HeadingDeg = scene.HeadingDeg, CameraDeg = scene.CameraDeg,
            Steering = scene.Page == "ap.world" && scene.Overlay == null ? run.Live.Steering : null,
            Mounted = scene.Mounted, Flying = scene.Flying });
        if (position?.Teleport is { } trip)
        {
            bool crest = inTransit && !crestChecked && scene.MiniMap == null && scene.Overlay is null or "ap.unknown" &&
                _vision.TeleportCrest(frame);
            bool loading = inTransit && (scene.Page == "ap.loading" || crest);
            if (inTransit && scene is { Page: "ap.world", Overlay: null, MiniMap: not null })
                position.BeginLanding(run, now);
            else if (OverlayRegion.LoadingView(scene.Page, scene.Overlay, scene.MiniMap != null,
                scene.Hits.ContainsKey("danger"), loading))
            {
                Interrupt(run, inTransit ? "nav.teleporting" : "nav.landing");
                if (crest) trip.ObserveCrest(run.NowMs, true);
                else
                {
                    if (inTransit && trip.ShouldReportUnknown(run.NowMs, loading))
                        run.Stage("nav.teleportUnknown", $"page={scene.Page}");
                    _waitUntil = run.NowMs + 180;
                }
                return null;
            }
        }
        if (pendingCard && (scene.Overlay == "ap.cost" || scene.CardReview == "matched"))
        {
            var decision = _card.Observe(run.NowMs, scene.FrameId, scene.CardReview == "matched");
            if (decision == HatchCard.Decision.Stop)
            {
                BlockedReason = "hatch.cardBlocked";
                return null;
            }
            if (decision == HatchCard.Decision.Wait || scene.Overlay != "ap.cost")
            {
                run.Status("hatch.cardWatching");
                _waitUntil = now + 200;
                return null;
            }
            if (scene.Hits.ContainsKey("confirmCard"))
                run.Log.Add("hatch.cardAllowed", $"{_card.Matches}/{_card.Samples}");
        }
        else _card.Reset();
        var delivery = _delivery.Observe(scene, frame.Content, run.NowMs, out var blank);
        if (delivery != DeliveryPopup.Decision.Other)
        {
            Interrupt(run, delivery == DeliveryPopup.Decision.Review ? "session.needsReview" :
                scene.Overlay == "ap.monthlyReceipt" ? "session.monthlyReceipt" :
                scene.Overlay == "ap.subscription" ? "session.subscription" : "session.receipt");
            _recovering = true;
            _waitUntil = run.NowMs + 260;
            if (delivery == DeliveryPopup.Decision.Close && _device().Foreground && IsCurrent(frame))
            {
                Act(run, scene, new(InputKind.Click, From: blank), 950);
                _delivery.Clicked(run.NowMs, scene.Overlay == "ap.monthlyReceipt");
            }
            return null;
        }
        if (FarmScan?.Invoke(frame, scene, run) == true) return null;
        if ((fighting || checkParty && !ReturningFromMob) && WatchParty(frame, scene, run, cancel,
            scene is { Page: "ap.world", Overlay: null, MiniMap: not null, Mounted: false } &&
                BossBar.SkillHudVisible(frame), false)) return null;
        if ((_watch != null || _station != null || ReturningFromMob || FallenParty != 0) && WatchBattle(frame, scene, run, cancel))
            return null;
        // Without a fighting owner a battle is an interruption: drop the controls and wait for it to end.
        if (scene.InCombat && !_fight)
        {
            Interrupt(run, "session.battle");
            _recovering = true;
            if (_combat?.Invoke(scene) is { } action) Act(run, scene, action, 100);
            return null;
        }
        // An unrecognized selector is not a menu to dismiss.
        if (position?.WaitForRegion(scene, run) == true)
        {
            _waitUntil = run.NowMs + 250;
            return null;
        }
        var menu = Locator == null ? MenuReturn.Action.Continue : _menu.Check(scene, run.NowMs);
        if (menu != MenuReturn.Action.Continue)
        {
            Interrupt(run, menu == MenuReturn.Action.Review ? "nav.menuBlocked" : "nav.exitMenu");
            _recovering = true;
            if (menu == MenuReturn.Action.Escape) Key(run, scene, "menu", 550);
            else if (menu == MenuReturn.Action.Review && _menu.Exhausted) BlockedReason = "nav.menuBlocked";
            else _waitUntil = run.NowMs + (menu == MenuReturn.Action.Review ? 600 : 110);
            return null;
        }
        if (_recovering)
        {
            Navigation.Reset();
            _recovering = false;
            run.Log.Add("session.reacquire");
        }
        bool hatchResult = pendingHatchResult && scene.Hits.ContainsKey("resultClose") && scene.Hits.ContainsKey("resultTools");
        if (insideHatch && HomeSchedule.WaitForNest(scene.Page, scene.Overlay, scene.Transition, hatchResult))
        {
            if (run.Live.Status != "hatch.recheck")
                run.Log.Add("hatch.view", $"{scene.Page} / {scene.Overlay ?? "-"} / {string.Join(',', scene.Hits.Keys.Take(12))}");
            run.Status("hatch.recheck");
            _waitUntil = run.NowMs + 350;
            return null;
        }
        // A combat cinematic can hide the world HUD. Do not try to dismiss it with Escape.
        if (_fight && fighting && scene.Overlay == null && !scene.Hits.ContainsKey("danger") &&
            (scene.Page == "ap.unknown" || scene.Page == "ap.world" && scene.MiniMap == null))
        {
            CombatViewMissing = true;
            Interrupt(run, "farmShiny.waitHud");
            return null;
        }
        // Carousel animations can hide every label. Wait for the next frame without
        // sending Escape or discarding the verified region and expected difficulty.
        if (worldLevel && scene.Overlay == null && (scene.Transition || scene.Page == "ap.unknown") &&
            !scene.Hits.ContainsKey("danger"))
        {
            _waitUntil = now + 180;
            return null;
        }
        if (scene.Transition && scene.Overlay == null && !hatchResult)
        {
            Interrupt(run, "session.loading");
            _waitUntil = now + 180;
            return null;
        }
        // A temporary OCR miss must not invalidate an in-flight submission or trigger Escape.
        if (identifyingBuilding && scene is { Page: "ap.unknown", Overlay: null } && !scene.Hits.ContainsKey("danger")) return scene;
        if (homeTarget == "ap.smelt" && MillView.ShouldWait(scene.Page, scene.Overlay, false))
        {
            run.Status("smelt.recheck");
            _waitUntil = now + 350;
            return null;
        }
        if (insideMill && MillView.ShouldWait(scene.Page, scene.Overlay, awaitingReward))
        {
            if (run.Live.Status != "mill.recheck")
                run.Log.Add("mill.view", $"{scene.Page} / {scene.Overlay ?? "-"} / {string.Join(',', scene.Hits.Keys.Take(12))}");
            run.Status("mill.recheck");
            _waitUntil = run.NowMs + 350;
            return null;
        }
        // Harvest backs out one layer at a time instead of clicking a popup's close or dismiss hit.
        bool accepted = (returningFromHarvest && scene.Overlay is null or "ap.settlement" or "ap.blocker" && !scene.Hits.ContainsKey("danger")) ||
                        (pendingCard && scene.Overlay == "ap.cost" && scene.Hits.ContainsKey("confirmCard")) ||
                        (hatchResult && scene.Overlay is null or "ap.blocker" or "ap.settlement") ||
                        (readingPin && scene is { Page: "ap.map" or "ap.region", Overlay: "ap.marker" } &&
                            !scene.Hits.ContainsKey("danger") && !scene.Hits.ContainsKey("transportCost")) ||
                        (scene.Overlay == "ap.teleport" && acceptTeleport) ||
                        (scene.Overlay == "ap.settlement" && awaitingReward);
        if (!accepted && (scene.Overlay != null || scene.Page == "ap.unknown"))
        {
            if (pendingCard || pendingHatchResult)
            {
                if (pendingCard && scene.Overlay == "ap.cost" && run.Live.Status != "session.needsReview")
                    run.Log.Add("hatch.cardMissing", $"{scene.CardReview ?? "prompt"} / {frame.Content.Width}x{frame.Content.Height}");
                run.Status("session.needsReview");
                _waitUntil = now + 280;
                return null;
            }
            Obstruction(scene, run, frame);
            return null;
        }
        _block = null;
        _disengaged = false;
        _escapeStep = 0;
        _obscuredAt = 0;
        return scene;
    }

    private void Obstruction(Scene scene, RunContext run, Frame frame)
    {
        string top = scene.Overlay ?? scene.Page;
        bool unknown = scene is { Page: "ap.unknown", Overlay: null } && !scene.Hits.ContainsKey("danger");
        bool black = unknown && PageRecovery.Black(frame);
        Interrupt(run, black ? "session.waitBlack" : unknown ? "session.waitPage" : "session.obscured");
        if (_block != top)
        {
            if (_fight) run.Log.Add("session.obscured", $"{scene.Page}/{top}");
            _block = top;
            _obscuredAt = run.NowMs;
            _lastBlackAt = 0;
            _escapeStep = 0;
        }
        // Dangerous prompts never share the generic confirmation or blank-area action.
        bool danger = top == "ap.cost" || scene.Hits.ContainsKey("danger");
        if (danger)
        {
            run.Status("session.protected");
            if (_escapeStep == 0 && Click(run, scene, "close", 750)) _escapeStep++;
            return;
        }
        if (top == "ap.reconnect" && scene.Hits.ContainsKey("reconnect"))
        {
            if (_escapeStep >= 4)
            {
                BlockedReason = "session.reconnectFailed";
                return;
            }
            run.Status("session.reconnecting");
            if (Click(run, scene, "reconnect", 4000)) _escapeStep++;
            return;
        }
        long elapsed = run.NowMs - _obscuredAt;
        if (black)
        {
            _lastBlackAt = run.NowMs;
            if (elapsed >= 20000)
            {
                BlockedReason = "session.blackTimeout";
                OnBlockedFrame?.Invoke(run, frame);
            }
            else _waitUntil = run.NowMs + 180;
            return;
        }
        if (unknown && _lastBlackAt != 0 && run.NowMs - _lastBlackAt < 1200 && elapsed < 20000) return;
        if (elapsed < (unknown ? 5000 : 700)) return;
        while (_escapeStep < 3)
        {
            switch (_escapeStep++)
            {
                case 0:
                    if (Click(run, scene, "close", 600)) return;
                    if (top is "ap.blocker" or "ap.settlement" && Click(run, scene, "dismiss", 600)) return;
                    break;
                case 1:
                    if (Click(run, scene, "safeBlank", 650)) return;
                    break;
                case 2:
                    Key(run, scene, "menu", 850);
                    return;
            }
        }
        // Still on the same obstruction after the last action and its observation window.
        BlockedReason = unknown ? "session.unknownTimeout" : "session.blocked";
        OnBlockedFrame?.Invoke(run, frame);
    }

    public void Dispose()
    {
        _watch?.Dispose();
        _farmView?.Dispose();
        try { Spatial.Attach(null); }
        finally
        {
            try { Scanner?.Dispose(); }
            finally
            {
                Pin?.Dispose();
                _vision.Dispose();
                Locator?.Dispose();
            }
        }
    }
}
