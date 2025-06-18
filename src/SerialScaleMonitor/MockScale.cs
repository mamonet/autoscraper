// src/SerialScaleMonitor/MockScale.cs
namespace SerialScaleMonitor;

/// <summary>
/// An <see cref="ISerialPort"/> that behaves like a continuous indicator, so the library, the
/// reconnect path and the demo all run with no hardware.
///
/// Emitted sequence per connection:
/// settling ramp toward the target with the motion bit set, then stable frames with the motion bit
/// clear and display-increment jitter, then an occasional dropout that closes the port the way a
/// yanked USB cable does, after which the next <see cref="Open"/> starts the cycle again.
///
/// Deterministic for a given seed: frame content is a function of the frame counter, and jitter and
/// dropout timing come from a seeded <see cref="Random"/>. Wall-clock pacing does not affect content.
/// </summary>
public sealed class MockScale : ISerialPort
{
    private readonly MockScaleSettings _settings;
    private readonly Random _random;
    private readonly byte[] _frame = new byte[ContinuousAsciiProtocol.FrameLength];
    private readonly object _gate = new();

    private int _framePos = ContinuousAsciiProtocol.FrameLength; // fully drained
    private long _frameIndex;                                    // frames since this connection opened
    private long _totalFrames;                                   // frames since construction
    private int _nextDropoutAt;
    private DateTime _nextFrameDueUtc = DateTime.MinValue;
    private bool _open;
    private bool _disposed;

    /// <summary>Creates a mock scale.</summary>
    /// <param name="settings">Behaviour settings; defaults are a 12.345 kg load that settles in about a second.</param>
    public MockScale(MockScaleSettings? settings = null)
    {
        _settings = settings ?? new MockScaleSettings();
        _random = new Random(_settings.Seed);
        _nextDropoutAt = ScheduleDropout();
    }

    /// <inheritdoc/>
    public string PortName => _settings.PortName;

    /// <inheritdoc/>
    public bool IsOpen
    {
        get { lock (_gate) { return _open; } }
    }

    /// <summary>Total frames emitted since construction, for assertions in tests.</summary>
    public long FramesEmitted
    {
        get { lock (_gate) { return _totalFrames; } }
    }

    /// <summary>Number of simulated dropouts so far.</summary>
    public int Dropouts { get; private set; }

    /// <summary>
    /// Current target weight. Set it to move the load; the mock re-enters the settling ramp,
    /// which is what a real platform does when something is put on it.
    /// </summary>
    public decimal TargetWeight
    {
        get { lock (_gate) { return _settings.TargetWeight; } }
        set
        {
            lock (_gate)
            {
                _settings.TargetWeight = value;
                _frameIndex = 0; // restart the ramp
            }
        }
    }

