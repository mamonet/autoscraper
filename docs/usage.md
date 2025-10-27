<!-- docs/usage.md -->
# Integration guide

## Install

There is no package feed for this; add the project.

```bash
git clone <repo-url>
dotnet add <your-app>.csproj reference src/SerialScaleMonitor/SerialScaleMonitor.csproj
```

Targets .NET 8. The only dependency is `System.IO.Ports`, which is an out-of-band package even on
net8.0. Serial ports mean Windows in practice, but nothing outside `SerialPortWrapper.cs` is
Windows-specific, and the tests run with no port and no hardware.

## Construct

One instance per scale, created once and kept for the lifetime of the application. It is not a
per-operation object.

```csharp
var scale = SerialScale.ForPort(
    new SerialScaleOptions
    {
        PortName = "COM3",
        BaudRate = 9600,
        ReadTimeout = TimeSpan.FromSeconds(1),
    },
    new ContinuousAsciiProtocol(),
    new ConsoleLogSink());

scale.Start();   // returns immediately; the port is opened on the reader thread
```

`Start()` does not block and does not throw if the port is missing. A scale that is switched off at
startup is a reconnect loop that has not succeeded yet, not a startup failure, so it must not stop your
application from loading.

Settings worth checking against the indicator's own setup menu: baud rate, and parity/data bits, since
a fair number of indicators ship as 7E1 rather than 8N1. Everything else has a sensible default.
`Validate()` runs in the constructor and rejects settings that cannot produce a working reader.

For a hardware-free run, pass `MockScale` as the port:

```csharp
var scale = new SerialScale(
    new MockScale(new MockScaleSettings { StableAtStartup = true }),
    new ContinuousAsciiProtocol(),
    new SerialScaleOptions { PortName = "MOCK" });
```

Dispose on shutdown. `Dispose()` stops both threads and releases the COM handle for the next process.

## Read at the moment of use

This is the part that matters.

```csharp
private void OnAddMaterialClicked()
{
    var w = scale.CurrentWeight;      // already there; no I/O, no wait

    if (!w.HasValue)
    {
        ShowMessage($"No reading from the scale yet ({scale.State}).");
        return;
    }

    if (!w.IsStable)
    {
        ShowMessage("The load is still moving.");
        return;
    }

    if (DateTimeOffset.UtcNow - w.Timestamp > TimeSpan.FromSeconds(3))
    {
        ShowMessage($"Last reading is {(DateTimeOffset.UtcNow - w.Timestamp).TotalSeconds:0}s old " +
                    $"({scale.State}).");
        return;
    }

    Record(w.Value, w.Unit);
}
```

Four things to note.

**`HasValue`, not `Value == 0`.** An empty platform genuinely reads 0.000 kg. Testing the value against
zero to mean "nothing yet" is a real bug with a real consequence: recording a zero as if it were a
weight.

**`IsStable` before recording.** A moving load has a number attached to it, and the number is wrong.

**The timestamp is the freshness check.** During a reconnect or a stall, `CurrentWeight` deliberately
keeps returning the last good reading rather than clearing it, because a slightly old weight is often
exactly what you want to display. Whether it is fresh enough to *record* is your policy, and the
timestamp is what lets you write that policy down. Nothing here needs a round trip to the indicator to
find out.

**The unit travels with the value.** Store both, or convert explicitly. Never `decimal` alone.

## Subscribe, when you want to react

```csharp
scale.WeightChanged += (_, w) => BeginInvoke(() => weightLabel.Text = w.ToString());
scale.StateChanged  += (_, e) => BeginInvoke(() => statusLabel.Text = e.Current.ToString());
```

Events arrive on the library's dispatcher thread, so marshal to the UI yourself, and use the
non-blocking form (`BeginInvoke`, not `Invoke`). A slow handler cannot stall the reader; it only causes
intermediate readings to be skipped, counted in `SkippedWeightEvents`. See `docs/threading.md`.

For a live display, a UI timer reading `CurrentWeight` every 200 ms is simpler than events and cannot
fall behind. Events are the better fit for reacting to a change, such as auto-recording once a load
goes stable.

## The anti-pattern this removes

The common broken shape:

