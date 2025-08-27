// tests/FakeSerialPort.cs
namespace SerialScaleMonitor.Tests;

/// <summary>What the port does once the script runs out.</summary>
public enum EndOfScript
{
    /// <summary>Block until the port is closed, then report end of stream. The realistic default: a
    /// quiet-but-alive link that neither feeds nor faults.</summary>
    Park = 0,

    /// <summary>Report end of stream immediately. Makes the reader recycle the port in a tight loop.</summary>
    Eof = 1,

    /// <summary>Time out. Models an indicator that has gone silent with the cable still in.</summary>
    Stall = 2,
}

/// <summary>
/// An <see cref="ISerialPort"/> that replays a scripted byte stream.
///
/// No threads and no sleeping: every step is driven by the reader thread pulling on it, and the test
/// thread decides when the stream advances by opening a gate. Where a step has to block (a gate, or
/// the park at the end of the script) it blocks on an event that <see cref="Close"/> also signals,
/// which is exactly the ISerialPort contract requirement that Close unblocks a read in flight.
///
/// The script survives a close and reopen, so a <see cref="Drop"/> in the middle of it is followed by
/// the reader reopening and picking up at the next step. That is what makes the reconnect tests
/// readable: the script is written as one continuous story.
/// </summary>
public sealed class FakeSerialPort : ISerialPort
{
    private enum Kind { Data, Stall, Drop, Eof, Gate, Park }

    private sealed record Step(Kind Kind, byte[]? Data = null, ManualResetEventSlim? Gate = null);

    private readonly List<Step> _script = [];
    private readonly object _gate = new();

    // Set by Close/Dispose to release whatever the reader thread is parked on.
    private readonly ManualResetEventSlim _interrupt = new(false);

    private int _pos;
    private int _openFailures;
    private bool _open;
    private bool _disposed;
    private int _openCount;
    private int _closeCount;
    private int _readCount;
    private int _chunks;

    /// <summary>Creates a fake port.</summary>
    /// <param name="portName">Name reported in logs and messages.</param>
    public FakeSerialPort(string portName = "FAKE") => PortName = portName;

    /// <inheritdoc/>
    public string PortName { get; }

    /// <summary>Behaviour once the script is exhausted.</summary>
    public EndOfScript AtEnd { get; set; } = EndOfScript.Park;

    /// <summary>Set once the reader has consumed every scripted step.</summary>
    public ManualResetEventSlim ScriptExhausted { get; } = new(false);

    /// <inheritdoc/>
    public bool IsOpen
    {
        get { lock (_gate) { return _open; } }
    }

    /// <summary>Successful and failed <see cref="Open"/> calls. 1 means the link never had to be rebuilt.</summary>
    public int OpenCount
    {
        get { lock (_gate) { return _openCount; } }
    }

    /// <summary>Number of <see cref="Close"/> calls.</summary>
    public int CloseCount
    {
        get { lock (_gate) { return _closeCount; } }
    }

    /// <summary>Number of <see cref="Read"/> calls.</summary>
    public int ReadCount
    {
        get { lock (_gate) { return _readCount; } }
    }

    /// <summary>Number of scripted data chunks actually handed over.</summary>
    public int ChunksDelivered
    {
        get { lock (_gate) { return _chunks; } }
    }

    // ---- script building; all return this so a script reads as one sentence ----

    /// <summary>Hands these bytes to a single read. Longer than the caller's buffer splits across reads.</summary>
    /// <param name="bytes">Bytes to deliver.</param>
    /// <returns>This port.</returns>
    public FakeSerialPort Emit(params byte[] bytes) => Add(new Step(Kind.Data, bytes));

    /// <summary>Delivers the bytes in fixed-size pieces, one per read, to exercise frame reassembly.</summary>
    /// <param name="bytes">Bytes to deliver.</param>
    /// <param name="chunkSize">Bytes per read.</param>
    /// <returns>This port.</returns>
    public FakeSerialPort EmitChunked(byte[] bytes, int chunkSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        for (int i = 0; i < bytes.Length; i += chunkSize)
            Add(new Step(Kind.Data, bytes[i..Math.Min(i + chunkSize, bytes.Length)]));
        return this;
    }

    /// <summary>Times out the next read with the port still open: the indicator has gone quiet.</summary>
    /// <param name="timeout">Timeout to report.</param>
    /// <returns>This port.</returns>
    public FakeSerialPort Stall(TimeSpan? timeout = null) =>
        Add(new Step(Kind.Stall, Data: BitConverter.GetBytes((timeout ?? TimeSpan.FromMilliseconds(1000)).Ticks)));

    /// <summary>Kills the link mid-stream the way a yanked cable does: the port closes and the read throws.</summary>
    /// <returns>This port.</returns>
    public FakeSerialPort Drop() => Add(new Step(Kind.Drop));

