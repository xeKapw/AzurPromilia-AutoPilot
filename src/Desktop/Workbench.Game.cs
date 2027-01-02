using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.KiboDuel;
using Apap.Windows;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private static Settings ReadSettings(Settings candidate)
    {
        var normalized = candidate.Normalize();
        GameDevice.CheckBindings(normalized.Device.StopKey, normalized.Bindings
            .Where(pair => !(pair.Key is "attack" or "counter" && pair.Value is "LButton" or "RButton"))
            .Select(pair => pair.Value)
            .Concat(normalized.SwitchParty ? normalized.PartyKeys.Split(',') : Array.Empty<string>()));
        return normalized;
    }

    private void ValidateGamePaths(Settings settings)
    {
        if (!_child && settings.Cloud?.Enabled == true) return;
        if (!settings.AutoRestart && !settings.AutoStartGame && !settings.RestartFrozenGame) return;
        if (!GameDevice.IsClientPath(settings.GameExe)) throw new DataError("settings.exe");
        if (!GameDevice.MatchesProcessName(settings.GameExe, settings.Device.ProcessName))
            throw new DataError("game.wrongProcess");
        if (!GameDevice.IsClientPath(settings.LauncherExe)) throw new DataError("game.launcherRequired");
        if (settings.GameExe.Equals(settings.LauncherExe, StringComparison.OrdinalIgnoreCase))
            throw new DataError("settings.sameExe");
    }

    // One start per queue, deferred until the first job actually gets control.
    private Func<RunContext, CancellationToken, Task?>? PrepareGame(Settings settings, GameAssets assets,
        Func<CancellationToken, Task>? closeMainClients)
    {
        var cloud = _cloud;
        bool initial = cloud == null && settings.AutoStartGame;
        bool restartPending = false;
        if (closeMainClients == null && !initial && !settings.AutoRestart && !settings.RestartFrozenGame) return null;
        long missing = 0, nextLaunch = 0, nextSample = 0, alert = SpecialAlertAt;
        CancellationToken active = default;
        bool Interrupted() => cloud?.StreamInterrupted ?? _local.ClientHung(settings.GameExe);
        bool Protected(RunContext run) => !GameStartPolicy.CanRestart(run.Live.Page, run.Live.Overlay, SpecialAlertAt != alert);

        return (run, pulse) =>
        {
            long now = Environment.TickCount64;
            if (active != pulse)
            {
                // An explicit resume acknowledges the previous alert. Never count paused time as an outage.
                if (active.CanBeCanceled) alert = SpecialAlertAt;
                active = pulse;
                missing = 0;
            }
            if (closeMainClients != null || initial) return PrepareAsync(run, pulse, first: true);
            if (restartPending) return PrepareAsync(run, pulse);
            if (settings.AutoRestart && _local.Status.State == "device.missing")
            {
                if (missing == 0) missing = now;
                if (now - missing >= 15000 && now >= nextLaunch && SpecialAlertAt == alert && run.Live.Overlay.Length == 0)
                    return PrepareAsync(run, pulse, exited: true);
                return null;
            }
            missing = 0;
            if (!settings.RestartFrozenGame || now < nextSample) return null;
            nextSample = now + 2000;
            return !Protected(run) && Interrupted() ? PrepareAsync(run, pulse) : null;
        };

        async Task PrepareAsync(RunContext run, CancellationToken pulse, bool first = false, bool exited = false)
        {
            try
            {
                pulse.ThrowIfCancellationRequested();
                run.Release();
                await _device.WaitForReleaseAsync(pulse).ConfigureAwait(false);
                if (closeMainClients != null)
                {
                    run.Status("session.closingClients");
                    await closeMainClients(pulse).ConfigureAwait(false);
                    closeMainClients = null;
                    pulse.ThrowIfCancellationRequested();
                    run.Stage("session.event", "mainClients=cleared");
                    if (!initial) return;
                }
                if (!first && !exited && !restartPending)
                {
                    run.Status("game.waitResponse");
                    long until = Environment.TickCount64 + 120000;
                    do
                    {
                        await Task.Delay(2000, pulse).ConfigureAwait(false);
                        if (Protected(run) || !Interrupted()) return;
                    } while (Environment.TickCount64 < until);
                    if (cloud == null)
                    {
                        try { await _local.CloseHungClientAsync(settings.GameExe, pulse).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (pulse.IsCancellationRequested)
                        {
                            // A close may already have been accepted. Resume may relaunch but must not repeat the close.
                            restartPending = true;
                            throw;
                        }
                    }
                }
                restartPending = !first;
                await StartWithRetryAsync(async (_, cancel) =>
                {
                    run.Status(first ? "game.starting" : "game.restarting");
                    if (cloud != null) await RestartCloudGameAsync(cancel).ConfigureAwait(false);
                    else
                    {
                        nextLaunch = Environment.TickCount64 + 120000;
                        var rule = JsonFile.Read<GameDevice.LauncherRule>(
                            Path.Combine(_content, "games", GameLibrary.GameId, "visual", "zh-CN", "launcher.json"));
                        await GameDevice.LaunchOfficialAsync(settings.GameExe, settings.LauncherExe, rule, cancel)
                            .ConfigureAwait(false);
                        run.Status("game.waitWorld");
                        await EnterLocalWorldAsync(run, settings, assets, first, cancel).ConfigureAwait(false);
                    }
                }, pulse).ConfigureAwait(false);
                initial = false;
                restartPending = false;
            }
            catch (Exception error) when (error is not (DataError or OutOfMemoryException) && !pulse.IsCancellationRequested)
            {
                throw new DataError(first ? "game.startFailed" : "game.restartFailed", error);
            }
        }
    }

    private async Task StartWithRetryAsync(Func<int, CancellationToken, Task> start, CancellationToken cancel)
    {
        for (int attempt = 0; ; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(GameStartPolicy.Timeout);
            try
            {
                await start(attempt, limit.Token).ConfigureAwait(false);
                limit.Token.ThrowIfCancellationRequested();
                return;
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                cancel.ThrowIfCancellationRequested();
                if (_cloud is { } cloud)
                {
                    if (cloud.Phase is CloudPhase.Login or CloudPhase.Ended or CloudPhase.Outside)
                        throw new DataError(CloudBrowser.Key(cloud.Phase));
                    if (cloud.SurfaceIssue is "occluded" or "paused") throw new DataError(CloudWaitKey(cloud));
                }
                if (!GameStartPolicy.Retry(attempt, limit.IsCancellationRequested, cancel.IsCancellationRequested))
                    throw new DataError("game.startTimeout");
                _log.Add("game.restarting", "retry=1");
            }
        }
    }

    private async Task EnterLocalWorldAsync(RunContext run, Settings settings, GameAssets assets, bool allowMenu,
        CancellationToken cancel)
    {
        using var vision = new GameVision(assets.VisualRoot, settings.GameLocale, GameDevice.ReadTextAsync,
            assets.ModelRoot, assets.Pages, settings.OcrEngine);
        bool initialDuel = allowMenu && _engine.ActivePlugin == DuelActivity.Spec.Id;
        static bool HasWarning(Scene scene) => scene.Hits.ContainsKey("danger") || scene.Hits.ContainsKey("transportCost") ||
            scene.Hits.ContainsKey("purchaseOffer");
        long lastFrame = -1, nextClick = 0, nextFocus = 0;
        int clicks = 0, focusAttempts = 0;
        string? previous = null;
        void Observe(string state)
        {
            if (previous == state) return;
            previous = state;
            run.Stage(run.Live with { Status = state == "background" ? "device.focus" : "game.waitWorld" }, $"scene={state}");
        }
        while (true)
        {
            await Task.Delay(350, cancel).ConfigureAwait(false);
            var status = _local.Status;
            if (status.WindowId != 0 && !status.Foreground)
            {
                Observe("background");
                if (clicks == 0 && focusAttempts < 3 && Environment.TickCount64 >= nextFocus)
                {
                    cancel.ThrowIfCancellationRequested();
                    _local.FocusWindow();
                    focusAttempts++;
                    nextFocus = Environment.TickCount64 + 3000;
                }
                continue;
            }
            using var frame = _local.Acquire();
            if (frame == null || frame.Sequence == lastFrame || Environment.TickCount64 - frame.CapturedMs > 500)
            {
                Observe("waitFrame");
                continue;
            }
            if (!_local.ClientMatches(settings.GameExe)) { Observe("clientMismatch"); continue; }
            lastFrame = frame.Sequence;
            var scene = await vision.ObserveAsync(frame, null, "ap.title", cancel).ConfigureAwait(false);
            // The title reader can mistake the opponent detail for a normal teleport panel.
            bool duelReady = false;
            if (initialDuel && clicks == 0 && !HasWarning(scene) &&
                scene is { Page: "ap.unknown" or "ap.world", Overlay: null, MiniMap: null } or
                    { Page: "ap.map", Overlay: "ap.teleport" })
            {
                var duel = await vision.ObserveAsync(frame, null, "ap.duel", cancel).ConfigureAwait(false);
                duelReady = duel.DuelMap != null || scene.Overlay == null &&
                    (duel.Page == "ap.duelLobby" || duel.Page == "ap.world" && duel.Hits.ContainsKey("duelNpc"));
                if (duelReady || duel.Overlay != null || HasWarning(duel)) scene = duel;
            }
            cancel.ThrowIfCancellationRequested();
            if (frame.CaptureId != _local.Status.CaptureId || !_local.ClientMatches(settings.GameExe))
            {
                Observe("bindingChanged");
                continue;
            }
            Observe(scene.Page);
            if (scene.Overlay != null || HasWarning(scene)) throw new DataError("game.blocked");
            if (duelReady || scene.Page == "ap.world" && scene.MiniMap != null) return;
            if (allowMenu && clicks == 0 && scene.Page is not ("ap.title" or "ap.unknown" or "ap.loading" or "ap.world")) return;
            if (scene.Page != "ap.title" || !scene.Hits.TryGetValue("startJourney", out var hit) ||
                clicks >= 3 || Environment.TickCount64 < nextClick) continue;
            cancel.ThrowIfCancellationRequested();
            run.SendForFrame(frame, new(InputKind.Click, From: hit.Center, DurationMs: 80));
            nextClick = Environment.TickCount64 + 3000;
            clicks++;
            run.Stage("game.waitWorld", $"request=startJourney try={clicks} capture={frame.CaptureId} errors={status.InputErrors}");
        }
    }
}
