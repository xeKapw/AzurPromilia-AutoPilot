using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

public enum LocationState { Observing, Measured, Unavailable }

/// <summary>Teleport markers on a map are destinations to click, never observations of the player's landing.</summary>
public sealed class Positioning(GameSession game)
{
    private bool _needMap = true;
    private bool _closing;
    private bool _requestedDetail;
    private int _optionClicks;
    private int _optionScrolls;
    private string? _lastOptions;
    private KiboSite? _node;
    private bool _triedOtherLayer;
    private bool _checkedOrigin;
    private bool _openedRegions;
    private int _selectorAttempts;
    private RegionDecision? _region;
    private long _regionFrame = -1;
    public bool SwitchingRegion { get; private set; }
    private long? _unknownRegionSince;
    private int _regionOpens;
    private long _overviewSince;
    internal TeleportWindow? Teleport { get; private set; }
    private long _detailSeenAt;
    private long _clickUntil;
    private int _registrationMisses;
    private long _unregisteredAt;
    private long _retryRegistrationAt;
    private long _lastMissFrame = -1;
    private readonly PositionContinuity _continuity = new();
    private int _pans;
    private Pixel? _priorTarget;
    private Pixel? _projected;
    private long _projectionSince;
    private long _projectionFrame;
    private bool _searchedAtlas;
    private int _stalledPans;
    private int _zoomAttempts;
    private bool _viewportReset;
    private double _scaleBefore, _scaleAfter;
    private static readonly MapZoomHints ZoomHints = new();
    private double _selectedScale, _failedScale;
    private bool _enlarged;
    private int _markerMisses;
    private long _panelResetUntil;
    private bool _dragOnly;
    private long _zoomFrame = -1;
    private int _teleportTries;
    private int _teleportClickTries;
    private int _dismissals;
    private int _mapCycles;
    private WorldPoint? _anchor;
    private WorldPoint? _landing;
    private Waypoint? _boss;
    private WorldPoint? _mapSeed;
    private WorldPoint? _recoveryFix;
    private long _recoveryFrame = -1;
    private long _recoveryAt;
    internal WorldPoint? RecoveryPoint { get; private set; }
    private long _lastAcceptedId = -1;

    public WorldPoint Position => _continuity.Position!.Value;
    public bool AwaitingDetail => _needMap && _anchor.HasValue;
    public bool Teleported { get; private set; }
    internal TeleportRead ReadDetail
    {
        get
        {
            if (!AwaitingDetail || !_requestedDetail) return TeleportRead.None;
            if (_boss != null) return TeleportRead.Boss;
            return InTransit ? TeleportRead.None : TeleportRead.Options;
        }
    }
    public bool InMap => _needMap || _closing;
    private bool KnownOverlap => _node?.Id == "tp:1010003";

    public bool InTransit => Teleport is { Locating: false };
    public int Failures => _continuity.Failures;
    /// <summary>How far the last try for the anchor got. It goes into the log of a task that gives up.</summary>
    public string AnchorAttempts =>
        $"pans={_pans} zooms={_zoomAttempts} markers={_teleportTries} buttons={_teleportClickTries} misses={_registrationMisses}";

    /// <param name="requireTeleport">The line is entered through its teleport every time. A player who happens to stand
    /// near the start is still teleported: the start of a line is where its teleport puts the player, and the
    /// previous line may have ended right there.</param>
    public void Reset(WorldPoint? anchor, WorldPoint? hint = null, Waypoint? departure = null, bool requireTeleport = false,
        double landingToleranceM = 24)
    {
        game.Spatial.Reset();
        _needMap = true;
        _retryRegistrationAt = 0;
        _lastMissFrame = -1;
        _closing = _requestedDetail = _triedOtherLayer = false;
        _optionClicks = 0;
        _optionScrolls = 0;
        _viewportReset = false;
        _enlarged = false;
        _markerMisses = 0;
        _selectedScale = _failedScale = 0;
        _panelResetUntil = 0;
        _scaleBefore = _scaleAfter = 0;
        _dragOnly = false;
        _lastOptions = null;
        _zoomFrame = -1;
        _checkedOrigin = requireTeleport;
        Teleported = false;
        _openedRegions = false;
        _region = anchor == null ? null : game.NavigationPolicy?.Invoke(game.TargetMap);
        _regionFrame = -1;
        SwitchingRegion = false;
        _unknownRegionSince = null;
        _regionOpens = 0;
        _overviewSince = 0;
        _selectorAttempts = _stalledPans = _zoomAttempts = _teleportClickTries = 0;
        Teleport = null;
        _detailSeenAt = 0;
        _projected = _priorTarget = null;
        _searchedAtlas = false;
        _anchor = anchor;
        _landing = anchor.HasValue ? departure?.Position ?? anchor : null;
        _continuity.LandingToleranceM = landingToleranceM;
        _boss = anchor != null && !string.IsNullOrWhiteSpace(departure?.BossName) ? departure : null;
        _node = _boss == null && anchor is { } pin ? game.TeleportAt(pin) : null;
        _mapSeed = hint;
        _recoveryFix = RecoveryPoint = null;
        _continuity.Reset();
        _registrationMisses = _pans = _dismissals = _teleportTries = _mapCycles = 0;
        _lastAcceptedId = -1;
        game.Navigation.Reset();
    }

