// src/SerialScaleMonitor/ReconnectPolicy.cs
namespace SerialScaleMonitor;

/// <summary>
/// Exponential backoff with a cap and jitter, reset on a successful read.
///
/// Why it is shaped this way, for a USB-serial scale specifically:
/// - A replug enumerates the COM port back in over a second or two. The first retries are fast
///   (min backoff) so a quick replug reconnects almost immediately.
/// - A port that is gone for good - unplugged for the night, driver removed, another process holding
///   it - would otherwise be retried thousands of times a minute, each attempt a failed CreateFile
///   against the driver stack. The doubling plus the cap turns that into one attempt every few
///   seconds forever, which costs nothing and still recovers on its own.
/// - Jitter matters when several instances of the app run against several scales on one machine, or
///   the app is restarted in a loop: without it they all retry on the same tick and hammer the driver
///   in lockstep. Full jitter spreads them.
/// - <see cref="Reset"/> on the first good read is what stops churn: a port that drops briefly every
///   few minutes must not creep up to the maximum delay over the day.
/// </summary>
public sealed class ReconnectPolicy
{
    private readonly TimeSpan _min;
    private readonly TimeSpan _max;
    private readonly Random _random;
    private int _attempt;

    /// <summary>Creates a policy.</summary>
    /// <param name="minBackoff">Delay before the first retry.</param>
    /// <param name="maxBackoff">Ceiling on the delay.</param>
    /// <param name="seed">Optional seed; supply one to make tests deterministic.</param>
    public ReconnectPolicy(TimeSpan minBackoff, TimeSpan maxBackoff, int? seed = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minBackoff, TimeSpan.Zero);
        if (maxBackoff < minBackoff)
            throw new ArgumentOutOfRangeException(nameof(maxBackoff), "maxBackoff must be >= minBackoff.");

        _min = minBackoff;
        _max = maxBackoff;
        _random = seed is { } s ? new Random(s) : new Random();
    }

    /// <summary>Creates a policy from options.</summary>
    /// <param name="options">Source of the backoff bounds.</param>
    /// <param name="seed">Optional seed for deterministic jitter.</param>
    public ReconnectPolicy(SerialScaleOptions options, int? seed = null)
        : this(options?.ReconnectMinBackoff ?? TimeSpan.FromMilliseconds(250),
               options?.ReconnectMaxBackoff ?? TimeSpan.FromSeconds(10),
               seed) { }

    /// <summary>Number of failures since the last <see cref="Reset"/>.</summary>
    public int Attempt => _attempt;

    /// <summary>Clears the backoff. Call after a read that actually produced bytes, not merely after the port opened.</summary>
    public void Reset() => _attempt = 0;

    /// <summary>
    /// Records a failure and returns how long to wait before the next attempt.
    /// Full jitter: a uniform pick in [min, ceiling], where ceiling doubles per attempt up to the cap.
    /// </summary>
    /// <returns>Delay before the next connect attempt.</returns>
    public TimeSpan NextDelay()
    {
        // Cap the shift before it can overflow; 30 doublings is far past any sane maximum.
        int shift = Math.Min(_attempt, 30);
        double ceiling = _min.TotalMilliseconds * Math.Pow(2, shift);
        ceiling = Math.Min(ceiling, _max.TotalMilliseconds);

        if (_attempt < int.MaxValue)
            _attempt++;

        double low = Math.Min(_min.TotalMilliseconds, ceiling);
        double delay = low + (_random.NextDouble() * (ceiling - low));
        return TimeSpan.FromMilliseconds(delay);
    }
}
