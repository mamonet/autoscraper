// src/SerialScaleMonitor/IScaleProtocol.cs
namespace SerialScaleMonitor;

/// <summary>
/// Decodes an indicator's byte stream into <see cref="Weight"/> readings.
///
/// Frame-oriented by design: the reader owns a rolling buffer and calls <see cref="TryParse"/>
/// repeatedly, so an implementation must be a pure function of the bytes it is shown and must hold
/// no cross-call state.
///
/// Return contract:
/// <list type="bullet">
///   <item><description><c>true</c>, <c>consumed</c> = full frame length: a reading was decoded. The
///   caller drops that many bytes and calls again.</description></item>
///   <item><description><c>false</c>, <c>consumed</c> = 0: the buffer holds a partial frame. The caller
///   keeps every byte and waits for more. Never return this when bytes are known to be junk, or the
///   buffer fills with garbage that is never dropped.</description></item>
///   <item><description><c>false</c>, <c>consumed</c> &gt; 0: those leading bytes are junk. The caller
///   drops them and calls again. This is the resynchronisation path; it must always make progress
///   past a garbled frame, never one byte at a time into the middle of the next good one.</description></item>
/// </list>
///
/// A garbled frame must be skipped without disturbing anything: the last good reading stays the
/// current reading. Brand quirks belong in a new implementation of this interface, not in the core.
/// </summary>
public interface IScaleProtocol
{
    /// <summary>Human-readable protocol name for logs.</summary>
    string Name { get; }

    /// <summary>
    /// Smallest number of bytes that could form a frame. The reader uses it to avoid pointless
    /// parse attempts on a nearly empty buffer.
    /// </summary>
    int MinimumFrameLength { get; }

    /// <summary>
    /// True when frames carry the indicator's own motion/stable bit, so <see cref="Weight.IsStable"/>
    /// as returned by <see cref="TryParse"/> is authoritative. False for protocols that only send a
    /// number, which makes the reader fall back to <see cref="StabilityDetector"/>.
    /// </summary>
    bool ReportsStability { get; }

    /// <summary>Attempts to decode one reading from the front of <paramref name="buffer"/>.</summary>
    /// <param name="buffer">Bytes received so far, oldest first.</param>
    /// <param name="weight">Decoded reading when the return value is <c>true</c>.</param>
    /// <param name="consumed">Bytes the caller should drop from the front of the buffer.</param>
    /// <returns><c>true</c> when a reading was decoded.</returns>
    bool TryParse(ReadOnlySpan<byte> buffer, out Weight weight, out int consumed);
}
