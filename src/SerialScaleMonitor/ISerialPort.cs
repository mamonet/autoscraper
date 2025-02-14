// src/SerialScaleMonitor/ISerialPort.cs
namespace SerialScaleMonitor;

/// <summary>
/// The hardware seam. Everything above this interface is testable with no device attached.
///
/// Contract an implementation must honour, because <see cref="SerialScale"/> relies on all of it:
/// <list type="bullet">
///   <item><description><see cref="Open"/> on an already-open port is a no-op, not an error.</description></item>
///   <item><description><see cref="Read"/> blocks at most the configured read timeout, then throws
///   <see cref="ScaleStallException"/>. It never blocks indefinitely and never returns a negative count.</description></item>
///   <item><description><see cref="Read"/> returns as soon as any bytes are available; a partial frame is
///   normal and is the caller's problem to reassemble. Returning 0 is allowed only when the port was
///   closed underneath the reader.</description></item>
///   <item><description>Losing the device (USB unplug) surfaces as <see cref="IOException"/> or
///   <see cref="InvalidOperationException"/> from <see cref="Read"/>, and <see cref="IsOpen"/> then reports false.</description></item>
///   <item><description><see cref="Close"/> is safe to call from another thread while a read is in flight and
///   must unblock that read. It is also safe to call when already closed.</description></item>
///   <item><description>Only one thread reads at a time; implementations need not make <see cref="Read"/> reentrant.</description></item>
/// </list>
/// </summary>
public interface ISerialPort : IDisposable
{
    /// <summary>True while the port is open and usable.</summary>
    bool IsOpen { get; }

    /// <summary>Name of the underlying port, for logging.</summary>
    string PortName { get; }

    /// <summary>Opens the port. No-op when already open.</summary>
    /// <exception cref="IOException">The port does not exist or is held by another process.</exception>
    void Open();

    /// <summary>Closes the port and unblocks any read in flight. Safe when already closed.</summary>
    void Close();

    /// <summary>
    /// Reads whatever bytes are available into <paramref name="buffer"/>, waiting at most the read timeout.
    /// </summary>
    /// <param name="buffer">Destination span.</param>
    /// <returns>Number of bytes written, 1..buffer.Length, or 0 if the port closed.</returns>
    /// <exception cref="ScaleStallException">No byte arrived within the read timeout.</exception>
    /// <exception cref="IOException">The device went away.</exception>
    int Read(Span<byte> buffer);
}

/// <summary>
/// A read timed out with the port still nominally open: the indicator stopped talking.
/// Typed separately from <see cref="TimeoutException"/> so the reader can treat "quiet port"
/// as a recoverable stall and recycle the port, rather than confusing it with an unplug.
/// </summary>
public sealed class ScaleStallException : IOException
{
    /// <summary>Creates a stall with a default message.</summary>
    /// <param name="portName">Port that went quiet.</param>
    /// <param name="timeout">Read timeout that elapsed.</param>
    public ScaleStallException(string portName, TimeSpan timeout)
        : base($"No data from '{portName}' within {timeout.TotalMilliseconds:0} ms.")
    {
        PortName = portName;
        Timeout = timeout;
    }

    /// <summary>Creates a stall wrapping the underlying timeout.</summary>
    /// <param name="portName">Port that went quiet.</param>
    /// <param name="timeout">Read timeout that elapsed.</param>
    /// <param name="inner">Underlying exception.</param>
    public ScaleStallException(string portName, TimeSpan timeout, Exception inner)
        : base($"No data from '{portName}' within {timeout.TotalMilliseconds:0} ms.", inner)
    {
        PortName = portName;
        Timeout = timeout;
    }

    /// <summary>Port that went quiet.</summary>
    public string PortName { get; }

    /// <summary>Read timeout that elapsed without a byte.</summary>
    public TimeSpan Timeout { get; }
}