    /// <summary>Ends the stream cleanly; the reader sees a zero-byte read and recycles the port.</summary>
    /// <returns>This port.</returns>
    public FakeSerialPort Eof() => Add(new Step(Kind.Eof));

    /// <summary>
    /// Blocks the stream until the test sets <paramref name="gate"/>. Nothing moves in between, which
    /// is how a test holds the reader still and asserts against a known-quiet system.
    /// </summary>
    /// <param name="gate">Gate the test opens.</param>
    /// <returns>This port.</returns>
    public FakeSerialPort Gate(ManualResetEventSlim gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return Add(new Step(Kind.Gate, Gate: gate));
    }

    /// <summary>Makes the next <paramref name="count"/> opens fail, as Windows does while a replugged port re-enumerates.</summary>
    /// <param name="count">Number of opens to fail.</param>
    /// <returns>This port.</returns>
    public FakeSerialPort FailNextOpens(int count)
    {
        lock (_gate)
        {
            _openFailures = count;
        }
        return this;
    }

    // ---- ISerialPort ----

    /// <inheritdoc/>
    public void Open()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _openCount++;
            if (_open)
                return;

            if (_openFailures > 0)
            {
                _openFailures--;
                throw new IOException($"The port '{PortName}' does not exist.");
            }

            _interrupt.Reset(); // a previous Close must not still be releasing reads
            _open = true;
        }
    }

    /// <inheritdoc/>
    public void Close()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _closeCount++;
            _open = false;
        }

        _interrupt.Set(); // release a read parked on a gate or on the end-of-script park
    }

    /// <inheritdoc/>
    public int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
            return 0;

        lock (_gate)
        {
            _readCount++;
        }

        while (true)
        {
            ManualResetEventSlim? waitOn = null;
            bool park = false;

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_open)
                    return 0;

                if (_pos >= _script.Count)
                {
                    ScriptExhausted.Set();
                    switch (AtEnd)
                    {
                        case EndOfScript.Eof:
                            return 0;
                        case EndOfScript.Stall:
                            throw new ScaleStallException(PortName, TimeSpan.FromMilliseconds(1000));
                        default:
                            park = true;
                            break;
                    }
                }
                else
                {
                    var step = _script[_pos];
                    switch (step.Kind)
                    {
                        case Kind.Data:
                        {
                            byte[] data = step.Data!;
                            int n = Math.Min(data.Length, buffer.Length);
                            data.AsSpan(0, n).CopyTo(buffer);

                            // Anything that did not fit stays at the head of the script for the next read.
                            if (n < data.Length)
                                _script[_pos] = step with { Data = data[n..] };
                            else
                                _pos++;

                            _chunks++;
                            return n;
                        }

                        case Kind.Eof:
                            _pos++;
                            return 0;

                        case Kind.Drop:
                            _pos++;
                            _open = false;
                            throw new IOException($"The device attached to '{PortName}' is not functioning.");

                        case Kind.Stall:
                            _pos++;
                            throw new ScaleStallException(PortName, TimeSpan.FromTicks(BitConverter.ToInt64(step.Data!)));

                        default: // Gate
                            waitOn = step.Gate;
                            break;
                    }
                }
            }

            // Blocking happens outside the lock so Close() can take it and signal the interrupt.
            if (park)
            {
                _interrupt.Wait();
                return 0;
            }

            int signalled = WaitHandle.WaitAny([waitOn!.WaitHandle, _interrupt.WaitHandle]);
            if (signalled == 1)
                return 0; // closed while held at the gate

            lock (_gate)
            {
                if (_pos < _script.Count && _script[_pos].Kind == Kind.Gate)
                    _pos++;
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return; // SerialScale disposes the port too; a test's using block must not double-dispose
            _disposed = true;
            _open = false;
        }

        // Set but deliberately not disposed: a reader thread may still be inside WaitAny on these
        // handles, and disposing one underneath it throws on that thread, where nothing can catch it.
        // Two abandoned events per test is the cheaper trade.
        _interrupt.Set();
    }

    private FakeSerialPort Add(Step step)
    {
        lock (_gate)
        {
            _script.Add(step);
        }
        return this;
    }
}

