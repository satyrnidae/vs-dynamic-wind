// Tests for the conversion from precipitation drift to cloud renderer speed.

using DynamicWind.Utils;
using Xunit;

namespace DynamicWind.Tests;

public class CloudMotionTests
{
    // The renderer advances its offset by speed x (real seconds x SpeedOfTime / 60). The calendar advances
    // SpeedOfTime x CalendarSpeedMul game seconds in each real second.
    [Theory]
    [InlineData(280.0, 60.0, 0.5)]
    [InlineData(280.0, 60.0, 1.0)]
    [InlineData(-120.0, 120.0, 0.5)]
    public void CloudOffsetAdvancesAsFarAsTheRainPattern(double driftPerHour, double speedOfTime, double calendarMul)
    {
        double realSeconds = 0.5;
        double cloud = CloudMotion.RendererSpeed(driftPerHour, calendarMul) * (realSeconds * speedOfTime / 60.0);
        double gameHours = realSeconds * speedOfTime * calendarMul / 3600.0;
        Assert.Equal(driftPerHour * gameHours, cloud, 3);
    }
}
