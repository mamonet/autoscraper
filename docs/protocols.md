<!-- docs/protocols.md -->
# Protocols

A protocol turns bytes into a `Weight`. It is the only place brand-specific behaviour is allowed to
live. If a new indicator needs a special case anywhere else in the library, that is a bug in this
split, not a missing feature in the core.

## The default: continuous ASCII

`ContinuousAsciiProtocol` reads the Toledo-style continuous output that most industrial indicators can
be set to. The indicator sends one fixed-length frame several times a second whether anyone is
listening or not, which is what makes "the weight is always known" possible in the first place.

One frame is 17 bytes:

| Offset | Length | Field | Notes |
|-------:|-------:|-------|-------|
| 0 | 1 | `STX` (0x02) | Frame start. The only byte the parser uses to find a boundary. |
| 1 | 1 | Status byte 1 | Bits 0-2 = number of decimal places in the weight field. |
| 2 | 1 | Status byte 2 | Bit 0 = negative, bit 1 = over capacity, bit 2 = motion (1 = unstable). |
| 3 | 1 | Status byte 3 | Bits 0-2 = unit code: 0 kg, 1 g, 2 lb, 3 oz. |
| 4 | 6 | Gross weight | ASCII digits, right aligned, space or zero padded, **no decimal point**. |
| 10 | 6 | Tare weight | Same encoding. Not used, but must be well formed. |
| 16 | 1 | `CR` (0x0D) | Terminator. |

Two things about this layout matter more than they look.

**The decimal point is not in the data.** The digits are an integer and status byte 1 says where the
point goes. `12.345 kg` is transmitted as `012345` with a decimals field of 3. So a frame whose status
byte is corrupt does not produce a slightly wrong weight, it produces one off by a factor of ten or a
thousand. That is why the parser validates the status bytes before it trusts the digits, and rejects
the whole frame if any part of it is wrong.

**Status bytes are sent with bit 5 set** so the entire frame stays printable and survives being pasted
into a terminal or a bug report. The parser masks the low bits it wants and sanity-checks that the
byte is in the printable range; a status byte outside that range means a framing error on the line,
which invalidates the frame.

### Reading the stable/motion bit

Bit 2 of status byte 2 is the indicator's own motion flag: set means the load is moving. Note the
inversion when it reaches `Weight`:

```csharp
bool motion = (sb2 & 0x04) != 0;
weight = new Weight(value, unit, !motion, timestamp);   // IsStable is the opposite of motion
```

This bit comes from firmware watching raw load cell counts at a rate the serial line never sees. It is
better than anything inferable downstream, so `ContinuousAsciiProtocol.ReportsStability` is `true` and
`StabilityDetector` passes the frame's own answer straight through. The detector's own N-readings
window is only ever used by protocols that report no motion bit. See `docs/threading.md` for where
that decision is made in the reading loop.

Over capacity (bit 1) is treated as a rejected frame rather than a reading, because the number in an
over-capacity frame is not a weight.

## Writing a protocol for another brand

The interface is three properties and one method:

```csharp
public interface IScaleProtocol
{
    string Name { get; }
    int MinimumFrameLength { get; }
    bool ReportsStability { get; }
    bool TryParse(ReadOnlySpan<byte> buffer, out Weight weight, out int consumed);
}
```

`TryParse` is shown the bytes received so far, oldest first, and must be a pure function of them. It
holds no state between calls: the reader owns the rolling buffer, and a protocol that remembered
"where it got to" would be wrong the moment the port dropped and the buffer was thrown away.

### The three answers

Everything hard about frame parsing is in getting these three cases right.

| Return | `consumed` | Meaning | Caller does |
|--------|-----------:|---------|-------------|
| `true` | frame length | A reading was decoded | Drops those bytes, calls again |
| `false` | `0` | Partial frame, need more bytes | Keeps every byte, waits for the next read |
| `false` | `> 0` | Those leading bytes are junk | Drops them, calls again |

The failure that matters is confusing the last two. Returning `false, 0` for bytes that are actually
junk wedges the reader: the buffer fills with garbage that is never dropped, no frame is ever found,
and the display freezes on the last good value with no error anywhere. Returning `false, 1` for every
bad byte is nearly as bad in a different way, because resynchronising one byte at a time walks into the
middle of the next frame and can lock onto a false boundary indefinitely.

The rule that avoids both: **on junk, skip to the next plausible frame start in one step, and when
skipping a frame that failed validation, resume the search past its own start byte.**

```csharp
// not at a boundary: drop everything up to the next one, or all of it if there is none
if (buffer[0] != Stx)
{
    int stx = buffer.IndexOf(Stx);
    consumed = stx < 0 ? buffer.Length : stx;
    return false;
}

if (buffer.Length < FrameLength)
    return false;                       // consumed stays 0: partial frame at a real boundary

// ... validate the whole frame; on success consumed = FrameLength, return true ...

// failed validation: search from index 1 so this same false boundary cannot be re-parsed
int next = buffer[1..].IndexOf(Stx);
consumed = next < 0 ? buffer.Length : next + 1;
return false;
```

### Checklist for a new protocol

1. **Find the boundary before parsing anything.** Attaching to a running indicator means the first
   bytes are the tail of a frame already in progress. That is normal, not an error.
2. **Validate the whole frame before accepting any of it.** Terminator present, checksum right if
   there is one, every field well formed. Half-validating gives you a plausible wrong weight, which is
   far worse than no weight.
3. **Never guess.** An unknown unit code, an unparseable digit field, an unexpected status value: all
   are rejected frames. The previous good reading survives untouched, and at several frames a second
   the cost of dropping one is invisible.
4. **Decide `ReportsStability` honestly.** `true` only if the frame really carries a motion or stable
   flag. Declaring `true` on a protocol that has none makes every reading look settled.
5. **Convert units into the `WeightUnit` enum yourself.** If the brand's code space differs, map it
   inside the protocol rather than extending `WeightUnits.TryFromCode`.
6. **Keep the value decimal.** Parse digits into an integer and divide by a power of ten. Never route
   a weight through `double` or `float`; see `docs/usage.md`.
7. **Timestamp from the injected `TimeProvider`,** not `DateTimeOffset.UtcNow`, so tests can drive the
   clock.

### Line-oriented protocols

Many cheaper indicators send something like `ST,GS,   12.345kg\r\n` instead of a fixed-length binary
frame. The same interface fits: find the terminator, and if there isn't one yet return `false, 0`;
split the fields; `WeightUnits.TryParse` handles the textual unit suffix. Prefix `ST`/`US` maps to
stable/unstable, in which case `ReportsStability` is `true`.

### Tests to copy

`tests/ProtocolTests.cs` is written against the interface contract rather than the continuous-ASCII
internals, so a new protocol can reuse the shape of every case in it: valid frame, motion bit, partial
frame retained, leading junk skipped in one step, each way of garbling a frame rejected, and
resynchronisation landing on the next good frame. `tests/FrameBuilder.cs` builds valid and deliberately
broken frames; a new protocol wants its own equivalent.
