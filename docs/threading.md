<!-- docs/threading.md -->
# Threading model

The whole design exists to make one operation cheap and safe: reading the current weight from whatever
thread the UI happens to be on. Everything below serves that.

## Who owns what

Three participants, with no overlap in what they touch.

**The reader thread** owns the port, the rolling byte buffer, the protocol instance, the stability
detector and the reconnect policy. Nothing else in the process touches any of them, so none of them
need a lock and none of them are written to be thread-safe. It is a background thread, so it never
keeps the process alive on its own.

**Published state** is `CurrentWeight` and `State`. The reader writes them, any thread reads them, and
a small lock guards the handoff.

**The dispatcher thread** raises `WeightChanged` and `StateChanged`. It exists so that foreign code
never runs on the reader thread.

```
        ┌────────────────┐  bytes   ┌─────────────────┐
  port ─┤ reader thread  ├─────────►│ protocol parser │
        └───────┬────────┘          └─────────────────┘
                │ publish (lock, microseconds)
                ▼
        ┌────────────────┐   read (lock)    ┌──────────────┐
        │ current weight ├─────────────────►│ any thread   │
        │ current state  │                  │ incl. the UI │
        └───────┬────────┘                  └──────────────┘
                │ handoff
                ▼
        ┌──────────────────┐  invoke   ┌──────────────────┐
        │ dispatcher thread├──────────►│ your handlers    │
        └──────────────────┘           └──────────────────┘
```

## Why a lock and not `volatile`

`Weight` is a readonly record struct holding a 128-bit `decimal`, a `WeightUnit`, a `bool` and a
`DateTimeOffset`. That is several machine words. There is no atomic load or store for a struct that
size and no `Volatile` or `Interlocked` overload that covers it, so a plain field can be read
half-updated: a new `Value` against an old `Unit`, or a value with the timestamp of the previous
reading. A weight that is wrong in that specific way is worse than no weight, because nothing about it
looks wrong.

So the publish is:

```csharp
lock (_stateGate) { _current = reading; }        // reader thread, once per frame
...
public Weight CurrentWeight
{
    get { lock (_stateGate) { return _current; } }   // any thread, copies out and returns
}
```

The lock is held for a struct copy and nothing else. It is uncontended in practice: one short write per
frame against short reads from the UI, at a handful of frames a second. `TimeoutTests` runs 50,000
`CurrentWeight` reads while the reader thread is deliberately stuck inside a read, which is the case
that would deadlock if the reader ever held this lock across I/O. It does not, and by construction
cannot: nothing between `lock` and the closing brace can block.

`_running` is a separate `volatile bool` because it genuinely is a single word and is only ever read as
a "should I still be going" flag.

## Why the consumer never blocks

Reading the weight touches no I/O. The value is already in memory because the reader put it there when
the frame arrived. There is nothing to wait for, no request to send, no response to time out, and no
lock that is ever held across an operation that could block. Reading is a struct copy under an
uncontended lock.

This is the whole argument for the design. In a request/response integration, "read the weight" is a
round trip: send a command, wait for an answer, decide what to do if it never comes, and decide what to
show while waiting. Here that entire class of problem does not exist, because by the time anyone asks,
the answer is already there.

The corollary: **`CurrentWeight` can be stale, and it tells you so.** During a reconnect or a stall the
reader keeps the last good reading rather than clearing it, and `Weight.Timestamp` says when it was
measured. A caller that cares about freshness compares the timestamp to now and decides for itself; it
never has to provoke a new reading to find out.

## Events and slow handlers

Handlers are foreign code. A `WeightChanged` handler that marshals to the UI thread with `Invoke`, or
writes a row to a database, can take longer than the frame interval. Raising events inline from the
parse loop would mean that handler stops the port being drained, the OS buffer backs up, and frames are
lost. So the reader hands off and goes straight back to reading.

The handoff is deliberately asymmetric:

**Weights are a single slot, latest wins.** If a handler is still running when the next reading is
parsed, the pending one is overwritten and counted in `SkippedWeightEvents`. For a live weight display
this is correct: an intermediate reading that is already superseded has no value, and a queue of them
would only grow. A non-zero `SkippedWeightEvents` means your handler is slower than the frame rate; it
does not mean anything was lost from `CurrentWeight`, which was updated for every frame regardless.

**State transitions are queued, not collapsed,** because each one is information. Connected → Stalled →
Connecting → Connected is a story; collapsing it to the last entry loses the fault. The queue is capped
so that a handler which never returns cannot grow it without bound.

### What a slow handler does and does not stall

| Slow `WeightChanged` handler | Effect |
|---|---|
| The reader thread | Not affected. It never waits on the dispatcher. |
| Draining the port | Not affected. Bytes keep being read and parsed. |
| `CurrentWeight` / `IsStable` / `State` | Not affected. Still current, still non-blocking. |
| Reconnect and stall detection | Not affected. They run on the reader thread. |
| Other `WeightChanged` deliveries | Delayed, and intermediate readings are skipped. |
| `StateChanged` deliveries | Delayed. One dispatcher thread serves both events. |

A handler that throws is caught and logged. It does not kill the dispatcher thread and it does not
affect the reader.

No lock is held while any handler runs. Events are raised outside every critical section, which is why
a handler can call back into `CurrentWeight` without deadlocking.

## Marshalling to the UI

Events arrive on the dispatcher thread, which is neither the reader thread nor your UI thread. Touching
a control from it throws. Marshal explicitly:

```csharp
scale.WeightChanged += (_, w) => BeginInvoke(() => label.Text = w.ToString());   // WinForms
scale.WeightChanged += (_, w) => Dispatcher.BeginInvoke(() => Label.Text = w.ToString());   // WPF
```

Use the non-blocking form. `Invoke` blocks the dispatcher thread until the UI thread is free, which is
exactly the slow handler described above; `BeginInvoke` does not.

Or skip events entirely on the display path: a 200 ms UI timer reading `CurrentWeight` is simpler, runs
on the UI thread already, and cannot fall behind. Events are the better fit for reacting to a change,
such as recording a weight once it goes stable.

## Start and stop

`Start()` returns immediately. The port is opened on the reader thread, so a missing or busy COM port
cannot block the caller, and a scale that is switched off at startup is just a reconnect loop that has
not succeeded yet.

`Stop()` is bounded. It clears the running flag, signals the event that a backoff wait is parked on so
shutdown does not wait out a retry delay, and closes the port, which unblocks a read parked in the
driver. Both threads are joined with a timeout rather than waited on forever. `Dispose()` calls `Stop()`
and then disposes the port.

## Testing this without hardware or sleeps

`tests/FakeSerialPort.cs` replays a scripted byte stream and can drop the link, stall, or hold the
stream at a gate the test opens. It creates no threads of its own and never sleeps: the reader thread
drives it, and the test decides when the stream advances.

Tests synchronise on events rather than on elapsed time. `ScaleProbe` turns `WeightChanged` and
`StateChanged` into awaitable conditions, so a test waits for the thing it is asserting about and the
timeout is only a failsafe against a genuine hang. `FakeTimeProvider` supplies frame timestamps, so
staleness is asserted exactly rather than approximately.
