<!-- docs/reconnect.md -->
# Reconnection and failure modes

A scale integration that runs all day on a shop floor will lose its link. The cable gets caught, the
adapter gets replugged into a different USB socket, the indicator is switched off at the end of a
shift. None of that is exceptional and none of it should reach the application.

The rule the reader follows: **any failure closes the port, waits out a backoff, and opens it again.**
There is one recovery path, not one per failure mode, because the alternative is a set of special cases
that are each individually untested.

## The failure modes

### Cable pulled, or the adapter yanked

The read throws `IOException` (or `InvalidOperationException`, depending on the .NET version and where
in the driver stack the loss is noticed). The port is dead and the handle is worthless.

The reader closes the port, moves to `Connecting`, and retries. The last good weight stays readable
throughout, timestamped, so a caller that cares can see it is no longer fresh. When the cable goes back
in, the next open succeeds and readings resume.

### USB replug changing the COM port

This is the annoying one. A USB-serial adapter unplugged and put back into a different socket can come
back as a different `COMn`. Windows also takes a second or two to re-enumerate it, during which opening
the old name fails with "the port does not exist" even when the number has not changed.

The retry loop covers the re-enumeration window on its own: the early retries are fast, so a quick
replug reconnects almost immediately. `ReconnectTests` covers this with a port that refuses the first
two opens and then appears, and asserts that the reader does not churn its state while it waits.

If the number itself changes, no amount of retrying on the old name will help. That is a configuration
question, not a transport one, and the library deliberately does not guess: it keeps retrying the port
it was told to use and keeps saying so through `StateChanged`. Options, in order of preference:

- Pin the port number in Windows Device Manager (Port Settings → Advanced → COM Port Number) so the
  adapter always comes back as the same name. Best fix, five minutes, no code.
- Resolve the port name at startup from the adapter's VID/PID or serial number via WMI, and pass the
  result in `SerialScaleOptions.PortName`.
- Let the operator pick the port in your settings UI, and construct a new `SerialScale` when they do.

### Device powered off

Every open fails, indefinitely. Handled by the backoff cap: attempts settle to one every few seconds
and stay there until the indicator comes back. That costs nothing, needs no supervision, and recovers
on its own the next morning without a restart.

### Stalled read with the port still open

The failure that looks like nothing. The cable is in, the port is open, the driver is happy, and no
byte ever arrives: the indicator has been switched out of continuous mode, its transmit line has
broken, or its firmware has locked up. Without a read timeout the reader parks forever and the weight
silently freezes at whatever it last was, with no error anywhere.

`SerialScaleOptions.ReadTimeout` is what makes this visible. A read that produces nothing within the
timeout raises `ScaleStallException`, a distinct type so the reader can tell "quiet port" from
"vanished device", and the reader moves to `ScaleState.Stalled`, closes the port and rebuilds it. Often
that is enough to wake the link. If it is not, it cycles quietly and recovers whenever the indicator
starts talking again.

Set the timeout comfortably longer than the frame interval. A continuous indicator sends several frames
a second, so the 1 second default is already generous; too tight a timeout turns a slow indicator into
a permanent reconnect loop.

`ReadTimeout` of zero is rejected by `SerialScaleOptions.Validate()`. An infinite read is the one
setting that would reintroduce an unbounded wait on the reader thread.

### Garbled frames

Not a connection failure, and deliberately not treated as one. Line noise corrupts a frame, the
protocol rejects it, the reader skips it and the current reading is untouched. At several frames a
second, losing one is invisible. Reconnecting because of it would turn a harmless glitch into a visible
outage. See `docs/protocols.md`.

## The backoff

Exponential with a cap and full jitter, reset on a good frame:

```
delay = uniform_random(min, min(min * 2^attempt, max))
```

Defaults are 250 ms minimum and 10 seconds maximum.

**Why exponential.** A port that is gone for good would otherwise be retried thousands of times a
minute, each attempt a failed `CreateFile` against the driver stack. Doubling turns that into a
non-event within a few seconds.

**Why a cap.** Unbounded doubling means that a device offline overnight is being retried once every
several hours by morning, so the first person in waits for a reconnection that should have been
instant. The cap keeps the worst case at one attempt every few seconds, forever, which is cheap enough
to run all night and quick enough to recover unattended.

**Why jitter.** Without it, every instance retries on the same tick. Several apps against several scales
on one machine, or one app in a restart loop, then hammer the driver in lockstep, and a driver that is
marginal under load is at its worst exactly when everything retries together. Full jitter picks
uniformly in `[min, ceiling]` and spreads them out.

**Why the reset is on a good frame and not on a successful open.** A port that opens and then produces
nothing is not a working link. Resetting on open would let a flapping port cycle open/fail/open at the
minimum delay forever. `ReconnectPolicy.Reset()` is called when a frame actually parses, which is the
only real proof the link works. This also stops slow creep: a scale that drops briefly every few minutes
must not walk up to the maximum delay over the course of a day, and `ReconnectTests` asserts exactly
that by checking the second drop retries at attempt #1 again.

## What the caller sees

Nothing, unless it subscribes. `CurrentWeight` keeps returning the last good reading with its original
timestamp, `IsStable` keeps returning that reading's stability, and neither ever blocks or throws.

For a status indicator in the UI, subscribe to `StateChanged`:

| State | Meaning |
|-------|---------|
| `Disconnected` | Not started, stopped, or the port is closed after a failure. |
| `Connecting` | Opening the port, or waiting out a backoff. |
| `Connected` | Port open and frames arriving. |
| `Stalled` | Port open, nothing arriving. Being recycled. |

`ScaleStateChangedEventArgs.Reason` carries the cause and, on a retry, the attempt number and the delay
before the next one. That string is what makes a support call answerable.

A weight that is old but readable is often still the right thing to show, greyed out with its age, and
the timestamp makes that possible. What is never right is showing a stale weight as if it were current;
`State` and `Weight.Timestamp` between them make sure you never have to.
