# serial-scale-monitor

A C# and .NET library, with a small demo app, that keeps a Windows application continuously connected
to an industrial scale over a serial port and always holds the current stable weight. Clicking "read
the weight" becomes reading a value that is already there, not triggering a fresh weigh.

It is written to be the reliable version of a scale integration: a background reader that stays up all
day, reconnects on its own when the link drops, and never forces an operator to lift and replace the
material just to get a reading. It ships with a built in mock scale, so it runs and demonstrates the
whole behaviour with no hardware attached.

## The problem it solves

A common broken workflow is that the software asks the scale for a weight only at the moment the
operator clicks a button, so an item already sitting on the scale is ignored until it is removed and
put back. The fix is to stop treating the weight as a request/response event and start treating it as
a value the application always knows. This library does that: it reads the scale stream continuously
on a background thread and exposes the latest stable weight at any instant.

## What it does

- **Continuous background reading.** A dedicated reader thread parses the scale's serial stream all the
  time, not on demand. The latest weight and its status are always current.
- **Stable weight detection.** Uses the scale's own stable/motion status flag when the protocol sends
  one, and otherwise treats a weight as stable after N consecutive readings within a small tolerance.
- **Always available current weight.** `CurrentWeight` and `IsStable` are properties you can read at
  any moment, plus a `WeightChanged` event. The consuming app never has to force a re-read.
- **Automatic reconnection.** On a dropped link, timeout, or a USB COM port that disappears and
  reappears on replug, it reconnects with backoff and no unnecessary reconnect churn.
- **Sensible timeouts.** A stalled read does not hang the app; it is detected, logged, and recovered.
- **Pluggable protocols.** A `IScaleProtocol` interface parses the byte stream into weight and status.
  A continuous-ASCII parser (Toledo-style strings with stable/motion flags) ships as the default;
  other formats are a new parser, not a rewrite.
- **Mock scale.** A `MockScale` emits realistic weight frames (settling, then stable, with occasional
  dropouts) so the library, the reconnect logic, and the demo all run with no device.

## Not in scope

Any specific product's codebase, and vendor-locked drivers. This is a generic, reusable serial-scale
reader with synthetic data and a mock device. Real brand-specific quirks are handled by writing the
matching `IScaleProtocol`, which is exactly how a real integration is kept clean.

## Use

```csharp
var scale = new SerialScale(
    new SerialScaleOptions { PortName = "COM3", BaudRate = 9600 },
    new ContinuousAsciiProtocol());

scale.WeightChanged += (_, w) => Console.WriteLine($"{w.Value} {w.Unit} stable={w.IsStable}");
scale.Start();                 // background reader + auto-reconnect run from here

// later, when the cashier picks a material:
if (scale.IsStable) Add(scale.CurrentWeight);   // uses the weight already on the scale
```

Run the demo with no hardware:

```bash
dotnet run --project demo -- --mock          # mock scale: watch weight settle, go stable, drop, reconnect
dotnet run --project demo -- --port COM3      # real scale on a COM port
```

## How the reading loop works

The reader owns the port. It reads whatever bytes are available into a rolling buffer and hands the
buffer to the protocol, which either consumes a complete frame or reports that it needs more bytes. A
partial frame is kept for the next pass; a garbled one is skipped without disturbing the last good
weight. That is what makes a corrupt frame harmless rather than a visible glitch on screen.

Stability comes from the scale's own status bits when the protocol provides them, because the scale
knows better than a heuristic does. When it does not, the detector falls back to N consecutive
readings inside a tolerance band.

Everything the consumer touches (`CurrentWeight`, `IsStable`) is a plain property read of state the
reader thread has already published, so the UI thread never waits on the port.

## Tests

Stable detection on a settling then steady stream; a value already stable at startup is available
immediately (the core scenario); reconnect after a simulated drop with no lost final weight; a stalled
port is timed out and recovered, not hung; a garbled frame is rejected without corrupting the current
value.

## Evidence (to be filled with real captured output)

> Produced by running the demo (mock is fine) and, if available, a real scale. Real output, not edited.
> Nothing in this table is filled in yet.

| Item | Result |
|------|--------|
| Weight already stable at startup, used with no re-weigh | _(fill: demo log)_ |
| Settle then stable detection | _(fill: log showing motion then stable)_ |
| Auto-reconnect after a dropped link | _(fill: log: drop, reconnect, weight resumes)_ |
| Stalled port timed out and recovered | _(fill: log)_ |
| Real scale (optional) | _(fill: brand + a short capture)_ |

## Repository layout

```
serial-scale-monitor/
  src/SerialScaleMonitor/
    SerialScale.cs         background reader, current weight/state, reconnect
    IScaleProtocol.cs      protocol interface
    ContinuousAsciiProtocol.cs
    MockScale.cs           hardware-free scale emitter
    Weight.cs              value + unit + stable/motion status
  demo/                    console (or WinForms) app: live weight, reconnect
  tests/
  SerialScaleMonitor.sln
```

## Notes

- The design point is that the weight is always known, so the UI action is a read, not a trigger.
- Reconnection and stability are the parts worth reading; the serial plumbing around them is small.
- Synthetic and mock only; no product code, no vendor drivers.

MIT licensed.
