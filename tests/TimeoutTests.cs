// tests/TimeoutTests.cs
using System.Diagnostics;

namespace SerialScaleMonitor.Tests;

/// <summary>
/// A stall is the failure that looks like nothing: the cable is in, the port is open, the driver is
/// happy, and no byte ever arrives. Without a read timeout the reader parks forever and the weight
/// silently freezes at whatever it last was. With one, the reader notices, says so, and recycles the
/// port - and throughout, a caller reading the weight gets an answer immediately.
/// </summary>
public class TimeoutTests
{
    private static SerialScaleOptions Options(int backoffMs = 1) => new()
    {
        PortName = "FAKE",
        ReadTimeout = TimeSpan.FromMilliseconds(200),
        ReconnectMinBackoff = TimeSpan.FromMilliseconds(backoffMs),
        ReconnectMaxBackoff = TimeSpan.FromMilliseconds(backoffMs * 5),
    };

    [Fact]
    public async Task A_quiet_port_becomes_Stalled_and_then_recovers()
    {
        using var resume = new ManualResetEventSlim(false);
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Frame(12.345m, stable: true))
            .Stall()           // port open, indicator silent past the read timeout
            .Gate(resume)
            .Emit(FrameBuilder.Frame(12.500m, stable: true));

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var before = await probe.WhenWeight(w => w.Value == 12.345m);

        var stalled = await probe.WhenState(ScaleState.Stalled);
        Assert.Contains("No data from", stalled.Reason!, StringComparison.Ordinal);

        // The stall is a transport fault, not a measurement. The last real reading stands.
        Assert.Equal(before, scale.CurrentWeight);

        resume.Set();
        var after = await probe.WhenWeight(w => w.Value == 12.500m);

        Assert.True(after.IsStable);
        Assert.Equal(ScaleState.Connected, scale.State);
        Assert.Equal(2, port.OpenCount); // the port was recycled, not merely retried on the same handle
    }

    [Fact]
    public async Task Reading_the_weight_while_the_reader_is_stuck_returns_immediately()
    {
        // The reader thread is held inside Read for the whole loop below. If CurrentWeight took a lock
        // the reader holds across I/O - the obvious wrong implementation - this would deadlock, and if
        // it went to the port it would block. It does neither: it copies out published state.
        using var hold = new ManualResetEventSlim(false);
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Frame(9.100m, stable: true))
            .Gate(hold)
            .Stall();

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var known = await probe.WhenWeight(w => w.HasValue);

        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 50_000; i++)
        {
            Assert.Equal(known, scale.CurrentWeight);
            Assert.True(scale.IsStable);
            _ = scale.State;
        }
        clock.Stop();

        // Generous by three orders of magnitude; the point is that it is bounded at all.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"50k reads took {clock.Elapsed}");

        hold.Set();
        await probe.WhenState(ScaleState.Stalled);
        Assert.Equal(known, scale.CurrentWeight);
    }

    [Fact]
    public async Task An_indicator_that_never_comes_back_keeps_cycling_without_faulting_the_caller()
    {
        // Switched off at the end of a shift: every read times out, forever. The reader must keep
        // cycling quietly rather than give up or throw, and the last weight stays readable.
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Frame(6.000m, stable: true));
        port.AtEnd = EndOfScript.Stall;

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options(backoffMs: 20));
        using var probe = new ScaleProbe(scale);

        scale.Start();
        await probe.WhenWeight(w => w.HasValue);

        // Twice, so this is a recovery cycle and not a one-shot transition into a dead end.
        await probe.WhenState(ScaleState.Stalled, occurrence: 2);

        Assert.Equal(6.000m, scale.CurrentWeight.Value);
        Assert.True(port.OpenCount >= 2, "the port must be recycled on each stall, not reused");
    }

    [Fact]
    public void A_stall_is_typed_so_the_reader_can_tell_a_quiet_port_from_a_lost_one()
    {
        var stall = new ScaleStallException("COM3", TimeSpan.FromMilliseconds(500));

        Assert.IsAssignableFrom<IOException>(stall); // the reader's catch-all still covers it
        Assert.Equal("COM3", stall.PortName);
        Assert.Equal(TimeSpan.FromMilliseconds(500), stall.Timeout);
        Assert.Contains("500 ms", stall.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_infinite_read_timeout_is_rejected_at_configuration_time()
    {
        // The one setting that could reintroduce an unbounded wait on the reader thread.
        var options = new SerialScaleOptions { PortName = "COM3", ReadTimeout = TimeSpan.Zero };
        var error = Assert.Throws<ArgumentException>(options.Validate);
        Assert.Contains("hang", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Stop_returns_promptly_even_with_the_reader_parked_in_a_read()
    {
        // Shutdown must not wait out a read timeout or a backoff delay.
        using var hold = new ManualResetEventSlim(false);
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Frame(1.000m, stable: true))
            .Gate(hold);

        var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options(backoffMs: 1000));
        using var probe = new ScaleProbe(scale);
        scale.Start();

        // Await the first reading so the reader is provably parked at the gate, not still starting.
        await probe.WhenWeight(w => w.HasValue);

        var clock = Stopwatch.StartNew();
        scale.Stop();
        clock.Stop();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"Stop took {clock.Elapsed}");
        Assert.Equal(ScaleState.Disconnected, scale.State);

        scale.Dispose();
    }
}