    internal void ReacquireNear(WorldPoint point)
    {
        Reset(null, point);
        _needMap = false;
        _continuity.RecheckAfterMap();
    }

    internal void BeginLanding(RunContext run, long now)
    {
        _needMap = _requestedDetail = false;
        Teleport!.World(now);
        game.Spatial.Reset();
        Teleported = true;
        _mapSeed = _landing ?? _anchor;
        _anchor = null;
        _continuity.Reset(_mapSeed);
        game.Navigation.Reset();
        run.Status("nav.landing");
    }

    public LocationState Observe(Frame frame, Scene scene, RunContext run, CancellationToken token, bool tolerateMissing = false,
        bool panelHandled = false)
    {
        RecoveryPoint = null;
        if (game.Locator == null)
        {
            run.Status("atlas.required");
            return LocationState.Unavailable;
        }
        MiniFix? initial = null;
        // Starting at the selected node is common after a manual teleport or resuming a probe.
        if (!_checkedOrigin && !InTransit && _needMap && _anchor is { } origin && scene is { Page: "ap.world", Overlay: null })
        {
            _checkedOrigin = true;
            var local = game.Locator.LocateMini(frame, scene, null, true, token);
            if (local is { Ambiguous: false, Score: >= .60, Position: { } current } &&
                current.DistanceTo(_landing ?? origin) < 8 && game.IsCurrent(frame))
            {
                initial = local;
                _continuity.Reset(_landing ?? origin);
                _anchor = null;
                _needMap = false;
                _mapSeed = current;
                game.Navigation.Reset();
            }
        }
        if (InTransit && (scene.Overlay == "ap.teleport" || scene.Page is "ap.map" or "ap.region"))
        {
            if (Geometry.AwaitTeleport(Teleport!.ClickedAt, frame.CapturedMs)) return LocationState.Observing;
        }
        if (InTransit && scene.Overlay != "ap.teleport" && scene.Page is "ap.map" or "ap.region")
        {
            // A map-like loading image is not evidence that the click failed.
            if (!scene.Hits.ContainsKey("mapSwitch") && !OverlayRegion.Overview(scene.Hits.Keys) &&
                game.ReadMap(frame, scene, token) == null)
            {
                if (Teleport!.ShouldReportUnknown(run.NowMs, false))
                    run.Stage("nav.teleportUnknown", $"page={scene.Page}");
                return LocationState.Observing;
            }
            Teleport = null;
            _requestedDetail = false;
            _detailSeenAt = 0;
            if (_teleportClickTries >= 3) return LocationState.Unavailable;
        }
        if (_needMap)
        {
            if (_panelResetUntil != 0)
            {
                if (scene.Overlay != null || scene.Hits.ContainsKey("customMarker"))
                    return run.NowMs < _panelResetUntil ? LocationState.Observing : LocationState.Unavailable;
                _panelResetUntil = 0;
                if (scene.Page == "ap.map" && !OverlayRegion.Overview(scene.Hits.Keys))
                    return RecoverViewport(frame, scene, run, _markerMisses >= 2 ? "marker" : "panel");
            }
            if (scene.Page is "ap.map" or "ap.region" && _anchor != null &&
                (scene.Overlay == null || scene.Overlay == "ap.teleport" && scene.Hits.ContainsKey("customMarker")))
            {
                if (scene.Hits.ContainsKey("customMarker"))
                {
                    if (!game.IsCurrent(frame)) return LocationState.Observing;
                    if (_requestedDetail && _teleportTries > 0) _markerMisses++;
                    if (_dismissals++ >= 3 || _markerMisses >= 2)
                    {
                        if (_viewportReset || InTransit || scene.Hits.ContainsKey("danger") ||
                            scene.Hits.ContainsKey("transportCost")) return LocationState.Unavailable;
                        _panelResetUntil = run.NowMs + 3500;
                    }
                    _requestedDetail = false;
                    _detailSeenAt = 0;
                    game.Key(run, scene, "menu", 650);
                    run.Status("nav.reselect");
                    return LocationState.Observing;
                }
                if (_requestedDetail && !InTransit)
                {
                    if (!game.IsCurrent(frame)) return LocationState.Observing;
                    if (ReadDetail == TeleportRead.Options && scene.Interactions.Length > 0 &&
                        ChooseNode(scene, run)) return LocationState.Observing;
                    if (run.NowMs < _clickUntil) return LocationState.Observing;
                    _requestedDetail = false;
                    if (_boss == null)
                        run.Log.Add("nav.reselect", $"id={_node?.Id} rows={scene.Interactions.Length} nodes={scene.Interactions.Count(r => r.Node)} other={scene.Interactions.Count(r => r.Other)} choices={_optionClicks} scrolls={_optionScrolls}");
                    if (scene.Interactions.Any(r => r.Other) && (_optionScrolls > 0 || _optionClicks > 0 || KnownOverlap))
                    {
                        game.Key(run, scene, "menu", 450);
                        run.Status("nav.reselect");
                        return LocationState.Observing;
                    }
                }
                if (_region != null)
                {
                    if (CheckRegion(frame, scene, run, false)) return LocationState.Observing;
                }
                else
                {
                    if (OverlayRegion.Overview(scene.Hits.Keys))
                    {
                        if (_overviewSince == 0) _overviewSince = run.NowMs;
                        if (_selectorAttempts >= 2 || run.NowMs - _overviewSince >= 4500)
                        {
                            run.Log.Add("nav.regionMiss", $"target={game.TargetMap} engine={game.Settings.OcrEngine} clicks={_selectorAttempts} " +
                                $"valley={scene.Hits.ContainsKey("sproutCard")} city={scene.Hits.ContainsKey("felisCard")} current={game.IsCurrent(frame)}");
                            return RecoverViewport(frame, scene, run, "overview");
                        }
                        if (OverlayRegion.Card(scene.Hits.Keys, game.TargetMap) is not { } card || !game.IsCurrent(frame))
                            return LocationState.Observing;
                        var region = scene.Hits[card];
                        // First try the label itself. Its illustration is directly above it on the world map.
                        var at = region.Center;
                        if (_selectorAttempts++ > 0) at = at with { Y = at.Y - (int)(frame.Height * .09) };
                        if (!frame.Content.Contains(at)) return LocationState.Unavailable;
                        game.Act(run, scene, new(InputKind.Click, From: at), 1800);
                        _openedRegions = false;
                        _scaleBefore = _scaleAfter = 0;
                        _projected = _priorTarget = null;
                        _registrationMisses = _pans = _stalledPans = _teleportTries = 0;
                        if (_zoomAttempts > 0) _dragOnly = true;
                        _triedOtherLayer = false;
                        game.Navigation.Reset();
                        run.Log.Add("nav.pickRegion", $"map={game.TargetMap} try={_selectorAttempts} at={at.X},{at.Y}");
                        run.Status("nav.pickRegion");
                        return LocationState.Observing;
                    }
                    _overviewSince = 0;
                    if (OverlayRegion.WrongRegion(scene.Hits.Keys, game.TargetMap))
                    {
                        if (!game.IsCurrent(frame)) return LocationState.Observing;
                        return OpenRegions(scene, run) ? LocationState.Observing : LocationState.Unavailable;
                    }
                }
            }
            if (scene.Overlay == "ap.teleport" && AwaitingDetail)
            {
                // Wait from the actual selection, not from the first successful OCR pass.
                if (_detailSeenAt == 0) _detailSeenAt = frame.CapturedMs;
                if (run.NowMs - _detailSeenAt < 350)
                    return LocationState.Observing;
                if (scene.Hits.ContainsKey("danger") || scene.Hits.ContainsKey("transportCost"))
                    return LocationState.Unavailable;
                if (!DepartureCheck.Matches(scene.Page, scene.Overlay, scene.Hits, _requestedDetail && _teleportTries > 0))
                {
                    if (_requestedDetail && run.NowMs < _clickUntil) return LocationState.Observing;
                    // Starting a retry while the previous target is still open must not trap the route.
                    if (!game.IsCurrent(frame)) return LocationState.Observing;
                    if (_dismissals++ >= 2)
                    {
                        if (_viewportReset || InTransit) return LocationState.Unavailable;
                        _panelResetUntil = run.NowMs + 3500;
                    }
                    run.Log.Add("nav.reselect", $"selected={_requestedDetail} button={scene.Hits.ContainsKey("teleport")}");
                    _requestedDetail = false;
                    _detailSeenAt = 0;
                    game.Key(run, scene, "menu", 650);
                    return LocationState.Observing;
                }
                if (InTransit)
                {
                    // The same detail is still visible on a fresh, verified map.
                    Teleport = null;
                    if (_teleportClickTries >= 3)
                    {
                        _requestedDetail = false;
                        run.Status("nav.unavailable");
                        return LocationState.Unavailable;
                    }
                    _clickUntil = run.NowMs + 1750;
                }
                if (!game.IsCurrent(frame)) return LocationState.Observing;
                if (scene.Hits.TryGetValue("teleport", out var teleportBox))
                {
                    var clickAt = teleportBox.Center;
                    game.Act(run, scene, new(InputKind.Click, From: clickAt), 550);
                    Teleport = new(run.NowMs);
                    _teleportClickTries++;
                    run.Log.Add("nav.clickTeleport",
                        $"try={_teleportClickTries} hit={teleportBox.X},{teleportBox.Y},{teleportBox.Width}x{teleportBox.Height} click={clickAt.X},{clickAt.Y} frame={frame.Width}x{frame.Height} content={frame.Content.X},{frame.Content.Y},{frame.Content.Width}x{frame.Content.Height}");
                    return LocationState.Observing;
                }
                if (run.NowMs < _clickUntil) return LocationState.Observing;
                _requestedDetail = false;
                run.Status("nav.unavailable");
                return LocationState.Unavailable;
            }
            if (scene.Page is not ("ap.map" or "ap.region"))
            {
                var move = game.Navigation.Go(game, scene, "ap.map", run);
                if (move != NavigationState.Unavailable) return LocationState.Observing;
                // A hidden shortcut need not disable a visible mini-map.
                if (scene.Page == "ap.world" && _anchor == null && scene.MiniMap != null)
                    _needMap = false;
                else return LocationState.Unavailable;
            }
            else return Register(frame, scene, run, token);
        }
        if (scene.Page != "ap.world")
        {
            var move = game.Navigation.Go(game, scene, "ap.world", run);
            return move == NavigationState.Unavailable ? LocationState.Unavailable : LocationState.Observing;
        }
        _closing = false;
        if (frame.Sequence != scene.FrameId || !game.IsCurrent(frame)) return LocationState.Observing;
        if (!panelHandled && (game.Spatial.Requested & SpatialFields.Panel) != 0)
            game.Hud.Observe(frame, scene, token);
        // A static observation remains valid, but cannot prove the effect of a command issued from it.
        if (_lastAcceptedId == scene.FrameId)
            return run.LastCommandFrame == scene.FrameId ? LocationState.Observing : LocationState.Measured;
        var seed = _continuity.Position ?? _mapSeed;
        var fix = initial ?? game.Locator.LocateMini(frame, scene, seed, _continuity.Wide || seed == null, token);
        // A stale map seed can keep the local search on the wrong terrain after an interruption.
        if (_mapCycles > 0 && !_searchedAtlas && seed != null && _continuity.Wide && fix?.Position == null && !_continuity.Landing)
        {
            _searchedAtlas = true;
            fix = game.Locator.LocateMini(frame, scene, null, true, token);
            if (fix?.Position is { } candidate && _continuity.Position == null) _mapSeed = candidate;
        }
        token.ThrowIfCancellationRequested();
        if (!game.IsCurrent(frame)) return LocationState.Observing;
        // Refresh the seed once, then keep collecting stable samples until the landing deadline.
        tolerateMissing |= Teleport?.Locating == true && _mapCycles > 0;
        var check = _continuity.Check(scene, frame.CapturedMs, frame.CaptureId, game.Discontinuity,
            fix, game.Settings.MoveMetersPerSecond, tolerateMissing, game.Fights);
        if (Teleport?.Expired(run.NowMs) == true) return LocationState.Unavailable;
        if (check == PositionCheck.Accept)
        {
            // The world HUD may return before the landing position is stable.
            if (Teleport?.Locating == true) game.PatrolLanded(run.NowMs);
            Teleport = null;
            if (Teleported && _node != null && _selectedScale > 0)
            {
                ZoomHints.Confirm(game.TargetMap, _node.Id, _failedScale, _selectedScale);
                _failedScale = _selectedScale = 0;
            }
            _recoveryFix = null;
            _lastAcceptedId = scene.FrameId;
            _mapCycles = 0;
            var fields = game.Spatial.Requested;
            var panel = (fields & SpatialFields.Panel) != 0 ? game.Hud.Panel(frame) : null;
            if ((fields & ~SpatialFields.Panel) == SpatialFields.None && panel == null)
                run.Measure(Position, fix!.Score);
            else
            {
                var sample = new SpatialFix(game.TargetMap, frame.CapturedMs, Position, scene.HeadingDeg,
                    scene.CameraDeg, scene.Mounted, scene.Flying, PanelSpeed: panel?.Speed, PanelCapturedMs: panel?.At);
                var spatial = game.Spatial.Read(frame, sample, fields);
                game.Spatial.Requested &= ~SpatialFields.StaticZ;
                var height = (fields & SpatialFields.Altitude) == 0 ? null :
                    HeightObservation.FromFix(spatial, game.EffectiveFlightSpeed(frame.CapturedMs));
                if (height is { EffectivePanel: null } && spatial.AltitudeMode != null)
                    height = height with { SpeedSource = "reference", EffectivePanel = game.Speed.Effective(frame.CapturedMs) };
                if (height != null && run.Live.Height?.At(frame.CaptureId, run.NowMs, 0) is { MeasuredZ: not null } last)
                    height = height with { MeasuredZ = last.MeasuredZ, MeasuredMs = last.MeasuredMs };
                run.Measure(spatial, fix!.Score, height);
            }
            return LocationState.Measured;
        }
        if (check == PositionCheck.Wait)
        {
            if (_continuity.Landing) run.Status("nav.landing");
            return LocationState.Observing;
        }
        run.Update(run.Live with { Status = fix?.Ambiguous == true ? "nav.ambiguous" : "nav.searching",
            Pose = null, Spatial = null, Height = null, Confidence = fix?.Score ?? 0, Prediction = null });
        if (check == PositionCheck.Missing)
        {
            if (_recoveryFix is { } point && frame.Sequence > _recoveryFrame &&
                frame.CapturedMs - _recoveryAt is >= 0 and <= 3500 && _continuity.Wide &&
                fix == null && scene is { Flying: true, Overlay: null, InCombat: false, MiniMap: not null })
                RecoveryPoint = point;
            return LocationState.Observing;
        }
        _recoveryFix = null;
        run.Log.Add("nav.relocate", $"cycle={++_mapCycles} mini={scene.MiniMap?.Width} score={fix?.Score:F2} ambiguous={fix?.Ambiguous} flying={scene.Flying} landing={_continuity.Landing} gapMs={_continuity.SampleGapMs} stable={_continuity.StableSamples} heading={scene.HeadingDeg:F0} fix={fix?.Position} expected={_landing}");
        if (Teleport == null && _mapCycles >= (_continuity.Landing ? 2 : 4)) return LocationState.Unavailable;
        game.Spatial.Reset();
        _mapSeed = _continuity.Position ?? _mapSeed;
        _searchedAtlas = false;
        _continuity.RecheckAfterMap();
        _lastAcceptedId = -1;
        _needMap = true;
        _registrationMisses = _pans = 0;
        _triedOtherLayer = false;
        game.Navigation.Reset();
        return LocationState.Observing;
    }

