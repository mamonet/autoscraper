// tests/WeightUnitTests.cs
using System.Globalization;

namespace SerialScaleMonitor.Tests;

/// <summary>
/// A weight is a number and a unit, and the number is decimal. Both halves are load-bearing: a bare
/// number gets added to a total in the wrong unit, and a binary float turns 0.005 kg increments into
/// values that do not print back the way the indicator showed them.
/// </summary>
public class WeightUnitTests
{
    [Theory]
    [InlineData(0, WeightUnit.Kilogram)]
    [InlineData(1, WeightUnit.Gram)]
    [InlineData(2, WeightUnit.Pound)]
    [InlineData(3, WeightUnit.Ounce)]
    public void Unit_codes_map_to_units(int code, WeightUnit expected)
    {
        Assert.True(WeightUnits.TryFromCode(code, out var unit));
        Assert.Equal(expected, unit);
    }

    [Fact]
    public void An_unknown_unit_code_is_rejected_rather_than_guessed()
    {
        // Guessing kilograms here would silently mis-scale everything downstream.
        Assert.False(WeightUnits.TryFromCode(7, out _));
        Assert.False(WeightUnits.TryFromCode(-1, out _));
    }

    [Theory]
    [InlineData("kg", WeightUnit.Kilogram)]
    [InlineData("KG", WeightUnit.Kilogram)]
    [InlineData(" g ", WeightUnit.Gram)]
    [InlineData("lb", WeightUnit.Pound)]
    [InlineData("lbs", WeightUnit.Pound)] // firmware writes both
    [InlineData("Oz", WeightUnit.Ounce)]
    public void Textual_unit_suffixes_parse(string text, WeightUnit expected)
    {
        Assert.True(WeightUnits.TryParse(text, out var unit));
        Assert.Equal(expected, unit);
    }

    [Theory]
    [InlineData("")]
    [InlineData("kgs")]
    [InlineData("tonne")]
    public void An_unrecognised_unit_suffix_is_rejected(string text) =>
        Assert.False(WeightUnits.TryParse(text, out _));

    [Theory]
    [InlineData(WeightUnit.Kilogram, "kg")]
    [InlineData(WeightUnit.Gram, "g")]
    [InlineData(WeightUnit.Pound, "lb")]
    [InlineData(WeightUnit.Ounce, "oz")]
    public void Units_render_with_their_usual_symbol(WeightUnit unit, string symbol) =>
        Assert.Equal(symbol, unit.ToSymbol());

    [Theory]
    [InlineData(WeightUnit.Kilogram)]
    [InlineData(WeightUnit.Gram)]
    [InlineData(WeightUnit.Pound)]
    [InlineData(WeightUnit.Ounce)]
    public void The_unit_field_survives_a_round_trip_through_a_frame(WeightUnit unit)
    {
        var protocol = new ContinuousAsciiProtocol();

        Assert.True(protocol.TryParse(FrameBuilder.Frame(1.500m, unit, stable: true), out var weight, out _));
        Assert.Equal(unit, weight.Unit);
        Assert.Equal(1.500m, weight.Value);
    }

    [Theory]
    [InlineData(0, "1234", 1234)]
    [InlineData(1, "123.4", 1234)]
    [InlineData(2, "12.34", 1234)]
    [InlineData(3, "1.234", 1234)]
    [InlineData(4, "0.1234", 1234)]
    public void The_decimal_places_field_places_the_point(int decimals, string expected, int raw)
    {
        // Continuous ASCII sends the digits with no point and says separately where it goes.
        var protocol = new ContinuousAsciiProtocol();
        decimal value = raw / (decimal)Math.Pow(10, decimals);

        Assert.True(protocol.TryParse(
            FrameBuilder.Frame(value, decimals: decimals), out var weight, out _));

        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), weight.Value);
    }

    [Fact]
    public void Small_increments_survive_exactly()
    {
        var protocol = new ContinuousAsciiProtocol();

        Assert.True(protocol.TryParse(FrameBuilder.Frame(0.005m), out var weight, out _));
        Assert.Equal(0.005m, weight.Value);

        // A hundred of the smallest increment the indicator can show, added up. Exact, because the
        // arithmetic is decimal all the way through; the same loop in double drifts off 0.5.
        decimal total = 0m;
        for (int i = 0; i < 100; i++)
            total += weight.Value;

        Assert.Equal(0.5m, total);
    }

    [Fact]
    public void Decimal_is_not_an_incidental_choice()
    {
        // The reason, in one line. Anyone who "simplifies" Weight.Value to double reintroduces this.
        Assert.NotEqual(0.3, 0.1 + 0.2);
        Assert.Equal(0.3m, 0.1m + 0.2m);

        Assert.Equal(typeof(decimal), typeof(Weight).GetProperty(nameof(Weight.Value))!.PropertyType);
    }

    [Fact]
    public void Large_and_negative_values_are_carried_intact()
    {
        var protocol = new ContinuousAsciiProtocol();

        Assert.True(protocol.TryParse(FrameBuilder.Frame(999999m, decimals: 0), out var big, out _));
        Assert.Equal(999999m, big.Value);

        Assert.True(protocol.TryParse(FrameBuilder.Frame(-1.250m), out var below, out _));
        Assert.Equal(-1.250m, below.Value); // a tared platform reads below zero; it is not an error
    }

    [Fact]
    public void A_weight_renders_with_its_unit_and_its_status()
    {
        var reading = new Weight(12.345m, WeightUnit.Kilogram, IsStable: true, DateTimeOffset.UnixEpoch);
        Assert.Equal("12.345 kg (stable)", reading.ToString());

        var moving = reading with { IsStable = false };
        Assert.Equal("12.345 kg (motion)", moving.ToString());

        Assert.Equal("(no reading)", Weight.Empty.ToString());
        Assert.False(Weight.Empty.HasValue);
    }

    [Fact]
    public void A_genuine_zero_reading_is_not_the_absence_of_a_reading()
    {
        // An empty platform reads 0.000 kg. Testing Value against zero to mean "nothing yet" is the
        // bug this distinction exists to prevent.
        var protocol = new ContinuousAsciiProtocol();

        Assert.True(protocol.TryParse(FrameBuilder.Frame(0m), out var zero, out _));
        Assert.Equal(0m, zero.Value);
        Assert.True(zero.HasValue);
        Assert.NotEqual(Weight.Empty, zero);
    }
}
