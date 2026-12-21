// The reference wind speed that the mod treats as 100%.

namespace DynamicWind.Utils;

/// <summary>The wind speed magnitude that the mod treats as "100%". The vane turn rate, the rotorvane spin
/// and sound, the wind arrow scale and the sailboat wind boost use it. The value is the calm-baseline
/// magnitude of the jetstream field. It is not a cap, because front excess and storms go well above it.</summary>
internal static class WindReference
{
    public const double Speed = 1.0;
}
