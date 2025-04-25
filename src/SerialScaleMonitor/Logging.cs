// src/SerialScaleMonitor/Logging.cs
using System.Globalization;

namespace SerialScaleMonitor;

/// <summary>Severity of a log record.</summary>
public enum LogLevel
{
    /// <summary>Frame-level detail; noisy.</summary>
    Debug = 0,

    /// <summary>Connection lifecycle.</summary>
    Info = 1,

    /// <summary>Recoverable trouble: stall, drop, garbled frame burst.</summary>
    Warn = 2,

    /// <summary>The reader could not continue.</summary>
    Error = 3,
}

/// <summary>
/// Minimal log seam. Deliberately not tied to Microsoft.Extensions.Logging: this library is meant to
/// drop into WinForms/WPF apps that have their own logging, or none. Adapting is one small class.
/// Implementations must be thread-safe and must not block; the reader thread calls this.
/// </summary>
public interface ILogSink
{
    /// <summary>Writes one record.</summary>
    /// <param name="level">Severity.</param>
    /// <param name="message">Message text.</param>
    /// <param name="exception">Associated exception, if any.</param>
    void Log(LogLevel level, string message, Exception? exception = null);
}

/// <summary>Discards everything. Default so callers never have to pass a sink.</summary>
public sealed class NullLogSink : ILogSink
{
    /// <summary>Shared instance.</summary>
    public static readonly NullLogSink Instance = new();

    private NullLogSink() { }

    /// <inheritdoc/>
    public void Log(LogLevel level, string message, Exception? exception = null) { }
}

/// <summary>Writes to the console, one line per record, filtered by minimum level.</summary>
public sealed class ConsoleLogSink : ILogSink
{
    private readonly LogLevel _minimum;
    private readonly object _gate = new();

    /// <summary>Creates a console sink.</summary>
    /// <param name="minimum">Records below this level are dropped.</param>
    public ConsoleLogSink(LogLevel minimum = LogLevel.Info) => _minimum = minimum;

    /// <inheritdoc/>
    public void Log(LogLevel level, string message, Exception? exception = null)
    {
        if (level < _minimum)
            return;

        string line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.Now:HH:mm:ss.fff} [{level,-5}] {message}");

        // Console.Out is thread-safe but two writes would interleave; keep a record on one line.
        lock (_gate)
        {
            var writer = level >= LogLevel.Warn ? Console.Error : Console.Out;
            writer.WriteLine(line);
            if (exception is not null)
                writer.WriteLine("        " + exception);
        }
    }
}

/// <summary>Level shorthands for <see cref="ILogSink"/>.</summary>
public static class LogSinkExtensions
{
    /// <summary>Logs at <see cref="LogLevel.Debug"/>.</summary>
    /// <param name="sink">Target sink.</param>
    /// <param name="message">Message text.</param>
    public static void Debug(this ILogSink sink, string message) => sink.Log(LogLevel.Debug, message);

    /// <summary>Logs at <see cref="LogLevel.Info"/>.</summary>
    /// <param name="sink">Target sink.</param>
    /// <param name="message">Message text.</param>
    public static void Info(this ILogSink sink, string message) => sink.Log(LogLevel.Info, message);

    /// <summary>Logs at <see cref="LogLevel.Warn"/>.</summary>
    /// <param name="sink">Target sink.</param>
    /// <param name="message">Message text.</param>
    /// <param name="exception">Associated exception, if any.</param>
    public static void Warn(this ILogSink sink, string message, Exception? exception = null) =>
        sink.Log(LogLevel.Warn, message, exception);

    /// <summary>Logs at <see cref="LogLevel.Error"/>.</summary>
    /// <param name="sink">Target sink.</param>
    /// <param name="message">Message text.</param>
    /// <param name="exception">Associated exception, if any.</param>
    public static void Error(this ILogSink sink, string message, Exception? exception = null) =>
        sink.Log(LogLevel.Error, message, exception);
}
