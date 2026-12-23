// Unit tests for the small WindField helpers (the pressure clamp and the front-type weighted mean).

using DynamicWind.WindSystem;
using Xunit;

namespace DynamicWind.Tests;

public class WindFieldHelpersTests
{
    [Theory]
    [InlineData(0.4, 0.4)]
    [InlineData(2.0, 1.5)]
    [InlineData(-9.0, -1.5)]
    public void ClampPressure_LimitsToPressureClamp(double input, double expected)
    {
        Assert.Equal(expected, WindField.ClampPressure(input));
    }

    [Fact]
    public void WeightedMean_WeightsEachRegimeMultiplier()
    {
        var bias = new WindField.FrontRegimeBias { Cold = 1, Warm = 3 };

        // The expected mean is (1 x 2.0 + 3 x 1.0) / 4.
        Assert.Equal(1.25, bias.WeightedMean(occluded: 9, cold: 2, warm: 1, stationary: 9), 9);
    }

    [Fact]
    public void WeightedMean_WithNoWeight_ReturnsFallback()
    {
        var bias = new WindField.FrontRegimeBias();

        Assert.Equal(1.0, bias.WeightedMean(2, 2, 2, 2));
        Assert.Equal(0.5, bias.WeightedMean(2, 2, 2, 2, fallback: 0.5));
    }
}
