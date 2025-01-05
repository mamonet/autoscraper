// src/SerialScaleMonitor/WeightUnit.cs
namespace SerialScaleMonitor;

/// <summary>Unit of a <see cref="Weight"/>. Always carried with the value; a bare number is never a weight.</summary>
public enum WeightUnit
{
    /// <summary>Kilograms.</summary>
    Kilogram = 0,

    /// <summary>Grams.</summary>
    Gram = 1,

    /// <summary>Pounds (avoirdupois).</summary>
    Pound = 2,

    /// <summary>Ounces (avoirdupois).</summary>
    Ounce = 3,
}

/// <summary>Parsing and formatting helpers for <see cref="WeightUnit"/>.</summary>
public static class WeightUnits
{
    /// <summary>
    /// Maps the numeric unit code carried in a protocol status field to a <see cref="WeightUnit"/>.
    /// The code space is the one used by <see cref="ContinuousAsciiProtocol"/>: 0=kg, 1=g, 2=lb, 3=oz.
    /// A protocol with a different code space converts to these values itself rather than extending this map.
    /// </summary>
    /// <param name="code">Unit code from the protocol frame.</param>
    /// <param name="unit">Parsed unit when the code is known.</param>
    /// <returns><c>true</c> when the code is known.</returns>
    public static bool TryFromCode(int code, out WeightUnit unit)
    {
        switch (code)
        {
            case 0: unit = WeightUnit.Kilogram; return true;
            case 1: unit = WeightUnit.Gram; return true;
            case 2: unit = WeightUnit.Pound; return true;
            case 3: unit = WeightUnit.Ounce; return true;
            default: unit = WeightUnit.Kilogram; return false;
        }
    }

    /// <summary>
    /// Parses a textual unit suffix as emitted by line-oriented scale protocols ("kg", "g", "lb", "oz").
    /// Case-insensitive, surrounding whitespace ignored. "lbs" is accepted because firmware writes both.
    /// </summary>
    /// <param name="text">Unit text from the frame.</param>
    /// <param name="unit">Parsed unit when the text is recognised.</param>
    /// <returns><c>true</c> when the text is recognised.</returns>
    public static bool TryParse(ReadOnlySpan<char> text, out WeightUnit unit)
    {
        text = text.Trim();
        if (text.Equals("kg", StringComparison.OrdinalIgnoreCase)) { unit = WeightUnit.Kilogram; return true; }
        if (text.Equals("g", StringComparison.OrdinalIgnoreCase)) { unit = WeightUnit.Gram; return true; }
        if (text.Equals("lb", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("lbs", StringComparison.OrdinalIgnoreCase)) { unit = WeightUnit.Pound; return true; }
        if (text.Equals("oz", StringComparison.OrdinalIgnoreCase)) { unit = WeightUnit.Ounce; return true; }
        unit = WeightUnit.Kilogram;
        return false;
    }

    /// <summary>Short display symbol for the unit.</summary>
    /// <param name="unit">Unit to render.</param>
    /// <returns>The symbol, e.g. "kg".</returns>
    public static string ToSymbol(this WeightUnit unit) => unit switch
    {
        WeightUnit.Kilogram => "kg",
        WeightUnit.Gram => "g",
        WeightUnit.Pound => "lb",
        WeightUnit.Ounce => "oz",
        _ => "?",
    };
}
