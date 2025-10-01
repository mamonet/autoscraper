// tests/ReconnectTests.cs
namespace SerialScaleMonitor.Tests;

/// <summary>
/// A cable comes out, a USB port re-enumerates, an indicator is switched off at the end of a shift.
/// None of it may reach the caller, and none of it may throw away the last weight that was known good.
/// </summary>
public class ReconnectTests
{
    private static SerialScaleOptions Options() => new()
    {
        PortName = "FAKE",
        ReadTimeout = TimeSpan.FromMilliseconds(200),
        // Backoff bounds are kept tiny so the reader's own wait is not what the test is measuring;
        // the backoff arithmetic itself is asserted directly against ReconnectPolicy below.
        ReconnectMinBackoff = TimeSpan.FromMilliseconds(1),
        ReconnectMaxBackoff = TimeSpan.FromMilliseconds(5),
    };

    [Fact]
    public async Task Port_closing_mid_stream_reconnects_and_the_weight_resumes()
    {
        using var resume = new ManualResetEventSlim(false);
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Frame(12.345m, stable: true))
            .Drop()            // cable out, mid-stream
            .Gate(resume)      // link back but silent, so the test can inspect the gap
            .Emit(FrameBuilder.Frame(12.500m, stable: true));

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var before = await probe.WhenWeight(w => w.Value == 12.345m);

        await probe.WhenState(e => e.Current == ScaleState.Connecting && e.Reason is not null);

        // The gap. Nothing is arriving, and the last good reading is still the answer, timestamped so
        // a caller that cares about staleness can see exactly how old it is.
        Assert.Equal(before, scale.CurrentWeight);
        Assert.Equal(12.345m, scale.CurrentWeight.Value);
        Assert.True(scale.CurrentWeight.HasValue);

        resume.Set();
        var after = await probe.WhenWeight(w => w.Value == 12.500m);

        Assert.True(after.IsStable);
        Assert.Equal(2, port.OpenCount); // one rebuild, not a churn of them
    }

    [Fact]
    public async Task Backoff_resets_after_a_good_frame_so_repeated_drops_do_not_creep_upwards()
    {
        // Two drops, each preceded by a successful read. If the attempt counter survived a successful
        // connection, the second retry would be #2 and a scale that drops every few minutes would
        // drift up to the maximum delay over a shift.
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Frame(10.000m, stable: true))
            .Drop()
            .Emit(FrameBuilder.Frame(20.000m, stable: true))
            .Drop()
            .Emit(FrameBuilder.Frame(30.000m, stable: true));

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        await probe.WhenWeight(w => w.Value == 30.000m);

        var retries = probe.States
            .Where(s => s.Reason is not null && s.Reason.Contains("retry #", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(2, retries.Count);
        Assert.All(retries, r => Assert.Contains("retry #1", r.Reason!, StringComparison.Ordinal));
        Assert.Equal(3, port.OpenCount);
    }

    [Fact]
    public async Task A_port_that_is_not_there_yet_is_retried_until_it_appears()
    {
        // Windows takes a second or two to re-enumerate a replugged USB-serial adapter. Until it does,
        // opening the port throws. Nothing about that reaches the caller.
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Frame(4.200m, stable: true));
        port.FailNextOpens(2);

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var reading = await probe.WhenWeight(w => w.HasValue);

        Assert.Equal(4.200m, reading.Value);
        Assert.Equal(3, port.OpenCount); // two refusals, then the port appears

        // No state churn while it retries: the reader was already Connecting and stays there, so a UI
        // bound to StateChanged does not flicker once per failed open.
        var states = probe.States.Select(s => s.Current).ToArray();
        Assert.Equal(new[] { ScaleState.Connecting, ScaleState.Connected }, states);
    }

    [Fact]
    public void First_delay_is_the_minimum_and_the_ceiling_doubles_from_there()
    {
        var policy = new ReconnectPolicy(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10), seed: 7);

        // Full jitter picks in [min, ceiling], and on the first attempt the ceiling is the minimum,
        // so the first retry is exact: a brief drop reconnects fast.
        Assert.Equal(TimeSpan.FromMilliseconds(100), policy.NextDelay());
        Assert.Equal(1, policy.Attempt);

        var second = policy.NextDelay();
        Assert.InRange(second, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200));
        Assert.Equal(2, policy.Attempt);

        var third = policy.NextDelay();
        Assert.InRange(third, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400));
    }

    [Fact]
    public void Backoff_is_capped_so_a_device_left_off_overnight_still_retries_at_a_steady_rate()
    {
        var min = TimeSpan.FromMilliseconds(100);
        var max = TimeSpan.FromSeconds(10);
        var policy = new ReconnectPolicy(min, max, seed: 7);

        for (int i = 0; i < 200; i++)
            Assert.InRange(policy.NextDelay(), min, max);

        Assert.Equal(200, policy.Attempt);
    }

    [Fact]
    public void Reset_puts_the_delay_back_to_the_minimum()
    {
        var policy = new ReconnectPolicy(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10), seed: 7);

        for (int i = 0; i < 20; i++)
            policy.NextDelay();
        Assert.Equal(20, policy.Attempt);

        policy.Reset();
        Assert.Equal(0, policy.Attempt);
        Assert.Equal(TimeSpan.FromMilliseconds(100), policy.NextDelay());
    }

    [Fact]
    public void Jitter_spreads_retries_instead_of_lining_them_up()
    {
        // Several apps against several scales on one machine must not retry on the same tick.
        var policy = new ReconnectPolicy(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10), seed: 7);

        for (int i = 0; i < 8; i++)
            policy.NextDelay(); // climb to a wide ceiling first

        var draws = Enumerable.Range(0, 50).Select(_ => policy.NextDelay()).ToList();
        Assert.True(draws.Distinct().Count() > 1, "capped backoff must still be jittered");
        Assert.All(draws, d => Assert.InRange(d, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void A_maximum_below_the_minimum_is_a_configuration_error()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ReconnectPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1)));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ReconnectPolicy(TimeSpan.Zero, TimeSpan.FromSeconds(1)));
    }
}
