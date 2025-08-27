// tests/FrameBuilder.cs
namespace SerialScaleMonitor.Tests;

/// <summary>
/// Builds continuous-ASCII frames for tests: valid ones, and ones broken in each of the specific ways
/// a real line goes wrong.
///
/// Valid frames come from <see cref="MockScale.BuildFrame"/>, the same encoder the shipped mock uses,
/// so a test can never pass against a frame layout that only the tests believe in. The garbled
/// variants start from a valid frame and damage one field, which is what makes them useful: the
/// parser has to reject them for the right reason, not because the bytes are obviously nonsense.
/// </summary>
public static class FrameBuilder
{
    /// <summary>Frame length, mirrored here so tests read without reaching into the protocol constants.</summary>
    public const int FrameLength = ContinuousAsciiProtocol.FrameLength;

    /// <summary>Builds one valid frame.</summary>
    /// <param name="value">Weight value.</param>
    /// <param name="unit">Unit to encode.</param>
    /// <param name="stable">False sets the motion bit.</param>
    /// <param name="decimals">Decimal places, 0-7.</param>
    /// <param name="overCapacity">Sets the over-capacity bit.</param>
    /// <returns>A 17-byte frame.</returns>
    public static byte[] Frame(decimal value, WeightUnit unit = WeightUnit.Kilogram, bool stable = true,
        int decimals = 3, bool overCapacity = false)
    {
        var frame = new byte[FrameLength];
        MockScale.BuildFrame(frame, value, decimals, unit, motion: !stable, overCapacity: overCapacity);
        return frame;
    }

    /// <summary>Repeats a frame, the way a continuous indicator repeats an unchanging display value.</summary>
    /// <param name="frame">Frame to repeat.</param>
    /// <param name="count">Number of copies.</param>
    /// <returns>The concatenated stream.</returns>
    public static byte[] Repeat(byte[] frame, int count)
    {
        var stream = new byte[frame.Length * count];
        for (int i = 0; i < count; i++)
            frame.CopyTo(stream, i * frame.Length);
        return stream;
    }

    /// <summary>Concatenates byte runs into one stream.</summary>
    /// <param name="parts">Runs to join.</param>
    /// <returns>The concatenated stream.</returns>
    public static byte[] Stream(params byte[][] parts)
    {
        var stream = new byte[parts.Sum(p => p.Length)];
        int offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(stream, offset);
            offset += part.Length;
        }
        return stream;
    }

    /// <summary>
    /// A settling run: values approaching the target with the motion bit set, then the target itself
    /// still in motion. Add stable frames after it to make the reading settle.
    /// </summary>
    /// <param name="target">Final value.</param>
    /// <param name="steps">Number of settling frames.</param>
    /// <param name="unit">Unit to encode.</param>
    /// <returns>The settling stream.</returns>
    public static byte[] Settling(decimal target, int steps = 5, WeightUnit unit = WeightUnit.Kilogram)
    {
        var parts = new byte[steps][];
        for (int i = 0; i < steps; i++)
        {
            // Overshoot then close in, alternating sides, so no two consecutive frames agree.
            decimal offset = target * 0.10m / (i + 1);
            decimal value = i % 2 == 0 ? target + offset : target - offset;
            parts[i] = Frame(decimal.Round(value, 3), unit, stable: false);
        }
        return Stream(parts);
    }

    // ---- deliberately broken frames ----

    /// <summary>Frame with the CR terminator replaced, as when a byte is lost and the frame runs into the next.</summary>
    /// <param name="value">Weight value to encode before breaking it.</param>
    /// <returns>A 17-byte frame that must be rejected.</returns>
    public static byte[] MissingTerminator(decimal value = 9.999m)
    {
        var frame = Frame(value);
        frame[FrameLength - 1] = (byte)'X';
        return frame;
    }

    /// <summary>Frame whose weight field holds a non-digit, the usual shape of a line-noise hit.</summary>
    /// <param name="value">Weight value to encode before breaking it.</param>
    /// <returns>A 17-byte frame that must be rejected.</returns>
    public static byte[] BadDigits(decimal value = 9.999m)
    {
        var frame = Frame(value);
        frame[ContinuousAsciiProtocol.WeightFieldOffset + 2] = (byte)'*';
        return frame;
    }

    /// <summary>Frame with a status byte outside the printable range, as when a framing error drops bit 5.</summary>
    /// <param name="value">Weight value to encode before breaking it.</param>
    /// <returns>A 17-byte frame that must be rejected.</returns>
    public static byte[] BadStatus(decimal value = 9.999m)
    {
        var frame = Frame(value);
        frame[2] = 0x01;
        return frame;
    }

    /// <summary>Bytes containing no STX at all: the tail of a frame we attached in the middle of.</summary>
    /// <param name="count">Number of junk bytes.</param>
    /// <returns>Junk with no frame boundary in it.</returns>
    public static byte[] Noise(int count = 9)
    {
        var noise = new byte[count];
        for (int i = 0; i < count; i++)
            noise[i] = (byte)('A' + (i % 26)); // printable, never 0x02
        return noise;
    }
}

/// <summary>
/// A clock the test moves by hand. Injected into <see cref="ContinuousAsciiProtocol"/> so every
/// <see cref="Weight.Timestamp"/> is a value the test chose, which is what lets staleness and ordering
/// be asserted exactly instead of approximately.
/// </summary>
public sealed class FakeTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private DateTimeOffset _now;

    /// <summary>Creates a clock.</summary>
    /// <param name="start">Initial time; defaults to a fixed instant so failures are reproducible.</param>
    public FakeTimeProvider(DateTimeOffset? start = null) =>
        _now = start ?? new DateTimeOffset(2024, 1, 1, 9, 0, 0, TimeSpan.Zero);

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    /// <summary>Moves the clock forward.</summary>
    /// <param name="by">Amount to advance.</param>
    public void Advance(TimeSpan by)
    {
        lock (_gate)
        {
            _now += by;
        }
    }
}
