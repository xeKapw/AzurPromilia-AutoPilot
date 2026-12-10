namespace Apap.Input;

/// <summary>An opaque handle for one movement authorization.</summary>
public sealed class MovementLease
{
    internal MovementLease(long deadline, CancellationToken cancellationToken)
    {
        Deadline = deadline;
        CancellationToken = cancellationToken;
    }

    internal long Deadline { get; }
    internal CancellationToken CancellationToken { get; }
}

/// <summary>Serializes movement key ownership for one worker and its input transport.</summary>
/// <remarks>
/// The worker supplies verified evidence timestamps and schedules <see cref="CheckSafety"/> independently
/// of its control loop to process deadlines and cancellation. It calls <see cref="End"/> when a gate denies
/// an active lease and <see cref="Stop"/> at shutdown. An unconfirmed transport operation blocks new leases
/// and leaves unconfirmed releases available for retry. Synchronous transport calls are serialized, so
/// blocked I/O can delay cleanup.
/// </remarks>
public sealed class MovementInput
{
    private readonly IMovementInputTransport _transport;
    private readonly TimeProvider _clock;
    private readonly long _timestampFrequency;
    private readonly long _maximumEvidenceAgeTicks;
    private readonly HashSet<MovementKey> _heldKeys = [];
    private readonly Lock _sync = new();
    private MovementLease? _current;
    private long? _lastEvidence;
    private bool _stopped;

    public MovementInput(IMovementInputTransport transport, TimeSpan maximumEvidenceAge, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumEvidenceAge, TimeSpan.Zero);
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _clock = clock ?? TimeProvider.System;
        _timestampFrequency = _clock.TimestampFrequency;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_timestampFrequency, nameof(clock));
        _maximumEvidenceAgeTicks = maximumEvidenceAge.Ticks;
    }

    /// <summary>
    /// Opens a lease with an absolute, exclusive deadline and a verified evidence timestamp, both in the
    /// same monotonic time domain as the clock. A new lease requires evidence newer than any prior lease used.
    /// </summary>
    public MovementLease? TryBegin(long deadline, long evidenceTimestamp, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_current is not null && CheckCurrentLease(_clock.GetTimestamp()))
                return null;

            var now = _clock.GetTimestamp();
            if (_stopped || cancellationToken.IsCancellationRequested || now >= deadline
                || (_lastEvidence is { } previous && evidenceTimestamp <= previous)
                || !IsFresh(evidenceTimestamp, now))
                return null;

            _lastEvidence = evidenceTimestamp;
            return _current = new MovementLease(deadline, cancellationToken);
        }
    }

    /// <summary>Accepts newer verified evidence for the current lease without moving its absolute deadline.</summary>
    public bool TryHeartbeat(MovementLease lease, long evidenceTimestamp)
    {
        lock (_sync)
        {
            if (!IsCurrent(lease))
                return false;

            var now = _clock.GetTimestamp();
            if (!CheckCurrentLease(now))
                return false;
            if (!IsFresh(evidenceTimestamp, now))
            {
                ReleaseOwnedKeys();
                return false;
            }
            if (evidenceTimestamp <= _lastEvidence)
                return false;

            _lastEvidence = evidenceTimestamp;
            return true;
        }
    }

    /// <summary>Confirms the key is held under a usable lease. Repeated calls keep a single ownership record.</summary>
    public bool TryPress(MovementLease lease, MovementKey key)
    {
        lock (_sync)
        {
            if (!IsCurrent(lease) || !CheckCurrentLease(_clock.GetTimestamp()) || !Enum.IsDefined(key))
                return false;
            if (!_heldKeys.Add(key))
                return true;

            // Track before sending because an unconfirmed down may have reached the game.
            if (TrySend(key, down: true))
                return CheckCurrentLease(_clock.GetTimestamp());

            _stopped = true;
            ReleaseOwnedKeys();
            return false;
        }
    }

    /// <summary>Confirms the key is up and the same lease remains usable.</summary>
    public bool TryRelease(MovementLease lease, MovementKey key)
    {
        lock (_sync)
        {
            if (!IsCurrent(lease) || !CheckCurrentLease(_clock.GetTimestamp()) || !Enum.IsDefined(key))
                return false;
            if (!_heldKeys.Contains(key))
                return true;
            if (TrySend(key, down: false))
            {
                _heldKeys.Remove(key);
                return CheckCurrentLease(_clock.GetTimestamp());
            }

            _stopped = true;
            ReleaseOwnedKeys(except: key);
            return false;
        }
    }

    /// <summary>Revokes the current lease and returns whether all its releases were confirmed.</summary>
    public bool End(MovementLease lease)
    {
        lock (_sync)
            return IsCurrent(lease) && ReleaseOwnedKeys();
    }

    /// <summary>Checks expiration and cancellation, retries pending releases, and reports whether a lease is active.</summary>
    public bool CheckSafety()
    {
        lock (_sync)
        {
            if (_current is not null)
                return CheckCurrentLease(_clock.GetTimestamp());
            if (_heldKeys.Count > 0)
                ReleaseOwnedKeys();
            return false;
        }
    }

    /// <summary>Prevents further leases and returns whether all owned releases have been confirmed.</summary>
    public bool Stop()
    {
        lock (_sync)
        {
            _stopped = true;
            return ReleaseOwnedKeys();
        }
    }

    /// <summary>True once this owner has no key held or pending an acknowledged key-up.</summary>
    public bool AllKeysReleased { get { lock (_sync) return _heldKeys.Count == 0; } }

    private bool IsCurrent(MovementLease lease) => _current is not null && ReferenceEquals(_current, lease);

    private bool CheckCurrentLease(long now)
    {
        if (_current is { } current && now < current.Deadline && !current.CancellationToken.IsCancellationRequested
            && _lastEvidence is { } evidence && IsFresh(evidence, now))
            return true;

        ReleaseOwnedKeys();
        return false;
    }

    private bool IsFresh(long evidenceTimestamp, long now)
        => evidenceTimestamp <= now
            && ((decimal)now - evidenceTimestamp) * TimeSpan.TicksPerSecond / _timestampFrequency
                < _maximumEvidenceAgeTicks;

    private bool ReleaseOwnedKeys(MovementKey? except = null)
    {
        _current = null;
        foreach (var key in _heldKeys.Order().ToArray())
        {
            if (key == except)
                continue;
            if (TrySend(key, down: false))
                _heldKeys.Remove(key);
            else
                _stopped = true;
        }
        return _heldKeys.Count == 0;
    }

    private bool TrySend(MovementKey key, bool down)
    {
        try
        {
            return _transport.TrySend(key, down);
        }
        catch (Exception)
        {
            // Treat an incomplete transport call as unconfirmed so cleanup can continue for other keys.
            return false;
        }
    }
}
