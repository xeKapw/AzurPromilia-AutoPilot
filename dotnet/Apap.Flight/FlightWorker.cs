using Apap.Navigation;
using Apap.Patrol;

namespace Apap.Flight;

public readonly record struct FlightRequestReceipt(bool Succeeded, FlightDepartureFix? Departure = null);

public interface IFlightPlatform : IFlightControls
{
    ValueTask<FlightPose?> ReadPoseAsync(CancellationToken cancellationToken);
    /// <summary>Owns and releases action input while enforcing focus, evidence and cancellation for the full action.</summary>
    ValueTask<FlightRequestReceipt> ExecuteAsync(FlightRequest request, Func<long, TimeSpan> toFlightTime,
        CancellationToken cancellationToken);
}

/// <summary>Runs one flight workflow and schedules input safety independently of frame acquisition and action execution.</summary>
public sealed class FlightWorker(RoutePlan route, GroundPoint initialPosition, IFlightPlatform platform, TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan SafetyInterval = TimeSpan.FromMilliseconds(50);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly FlightControl _control = new(route, initialPosition, platform, timeProvider);
    private int _started;

    public FlightControlState State => _control.State;

    /// <summary>Retries pending key-up receipts after a terminal state. Keep the owning transport alive until acknowledged.</summary>
    public bool RetryKeyRelease()
    {
        if (State.Decision.Phase is not (FlightPhase.Completed or FlightPhase.Stopped or FlightPhase.Failed))
            throw new InvalidOperationException("A flight must finish before retrying cleanup.");
        return _control.CheckSafety().AllKeysReleased;
    }

    public async Task<FlightControlState> RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("A flight worker can only run once.");

        using var watchdogStop = new CancellationTokenSource();
        var watchdog = WatchInputAsync(watchdogStop.Token);
        using var stop = cancellationToken.Register(() => _control.Stop());
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var decision = _control.State.Decision;
                if (decision.Phase is FlightPhase.Stopped or FlightPhase.Completed or FlightPhase.Failed)
                    break;

                if (decision.Request is { } request)
                {
                    if (!platform.CanSend)
                    {
                        _control.CheckSafety();
                        await Task.Delay(SafetyInterval, _clock, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    var receipt = await platform.ExecuteAsync(request, _control.ToFlightTime, cancellationToken).ConfigureAwait(false);
                    if (!_control.Confirm(request.Id, receipt.Succeeded, receipt.Departure))
                        _control.Confirm(request.Id, false);
                }
                else
                {
                    var frame = await platform.ReadPoseAsync(cancellationToken).ConfigureAwait(false);
                    _control.Step(frame, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            _control.Stop();
            await watchdogStop.CancelAsync().ConfigureAwait(false);
            await watchdog.ConfigureAwait(false);
        }
        return _control.CheckSafety();
    }

    private async Task WatchInputAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(SafetyInterval, _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                _control.CheckSafety();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }
}
