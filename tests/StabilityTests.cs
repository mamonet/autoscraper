// tests/StabilityTests.cs
namespace SerialScaleMonitor.Tests;

/// <summary>
/// Stability decides whether a reading is safe to record, so the two ways of getting it wrong both
/// matter: calling a moving load settled, and refusing to settle on a load that has.
/// </summary>
public class StabilityTests
{
    private static readonly DateTimeOffset T0 = new(2024, 1, 1, 9, 0, 0, TimeSpan.Zero);

    private static SerialScaleOptions Options() => new()
    {
        PortName = "FAKE",
        ReadTimeout = TimeSpan.FromMilliseconds(200),
        StabilityWindow = 5,
        StabilityTolerance = 0.02m,
        ReconnectMinBackoff = TimeSpan.FromMilliseconds(1),
        ReconnectMaxBackoff = TimeSpan.FromMilliseconds(5),
    };

    private static Weight Reading(decimal value, bool stable = false, WeightUnit unit = WeightUnit.Kilogram) =>
        new(value, unit, stable, T0);

    /// <summary>
    /// The continuous-ASCII frames unchanged, but declared to carry no motion bit. Models the
    /// protocols that only send a number and forces the fallback path.
    /// </summary>
    private sealed class NoStabilityFlagProtocol : IScaleProtocol
    {
        private readonly ContinuousAsciiProtocol _inner = new();

        public string Name => "Continuous ASCII, motion bit ignored";

        public int MinimumFrameLength => _inner.MinimumFrameLength;

        public bool ReportsStability => false;

        public bool TryParse(ReadOnlySpan<byte> buffer, out Weight weight, out int consumed) =>
            _inner.TryParse(buffer, out weight, out consumed);
    }

    [Fact]
    public void Protocol_stable_flag_wins_when_the_protocol_has_one()
    {
        // The indicator watches its own load cell counts. Nothing inferable from the serial stream
        // beats that, so when the flag is present the fallback is not consulted at all - note the
        // values here are wildly unsteady and the answer still follows the flag.
        var detector = new StabilityDetector(window: 5, tolerance: 0.02m);

        Assert.True(detector.Update(Reading(10.000m, stable: true), protocolReportsStability: true).IsStable);
        Assert.True(detector.Update(Reading(48.900m, stable: true), protocolReportsStability: true).IsStable);
        Assert.True(detector.IsStable);

        Assert.False(detector.Update(Reading(48.900m, stable: false), protocolReportsStability: true).IsStable);
        Assert.False(detector.IsStable);
    }

    [Fact]
    public void Fallback_settles_once_the_window_is_full_and_tight()
    {
        var detector = new StabilityDetector(window: 5, tolerance: 0.02m);

        // Window not yet full: no opinion, which must read as "not stable".
        for (int i = 0; i < 4; i++)
            Assert.False(detector.Update(Reading(10.000m), protocolReportsStability: false).IsStable);

        Assert.True(detector.Update(Reading(10.000m), protocolReportsStability: false).IsStable);
    }

    [Fact]
    public void Fallback_rejects_a_slow_drift_even_though_every_step_is_inside_the_tolerance()
    {
        // The trap: 0.01 per frame against a 0.02 tolerance. Comparing each reading to the one before
        // it calls this stable while the load is visibly climbing. Comparing the spread across the
        // whole window does not.
        var detector = new StabilityDetector(window: 5, tolerance: 0.02m);

        decimal[] drift = [10.00m, 10.01m, 10.02m, 10.03m, 10.04m];
        foreach (var value in drift)
            Assert.False(detector.Update(Reading(value), protocolReportsStability: false).IsStable);

        // It settles only once the drift stops.
        for (int i = 0; i < 5; i++)
            detector.Update(Reading(10.04m), protocolReportsStability: false);
        Assert.True(detector.IsStable);
    }

    [Fact]
    public void Fallback_forgets_its_window_on_reset_and_on_a_unit_change()
    {
        var detector = new StabilityDetector(window: 3, tolerance: 0.02m);

        for (int i = 0; i < 3; i++)
            detector.Update(Reading(5.000m), protocolReportsStability: false);
        Assert.True(detector.IsStable);

        // Reconnect: readings from before the drop must not vouch for readings after it.
        detector.Reset();
        Assert.False(detector.IsStable);

        for (int i = 0; i < 3; i++)
            detector.Update(Reading(5.000m), protocolReportsStability: false);
        Assert.True(detector.IsStable);

        // Tolerance is expressed in the reading's unit, so a unit change invalidates the window.
        Assert.False(detector.Update(Reading(5000m, unit: WeightUnit.Gram), protocolReportsStability: false).IsStable);
    }

    [Fact]
    public void Fallback_uses_the_options_window_and_tolerance()
    {
        var detector = new StabilityDetector(Options());

        for (int i = 0; i < 4; i++)
            detector.Update(Reading(2.000m), protocolReportsStability: false);
        Assert.False(detector.IsStable);

        Assert.True(detector.Update(Reading(2.015m), protocolReportsStability: false).IsStable); // spread 0.015 <= 0.02
    }

    [Fact]
    public async Task Settling_stream_then_steady_reaches_stable_end_to_end()
    {
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Settling(12.345m, steps: 5))
            .Emit(FrameBuilder.Repeat(FrameBuilder.Frame(12.345m, stable: true), 3));

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();

        var moving = await probe.WhenWeight(w => !w.IsStable);
        Assert.NotEqual(12.345m, moving.Value); // still on the ramp

        var settled = await probe.WhenWeight(w => w.IsStable);
        Assert.Equal(12.345m, settled.Value);
        Assert.True(scale.IsStable);
    }

    [Fact]
    public async Task Without_a_motion_bit_the_reader_falls_back_to_the_detector()
    {
        // Identical bytes, but the protocol declares it has no motion bit. Five steady frames are
        // what makes this stable, not anything in the frame.
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Repeat(FrameBuilder.Frame(8.200m, stable: true), 5));

        using var scale = new SerialScale(port, new NoStabilityFlagProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();

        var settled = await probe.WhenWeight(w => w.IsStable);
        Assert.Equal(8.200m, settled.Value);
    }

    [Fact]
    public async Task Without_a_motion_bit_a_drifting_stream_never_reports_stable()
    {
        using var port = new FakeSerialPort()
            .Emit(FrameBuilder.Stream(
                FrameBuilder.Frame(10.000m, stable: true),
                FrameBuilder.Frame(10.010m, stable: true),
                FrameBuilder.Frame(10.020m, stable: true),
                FrameBuilder.Frame(10.030m, stable: true),
                FrameBuilder.Frame(10.040m, stable: true)));

        using var scale = new SerialScale(port, new NoStabilityFlagProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();

        // Every frame carries the indicator's stable flag set; the fallback overrides it because the
        // protocol says that flag is not trustworthy here.
        await probe.WhenWeight(w => w.Value == 10.040m);
        Assert.False(scale.IsStable);
        Assert.All(probe.Weights, w => Assert.False(w.IsStable));
    }
}
