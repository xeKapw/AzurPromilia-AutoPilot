using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Apap.Core;

namespace Apap.Windows;

public sealed partial class CloudDevice
{
    private const double ReleaseTimeoutSeconds = 2.0;
    private const double ReleaseRetrySeconds = 0.15;
    private const int MaxHoldMs = 2000;
    private long _keyRenewals;
    private long _keyRenewalAttempts;

    private sealed class Press
    {
        public required string Id { get; init; }
        public required double Stamp { get; init; }
        public required double Owner { get; init; }
        public required int X { get; init; }
        public required int Y { get; init; }
        public required bool IsKey { get; init; }
        public required string Button { get; init; }
        public CloudKey Key { get; init; }
        public double Expires { get; set; }
        public bool Releasing { get; set; }
        public bool Superseded { get; set; }
        public CancellationTokenSource? Timer { get; set; }
        public CancellationTokenSource? Dispatch { get; set; }
        public Task? ReleaseTask { get; set; }
    }

    private readonly Lock _lifecycle = new();
    private readonly ConcurrentDictionary<string, Press> _held = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _grant = new(1, 1);
    private long _revision;
    private long _releasedRevision;
    private int _inputClosed;

    private bool Current(long generation) =>
        !_closing && Volatile.Read(ref _inputClosed) == 0 &&
        generation == Interlocked.Read(ref _generation);

    private bool CurrentLocked(long generation) =>
        !_closing && Volatile.Read(ref _inputClosed) == 0 &&
        generation == Interlocked.Read(ref _generation);

