using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Apap.Windows;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    internal void RecordSession(string detail, bool failure = false) => _log.Add("session.event", detail, failure);
    internal void RecordExit(string source) => _log.Add("session.stop." + source, "Worker.shutdown");
    internal (string Game, string Launcher) SessionPaths => (_settings.GameExe, _settings.LauncherExe);
    private int _loginPending = 1;
    private bool _interactive;
    internal volatile bool PreviewRequested;

    private bool SessionIdle => !_closed && !_updating && !_installingOcr && _homeAlarm.Due == null &&
        !Automating && _engine.WhenStopped().IsCompleted;

    internal bool CanSwitch
    {
        get
        {
            lock (_control)
                return !_maintaining && _commands == 0 && _changes.CurrentCount != 0 && SessionIdle;
        }
    }

    internal async Task MaintainAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        var gameWindow = _child ? new ChildGameWindow() : null;
        var dialogs = _child ? new ChildDialogMonitor() : null;
        long nextDialog = 0;
        long nextCheck = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try { Maintain(PreviewRequested); }
                catch (Exception error) { NoteFault(error); }
                if (dialogs != null && Environment.TickCount64 >= nextDialog)
                {
                    nextDialog = Environment.TickCount64 + 4000;
                    try
                    {
                        bool Enabled() => !_interactive && !_closed && _settings.SessionClean && !token.IsCancellationRequested;
                        lock (_control) { if (!Enabled()) dialogs.Reset(); }
                        if (Enabled() && dialogs.Check(send =>
                        {
                            lock (_control) return Enabled() && send();
                        }) is { } key) RecordSession(_text(key) + (key == "session.cleanSent" ? " kmenureg.exe 0xc0000142" : ""));
                    }
                    catch (Exception error)
                    {
                        nextDialog += 56000;
                        RecordSession($"session.clean {RecentLog.ExceptionDetail(error)}", true);
                    }
                }
                if (gameWindow == null || Environment.TickCount64 < nextCheck) continue;
                try
                {
                    var result = gameWindow.Check(_settings.GameExe, out var dimensions);
                    nextCheck = Environment.TickCount64 + (result == false ? 30000 : 1000);
                    if (result.HasValue) RecordSession($"game.borderless={result.Value} {dimensions}", !result.Value);
                }
                catch (Exception error)
                {
                    nextCheck = Environment.TickCount64 + 30000;
                    RecordSession($"game.borderless.check {RecentLog.ExceptionDetail(error)}", true);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    internal void ReleaseSessionInput() => _device.EmergencyRelease();

    internal async Task PreviewLease(bool interactive, CancellationToken token)
    {
        lock (_control)
        {
            if (!interactive) { _interactive = false; return; }
            if (_interactive) return;
            if (_homeAlarm.Due != null || _closed) throw new DataError("session.guard.busy");
            _intent++; // Also invalidate a start still resolving its resources.
            _engine.Pause();
            _interactive = true;
        }
        // Wait for the input thread to process the revocation before admitting manual input.
        await _device.WaitForReleaseAsync(token);
    }

    internal void ConfirmTakeover()
    {
        lock (_control)
        {
            if (!_interactive || _closed) throw new DataError("error.cancelled");
            _engine.ConfirmTakeover();
        }
    }
}