    private bool ChooseNode(Scene scene, RunContext run)
    {
        var rows = scene.Interactions;
        // Re-read the list if a click missed. A fading label alone cannot authorize a second click.
        if (_optionClicks > 0 && (_optionClicks >= 2 || run.NowMs - _detailSeenAt < 1000 ||
            !rows.Any(row => row.Other))) return false;
        var option = InteractionRows.Node(rows, _node?.Label.Split('·')[0], KnownOverlap);
        if (option != null)
        {
            game.Act(run, scene, new(InputKind.Click, From: option.Bounds.Center), 500);
            _optionClicks++;
            _detailSeenAt = run.NowMs;
            _clickUntil = run.NowMs + 2200;
            run.Log.Add("nav.chooseNode", $"id={_node?.Id} rows={rows.Length} at={option.Bounds.Center}");
            run.Status("nav.chooseNode");
            return true;
        }
        if (_optionClicks > 0 || !InteractionRows.CanScroll(rows) || _optionScrolls >= 3) return false;
        var labels = string.Join('|', rows.Select(r => r.Text));
        if (labels == _lastOptions) return false;
        _lastOptions = labels;
        _optionScrolls++;
        game.Act(run, scene, new(InputKind.Scroll, From: rows[0].Bounds.Center, Value: -120), 400);
        _clickUntil = run.NowMs + 1500;
        run.Status("nav.findNode");
        return true;
    }