```csharp
// Don't. This is the bug, not a simplification of it.
private void OnAddMaterialClicked()
{
    port.Write("W\r\n");                       // ask the scale for a weight
    var line = port.ReadLine();                // block the UI thread until it answers
    Record(decimal.Parse(line));
}
```

Everything wrong with a scale integration is in those three lines.

- **It blocks the UI thread on a serial port.** If the indicator does not answer, the application is
  frozen with no error, and the operator's only recourse is Task Manager.
- **It reads whatever arrives**, stable or not, because a single request/response has no window over
  which to judge stability.
- **The worst part, and the one operators actually complain about:** a load already sitting on the
  platform is ignored. The response comes back as motion, or as the pre-tare value, or with no
  stability information at all, so the operator learns to lift the material and put it back to force a
  "fresh" reading. That is a workaround for a software design, performed by hand, hundreds of times a
  day, on material that may be heavy or awkward.

The fix is not a better timeout or a retry around the request. It is to stop modelling the weight as a
request at all. The indicator is already sending it, several times a second, whether anyone is
listening or not. Read that stream continuously and the button click becomes a property read: instant,
non-blocking, and correct for a load that has been on the platform for ten minutes.

`tests/StartupWeightTests.cs` is that claim written as a test. The scripted port sends exactly one
frame, before anything asks for anything, and the weight is available. If a re-weigh were needed
anywhere in the path, that test could not pass.

## Run the demo

```bash
dotnet run --project demo -- --mock                      # mock scale: settle, go stable, drop, reconnect
dotnet run --project demo -- --mock --already-loaded     # load already on the platform at startup
dotnet run --project demo -- --port COM3 --baud 9600     # real indicator
```

Press `R` to take a reading, `Q` or Ctrl-C to quit.

The shape of the output, so you know what to look for. **This is an illustrative format example, not a
capture: every `<...>` is a placeholder, and no run has been recorded here.**

```
Reading <protocol-name> from <port-name>.
R = read the current weight, Q or Ctrl-C = quit.
[state] Disconnected -> Connecting
[state] Connecting -> Connected
    <weight> <unit>  <stable|motion>
[read ] <weight> <unit> <stable|IN MOTION - do not record>, measured <n> ms ago, state <state>. No command sent to the scale.
[state] Connected -> Connecting  (<cause>; retry #<n> in <n> ms)
```

The line to watch for is the `[read ]` one. With `--already-loaded`, press `R` as soon as the demo
starts: the reading is there, and its age is the milliseconds since the frame arrived, not the time it
took to fetch it.

## Evidence

> To be filled with real captured output from running the demo, and from a real indicator if one is
> available. Paste real output, unedited.
>
> **Nothing in this table is filled in yet.** The `_(fill: ...)_` cells are placeholders, not results.

| Item | Result |
|------|--------|
| Weight already stable at startup, used with no re-weigh | _(fill: demo log, `--mock --already-loaded`, showing the first `[read ]` line)_ |
| Settle then stable detection | _(fill: log showing motion frames then stable)_ |
| Auto-reconnect after a dropped link | _(fill: log: drop, retry with backoff, weight resumes)_ |
| Stalled port timed out and recovered | _(fill: log: Stalled, reconnect, frames resume)_ |
| Garbled frame rejected without disturbing the reading | _(fill: log or test output)_ |
| Test suite result | _(fill: `dotnet test` summary)_ |
| Real scale (optional) | _(fill: brand, model, port settings, and a short capture)_ |

## Troubleshooting

| Symptom | Likely cause |
|---------|--------------|
| Stays `Connecting`, never connects | Wrong port name, or another process holds the port. Check Device Manager. |
| Connects, then `Stalled` repeatedly | Indicator not in continuous output mode, or its transmit line is not wired. |
| Connects but no readings | Frames arriving but not parsing: wrong protocol, or wrong baud/parity. Log at `Debug`. |
| Weight is off by a factor of 10 or 1000 | Decimal-places field misread, so the protocol does not match this indicator. |
| Weight never goes stable | Protocol reports no motion bit and the fallback tolerance is tighter than the indicator's own display increment. Raise `StabilityTolerance`. |
| `SkippedWeightEvents` climbing | A `WeightChanged` handler is slower than the frame rate. Harmless for `CurrentWeight`; use `BeginInvoke`. |
