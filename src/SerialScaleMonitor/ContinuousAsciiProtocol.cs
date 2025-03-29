// src/SerialScaleMonitor/ContinuousAsciiProtocol.cs
namespace SerialScaleMonitor;

/// <summary>
/// Toledo-style continuous ASCII output: a fixed 17-byte frame repeated several times a second.
///
/// <code>
/// off len field
/// 0   1   STX (0x02)
/// 1   1   SB1  bits 0-2 = decimal places in the weight field
/// 2   1   SB2  bit 0 = negative, bit 1 = over capacity, bit 2 = motion (1 = unstable)
/// 3   1   SB3  bits 0-2 = unit code (0 kg, 1 g, 2 lb, 3 oz)
/// 4   6   gross weight, ASCII digits, right aligned, space or zero padded, no decimal point
/// 10  6   tare weight, same encoding, ignored here
/// 16  1   CR (0x0D)
/// </code>
///
/// Status bytes are transmitted with bit 5 set so the whole frame stays printable; the parser masks
/// the low bits and only sanity-checks the printable range.
/// </summary>
// FIX (was in v1): resynchronisation after a garbled frame consumed exactly one byte per call and
// re-entered TryParse mid-frame. A weight digit that happens to be 0x02 then looked like a new STX,
// so the parser could lock onto a false boundary and mis-frame every subsequent frame - garbage in,
// garbage out, indefinitely, with no way back to the real boundary.
// Now: if the buffer does not start at STX, hunt for the next STX and drop everything before it in
// one step. A frame is validated end to end - full length present, CR terminator in place, status
// bytes printable, digit fields well formed - before any part of it is accepted, and a frame that
// fails validation is skipped by resuming the hunt *past* its own STX rather than one byte in.
public sealed class ContinuousAsciiProtocol : IScaleProtocol
{
    /// <summary>Start of a frame.</summary>
    public const byte Stx = 0x02;

    /// <summary>End of a frame.</summary>
    public const byte Cr = 0x0D;

    /// <summary>Total frame size in bytes.</summary>
    public const int FrameLength = 17;

    /// <summary>Offset of the 6-digit gross weight field.</summary>
    public const int WeightFieldOffset = 4;

    /// <summary>Length of a numeric field.</summary>
    public const int NumericFieldLength = 6;

    private static readonly decimal[] Scale = [1m, 10m, 100m, 1000m, 10000m, 100000m, 1000000m, 10000000m];

    private readonly TimeProvider _time;

    /// <summary>Creates the parser using the system clock.</summary>
    public ContinuousAsciiProtocol() : this(TimeProvider.System) { }

    /// <summary>Creates the parser with an injectable clock, so tests can stamp deterministic timestamps.</summary>
    /// <param name="timeProvider">Clock used for <see cref="Weight.Timestamp"/>.</param>
    public ContinuousAsciiProtocol(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _time = timeProvider;
    }

    /// <inheritdoc/>
    public string Name => "Continuous ASCII (Toledo-style)";

    /// <inheritdoc/>
    public int MinimumFrameLength => FrameLength;

    /// <inheritdoc/>
    public bool ReportsStability => true; // SB2 motion bit

    /// <inheritdoc/>
    public bool TryParse(ReadOnlySpan<byte> buffer, out Weight weight, out int consumed)
    {
        weight = Weight.Empty;
        consumed = 0;

        if (buffer.IsEmpty)
            return false;

        // Leading junk: drop straight to the next candidate boundary, not one byte at a time.
        if (buffer[0] != Stx)
        {
            int stx = buffer.IndexOf(Stx);
            consumed = stx < 0 ? buffer.Length : stx;
            return false;
        }

        if (buffer.Length < FrameLength)
            return false; // partial frame at a real boundary, keep every byte

        var frame = buffer[..FrameLength];

        // Whole-frame validation before anything is accepted: terminator first, then contents.
        if (frame[FrameLength - 1] == Cr && TryDecode(frame, out weight))
        {
            consumed = FrameLength;
            return true;
        }

        // Bad frame. Resume the hunt after this STX so we cannot re-parse the same false boundary,
        // and drop everything up to the next one in a single step.
        int next = buffer[1..].IndexOf(Stx);
        consumed = next < 0 ? buffer.Length : next + 1;
        weight = Weight.Empty;
        return false;
    }

    private bool TryDecode(ReadOnlySpan<byte> frame, out Weight weight)
    {
        weight = Weight.Empty;

        byte sb1 = frame[1], sb2 = frame[2], sb3 = frame[3];
        if (!IsPrintable(sb1) || !IsPrintable(sb2) || !IsPrintable(sb3))
            return false;

        int decimals = sb1 & 0x07;
        if (decimals >= Scale.Length)
            return false;

        bool negative = (sb2 & 0x01) != 0;
        bool overCapacity = (sb2 & 0x02) != 0;
        bool motion = (sb2 & 0x04) != 0;
        if (overCapacity)
            return false; // an over-capacity frame carries no usable number

        if (!WeightUnits.TryFromCode(sb3 & 0x07, out var unit))
            return false;

        if (!TryReadDigits(frame.Slice(WeightFieldOffset, NumericFieldLength), out long raw))
            return false;

        // Tare field is not used, but a malformed one means the frame is not trustworthy.
        if (!TryReadDigits(frame.Slice(WeightFieldOffset + NumericFieldLength, NumericFieldLength), out _))
            return false;

        decimal value = raw / Scale[decimals];
        if (negative)
            value = -value;

        weight = new Weight(value, unit, !motion, _time.GetUtcNow());
        return true;
    }

    private static bool IsPrintable(byte b) => b is >= 0x20 and < 0x7F;

    /// <summary>Reads a right-aligned, space- or zero-padded ASCII integer field.</summary>
    private static bool TryReadDigits(ReadOnlySpan<byte> field, out long value)
    {
        value = 0;
        bool anyDigit = false;

        foreach (byte b in field)
        {
            if (b == (byte)' ')
            {
                if (anyDigit)
                    return false; // padding after digits is not a valid field
                continue;
            }

            if (b is < (byte)'0' or > (byte)'9')
                return false;

            value = (value * 10) + (b - '0');
            anyDigit = true;
        }

        return anyDigit;
    }
}
