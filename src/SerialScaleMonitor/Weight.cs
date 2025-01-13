// src/SerialScaleMonitor/Weight.cs
using System.Globalization;

namespace SerialScaleMonitor;

/// <summary>
/// A single weight reading. <see cref="Value"/> is <see cref="decimal"/> because a displayed weight
/// is a decimal quantity from a decimal-fixed-point instrument; binary floating point would round
/// 0.005 kg increments into values that do not print back the way the indicator showed them.
/// </summary>
/// <param name="Value">Magnitude in <paramref name="Unit"/>. Negative when the scale reports below zero.</param>
/// <param name="Unit">Unit the value is expressed in.</param>
/// <param name="IsStable">True when the reading is settled and safe to record.</param>
/// <param name="Timestamp">When the frame that produced this reading was parsed.</param>
public readonly record struct Weight(decimal Value, WeightUnit Unit, bool IsStable, DateTimeOffset Timestamp)
{
    /// <summary>The "no reading yet" value. Distinguished by <see cref="HasValue"/>, not by a zero weight.</summary>
    public static Weight Empty => default;

    /// <summary>
    /// False only for <see cref="Empty"/>. A real 0.000 kg reading from an empty platform still has a value,
    /// so callers must test this rather than testing <see cref="Value"/> against zero.
    /// </summary>
    public bool HasValue => Timestamp != default;

    /// <summary>Same reading with a different stability flag, used when an external detector overrides the frame flag.</summary>
    /// <param name="isStable">Stability to apply.</param>
    /// <returns>A copy with the given stability.</returns>
    public Weight WithStability(bool isStable) => this with { IsStable = isStable };

    /// <summary>Formats as "12.345 kg (stable)". Invariant culture so logs are diffable across machines.</summary>
    /// <returns>Human-readable reading.</returns>
    public override string ToString() =>
        HasValue
            ? string.Create(CultureInfo.InvariantCulture,
                $"{Value:0.####} {Unit.ToSymbol()} ({(IsStable ? "stable" : "motion")})")
            : "(no reading)";
}
