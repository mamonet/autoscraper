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
///
/// THREADING MODEL
/// Three participants:
/// 1. The reader thread owns the port, the rolling buffer, the protocol and the stability detector.
///    Nothing else touches those, so none of them need locks.
/// 2. Published state (<see cref="CurrentWeight"/>, <see cref="State"/>) lives behind
///    <c>_stateGate</c>. A <see cref="Weight"/> is a multi-word struct holding a 128-bit
///    <see cref="decimal"/>; there is no atomic load or store for it and no Volatile/Interlocked
///    overload that covers it, so a plain field can be read half-updated - a new Value against an old
///    Unit or Timestamp. The lock is uncontended in practice (one short write per frame, short reads
///    from the UI) and costs far less than a wrong weight. Reads copy the struct out and return it,
///    so a caller never holds the lock while doing anything of its own.
/// 3. A dispatcher thread raises <see cref="WeightChanged"/> and <see cref="StateChanged"/>. Handlers
///    are foreign code and may be slow (a WinForms Invoke, a database write); running them on the
///    reader thread would stop draining the port and overflow the driver buffer. The reader hands off
///    and goes straight back to reading. The weight handoff is a single slot, latest wins: if a
///    handler is slower than the frame rate, intermediate readings are dropped rather than queued,
///    which is right for a live display where only the newest value matters. Dropped ones are counted
///    in <see cref="SkippedWeightEvents"/>. State transitions are queued, not collapsed, because each
///    one is meaningful.
/// No lock is ever held while foreign code runs.
/// </summary>
// FIX (was in v1/v2): CurrentWeight was a plain field written by the reader thread and read directly
// by callers - a torn or indefinitely stale read on any CPU, since the struct is wider than a word and
// nothing forced the write to be visible to other threads. WeightChanged was also raised inline from
// the reader's parse loop, so one slow handler blocked reading, the OS buffer backed up and frames
// were lost. Both are fixed here: state is published under a lock, and events are raised on a separate
// dispatcher thread outside every critical section.
public sealed class SerialScale : IDisposable
{
    private readonly ISerialPort _port;
    private readonly IScaleProtocol _protocol;
    private readonly SerialScaleOptions _options;
    private readonly ILogSink _log;
    private readonly StabilityDetector _stability;
    private readonly ReconnectPolicy _reconnect;
    private readonly byte[] _buffer;

    // Guards the published snapshot below. Never held while user code runs.
    private readonly object _stateGate = new();
    private Weight _current;
    private ScaleState _state;

    // Handoff to the dispatcher thread.
    private readonly object _dispatchGate = new();
    private readonly Queue<ScaleStateChangedEventArgs> _pendingStates = new();
    private Weight _pendingWeight;
    private bool _hasPendingWeight;
    private bool _dispatching;
    private long _skipped;

    // Signalled by Stop() so a backoff wait ends immediately instead of running its full delay.
    private readonly ManualResetEventSlim _wake = new(false);

    private Thread? _reader;
    private Thread? _dispatcher;
    private volatile bool _running;
    private int _length;
    private bool _disposed;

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
    /// before the drop stays readable, timestamped so staleness is visible. Safe from any thread.
    /// </summary>
    public Weight CurrentWeight
    {
        get { lock (_stateGate) { return _current; } }
    }

    /// <summary>True when the latest reading is settled. Safe from any thread.</summary>
    public bool IsStable
    {
        get { lock (_stateGate) { return _current.IsStable; } }
    }

    /// <summary>Connection state. Safe from any thread.</summary>
    public ScaleState State
    {
        get { lock (_stateGate) { return _state; } }
    }

    /// <summary>
    /// Readings that were superseded before a slow <see cref="WeightChanged"/> handler could see them.
    /// Non-zero means the handler is slower than the frame rate; the current value is unaffected.
    /// </summary>
    public long SkippedWeightEvents
    {
        get { lock (_dispatchGate) { return _skipped; } }
    }

    /// <summary>
    /// Raised for every parsed reading, on the dispatcher thread, not the reader thread and not the
    /// UI thread. Marshal to the UI yourself. A slow handler cannot stall reading; it only causes
    /// intermediate readings to be skipped.
    /// </summary>
    public event EventHandler<Weight>? WeightChanged;

