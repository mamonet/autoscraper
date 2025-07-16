// demo/Program.cs
using SerialScaleMonitor;

namespace SerialScaleMonitor.Demo;

/// <summary>
/// Prints the live weight from a scale, real or mock.
///
/// The point of the demo is what it does not do: it never sends anything to the indicator and never
/// asks for a reading. It subscribes once, and every line below comes from a value the reader already
/// had.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            Usage();
            return 0;
        }

        bool mock = false;
        string? portName = null;
        int baud = 9600;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--mock":
                    mock = true;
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

        var options = new SerialScaleOptions
        {
            PortName = portName ?? "MOCK",
            BaudRate = baud,
            ReadTimeout = TimeSpan.FromMilliseconds(1000),
        };

        var log = new ConsoleLogSink(LogLevel.Info);
        var protocol = new ContinuousAsciiProtocol();

        // Same SerialScale either way; only the port seam differs.
        using var scale = mock
            ? new SerialScale(new MockScale(new MockScaleSettings { ReadTimeout = options.ReadTimeout }), protocol, options, log)
            : SerialScale.ForPort(options, protocol, log);

        // Throttled to changes: a continuous indicator sends several frames a second and most of them
        // repeat the same display value.
        string last = string.Empty;
        scale.WeightChanged += (_, w) =>
        {
            string line = $"{w.Value,10:0.000} {w.Unit.ToSymbol(),-2}  {(w.IsStable ? "stable" : "motion")}";
            if (line == last)
                return;
            last = line;
            Console.WriteLine(line);
        };

        Console.WriteLine($"Reading {protocol.Name} from {options.PortName}. Enter to quit.");
        scale.Start();
        Console.ReadLine();
        scale.Stop();
        return 0;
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
            usage: demo [--mock | --port COM3] [--baud 9600]

              --mock          run against the built-in mock scale, no hardware needed
              --port NAME     serial port of a real indicator, e.g. COM3
              --baud N        baud rate (default 9600)
            """);
    }
}
