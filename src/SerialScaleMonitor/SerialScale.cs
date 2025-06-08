// src/SerialScaleMonitor/SerialScale.cs
namespace SerialScaleMonitor;

/// <summary>
/// Keeps a continuous scale's current weight available at all times.
///
/// The design point: a background thread drains the port and parses every frame, so
/// <see cref="CurrentWeight"/> is already correct when the UI asks for it. Reading the weight is a
/// property read, not a command sent to the indicator, so there is no round trip to wait on and a
/// load already sitting on the platform at startup is usable as soon as the first frame arrives.
///
/// Faults never reach the caller. A read that times out puts the reader in
/// <see cref="ScaleState.Stalled"/>; a dropped port puts it in <see cref="ScaleState.Connecting"/>.
/// Either way the reader recycles the port on its own thread under <see cref="ReconnectPolicy"/>,
/// and the last good reading stays readable throughout.
/// </summary>
public sealed class SerialScale : IDisposable
{
    private readonly ISerialPort _port;
    private readonly IScaleProtocol _protocol;
    private readonly SerialScaleOptions _options;
    private readonly ILogSink _log;
    private readonly StabilityDetector _stability;
    private readonly ReconnectPolicy _reconnect;
    private readonly byte[] _buffer;

    // Signalled by Stop() so a backoff wait ends immediately instead of running its full delay.
    private readonly ManualResetEventSlim _wake = new(false);

    private Thread? _reader;
    private volatile bool _running;
    private int _length;
    private bool _disposed;

    // Written by the reader thread, read by whoever asks.
    private Weight _current;
    private ScaleState _state;

    /// <summary>Creates a reader over an explicit port, which is how tests and the mock are wired in.</summary>
    /// <param name="port">Port seam.</param>
    /// <param name="protocol">Frame decoder.</param>
    /// <param name="options">Behaviour settings.</param>
    /// <param name="log">Optional log sink.</param>
    /// <param name="reconnectSeed">Optional jitter seed, for deterministic tests.</param>
    public SerialScale(ISerialPort port, IScaleProtocol protocol, SerialScaleOptions options,
        ILogSink? log = null, int? reconnectSeed = null)
    {
        ArgumentNullException.ThrowIfNull(port);
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _port = port;
        _protocol = protocol;
        _options = options.Clone();
        _log = log ?? NullLogSink.Instance;
        _stability = new StabilityDetector(_options);
        _reconnect = new ReconnectPolicy(_options, reconnectSeed);
        _buffer = new byte[_options.ReadBufferSize];
    }

    /// <summary>Creates a reader over a real serial port.</summary>
    /// <param name="options">Port settings; <see cref="SerialScaleOptions.PortName"/> is required.</param>
    /// <param name="protocol">Frame decoder; defaults to <see cref="ContinuousAsciiProtocol"/>.</param>
    /// <param name="log">Optional log sink.</param>
    /// <returns>A reader that has not been started.</returns>
    public static SerialScale ForPort(SerialScaleOptions options, IScaleProtocol? protocol = null, ILogSink? log = null) =>
        new(new SerialPortWrapper(options), protocol ?? new ContinuousAsciiProtocol(), options, log);

    /// <summary>
    /// The latest reading. Always current, never triggers a weighing. <see cref="Weight.HasValue"/>
    /// is false until the first frame is parsed. Survives a stall or a reconnect: the value from
    /// before the drop stays readable, timestamped so staleness is visible.
    /// </summary>
    public Weight CurrentWeight => _current;

    /// <summary>True when the latest reading is settled.</summary>
    public bool IsStable => _current.IsStable;

    /// <summary>Connection state.</summary>
    public ScaleState State => _state;

    /// <summary>Raised for every parsed reading.</summary>
    public event EventHandler<Weight>? WeightChanged;

