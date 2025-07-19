// demo/Program.cs
using System.Globalization;
using SerialScaleMonitor;

namespace SerialScaleMonitor.Demo;

/// <summary>
/// Prints the live weight and connection state from a scale, real or mock, and lets you press R to
/// take a reading.
///
/// R is the whole argument of the project in one keystroke. It sends nothing to the indicator and
/// waits for nothing: it prints the value the reader already holds, plus how old that value is. In an
/// app that asks the scale for a weight on button click, the same keystroke would start a round trip,
/// and a load already sitting on the platform would have to be lifted and put back before the
/// indicator produced a fresh stable reading.
/// </summary>
internal static class Program
{
    // v1 printed weights and nothing else, so a dropped cable looked like the scale had simply gone
    // quiet. Connection state is now on screen, including the reconnect attempt and its backoff, so
    // "no new weights" is always distinguishable from "the weight stopped changing".
    private static int Main(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            Usage();
            return 0;
        }

        bool mock = false;
        bool alreadyLoaded = false;
        string? portName = null;
        int baud = 9600;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--mock":
                    mock = true;
                    break;

                case "--already-loaded":
                    alreadyLoaded = true;
                    break;

                case "--port":
                    if (++i >= args.Length)
                        return Fail("--port needs a port name, e.g. --port COM3");
                    portName = args[i];
                    break;

                case "--baud":
                    if (++i >= args.Length || !int.TryParse(args[i], out baud))
                        return Fail("--baud needs a number, e.g. --baud 19200");
                    break;

                default:
                    return Fail($"unknown argument '{args[i]}'");
            }
        }

        if (mock == (portName is not null))
            return Fail("choose exactly one of --mock or --port COM3");
        if (alreadyLoaded && !mock)
            return Fail("--already-loaded only applies to --mock; a real scale is loaded by putting something on it");

        var options = new SerialScaleOptions
        {
            PortName = portName ?? "MOCK",
            BaudRate = baud,
            ReadTimeout = TimeSpan.FromMilliseconds(1000),
        };

        var log = new ConsoleLogSink(LogLevel.Warn); // state lines below carry the routine narrative
        var protocol = new ContinuousAsciiProtocol();

        using var scale = mock
            ? new SerialScale(
                new MockScale(new MockScaleSettings
                {
                    ReadTimeout = options.ReadTimeout,
                    StableAtStartup = alreadyLoaded, // load already on the platform when we attach
                }),
                protocol, options, log)
            : SerialScale.ForPort(options, protocol, log);

        string lastWeightLine = string.Empty;
        scale.WeightChanged += (_, w) =>
        {
            string line = $"{w.Value,10:0.000} {w.Unit.ToSymbol(),-2}  {(w.IsStable ? "stable" : "motion")}";
            if (line == lastWeightLine)
                return; // several frames a second, most repeating the same display value
            lastWeightLine = line;
            Console.WriteLine(line);
        };

        scale.StateChanged += (_, e) =>
        {
            string detail = e.Reason is null ? string.Empty : $"  ({e.Reason})";
            Console.WriteLine($"[state] {e.Previous} -> {e.Current}{detail}");
        };

        using var exit = new ManualResetEventSlim(false);

        // Ctrl-C: cancel the default kill, let the loop fall through to an orderly Stop().
        // The reader thread is a background thread, so the process would exit either way; doing it
        // properly is what closes the port and releases the COM handle for the next process.
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine();
            Console.WriteLine("shutting down.");
            exit.Set();
        };

        Console.WriteLine($"Reading {protocol.Name} from {options.PortName}.");
        Console.WriteLine("R = read the current weight, Q or Ctrl-C = quit.");
        scale.Start();

        bool interactive = !Console.IsInputRedirected;

        // Wait() doubles as the shutdown wait and the key-poll tick; no spinning.
        while (!exit.Wait(TimeSpan.FromMilliseconds(100)))
        {
            if (!interactive || !Console.KeyAvailable)
                continue;

            var key = Console.ReadKey(intercept: true).Key;
            if (key is ConsoleKey.Q or ConsoleKey.Escape)
                break;
            if (key == ConsoleKey.R)
                ReadNow(scale);
        }

        scale.Stop();

        long skipped = scale.SkippedWeightEvents;
        if (skipped > 0)
            Console.WriteLine($"note: {skipped} intermediate readings were superseded before the print handler saw them.");

        return 0;
    }

    /// <summary>
    /// The read. Two property reads and no I/O, which is the point: by the time the operator presses
    /// the button the answer already exists, so this cannot block, cannot time out, and cannot need a
    /// re-weigh. The age line makes the freshness auditable instead of assumed.
    /// </summary>
    private static void ReadNow(SerialScale scale)
    {
        var w = scale.CurrentWeight;
        var state = scale.State;

        if (!w.HasValue)
        {
            Console.WriteLine($"[read ] no reading yet (state {state}); nothing has arrived from the indicator since start.");
            return;
        }

        var age = DateTimeOffset.UtcNow - w.Timestamp;
        string status = w.IsStable ? "stable" : "IN MOTION - do not record";
        string line = string.Create(CultureInfo.InvariantCulture,
            $"[read ] {w.Value:0.000} {w.Unit.ToSymbol()} {status}, measured {age.TotalMilliseconds:0} ms ago, state {state}. No command sent to the scale.");
        Console.WriteLine(line);
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"demo: {message}");
        Usage();
        return 2;
    }

    private static void Usage()
    {
        Console.WriteLine("""
            usage: demo [--mock [--already-loaded] | --port COM3] [--baud 9600]

              --mock             run against the built-in mock scale, no hardware needed
              --already-loaded   mock only: a load is on the platform before the app attaches,
                                 so the first frame is already stable
              --port NAME        serial port of a real indicator, e.g. COM3
              --baud N           baud rate (default 9600)

            keys: R read the current weight, Q or Ctrl-C quit
            """);
    }
}
