// src/SerialScaleMonitor/StabilityDetector.cs
namespace SerialScaleMonitor;

/// <summary>
/// Decides whether a reading is settled.
///
/// Two paths, and the first one wins whenever it exists:
/// 1. The indicator's own motion bit. It comes from the firmware watching its load cell counts and is
///    strictly better than anything inferable from the serial stream.
/// 2. Fallback for protocols with no motion bit: the last N readings must all fit inside a tolerance
///    band, measured as the spread across the whole window.
///
/// Not thread-safe. Owned by the reader thread.
/// </summary>
// FIX (was in v1): the fallback compared each reading only to its immediate predecessor. A slow drift -
// a load creeping on, a warming load cell, liquid still filling - moves less than the tolerance per
// frame, so every consecutive pair "agreed" and the detector reported stable while the weight was
// visibly climbing. Now the window's own min/max spread is tested, so a drift that accumulates past
// the tolerance across the window keeps the reading unstable no matter how gentle each step is.
public sealed class StabilityDetector
{
    private readonly int _window;
    private readonly decimal _tolerance;
    private readonly decimal[] _samples; // circular buffer of the last _window readings
    private int _next;
    private int _count;
    private WeightUnit _unit;

    /// <summary>Creates a detector.</summary>
    /// <param name="window">Number of recent readings the spread is measured over.</param>
    /// <param name="tolerance">Maximum spread across that window still counted as stable, in the reading's unit.</param>
    public StabilityDetector(int window, decimal tolerance)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(window, 2);
        ArgumentOutOfRangeException.ThrowIfNegative(tolerance);
        _window = window;
        _tolerance = tolerance;
        _samples = new decimal[window];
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
        _next = 0;
        _count = 0;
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
            return reading;
        }

        // A unit change invalidates the window; tolerance is expressed in the reading's own unit.
        if (_count > 0 && _unit != reading.Unit)
            Reset();
        _unit = reading.Unit;

        _samples[_next] = reading.Value;
        _next = (_next + 1) % _window;
        if (_count < _window)
            _count++;

        IsStable = _count >= _window && Spread() <= _tolerance;
        return reading.WithStability(IsStable);
    }

    /// <summary>Max minus min over the filled part of the window. Window is a handful of entries, so a linear scan is fine.</summary>
    private decimal Spread()
    {
        decimal min = _samples[0], max = _samples[0];
        for (int i = 1; i < _count; i++)
        {
            decimal v = _samples[i];
            if (v < min) min = v;
            if (v > max) max = v;
        }
        return max - min;
    }
}
