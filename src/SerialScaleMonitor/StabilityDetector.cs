// src/SerialScaleMonitor/StabilityDetector.cs
namespace SerialScaleMonitor;

/// <summary>
/// Decides whether a reading is settled.
///
/// Two paths, and the first one wins whenever it exists:
/// 1. The indicator's own motion bit. It comes from the firmware watching its load cell counts and is
///    strictly better than anything inferable from the serial stream.
/// 2. Fallback for protocols with no motion bit: N consecutive readings that agree within a tolerance.
///
/// Not thread-safe. Owned by the reader thread.
/// </summary>
public sealed class StabilityDetector
{
    private readonly int _window;
    private readonly decimal _tolerance;

    private decimal _previous;
    private WeightUnit _unit;
    private int _agreeing;
    private bool _hasPrevious;

    /// <summary>Creates a detector.</summary>
    /// <param name="window">Consecutive agreeing readings required by the fallback path.</param>
    /// <param name="tolerance">Maximum difference still counted as agreement, in the reading's unit.</param>
    public StabilityDetector(int window, decimal tolerance)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(window, 2);
        ArgumentOutOfRangeException.ThrowIfNegative(tolerance);
        _window = window;
        _tolerance = tolerance;
    }

    /// <summary>Creates a detector from options.</summary>
    /// <param name="options">Source of window and tolerance.</param>
    public StabilityDetector(SerialScaleOptions options)
        : this(options?.StabilityWindow ?? 0, options?.StabilityTolerance ?? 0m) { }

    /// <summary>True when the last reading passed to <see cref="Update"/> was stable.</summary>
    public bool IsStable { get; private set; }

    /// <summary>Forgets history. Called on reconnect so a pre-drop reading cannot vouch for a post-drop one.</summary>
    public void Reset()
    {
        _hasPrevious = false;
        _agreeing = 0;
        _previous = 0m;
        IsStable = false;
    }

    /// <summary>
    /// Feeds a freshly parsed reading and returns it with the resolved stability flag.
    /// </summary>
    /// <param name="reading">Reading as decoded by the protocol.</param>
    /// <param name="protocolReportsStability">
    /// True when the protocol carries a real motion bit, in which case <paramref name="reading"/>'s own
    /// flag is authoritative and the fallback is not used.
    /// </param>
    /// <returns>The reading with <see cref="Weight.IsStable"/> resolved.</returns>
    public Weight Update(Weight reading, bool protocolReportsStability)
    {
        if (protocolReportsStability)
        {
            IsStable = reading.IsStable;
            _previous = reading.Value;
            _unit = reading.Unit;
            _hasPrevious = true;
            return reading;
        }

        // A unit change invalidates the comparison; tolerance is expressed in the reading's own unit.
        if (_hasPrevious && _unit != reading.Unit)
            Reset();

        if (!_hasPrevious)
        {
            _previous = reading.Value;
            _unit = reading.Unit;
            _hasPrevious = true;
            _agreeing = 1;
            IsStable = false;
            return reading.WithStability(false);
        }

        decimal delta = Math.Abs(reading.Value - _previous);
        if (delta <= _tolerance)
            _agreeing++;
        else
            _agreeing = 1;

        _previous = reading.Value;
        _unit = reading.Unit;
        IsStable = _agreeing >= _window;
        return reading.WithStability(IsStable);
    }
}
