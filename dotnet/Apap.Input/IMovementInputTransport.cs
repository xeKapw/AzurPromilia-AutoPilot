namespace Apap.Input;

public enum MovementKey { W = 1, A, S, D, Space, Ctrl, Shift }

/// <summary>A synchronous movement key adapter owned by one worker.</summary>
public interface IMovementInputTransport
{
    /// <summary>
    /// Returns true only when the requested key state is confirmed by the transport. An unacknowledged down
    /// can be followed by an up. Releases must be available even after the worker's input gate denies downs.
    /// The adapter must tolerate a repeated unconfirmed release and must not call back into the owner.
    /// </summary>
    bool TrySend(MovementKey key, bool down);
}
