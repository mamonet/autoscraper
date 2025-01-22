// src/SerialScaleMonitor/ScaleState.cs
namespace SerialScaleMonitor;

/// <summary>Connection state of the reader. Orthogonal to weight stability.</summary>
public enum ScaleState
{
    /// <summary>Not started, stopped, or the port is closed after a failure.</summary>
    Disconnected = 0,

    /// <summary>Opening the port, or waiting out a reconnect backoff.</summary>
    Connecting = 1,

    /// <summary>Port open and frames arriving.</summary>
    Connected = 2,

    /// <summary>
    /// Port still open but no frame arrived within the read timeout. The cable is in but the
    /// indicator has gone quiet; the reader treats this as a fault and recycles the port.
    /// </summary>
    Stalled = 3,
}

/// <summary>Payload for <see cref="SerialScale.StateChanged"/>.</summary>
public sealed class ScaleStateChangedEventArgs : EventArgs
{
    /// <summary>Creates the event payload.</summary>
    /// <param name="previous">State before the transition.</param>
    /// <param name="current">State after the transition.</param>
    /// <param name="reason">Short human-readable cause, or null.</param>
    public ScaleStateChangedEventArgs(ScaleState previous, ScaleState current, string? reason = null)
    {
        Previous = previous;
        Current = current;
        Reason = reason;
        TimestampUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>State before the transition.</summary>
    public ScaleState Previous { get; }

    /// <summary>State after the transition.</summary>
    public ScaleState Current { get; }

    /// <summary>Short cause, e.g. the exception message that closed the port. Null when routine.</summary>
    public string? Reason { get; }

    /// <summary>When the transition happened.</summary>
    public DateTimeOffset TimestampUtc { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        Reason is null ? $"{Previous} -> {Current}" : $"{Previous} -> {Current}: {Reason}";
}