    /// <inheritdoc/>
    public void Open()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_open)
                return;

            if (_settings.OpenFailures > 0)
            {
                // Model the window where Windows has not re-enumerated the port yet.
                _settings.OpenFailures--;
                throw new IOException($"The port '{PortName}' does not exist.");
            }

            _open = true;
            _frameIndex = _settings.StableAtStartup ? _settings.SettlingFrames : 0;
            _framePos = ContinuousAsciiProtocol.FrameLength;
            _nextFrameDueUtc = DateTime.UtcNow;
            _nextDropoutAt = ScheduleDropout();
        }
    }

    /// <inheritdoc/>
    public void Close()
    {
        lock (_gate)
        {
            _open = false;
        }
    }

    /// <inheritdoc/>
    public int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
            return 0;

        TimeSpan wait;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_open)
                return 0;

            // Still bytes left from the last frame: hand them over immediately, splitting frames
            // across reads the way a real port does.
            if (_framePos < ContinuousAsciiProtocol.FrameLength)
                return CopyOutLocked(buffer);

            wait = _settings.Quiet ? _settings.ReadTimeout : _nextFrameDueUtc - DateTime.UtcNow;

            if (!_settings.Quiet && wait <= TimeSpan.Zero)
            {
                PrepareNextFrameLocked();
                return CopyOutLocked(buffer);
            }
        }

        // Pace outside the lock so Close() can interrupt.
        Thread.Sleep(wait < _settings.ReadTimeout ? wait : _settings.ReadTimeout);

        lock (_gate)
        {
            if (!_open)
                return 0;

            if (!_settings.Quiet)
            {
                PrepareNextFrameLocked();
                return CopyOutLocked(buffer);
            }
        }

        // Port open, indicator silent: the read timeout has elapsed, report a stall.
        throw new ScaleStallException(PortName, _settings.ReadTimeout);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _open = false;
        }
    }

    private int CopyOutLocked(Span<byte> buffer)
    {
        int available = ContinuousAsciiProtocol.FrameLength - _framePos;
        int n = Math.Min(available, buffer.Length);
        _frame.AsSpan(_framePos, n).CopyTo(buffer);
        _framePos += n;
        return n;
    }

    private void PrepareNextFrameLocked()
    {
        _nextFrameDueUtc = DateTime.UtcNow + _settings.FrameInterval;

        if (_settings.DropoutEnabled && _frameIndex >= _nextDropoutAt)
        {
            // Cable out. The port dies mid-stream; recovery is the caller's job.
            _open = false;
            Dropouts++;
            _settings.OpenFailures = _settings.OpenFailuresPerDropout;
            throw new IOException($"The device attached to '{PortName}' is not functioning.");
        }

        bool settling = _frameIndex < _settings.SettlingFrames;
        decimal value = settling ? SettlingValueLocked() : StableValueLocked();

        BuildFrame(_frame, value, _settings.Decimals, _settings.Unit, motion: settling);

        _frameIndex++;
        _totalFrames++;
        _framePos = 0;

        if (_settings.GarbleEveryNthFrame > 0 && _totalFrames % _settings.GarbleEveryNthFrame == 0)
        {
            // Line noise: flip a byte inside the frame so the parser has to resynchronise.
            int i = _random.Next(1, ContinuousAsciiProtocol.FrameLength - 1);
            _frame[i] = (byte)_random.Next(0x21, 0x7E);
        }
    }

    /// <summary>Ramp with overshoot, decaying toward the target, so the settling frames look like a real platform.</summary>
    private decimal SettlingValueLocked()
    {
        double progress = (double)_frameIndex / Math.Max(1, _settings.SettlingFrames);
        double target = (double)_settings.TargetWeight;
        double damped = target * (1 - Math.Exp(-4 * progress));
        double ring = target * 0.06 * Math.Exp(-3 * progress) * Math.Sin(progress * 14);
        double noise = (_random.NextDouble() - 0.5) * target * 0.01;
        return Quantize((decimal)(damped + ring + noise));
    }

    /// <summary>Settled: the target, occasionally off by one display increment.</summary>
    private decimal StableValueLocked()
    {
        decimal increment = Increment(_settings.Decimals);
        decimal jitter = _random.NextDouble() < _settings.StableJitterChance ? increment : 0m;
        return Quantize(_settings.TargetWeight + jitter);
    }

    private decimal Quantize(decimal v)
    {
        decimal q = Math.Round(v, _settings.Decimals, MidpointRounding.AwayFromZero);
        return q < 0m ? 0m : q;
    }

    private static decimal Increment(int decimals) => decimals switch
    {
        0 => 1m, 1 => 0.1m, 2 => 0.01m, 3 => 0.001m, _ => 0.0001m,
    };

    private int ScheduleDropout() =>
        _settings.DropoutEnabled
            ? _settings.FirstDropoutAfterFrames + _random.Next(0, Math.Max(1, _settings.DropoutJitterFrames))
            : int.MaxValue;

    /// <summary>
    /// Builds one continuous-ASCII frame. Public so tests can synthesise streams without a MockScale.
    /// </summary>
    /// <param name="destination">17-byte destination.</param>
    /// <param name="value">Weight value; sign is encoded in the status byte.</param>
    /// <param name="decimals">Decimal places, 0-7.</param>
    /// <param name="unit">Unit to encode.</param>
    /// <param name="motion">True to set the motion bit (unstable).</param>
    /// <param name="overCapacity">True to set the over-capacity bit.</param>
    public static void BuildFrame(Span<byte> destination, decimal value, int decimals, WeightUnit unit,
        bool motion, bool overCapacity = false)
    {
        if (destination.Length < ContinuousAsciiProtocol.FrameLength)
            throw new ArgumentException("Destination must be at least 17 bytes.", nameof(destination));
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 7);

        bool negative = value < 0m;
        decimal scaled = Math.Abs(value);
        for (int i = 0; i < decimals; i++)
            scaled *= 10m;
        long raw = (long)Math.Round(scaled, MidpointRounding.AwayFromZero);

        destination[0] = ContinuousAsciiProtocol.Stx;
        destination[1] = (byte)(0x20 | decimals);
        destination[2] = (byte)(0x20 | (negative ? 0x01 : 0) | (overCapacity ? 0x02 : 0) | (motion ? 0x04 : 0));
        destination[3] = (byte)(0x20 | (int)unit);
        WriteField(destination.Slice(ContinuousAsciiProtocol.WeightFieldOffset, ContinuousAsciiProtocol.NumericFieldLength), raw);
        WriteField(destination.Slice(ContinuousAsciiProtocol.WeightFieldOffset + ContinuousAsciiProtocol.NumericFieldLength,
            ContinuousAsciiProtocol.NumericFieldLength), 0);
        destination[ContinuousAsciiProtocol.FrameLength - 1] = ContinuousAsciiProtocol.Cr;
    }

    private static void WriteField(Span<byte> field, long value)
    {
        // Zero padded, right aligned. Overflow saturates to all nines, as indicators do.
        for (int i = field.Length - 1; i >= 0; i--)
        {
            field[i] = (byte)('0' + (int)(value % 10));
            value /= 10;
        }
        if (value > 0)
            field.Fill((byte)'9');
    }
}