    /// <summary>Raised on every connection state transition.</summary>
    public event EventHandler<ScaleStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// Starts the reader thread. Returns immediately: opening the port happens on the reader thread,
    /// so a missing or busy COM port cannot block the caller. Idempotent.
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_running)
            return;

        _running = true;
        _wake.Reset();
        _reader = new Thread(SuperviseLoop)
        {
            IsBackground = true, // never keep the process alive
            Name = $"SerialScale({_port.PortName})",
        };
        _reader.Start();
    }

    /// <summary>Stops the reader and closes the port. Safe to call twice.</summary>
    public void Stop()
    {
        if (!_running)
            return;

        _running = false;
        _wake.Set();   // cut any backoff wait short
        _port.Close(); // unblocks a read parked in the driver

        // Bounded join: a stuck reader must not become a stuck caller.
        _reader?.Join(TimeSpan.FromSeconds(2));
        _reader = null;
        SetState(ScaleState.Disconnected, "stopped");
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
        _port.Dispose();
        _wake.Dispose();
    }

    /// <summary>Connect, read until something breaks, back off, connect again. Runs until <see cref="Stop"/>.</summary>
    private void SuperviseLoop()
    {
        while (_running)
        {
            string? reason = null;

            try
            {
                SetState(ScaleState.Connecting);
                _port.Open();
                _length = 0;
                _stability.Reset(); // pre-drop readings must not vouch for post-drop ones
                SetState(ScaleState.Connected);
                _log.Info($"Connected to {_port.PortName}, reading {_protocol.Name}.");

                PumpFrames();
                reason = "port closed";
            }
            catch (ScaleStallException ex)
            {
                // Port is open, indicator went quiet. Recycle it rather than sitting on a dead stream.
                SetState(ScaleState.Stalled, ex.Message);
                _log.Warn($"Stalled: {ex.Message}");
                reason = "stalled";
            }
            catch (Exception ex) when (_running)
            {
                _log.Warn($"Read failed on {_port.PortName}: {ex.Message}", ex);
                reason = ex.Message;
            }

            SafeClose();

            if (!_running)
                break;

            var delay = _reconnect.NextDelay();
            SetState(ScaleState.Connecting, $"{reason}; retry #{_reconnect.Attempt} in {delay.TotalMilliseconds:0} ms");
            _log.Info($"Reconnecting to {_port.PortName} in {delay.TotalMilliseconds:0} ms (attempt {_reconnect.Attempt}).");

            // Interruptible: Stop() sets the event, so shutdown never waits out the backoff.
            _wake.Wait(delay);
        }

        SafeClose();
        SetState(ScaleState.Disconnected);
    }

    /// <summary>Reads and parses until the port stops producing. Throws on stall or device loss.</summary>
    private void PumpFrames()
    {
        while (_running)
        {
            int n = _port.Read(_buffer.AsSpan(_length));
            if (n <= 0)
                return; // port closed underneath us

            _length += n;
            Drain();

            if (_length == _buffer.Length)
            {
                // A full buffer with nothing parseable is noise, not a frame. Drop it rather
                // than wedging the reader.
                _log.Warn($"Discarding {_length} unparseable bytes from {_port.PortName}.");
                _length = 0;
            }
        }
    }

    /// <summary>Parses every complete frame in the buffer, then compacts the remainder to the front.</summary>
    private void Drain()
    {
        int offset = 0;

        while (offset < _length)
        {
            var span = _buffer.AsSpan(offset, _length - offset);
            if (_protocol.TryParse(span, out var reading, out int consumed))
            {
                offset += consumed;
                Publish(_stability.Update(reading, _protocol.ReportsStability));

                // Good frames are the only proof the link works; reset here, not merely on Open().
                _reconnect.Reset();
                if (_state != ScaleState.Connected)
                    SetState(ScaleState.Connected);
                continue;
            }

            if (consumed <= 0)
                break; // partial frame, wait for more bytes

            offset += consumed; // garbage skipped; the current reading is untouched
        }

        if (offset <= 0)
            return;

        _length -= offset;
        if (_length > 0)
            Buffer.BlockCopy(_buffer, offset, _buffer, 0, _length);
    }

    private void Publish(Weight reading)
    {
        _current = reading;
        WeightChanged?.Invoke(this, reading);
    }

    private void SetState(ScaleState next, string? reason = null)
    {
        var previous = _state;
        if (previous == next)
            return;
        _state = next;
        StateChanged?.Invoke(this, new ScaleStateChangedEventArgs(previous, next, reason));
    }

    private void SafeClose()
    {
        try { _port.Close(); }
        catch (Exception ex) { _log.Debug($"Close failed on {_port.PortName}: {ex.Message}"); }
    }
}
