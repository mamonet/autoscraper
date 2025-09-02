// tests/StartupWeightTests.cs
using System.Reflection;

namespace SerialScaleMonitor.Tests;

/// <summary>
/// The scenario the library exists for: a load is already sitting on the platform when the software
/// starts. The indicator has been sending its weight all along, so the correct behaviour is to pick up
/// the stream and have the answer at once. The broken behaviour this replaces is asking the scale for
/// a weight on button click, which forces the operator to lift the load and put it back.
/// </summary>
public class StartupWeightTests
{
    private static SerialScaleOptions Options() => new()
    {
        PortName = "FAKE",
        ReadTimeout = TimeSpan.FromMilliseconds(200),
        ReconnectMinBackoff = TimeSpan.FromMilliseconds(1),
        ReconnectMaxBackoff = TimeSpan.FromMilliseconds(5),
    };

    [Fact]
    public async Task Weight_already_on_the_platform_is_available_from_the_first_frame()
    {
        // One frame is all the indicator ever sends here. If the reading needed a re-weigh, or a
        // settling run, or a command, this test could not pass.
        using var port = new FakeSerialPort().Emit(FrameBuilder.Frame(12.345m, stable: true));
        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var reading = await probe.WhenWeight(w => w.HasValue);

        Assert.Equal(12.345m, reading.Value);
        Assert.Equal(WeightUnit.Kilogram, reading.Unit);
        Assert.True(reading.IsStable);

        Assert.Equal(reading, scale.CurrentWeight);
        Assert.True(scale.IsStable);

        Assert.Equal(1, port.ChunksDelivered); // no second frame was needed
        Assert.Equal(1, port.OpenCount);       // and the link was never rebuilt to get it
    }

    [Fact]
    public async Task Reading_the_current_weight_does_not_consume_it_or_pull_on_the_port()
    {
        using var port = new FakeSerialPort().Emit(FrameBuilder.Frame(7.500m, stable: true));
        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var first = await probe.WhenWeight(w => w.HasValue);

        // The stream is parked at the end of the script, so nothing can arrive during this loop.
        // Every read is the same value, and none of them touches the port.
        int chunksBefore = port.ChunksDelivered;
        for (int i = 0; i < 10_000; i++)
            Assert.Equal(first, scale.CurrentWeight);

        Assert.Equal(chunksBefore, port.ChunksDelivered);
    }

    [Fact]
    public async Task Current_weight_is_readable_before_any_frame_has_arrived()
    {
        // The read path must be answerable even when the answer is "nothing yet". A design that
        // waited for a reading here is the design that hangs the UI thread.
        using var gate = new ManualResetEventSlim(false);
        using var port = new FakeSerialPort()
            .Gate(gate)
            .Emit(FrameBuilder.Frame(3.210m, stable: true));

        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();

        var empty = scale.CurrentWeight;
        Assert.False(empty.HasValue);
        Assert.False(scale.IsStable);
        Assert.Equal("(no reading)", empty.ToString());

        gate.Set();
        var reading = await probe.WhenWeight(w => w.HasValue);
        Assert.Equal(3.210m, reading.Value);
    }

    [Fact]
    public void The_port_seam_has_no_way_to_ask_the_scale_for_anything()
    {
        // Structural, not behavioural: there is no write path, so "trigger a weighing" is not an
        // operation the library could perform even by mistake.
        string[] members = typeof(ISerialPort)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => m.Name)
            .ToArray();

        Assert.DoesNotContain(members, n => n.Contains("Write", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(members, n => n.Contains("Send", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(members, n => n.Contains("Request", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Read", members);
    }

    [Fact]
    public async Task Timestamp_shows_how_old_the_startup_reading_is_without_re_reading_it()
    {
        // Freshness is auditable: the caller compares the timestamp to now and decides. It never has
        // to provoke a new reading to find out whether the old one is current.
        var clock = new FakeTimeProvider();
        using var port = new FakeSerialPort().Emit(FrameBuilder.Frame(12.345m, stable: true));
        using var scale = new SerialScale(port, new ContinuousAsciiProtocol(clock), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var reading = await probe.WhenWeight(w => w.HasValue);

        Assert.Equal(clock.GetUtcNow(), reading.Timestamp);

        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), clock.GetUtcNow() - scale.CurrentWeight.Timestamp);
        Assert.Equal(reading, scale.CurrentWeight); // still the same reading, unaged and unrefetched
    }

    [Fact]
    public async Task The_shipped_mock_reproduces_the_scenario_end_to_end()
    {
        // Same claim, against MockScale rather than a scripted stream, so the demo's --already-loaded
        // mode is covered by a test rather than by assertion.
        var settings = new MockScaleSettings
        {
            StableAtStartup = true,
            TargetWeight = 12.345m,
            StableJitterChance = 0,
            DropoutEnabled = false,
            FrameInterval = TimeSpan.FromMilliseconds(5),
            ReadTimeout = TimeSpan.FromMilliseconds(200),
        };

        using var scale = new SerialScale(new MockScale(settings), new ContinuousAsciiProtocol(), Options());
        using var probe = new ScaleProbe(scale);

        scale.Start();
        var reading = await probe.WhenWeight(w => w.HasValue);

        Assert.True(reading.IsStable); // no settling ramp: the load was there before we attached
        Assert.Equal(12.345m, reading.Value);
        Assert.True(probe.Weights[0].IsStable);
    }
}