    internal bool WaitForRegion(Scene scene, RunContext run)
    {
        if (!SwitchingRegion || scene.Page != "ap.unknown" || scene.Overlay != null || scene.Hits.ContainsKey("danger"))
        {
            _unknownRegionSince = null;
            return false;
        }
        _unknownRegionSince ??= run.NowMs;
        if (run.NowMs - _unknownRegionSince >= 5000)
            ReviewRegion(run, $"target={game.TargetMap} action=UnknownSelector");
        return true;
    }

    private bool CheckRegion(Frame frame, Scene scene, RunContext run, bool failed)
    {
        if (!game.IsCurrent(frame) || scene.FrameId != frame.Sequence || frame.Sequence == _regionFrame) return true;
        var step = _region!(scene.Hits.Keys, run.NowMs, failed);
        if (step == RegionStep.Confirmed) SwitchingRegion = false;
        if (step is RegionStep.Register or RegionStep.Confirmed) return false;
        _regionFrame = frame.Sequence;
        if (step == RegionStep.Wait && !failed) return true;
        _registrationMisses = _pans = 0;
        _priorTarget = _projected = null;
        _requestedDetail = false;
        game.Navigation.Reset();
        if (step == RegionStep.Wait) return true;
        _stalledPans = 0;
        if (_zoomAttempts > 0) _dragOnly = true;
        _zoomFrame = -1;
        _scaleBefore = _scaleAfter = 0;
        string detail = $"target={game.TargetMap} action={step} hits={string.Join(',', scene.Hits.Keys)}";
        run.Log.Add("nav.regionCheck", detail);
        SwitchingRegion = true;
        if (step == RegionStep.Open && game.Click(run, scene, "mapSwitch", 1600))
        {
            run.Status("nav.openRegions");
            return true;
        }
        if (step is RegionStep.Pick or RegionStep.PickAbove && scene.Hits.TryGetValue("mapName." + game.TargetMap, out var box))
        {
            var at = box.Center;
            if (step == RegionStep.PickAbove) at = at with { Y = at.Y - (int)(frame.Height * .09) };
            if (frame.Content.Contains(at))
            {
                game.Act(run, scene, new(InputKind.Click, From: at), 2000);
                run.Status("nav.pickRegion");
                return true;
            }
        }
        ReviewRegion(run, detail);
        return true;
    }