    /// <summary>Raised on every connection state transition, on the dispatcher thread.</summary>
    public event EventHandler<ScaleStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// Starts the reader and dispatcher threads. Returns immediately: opening the port happens on the
    /// reader thread, so a missing or busy COM port cannot block the caller. Idempotent.
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_running)
            return;

        _running = true;
        _wake.Reset();

        lock (_dispatchGate)
        {
            _dispatching = true;
        }

        _dispatcher = new Thread(DispatchLoop)
        {
            IsBackground = true,
            Name = $"SerialScale.Events({_port.PortName})",
        };
        _dispatcher.Start();

        _reader = new Thread(SuperviseLoop)
        {
            IsBackground = true, // never keep the process alive
            Name = $"SerialScale({_port.PortName})",
        };
        _reader.Start();
    }

    /// <summary>Stops both threads and closes the port. Safe to call twice. Bounded: never hangs the caller.</summary>
    public void Stop()
    {
        if (!_running)
            return;

        _running = false;
        _wake.Set();   // cut any backoff wait short
        _port.Close(); // unblocks a read parked in the driver

        _reader?.Join(TimeSpan.FromSeconds(2));
        _reader = null;

        lock (_dispatchGate)
        {
            _dispatching = false;
            Monitor.PulseAll(_dispatchGate);
        }

        _dispatcher?.Join(TimeSpan.FromSeconds(2));
        _dispatcher = null;

        SetState(ScaleState.Disconnected, "stopped");
        DrainStateEventsInline(); // dispatcher is gone; deliver the final transition on this thread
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

    /// <summary>Publishes a reading and queues the notification. Returns immediately; no handler runs here.</summary>
    private void Publish(Weight reading)
    {
        lock (_stateGate)
        {
            _current = reading;
        }

        lock (_dispatchGate)
        {
            if (_hasPendingWeight)
                _skipped++; // handler is behind; the newest reading wins
            _pendingWeight = reading;
            _hasPendingWeight = true;
            Monitor.Pulse(_dispatchGate);
        }
    }

    private void SetState(ScaleState next, string? reason = null)
    {
        ScaleStateChangedEventArgs args;

        lock (_stateGate)
        {
            if (_state == next)
                return;
            args = new ScaleStateChangedEventArgs(_state, next, reason);
            _state = next;
        }

        lock (_dispatchGate)
        {
            // Transitions are queued rather than collapsed; each one is information.
            // Cap the backlog so a handler that never returns cannot grow the queue without bound.
            if (_pendingStates.Count >= 64)
                _pendingStates.Dequeue();
            _pendingStates.Enqueue(args);
            Monitor.Pulse(_dispatchGate);
        }
    }

    /// <summary>Raises queued events. Foreign handlers run here and nowhere else.</summary>
    private void DispatchLoop()
    {
        while (true)
        {
            Weight weight = default;
            bool hasWeight = false;
            ScaleStateChangedEventArgs? stateArgs = null;

            lock (_dispatchGate)
            {
                while (_dispatching && !_hasPendingWeight && _pendingStates.Count == 0)
                    Monitor.Wait(_dispatchGate);

                if (!_dispatching && !_hasPendingWeight && _pendingStates.Count == 0)
                    return;

                if (_pendingStates.Count > 0)
                {
                    stateArgs = _pendingStates.Dequeue();
                }
                else
                {
                    weight = _pendingWeight;
                    hasWeight = true;
                    _hasPendingWeight = false;
                }
            }

            // Outside every lock.
            if (stateArgs is not null)
                Raise(() => StateChanged?.Invoke(this, stateArgs), nameof(StateChanged));
            else if (hasWeight)
                Raise(() => WeightChanged?.Invoke(this, weight), nameof(WeightChanged));
        }
    }

    /// <summary>Delivers whatever state events are left once the dispatcher has stopped.</summary>
    private void DrainStateEventsInline()
    {
        while (true)
        {
            ScaleStateChangedEventArgs args;
            lock (_dispatchGate)
            {
                if (_pendingStates.Count == 0)
                    return;
                args = _pendingStates.Dequeue();
            }
            Raise(() => StateChanged?.Invoke(this, args), nameof(StateChanged));
        }
    }

    /// <summary>A throwing handler is the handler's problem; it must not kill the dispatcher thread.</summary>
    private void Raise(Action action, string eventName)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _log.Error($"{eventName} handler threw.", ex);
        }
    }

    private void SafeClose()
    {
        try { _port.Close(); }
        catch (Exception ex) { _log.Debug($"Close failed on {_port.PortName}: {ex.Message}"); }
    }
}
