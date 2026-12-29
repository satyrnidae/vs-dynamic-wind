// Converts the precipitation drift velocity into the speed unit of the vanilla cloud renderers.

namespace DynamicWind.Utils;

/// <summary>Speed conversion for <c>CloudRendererPatch</c>. It has no game types, so the tests can link it.</summary>
public static class CloudMotion
{
    /// <summary>
    /// Returns the <c>cloudSpeedX</c> or <c>cloudSpeedZ</c> value that moves the cloud pattern as fast as the
    /// rain pattern. The renderer adds <c>speed x seconds x SpeedOfTime / 60</c> blocks to its offset. The
    /// calendar advances <c>seconds x SpeedOfTime x CalendarSpeedMul</c> game seconds in the same time.
    /// <c>SpeedOfTime</c> therefore cancels.
    /// </summary>
    public static double RendererSpeed(double driftBlocksPerHour, double calendarSpeedMul)
        => driftBlocksPerHour * calendarSpeedMul / 60.0;
}