    private void ReviewRegion(RunContext run, string detail)
    {
        SwitchingRegion = false;
        _unknownRegionSince = null;
        run.Status("nav.regionPause");
        run.RequestReview();
        run.Log.Add("nav.regionPause", detail);
        _region = game.NavigationPolicy?.Invoke(game.TargetMap);
    }

    private bool OpenRegions(Scene scene, RunContext run)
    {
        if (_regionOpens >= 2 || _selectorAttempts >= 2 || !game.Click(run, scene, "mapSwitch", 1250)) return false;
        _regionOpens++;
        _openedRegions = true;
        _registrationMisses = 0;
        run.Log.Add("nav.openRegions", $"target={game.TargetMap} try={_regionOpens} pans={_pans}");
        run.Status("nav.openRegions");
        return true;
    }

    private LocationState RecoverViewport(Frame frame, Scene scene, RunContext run, string reason)
    {
        if (_viewportReset || _anchor == null || InTransit || scene.Overlay != null ||
            scene.Hits.ContainsKey("danger") || scene.Hits.ContainsKey("transportCost") ||
            (scene.Page != "ap.map" && !(reason == "overview" && scene.Page == "ap.region")))
            return LocationState.Unavailable;
        if (!game.IsCurrent(frame) || scene.FrameId != frame.Sequence) return LocationState.Observing;
        _dragOnly = true;
        _projected = _priorTarget = null;
        _requestedDetail = false;
        _detailSeenAt = 0;
        _registrationMisses = _stalledPans = _pans = _teleportTries = _dismissals = 0;
        game.Navigation.Reset();
        _markerMisses = 0;
        if (!_enlarged && Geometry.TryUndoZoom(reason, _scaleBefore, _scaleAfter))
        {
            _enlarged = true;
            if (reason is "selection" or "marker") _failedScale = _selectedScale;
            _selectedScale = 0;
            _scaleBefore = _scaleAfter = 0;
            _zoomFrame = frame.Sequence;
            game.Act(run, scene, new(InputKind.Scroll, From: frame.Content.Center, Value: 120), 500);
            run.Log.Add("nav.panning", $"zoomIn=1 reason={reason}");
            return LocationState.Observing;
        }
        _viewportReset = true;
        _failedScale = _selectedScale = 0;
        _scaleBefore = _scaleAfter = 0;
        run.Log.Add("nav.reselect", $"viewportReset={reason} zooms={_zoomAttempts}");
        if (reason == "overview")
        {
            _overviewSince = _selectorAttempts = 0;
            _openedRegions = false;
        }
        else if (_region == null && !_openedRegions && OpenRegions(scene, run))
            return LocationState.Observing;
        // Close only a confirmed map. The normal navigation path opens it from the world.
        game.Key(run, scene, "menu", 850);
        return LocationState.Observing;
    }