/// <summary>Behaviour knobs for <see cref="MockScale"/>.</summary>
public sealed class MockScaleSettings
{
    /// <summary>Reported port name.</summary>
    public string PortName { get; set; } = "MOCK";

    /// <summary>Seed for jitter and dropout scheduling. Same seed, same stream.</summary>
    public int Seed { get; set; } = 1234;

    /// <summary>Weight the platform settles at.</summary>
    public decimal TargetWeight { get; set; } = 12.345m;

    /// <summary>Decimal places in the encoded frame.</summary>
    public int Decimals { get; set; } = 3;

    /// <summary>Unit encoded in the frames.</summary>
    public WeightUnit Unit { get; set; } = WeightUnit.Kilogram;

    /// <summary>Gap between frames. Real continuous indicators send 3-10 per second.</summary>
    public TimeSpan FrameInterval { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Read timeout used when simulating a stall.</summary>
    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromMilliseconds(1000);

    /// <summary>Frames spent settling after a connection or a target change.</summary>
    public int SettlingFrames { get; set; } = 8;

    /// <summary>
    /// Skip the ramp and emit stable frames from the first one. Models the core scenario: a load is
    /// already on the platform when the app starts, and must be readable without lift-and-replace.
    /// </summary>
    public bool StableAtStartup { get; set; }

    /// <summary>Chance per stable frame of being off by one display increment.</summary>
    public double StableJitterChance { get; set; } = 0.15;

    /// <summary>Whether to simulate cable dropouts.</summary>
    public bool DropoutEnabled { get; set; } = true;

    /// <summary>Frames after a connection before the first dropout.</summary>
    public int FirstDropoutAfterFrames { get; set; } = 60;

    /// <summary>Random spread added to the dropout point.</summary>
    public int DropoutJitterFrames { get; set; } = 40;

    /// <summary>How many <see cref="MockScale.Open"/> calls fail after a dropout, modelling USB re-enumeration.</summary>
    public int OpenFailuresPerDropout { get; set; } = 2;

    /// <summary>Remaining scripted open failures. Set directly to test the reconnect path from the start.</summary>
    public int OpenFailures { get; set; }

    /// <summary>Port stays open but sends nothing, so reads time out. Flip at runtime to test stall recovery.</summary>
    public bool Quiet { get; set; }

    /// <summary>Corrupt every Nth frame; 0 disables. Used to prove a garbled frame does not disturb the current value.</summary>
    public int GarbleEveryNthFrame { get; set; }
}