internal sealed partial class SessionRpc
{
    public static async Task<int> WorkerAsync(string[] args, string root, string content)
    {
        if (args is not ["--next-child", var name, var parent, var session, "--data", _, "--log-session", var logSession] ||
            !LogRetention.ValidSession(logSession) ||
            !name.StartsWith("ApapNext-", StringComparison.Ordinal) || !Guid.TryParseExact(name[9..], "N", out _) ||
            !int.TryParse(parent, out int pid) || !int.TryParse(session, out int sid)) return 2;
        try
        {
            using var host = new SessionPeer(pid);
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, Options);
            using var urgent = new NamedPipeClientStream(".", name + "-stop", PipeDirection.InOut, Options);
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Task.WhenAll(pipe.ConnectAsync(lifetime.Token), urgent.ConnectAsync(lifetime.Token));
            SessionPipe.Verify(host, sid, pipe, urgent);
            await ReadReady(pipe, lifetime.Token);
            // Only the verified peer receives this fixed-size, pre-ready error packet.
            byte phase = 2;
            try
            {
                using var ownership = LockData(root);
                phase = 3;
                Program.LoadText();
                await using var w = new Workbench(root, content, Program.Text, child: true, logSession: logSession);
                phase = 1;
                try { await Serve(w, pipe, urgent, lifetime); }
                catch (Exception error)
                {
                    w.RecordSession($"{Program.Text("session.lost")} | Worker.{error.GetType().Name} CLR=0x{error.HResult:X8}", true);
                    throw;
                }
            }
            catch (Exception error) when (phase != 1)
            {
                byte[] packet = [phase, .. BitConverter.GetBytes(error.HResult)];
                await pipe.WriteAsync(packet, lifetime.Token);
                throw;
            }
            return 0;
        }
        catch (Exception error)
        {
            Trace.TraceError("Worker: {0} CLR=0x{1:X8}", error.GetType().Name, error.HResult);
            return 1;
        }
    }

    private static async Task Serve(Workbench w, Stream pipe, Stream urgent, CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        using var output = new SemaphoreSlim(1, 1);
        using var acknowledgements = new SemaphoreSlim(1, 1);
        using var images = new SemaphoreSlim(2, 2);
        var admission = new Lock();
        int epoch = 0, completedEpoch = 0;
        bool Stale(Request r) => r.Epoch != Volatile.Read(ref epoch) || r.Epoch != completedEpoch || Environment.TickCount64 >= r.Until;
        using var onLoss = token.Register(w.ReleaseSessionInput);

        async Task Acknowledge(long id)
        {
            await acknowledgements.WaitAsync(token);
            try { await Write(urgent, new Header(id, 0, null, null), token); }
            catch { lifetime.Cancel(); throw; }
            finally { acknowledgements.Release(); }
        }

        async Task EmergencyLoop()
        {
            byte[] signal = new byte[1];
            var replies = new List<Task>();
            try
            {
                while (true)
                {
                    await urgent.ReadExactlyAsync(signal, token);
                    replies.RemoveAll(reply => reply.IsCompletedSuccessfully);
                    if (signal[0] == MarkSignal)
                    {
                        w.MarkAnomaly();
                        continue;
                    }
                    if (signal[0] == PulseSignal)
                    {
                        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
                        // Keep reading stops even while an acknowledgement is pending.
                        replies.Add(Acknowledge(0));
                        continue;
                    }
                    if (signal[0] is not (StopSignal or ButtonSignal or FeedbackSignal or F11Signal or DisconnectSignal or ExitSignal)) throw new InvalidDataException();
                    int next = Interlocked.Increment(ref epoch);
                    w.ReleaseSessionInput();
                    bool feedback = signal[0] is FeedbackSignal or F11Signal;
                    string source = signal[0] switch
                    {
                        StopSignal => "F10", F11Signal => "F11", DisconnectSignal => "disconnect",
                        ExitSignal => "exit", _ => "button"
                    };
                    // Advance before admitting another start. Already admitted starts carry
                    // the previous Workbench intent, invalidated by SessionEmergency.
                    lock (admission)
                    {
                        if (signal[0] is DisconnectSignal or ExitSignal)
                        {
                            w.BeginShutdown();
                            w.RecordExit(source);
                        }
                        else if (signal[0] == ButtonSignal) w.Stop(source);
                        else w.SessionEmergency(feedback, source);
                        completedEpoch = next;
                    }
                    if (signal[0] == FeedbackSignal)
                    {
                        byte[] id = new byte[sizeof(long)];
                        await urgent.ReadExactlyAsync(id, token);
                        replies.Add(Acknowledge(BitConverter.ToInt64(id)));
                    }
                }
            }
            finally
            {
                lifetime.Cancel();
                await Task.WhenAll(replies);
            }
        }

        async Task Reply(Request request, Result result, string? error = null)
        {
            try
            {
                await output.WaitAsync(token);
                try
                {
                    await Write(pipe, new Header(request.Id, result.Bytes.Length, result.Type, error), token);
                    if (result.Bytes.Length != 0) await pipe.WriteAsync(result.Bytes, token);
                }
                finally { output.Release(); }
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch { lifetime.Cancel(); throw; }
        }

        async Task Dispatch(Request r, int intent, string? rejection)
        {
            var value = r.Value;
            var result = new Result([]);
            try
            {
                token.ThrowIfCancellationRequested();
                if (rejection != null || Environment.TickCount64 >= r.Until) throw new DataError(rejection ?? "error.cancelled");
                switch (r.Op)
                {
                    case "sessionLog":
                        w.RecordSession(value.GetProperty("detail").GetString()!, value.GetProperty("failure").GetBoolean());
                        break;
                    case "preview": await w.PreviewLease(value.GetBoolean(), token); break;
                    case "previewReady": w.ConfirmTakeover(); break;
                    case "launchGame":
                        w.LaunchSessionGame(() =>
                        {
                            // Commit only after path checks and process enumeration. Once
                            // admitted, the OS launch must not hold up emergency release.
                            lock (admission)
                            {
                                token.ThrowIfCancellationRequested();
                                if (Stale(r))
                                    throw new DataError("error.cancelled");
                            }
                        });
                        break;
                    case "tick":
                        if (value.GetProperty("paint").GetBoolean())
                            result = new(JsonSerializer.SerializeToUtf8Bytes(new { @event = "tick", data = w.Snapshot(true, null, out _, value.GetProperty("fullLogs").GetBoolean()) }, JsonFile.Options));
                        break;
                    case "invoke":
                        string command = value.GetProperty("command").GetString()!;
                        var data = await w.InvokeAsync(command, value.GetProperty("body"),
                            value.TryGetProperty("file", out var file) ? file.GetString() : null, intent, token);
                        result = new(JsonSerializer.SerializeToUtf8Bytes(new { id = value.GetProperty("id"), ok = true, data }, JsonFile.Options));
                        break;
                    case "image":
                        await images.WaitAsync(token);
                        try
                        {
                            if (Environment.TickCount64 >= r.Until) throw new DataError("error.cancelled");
                            result = await Render(w, new Uri(value.GetString()!), token);
                            await Reply(r, result);
                            return;
                        }
                        finally { images.Release(); }
                    case "pause": break;
                    default: throw new InvalidDataException();
                }
            }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) return;
                string key = w.NoteFault(error, r.Op == "invoke" ? value.GetProperty("command").GetString() ?? r.Op : r.Op);
                if (r.Op == "launchGame")
                {
                    if (value.ValueKind == JsonValueKind.True)
                        w.RecordSession($"{Program.Text("session.launch")} | {Program.Text(key)} | {key} CLR=0x{error.HResult:X8}", true);
                    result = new(Encoding.UTF8.GetBytes(key));
                }
                else if (r.Op == "invoke")
                    result = new(JsonSerializer.SerializeToUtf8Bytes(new { id = value.GetProperty("id"), ok = false, error = key }));
                else { await Reply(r, result, key); return; }
            }
            await Reply(r, result);
        }

        var jobs = new List<Task> { Task.Run(EmergencyLoop), w.MaintainAsync(token) };
        try
        {
            lifetime.CancelAfter(TimeSpan.FromSeconds(30));
            await pipe.WriteAsync(new byte[] { 1 }, token);
            while (true)
            {
                var request = await Read<Request>(pipe, token);
                token.ThrowIfCancellationRequested();
                if (request.Op == "exit")
                {
                    w.ReleaseSessionInput();
                    w.BeginShutdown();
                    await Acknowledge(request.Id);
                    w.RecordSession("Worker.exit.ack");
                    return;
                }

                // Capture ordering synchronously, before scheduling slow WebView work.
                int intent = 0;
                string? rejection = null;
                if (request.Op == "tick") w.PreviewRequested = request.Value.GetProperty("preview").GetBoolean();
                if (request.Op is "invoke" or "pause")
                {
                    string command = request.Op == "invoke" ? request.Value.GetProperty("command").GetString()! : request.Op;
                    lock (admission)
                    {
                        if (command is "start" or "explore" or "codexScanStart" or "codexFarmStart" or "resume" &&
                            Stale(request)) rejection = "error.cancelled";
                        else if (command is "feedbackMark" or "stop") rejection = "error.cancelled";
                        else try { intent = w.ReceiveControl(command); }
                        catch (DataError error) { rejection = error.Key; }
                    }
                }
                jobs.RemoveAll(job => job.IsCompletedSuccessfully);
                jobs.Add(Task.Run(() => Dispatch(request, intent, rejection)));
            }
        }
        finally
        {
            w.ReleaseSessionInput();
            w.BeginShutdown(); // Also fence starts and reservations on pipe loss or heartbeat expiry.
            lifetime.Cancel();
            long start = Environment.TickCount64;
            w.RecordSession("Worker.drain.begin");
            try { await Task.WhenAll(jobs); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { w.RecordSession($"Worker.drain.end ms={Environment.TickCount64 - start}"); }
        }
    }

    private static async Task<Result> Render(Workbench w, Uri uri, CancellationToken token)
    {
        var image = SessionResource.Parse(uri) ?? throw new UnauthorizedAccessException();
        if (image.Generated)
            return await image.Generate(w, token) is { } item && item.Bytes.Length <= MaxPayload
                ? new(item.Bytes, item.ContentType) : new([]);
        string? file = image.FilePath(w);
        if (file == null) return new([]);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        long length = stream.Length;
        if (length > MaxPayload) return new([]);
        byte[] bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return new(bytes, image.ContentType);
    }
}