    private LocationState Zoom(Frame frame, Scene scene, RunContext run)
    {
        if (scene.Overlay != null || !game.IsCurrent(frame) || scene.FrameId != frame.Sequence ||
            _zoomFrame == frame.Sequence) return LocationState.Observing;
        _projected = _priorTarget = null;
        _zoomFrame = frame.Sequence;
        game.Act(run, scene, new(InputKind.Scroll, From: frame.Content.Center, Value: -120), 400);
        run.Log.Add("nav.panning", $"zoom={++_zoomAttempts}");
        run.Status("nav.panning");
        return LocationState.Observing;
    }

    private LocationState Register(Frame frame, Scene scene, RunContext run, CancellationToken token)
    {
        // Finish the three-notch burst before doing another expensive map registration.
        if (!_dragOnly && _anchor != null && _zoomAttempts is 1 or 2)
            return Zoom(frame, scene, run);
        run.Status("nav.registering");
        if (_registrationMisses > 0 && game.CurrentMap == null && run.NowMs < _retryRegistrationAt)
            return LocationState.Observing;
        var fix = game.ReadMap(frame, scene, token);
        token.ThrowIfCancellationRequested();
        if (fix == null)
        {
            if (_zoomAttempts > 0) _dragOnly = true;
            _projected = null;
            if (_registrationMisses > 0 && _lastMissFrame == frame.Sequence)
                return Teleport?.Locating == true || run.NowMs - _unregisteredAt < 5500 ? LocationState.Observing : LocationState.Unavailable;
            _lastMissFrame = frame.Sequence;
            _retryRegistrationAt = run.NowMs + 120;
            if (++_registrationMisses == 1) _unregisteredAt = run.NowMs;
            if (Geometry.RetryRegistration(_anchor != null, _registrationMisses, run.NowMs - _unregisteredAt))
                return LocationState.Observing;
            if (_region != null && _anchor != null && scene.Overlay == null &&
                CheckRegion(frame, scene, run, true)) return LocationState.Observing;
            if (_anchor != null && !_viewportReset && scene.Page == "ap.map" && scene.Overlay == null)
                return RecoverViewport(frame, scene, run, "registration");
            if (!_triedOtherLayer && scene.Page == "ap.map" && scene.Hits.ContainsKey("region"))
            {
                _triedOtherLayer = true;
                _registrationMisses = 0;
                game.Navigation.Go(game, scene, "ap.region", run);
                return LocationState.Observing;
            }
            if (_anchor != null) return LocationState.Unavailable;
            // Return to the measured local terrain when the map has no distinctive features.
            _needMap = false;
            _closing = true;
            game.Navigation.Reset();
            return LocationState.Observing;
        }

        if (_anchor is { } anchor)
        {
            _registrationMisses = 0;
            var target = fix.Project(anchor);
            var box = fix.Viewport.Intersect(frame.Content);
            if (box.Width < 40 || box.Height < 40) return LocationState.Unavailable;
            int pad = Math.Clamp((int)Math.Round(frame.Content.Height / 30d), 12, Math.Min(box.Width, box.Height) / 3);
            var safe = new PixelRect(box.X + pad, box.Y + pad, box.Width - 2 * pad, box.Height - 2 * pad);
            if (scene.Overlay != null || !game.IsCurrent(frame) || scene.FrameId != frame.Sequence ||
                _zoomFrame == frame.Sequence) return LocationState.Observing;
            double scale = MapZoomHints.Scale(fix.WorldUnitsPerPixel, frame.Content.Height);
            if (!_viewportReset && !_enlarged && !InTransit && scene.Page == "ap.map" &&
                _node != null && ZoomHints.ShouldEnlarge(game.TargetMap, _node.Id, scale))
                return RecoverViewport(frame, scene, run, "knownScale");
            if (!_dragOnly && _zoomAttempts == 0 && !safe.Contains(target))
            {
                _scaleBefore = fix.WorldUnitsPerPixel;
                return Zoom(frame, scene, run);
            }
            if (_zoomAttempts == 3 && !_dragOnly && _scaleBefore > 0)
            {
                _scaleAfter = fix.WorldUnitsPerPixel;
                run.Log.Add("nav.panning", $"height={frame.Content.Height} before={_scaleBefore:F4} after={_scaleAfter:F4} ratio={_scaleAfter / _scaleBefore:F2}");
            }
            _dragOnly = true;
            if (!safe.Contains(target))
            {
                _projected = null;
                if (++_pans > 12) return RecoverViewport(frame, scene, run, "panLimit");
                bool stalled = _priorTarget is { } prior && Math.Abs(prior.X - target.X) < 28 &&
                    Math.Abs(prior.Y - target.Y) < 28;
                _stalledPans = stalled ? _stalledPans + 1 : 0;
                _priorTarget = target;
                if (_stalledPans >= 3) return RecoverViewport(frame, scene, run, "stalled");
                var (start, end) = Geometry.MapPan(safe, target, _stalledPans);
                // Allow map pan inertia to settle before re-projecting and clicking the teleport icon.
                game.Act(run, scene, new(InputKind.Drag, DurationMs: 320, From: start, To: end), 900);
                run.Status("nav.panning");
                return LocationState.Observing;
            }
            // Panning and zooming can continue well after the drag input ends.
            if (_projected != null && _projectionFrame == frame.Sequence)
                return run.NowMs - _projectionSince < 5500 ? LocationState.Observing : LocationState.Unavailable;
            _projectionFrame = frame.Sequence;
            var previous = _projected;
            _projected = target;
            if (previous == null) _projectionSince = run.NowMs;
            if (previous is not { } priorPixel || !Geometry.Settled(priorPixel, target, frame.Content.Height))
                return run.NowMs - _projectionSince < 5500 ? LocationState.Observing : RecoverViewport(frame, scene, run, "unstable");
            _projected = null;
            if (!game.IsCurrent(frame)) return LocationState.Observing;
            if (Geometry.MapSelection(target, safe, frame.Content.Height, _teleportTries) is not { } hit)
                return RecoverViewport(frame, scene, run, "selection");
            _selectedScale = scale;
            _detailSeenAt = run.NowMs;
            game.Act(run, scene, new(InputKind.Click, From: hit), 550);
            _teleportTries++;
            _optionClicks = 0;
            _optionScrolls = 0;
            _lastOptions = null;
            run.Log.Add("nav.selectAnchor", $"try={_teleportTries} project={target.X},{target.Y} click={hit.X},{hit.Y} inliers={fix.Inliers}");
            _requestedDetail = true;
            _clickUntil = run.NowMs + 2200;
            run.Status("nav.selectAnchor");
            return LocationState.Observing;
        }
        if (fix.Position is { } player)
        {
            if (_mapCycles > 0 && !_continuity.Landing && _mapSeed is { } last &&
                player.DistanceTo(last) <= 36 && game.Locator!.TerrainScore(player) < 50)
            {
                _recoveryFix = player;
                _recoveryFrame = frame.Sequence;
                _recoveryAt = frame.CapturedMs;
            }
            _mapSeed = player;
            if (!_continuity.Landing)
            {
                game.Spatial.Reset();
                run.Measure(player, fix.Score);
            }
        }
        _needMap = false;
        _closing = true;
        game.Navigation.Reset();
        return LocationState.Observing;
    }
}
