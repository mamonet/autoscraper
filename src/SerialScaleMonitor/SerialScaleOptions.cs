// src/SerialScaleMonitor/SerialScaleOptions.cs
using System.IO.Ports;

namespace SerialScaleMonitor;

/// <summary>
/// Port and behaviour settings for <see cref="SerialScale"/>. Defaults match the most common
/// industrial indicator setup (9600 8N1, continuous output) so a caller only has to set the port name.
/// </summary>
public sealed class SerialScaleOptions
{
    /// <summary>Serial port name, e.g. "COM3". Ignored when an <see cref="ISerialPort"/> is supplied directly.</summary>
    public string PortName { get; set; } = "COM1";

    /// <summary>Baud rate. 9600 is the usual indicator default.</summary>
    public int BaudRate { get; set; } = 9600;

    /// <summary>Parity. Some indicators ship 7E1; check the indicator's setup menu.</summary>
    public Parity Parity { get; set; } = Parity.None;

    /// <summary>Data bits, 7 or 8.</summary>
    public int DataBits { get; set; } = 8;

    /// <summary>Stop bits.</summary>
    public StopBits StopBits { get; set; } = StopBits.One;

    /// <summary>
    /// How long a single read may wait for bytes before the port is declared stalled.
    /// Must be comfortably longer than the frame interval; a continuous scale sends several frames a second.
    /// </summary>
    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromMilliseconds(1000);

    /// <summary>
    /// Number of consecutive readings the fallback stability detector inspects. Only used when the
    /// protocol does not report its own stable/motion flag.
    /// </summary>
    public int StabilityWindow { get; set; } = 5;

    /// <summary>
    /// Maximum spread across the stability window, in the reading's own unit, still counted as stable.
    /// Set to about one display increment.
    /// </summary>
    public decimal StabilityTolerance { get; set; } = 0.02m;

    /// <summary>First reconnect delay after a drop.</summary>
    public TimeSpan ReconnectMinBackoff { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Ceiling on the reconnect delay, so a long unplug still retries at a steady slow rate.</summary>
    public TimeSpan ReconnectMaxBackoff { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Read buffer size. Holds several frames so a burst is drained in one pass; overflow with no
    /// parseable frame is treated as garbage and discarded.
    /// </summary>
    public int ReadBufferSize { get; set; } = 4096;

    /// <summary>Throws when the settings cannot produce a working reader.</summary>
    /// <exception cref="ArgumentException">A setting is out of range or self-contradictory.</exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(PortName))
            throw new ArgumentException("PortName is required.", nameof(PortName));
        if (BaudRate <= 0)
            throw new ArgumentException("BaudRate must be positive.", nameof(BaudRate));
        if (DataBits is < 5 or > 8)
            throw new ArgumentException("DataBits must be between 5 and 8.", nameof(DataBits));
        if (ReadTimeout <= TimeSpan.Zero)
            throw new ArgumentException("ReadTimeout must be positive; an infinite read would hang the reader.", nameof(ReadTimeout));
        if (StabilityWindow < 2)
            throw new ArgumentException("StabilityWindow must be at least 2.", nameof(StabilityWindow));
        if (StabilityTolerance < 0m)
            throw new ArgumentException("StabilityTolerance cannot be negative.", nameof(StabilityTolerance));
        if (ReconnectMinBackoff <= TimeSpan.Zero)
            throw new ArgumentException("ReconnectMinBackoff must be positive.", nameof(ReconnectMinBackoff));
        if (ReconnectMaxBackoff < ReconnectMinBackoff)
            throw new ArgumentException("ReconnectMaxBackoff must be >= ReconnectMinBackoff.", nameof(ReconnectMaxBackoff));
        if (ReadBufferSize < 64)
            throw new ArgumentException("ReadBufferSize must be at least 64 bytes.", nameof(ReadBufferSize));
    }

    /// <summary>Shallow copy, so a caller can hand over settings and keep mutating their own instance.</summary>
    /// <returns>An independent copy.</returns>
    public SerialScaleOptions Clone() => (SerialScaleOptions)MemberwiseClone();
}
