// tests/ProtocolTests.cs
namespace SerialScaleMonitor.Tests;

/// <summary>
/// Frame decoding, and the three answers the parser has to be able to give: here is a reading, I need
/// more bytes, and these bytes are junk. Getting the second and third confused is what turns one
/// corrupt frame into a display that never recovers.
/// </summary>
public class ProtocolTests
{
    private static SerialScaleOptions Options() => new()
    {
        PortName = "FAKE",
        ReadTimeout = TimeSpan.FromMilliseconds(200),
        ReconnectMinBackoff = TimeSpan.FromMilliseconds(1),
        ReconnectMaxBackoff = TimeSpan.FromMilliseconds(5),
    };

    [Fact]
    public void Valid_frame_yields_value_unit_and_stability()
    {
        var clock = new FakeTimeProvider();
        var protocol = new ContinuousAsciiProtocol(clock);

        Assert.True(protocol.TryParse(FrameBuilder.Frame(12.345m, stable: true), out var weight, out int consumed));

        Assert.Equal(12.345m, weight.Value);
        Assert.Equal(WeightUnit.Kilogram, weight.Unit);
        Assert.True(weight.IsStable);
        Assert.Equal(clock.GetUtcNow(), weight.Timestamp);
        Assert.Equal(FrameBuilder.FrameLength, consumed);
    }

    [Fact]
    public void Motion_bit_and_sign_bit_are_read_from_the_status_byte()
    {
        var protocol = new ContinuousAsciiProtocol();

        Assert.True(protocol.TryParse(FrameBuilder.Frame(12.345m, stable: false), out var moving, out _));
        Assert.False(moving.IsStable);
        Assert.Equal(12.345m, moving.Value);

        Assert.True(protocol.TryParse(FrameBuilder.Frame(-0.250m, stable: true), out var negative, out _));
        Assert.Equal(-0.250m, negative.Value);
    }

    [Fact]
    public void Partial_frame_is_retained_until_the_rest_arrives()
    {
        var protocol = new ContinuousAsciiProtocol();
        var frame = FrameBuilder.Frame(4.500m, stable: true);

        // consumed = 0 is the instruction to keep every byte: dropping any of them would lose the
        // frame boundary and cost the next reading too.
        Assert.False(protocol.TryParse(frame.AsSpan(0, 10), out _, out int consumed));
        Assert.Equal(0, consumed);

        Assert.True(protocol.TryParse(frame, out var weight, out consumed));
        Assert.Equal(4.500m, weight.Value);
        Assert.Equal(FrameBuilder.FrameLength, consumed);
    }

    [Fact]
    public void Leading_junk_is_dropped_in_one_step_up_to_the_next_frame_boundary()
    {
        // Attaching mid-frame is the normal case at startup, not an error.
        var protocol = new ContinuousAsciiProtocol();
        var noise = FrameBuilder.Noise(9);
        var stream = FrameBuilder.Stream(noise, FrameBuilder.Frame(7.000m, stable: true));

        Assert.False(protocol.TryParse(stream, out _, out int consumed));
        Assert.Equal(noise.Length, consumed); // straight to the boundary, not one byte at a time

        Assert.True(protocol.TryParse(stream.AsSpan(consumed), out var weight, out _));
        Assert.Equal(7.000m, weight.Value);
    }

    [Fact]
    public void Junk_with_no_boundary_in_it_is_discarded_whole()
    {
        var protocol = new ContinuousAsciiProtocol();
        var noise = FrameBuilder.Noise(40);

        Assert.False(protocol.TryParse(noise, out _, out int consumed));
        Assert.Equal(noise.Length, consumed); // nothing here can ever become a frame

        Assert.False(protocol.TryParse(ReadOnlySpan<byte>.Empty, out _, out consumed));
        Assert.Equal(0, consumed);
    }

    [Theory]
    [MemberData(nameof(BrokenFrames))]
    public void A_garbled_frame_is_rejected_and_resynchronisation_finds_the_next_one(byte[] broken)
    {
        var protocol = new ContinuousAsciiProtocol();
        var stream = FrameBuilder.Stream(broken, FrameBuilder.Frame(3.000m, stable: true));

        // Rejected, and skipped past its own STX so the same false boundary cannot be re-parsed.
        Assert.False(protocol.TryParse(stream, out _, out int consumed));
        Assert.Equal(FrameBuilder.FrameLength, consumed);

        Assert.True(protocol.TryParse(stream.AsSpan(consumed), out var weight, out _));
        Assert.Equal(3.000m, weight.Value);
    }

    public static TheoryData<byte[]> BrokenFrames() => new()
    {
        FrameBuilder.MissingTerminator(),
        FrameBuilder.BadDigits(),
        FrameBuilder.BadStatus(),
        FrameBuilder.Frame(1.000m, overCapacity: true), // well formed, but carries no usable number
    };

    [Fact]
    public async Task A_garbled_frame_leaves_the_current_reading_untouched()
    {
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Frame(5.000m, stable: true))
            .Emit(FrameBuilder.BadDigits(9.999m));

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var good = await probe.WhenWeight(w => w.HasValue);

        // The script is exhausted only after the garbled frame has been read and dealt with.
        Assert.True(port.ScriptExhausted.Wait(ScaleProbe.Limit));

        Assert.Equal(5.000m, scale.CurrentWeight.Value);
        Assert.Equal(good, scale.CurrentWeight);
        Assert.All(probe.Weights, w => Assert.NotEqual(9.999m, w.Value));
    }

    [Fact]
    public async Task The_stream_resynchronises_after_a_garbled_frame()
    {
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Frame(5.000m, stable: true))
            .Emit(FrameBuilder.MissingTerminator(9.999m))
            .Emit(FrameBuilder.Frame(6.000m, stable: true));

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var recovered = await probe.WhenWeight(w => w.Value == 6.000m);

        Assert.True(recovered.IsStable);
        Assert.All(probe.Weights, w => Assert.NotEqual(9.999m, w.Value));
        Assert.Equal(1, port.OpenCount); // corruption is not a connection fault
    }

    [Fact]
    public async Task A_frame_split_across_reads_is_reassembled()
    {
        // Serial reads land on arbitrary boundaries; a 17-byte frame routinely arrives in pieces.
        using var port = new FakeSerialPort()
            .EmitChunked(FrameBuilder.Frame(11.111m, stable: true), chunkSize: 5);

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var weight = await probe.WhenWeight(w => w.HasValue);

        Assert.Equal(11.111m, weight.Value);
        Assert.Equal(4, port.ChunksDelivered); // 5 + 5 + 5 + 2
    }

    [Fact]
    public void The_protocol_advertises_what_the_reader_needs_to_know_about_it()
    {
        var protocol = new ContinuousAsciiProtocol();

        Assert.Equal(17, protocol.MinimumFrameLength);
        Assert.True(protocol.ReportsStability); // SB2 carries a real motion bit
        Assert.False(string.IsNullOrWhiteSpace(protocol.Name));
    }
}