/// <summary>
/// Turns <see cref="SerialScale"/>'s events into awaitable conditions, so tests synchronise on the
/// thing they care about instead of waiting a guessed number of milliseconds. Every wait here is
/// event-driven; the timeout is a failsafe against a hang, not a pacing device.
/// </summary>
public sealed class ScaleProbe : IDisposable
{
    /// <summary>Failsafe for every await in the tests. Reaching it means something is genuinely stuck.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private readonly SerialScale _scale;
    private readonly object _gate = new();
    private readonly List<Weight> _weights = [];
    private readonly List<ScaleStateChangedEventArgs> _states = [];
    private readonly List<(Func<Weight, bool> Match, TaskCompletionSource<Weight> Source)> _weightWaiters = [];
    private readonly List<(Func<ScaleStateChangedEventArgs, bool> Match, TaskCompletionSource<ScaleStateChangedEventArgs> Source)> _stateWaiters = [];

    /// <summary>Subscribes to a scale's events.</summary>
    /// <param name="scale">Scale to observe.</param>
    public ScaleProbe(SerialScale scale)
    {
        ArgumentNullException.ThrowIfNull(scale);
        _scale = scale;
        _scale.WeightChanged += OnWeight;
        _scale.StateChanged += OnState;
    }

    /// <summary>Every reading seen so far, in order.</summary>
    public IReadOnlyList<Weight> Weights
    {
        get { lock (_gate) { return _weights.ToArray(); } }
    }

    /// <summary>Every state transition seen so far, in order.</summary>
    public IReadOnlyList<ScaleStateChangedEventArgs> States
    {
        get { lock (_gate) { return _states.ToArray(); } }
    }

    /// <summary>Completes on the first reading matching <paramref name="match"/>, including ones already seen.</summary>
    /// <param name="match">Predicate.</param>
    /// <returns>The matching reading.</returns>
    public Task<Weight> WhenWeight(Func<Weight, bool> match)
    {
        var source = new TaskCompletionSource<Weight>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            foreach (var w in _weights)
            {
                if (match(w))
                    return Task.FromResult(w);
            }
            _weightWaiters.Add((match, source));
        }
        return source.Task.WaitAsync(Limit);
    }

    /// <summary>Completes on the first transition into <paramref name="state"/>, including ones already seen.</summary>
    /// <param name="state">State to wait for.</param>
    /// <returns>The transition.</returns>
    public Task<ScaleStateChangedEventArgs> WhenState(ScaleState state) => WhenState(e => e.Current == state);

    /// <summary>
    /// Completes on the Nth transition into <paramref name="state"/>. Used to prove a recovery cycle
    /// repeats rather than entering the state once and dying there.
    /// </summary>
    /// <param name="state">State to wait for.</param>
    /// <param name="occurrence">Which occurrence, 1-based.</param>
    /// <returns>The transition.</returns>
    public Task<ScaleStateChangedEventArgs> WhenState(ScaleState state, int occurrence)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(occurrence, 1);

        // The predicate is evaluated exactly once per transition, over history at registration and
        // then per event, so counting inside it is sound.
        int seen = 0;
        return WhenState(e => e.Current == state && ++seen >= occurrence);
    }

    /// <summary>Completes on the first transition matching <paramref name="match"/>, including ones already seen.</summary>
    /// <param name="match">Predicate.</param>
    /// <returns>The transition.</returns>
    public Task<ScaleStateChangedEventArgs> WhenState(Func<ScaleStateChangedEventArgs, bool> match)
    {
        var source = new TaskCompletionSource<ScaleStateChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            foreach (var e in _states)
            {
                if (match(e))
                    return Task.FromResult(e);
            }
            _stateWaiters.Add((match, source));
        }
        return source.Task.WaitAsync(Limit);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _scale.WeightChanged -= OnWeight;
        _scale.StateChanged -= OnState;
    }

    private void OnWeight(object? sender, Weight weight)
    {
        List<TaskCompletionSource<Weight>>? ready = null;

        lock (_gate)
        {
            _weights.Add(weight);
            for (int i = _weightWaiters.Count - 1; i >= 0; i--)
            {
                if (!_weightWaiters[i].Match(weight))
                    continue;
                (ready ??= []).Add(_weightWaiters[i].Source);
                _weightWaiters.RemoveAt(i);
            }
        }

        // Completed outside the lock; continuations are asynchronous so the dispatcher thread is not
        // borrowed to run test code.
        if (ready is not null)
        {
            foreach (var source in ready)
                source.TrySetResult(weight);
        }
    }

    private void OnState(object? sender, ScaleStateChangedEventArgs args)
    {
        List<TaskCompletionSource<ScaleStateChangedEventArgs>>? ready = null;

        lock (_gate)
        {
            _states.Add(args);
            for (int i = _stateWaiters.Count - 1; i >= 0; i--)
            {
                if (!_stateWaiters[i].Match(args))
                    continue;
                (ready ??= []).Add(_stateWaiters[i].Source);
                _stateWaiters.RemoveAt(i);
            }
        }

        if (ready is not null)
        {
            foreach (var source in ready)
                source.TrySetResult(args);
        }
    }
}