    private void InterruptInput(bool clearOwner, bool closeInput)
    {
        long revision;
        Press[] presses;
        lock (_lifecycle)
        {
            if (closeInput) Volatile.Write(ref _inputClosed, 1);
            if (clearOwner) Volatile.Write(ref _owner, 0);
            Interlocked.Increment(ref _generation);
            revision = Interlocked.Increment(ref _revision);
            while (_queue.Reader.TryRead(out _)) { }
            presses = _held.Values.ToArray();
            foreach (var press in presses)
            {
                try { press.Dispatch?.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
        _ = Task.Run(() => ReleaseAllSafeAsync(false, revision, presses));
    }

    private void RevokeInput(long runId)
    {
        long revision;
        Press[] presses;
        lock (_lifecycle)
        {
            if (runId == 0 || Interlocked.Read(ref _owner) != runId) return;
            Volatile.Write(ref _owner, 0);
            Interlocked.Increment(ref _generation);
            revision = Interlocked.Increment(ref _revision);
            while (_queue.Reader.TryRead(out _)) { }
            presses = _held.Values.ToArray();
            foreach (var press in presses)
            {
                try { press.Dispatch?.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
        _ = Task.Run(() => ReleaseAllSafeAsync(false, revision, presses));
    }

    private async Task ReleaseAllSafeAsync(bool closing, long revision, Press[]? presses)
    {
        try { await ReleaseAllAsync(closing, revision, presses).ConfigureAwait(false); }
        catch (Exception error) { Debug.WriteLine(error); }
    }

    public void BeginStopInput() => InterruptInput(clearOwner: true, closeInput: true);

    public void StopInput()
    {
        BeginStopInput();
        try { WaitForReleaseAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
    }

    public void EmergencyRelease() => InterruptInput(clearOwner: true, closeInput: false);

    private void Invalidate() => InterruptInput(clearOwner: false, closeInput: false);

    public async Task WaitForReleaseAsync(CancellationToken token)
    {
        long revision = Interlocked.Read(ref _revision);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(ReleaseTimeoutSeconds));
        while (Interlocked.Read(ref _releasedRevision) < revision)
            await Task.Delay(8, limit.Token).ConfigureAwait(false);
    }

    private async Task<Press?> PressAsync(string id, bool isKey, string button, CloudKey key, int x, int y,
        double? untilEpochMs, long generation)
    {
        await _grant.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            if (!Current(generation)) return null;
            if (_held.TryGetValue(id, out var existing) && existing.Expires > Now && !existing.Releasing)
            {
                if (!isKey || untilEpochMs is not { } extended) return existing;
                // The page and the desktop must agree on the same key-up deadline.
                // Never send a second key-down or revive a press already being released.
                Interlocked.Increment(ref _keyRenewalAttempts);
                var expression = $"window.__apapCloud?.renewKey({Json(id)},{Json(existing.Stamp)},{Json(existing.Owner)},{Json(extended)})";
                var reply = await Require.Page.EvaluateAsync(expression, 500, _life.Token).ConfigureAwait(false);
                lock (_lifecycle)
                {
                    if (!CurrentLocked(generation) || existing.Releasing ||
                        !_held.TryGetValue(id, out var held) || held != existing) return null;
                    double remaining = (extended - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000.0;
                    if (reply is { ValueKind: JsonValueKind.True } && remaining > 0 && existing.Expires > Now)
                    {
                        Interlocked.Increment(ref _keyRenewals);
                        Schedule(existing, Now + Math.Min(MaxHoldMs / 1000.0, remaining));
                        return existing;
                    }
                }
                await ReleaseAsync(existing, closing: false).ConfigureAwait(false);
                return null;
            }
            if (existing is not null)
            {
                existing.Superseded = true;
                if (!await ReleaseAsync(existing, closing: false).ConfigureAwait(false)) return null;
                if (!Current(generation)) return null;
            }
            var grant = await ArmAsync("down", id, x, y, untilEpochMs).ConfigureAwait(false);
            if (grant is null) return null;
            if (!Current(generation))
            {
                await CancelGrantAsync(grant.Token).ConfigureAwait(false);
                return null;
            }

            var fields = new Dictionary<string, object?>();
            Dictionary<string, object?> payload;
            if (isKey)
            {
                fields["type"] = "keyDown";
                fields["key"] = key.Key;
                fields["code"] = key.Code;
                fields["windowsVirtualKeyCode"] = key.VirtualKey;
                fields["autoRepeat"] = existing is not null;
                fields["timestamp"] = grant.Token;
                fields["modifiers"] = grant.Modifiers;
                payload = fields;
            }
            else
            {
                fields["type"] = "mousePressed";
                fields["x"] = grant.X;
                fields["y"] = grant.Y;
                fields["button"] = button;
                fields["buttons"] = grant.Buttons;
                fields["clickCount"] = 1;
                fields["timestamp"] = grant.Token;
                fields["modifiers"] = grant.Modifiers;
                payload = fields;
            }
            var press = new Press
            {
                Id = id, Stamp = grant.Stamp, Owner = grant.Token,
                X = isKey ? 0 : x, Y = isKey ? 0 : y, IsKey = isKey, Button = button, Key = key,
            };
            double lease = untilEpochMs is { } until
                ? Math.Max(0, (until - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000.0)
                : MaxHoldMs / 1000.0;
            lock (_lifecycle)
            {
                if (!CurrentLocked(generation)) return null;
                press.Dispatch = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
                _held[id] = press;
                Schedule(press, Now + Math.Max(0.001, lease));
            }
            Task<JsonElement?> send;
            lock (_lifecycle)
            {
                if (!CurrentLocked(generation))
                {
                    var dispatch = press.Dispatch;
                    press.Dispatch = null;
                    try { dispatch?.Cancel(); } catch (ObjectDisposedException) { }
                    dispatch?.Dispose();
                    _ = ReleaseAsync(press, closing: false);
                    return null;
                }
                send = Require.Page.SendAsync(isKey ? "Input.dispatchKeyEvent" : "Input.dispatchMouseEvent",
                    payload, 4000, press.Dispatch.Token);
            }
            try
            {
                await send.ConfigureAwait(false);
                if (!Current(generation))
                {
                    _ = ReleaseAsync(press, closing: false);
                    return press;
                }
                CloudDelivery delivery;
                try { delivery = await ReceiptAsync("down", id, grant.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    Interlocked.Increment(ref _errors);
                    Report("cloud.sendError", $"{id} receipt {error.GetType().Name}");
                    delivery = CloudDelivery.Ambiguous;
                }
                if (delivery != CloudDelivery.Delivered) _ = ReleaseAsync(press, closing: false);
                return press;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _errors);
                Report("cloud.sendError", $"{id} {error.GetType().Name}");
                _ = ReleaseAsync(press, closing: false);
                return press;
            }
            finally
            {
                lock (_lifecycle)
                {
                    press.Dispatch?.Dispose();
                    press.Dispatch = null;
                }
            }
        }
        finally { _grant.Release(); }
    }

    private void Schedule(Press press, double deadline)
    {
        press.Expires = deadline;
        press.Timer?.Cancel();
        press.Timer?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        press.Timer = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay((int)Math.Max(0, (deadline - Now) * 1000), token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            lock (_lifecycle)
            {
                if (press.Timer != cts || press.Releasing || !_held.TryGetValue(press.Id, out var held) || held != press) return;
                press.Releasing = true;
            }
            await ReleaseAsync(press, closing: false).ConfigureAwait(false);
        });
    }

    private Task<bool> ReleaseAsync(Press press, bool closing)
    {
        Task task;
        lock (_lifecycle)
        {
            press.Releasing = true;
            var existing = press.ReleaseTask;
            if (existing is { IsCompleted: false })
            {
                task = existing;
            }
            else
            {
                task = ReleaseCoreAsync(press, closing);
                press.ReleaseTask = task;
            }
        }
        return AwaitRelease(task, press);
    }

    private async Task<bool> AwaitRelease(Task task, Press press)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(ReleaseTimeoutSeconds)).ConfigureAwait(false);
            return !_held.TryGetValue(press.Id, out var current) || !ReferenceEquals(current, press);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    private enum ReleaseOutcome { Confirmed, Pending }

    private async Task ReleaseCoreAsync(Press press, bool closing)
    {
        int attempt = 0;
        string problem = "";
        try
        {
            while (!_life.IsCancellationRequested && !Displaced(press))
            {
                attempt++;
                if (!Connected)
                {
                    if (attempt == 1) Report("cloud.releaseError", $"{press.Id} disconnected");
                    if (closing) break;
                    try { await Task.Delay((int)(ReleaseRetrySeconds * 1000), _life.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
                ReleaseOutcome outcome;
                try
                {
                    await CancelGrantAsync(press.Owner).ConfigureAwait(false);
                    outcome = await ReleaseOnceAsync(press).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    outcome = ReleaseOutcome.Pending;
                    problem = $" {error.GetType().Name}";
                }
                if (outcome == ReleaseOutcome.Confirmed) { Forget(press); break; }
                if (attempt == 1)
                {
                    Interlocked.Increment(ref _errors);
                    Report("cloud.releaseError", $"{press.Id} attempt=1{problem}");
                }
                else if (attempt % 10 == 0) Report("cloud.releaseError", $"{press.Id} attempt={attempt}{problem}");
                if (closing) break;
                try { await Task.Delay((int)(ReleaseRetrySeconds * 1000), _life.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            press.Timer?.Cancel();
            press.Timer?.Dispose();
            press.Timer = null;
        }
    }

    private async Task<bool> CancelGrantAsync(double token)
    {
        if (!Connected) return false;
        var reply = await Require.Page.EvaluateAsync(
            $"window.__apapCloud ? window.__apapCloud.cancelGrant({token.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}) : false",
            1500).ConfigureAwait(false);
        return reply is { ValueKind: JsonValueKind.True };
    }

    private async Task<ReleaseOutcome> ReleaseOnceAsync(Press press)
    {
        int px = press.IsKey ? 0 : _pointer?.X ?? press.X;
        int py = press.IsKey ? 0 : _pointer?.Y ?? press.Y;
        var expression = $"window.__apapCloud ? window.__apapCloud.releaseState({Json(press.Id)},{press.Stamp.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)},{press.Owner},{px},{py}) : null";
        var reply = await Require.Page.EvaluateAsync(expression, 3000).ConfigureAwait(false);
        if (reply is { ValueKind: JsonValueKind.String }) return ReleaseOutcome.Pending;
        if (reply is not { ValueKind: JsonValueKind.Object } grant) return ReleaseOutcome.Pending;
        if (!grant.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.Number) return ReleaseOutcome.Pending;
        double owner = token.GetDouble();
        var payload = new Dictionary<string, object?>();
        if (press.IsKey)
        {
            payload["type"] = "keyUp";
            payload["key"] = press.Key.Key;
            payload["code"] = press.Key.Code;
            payload["windowsVirtualKeyCode"] = press.Key.VirtualKey;
            payload["timestamp"] = owner;
            payload["modifiers"] = IntField(grant, "modifiers", 0);
        }
        else
        {
            payload["type"] = "mouseReleased";
            payload["x"] = IntField(grant, "x", press.X);
            payload["y"] = IntField(grant, "y", press.Y);
            payload["button"] = press.Button;
            payload["buttons"] = IntField(grant, "buttons", 0);
            payload["clickCount"] = 1;
            payload["timestamp"] = owner;
            payload["modifiers"] = IntField(grant, "modifiers", 0);
        }
        await Require.Page.SendAsync(press.IsKey ? "Input.dispatchKeyEvent" : "Input.dispatchMouseEvent",
            payload, 4000).ConfigureAwait(false);
        CloudDelivery receipt;
        try { receipt = await ReceiptAsync("up", press.Id, owner).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            receipt = CloudDelivery.Ambiguous;
            Report("cloud.releaseError", $"{press.Id} receipt {error.GetType().Name}");
        }
        return receipt == CloudDelivery.Delivered ? ReleaseOutcome.Confirmed : ReleaseOutcome.Pending;
    }

    private bool Displaced(Press press) =>
        press.Superseded && _held.TryGetValue(press.Id, out var current) && !ReferenceEquals(current, press);

    private void Forget(Press press)
    {
        if (_held.TryGetValue(press.Id, out var current) && ReferenceEquals(current, press))
            _held.TryRemove(press.Id, out _);
    }

    private async Task ReleaseAllAsync(bool closing, long revision, Press[]? snapshot = null)
    {
        var presses = snapshot ?? _held.Values.ToArray();
        if (presses.Length > 0)
        {
            await Task.WhenAll(presses.Select(p => ReleaseAsync(p, closing))).ConfigureAwait(false);
            int confirmed = presses.Count(p => !_held.TryGetValue(p.Id, out var current) || !ReferenceEquals(current, p));
            Report("cloud.releaseAll", $"confirmed={confirmed} unconfirmed={presses.Length - confirmed}");
        }
        MarkReleased(revision);
    }

    private void MarkReleased(long revision)
    {
        while (true)
        {
            long seen = Interlocked.Read(ref _releasedRevision);
            if (revision <= seen) return;
            if (Interlocked.CompareExchange(ref _releasedRevision, revision, seen) == seen) return;
        }
    }
}
