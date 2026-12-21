// WindField.cs imports these namespaces and reads one constant from TerrainSystem. The real types need
// game code, so these stubs hold only the members that the linked file needs to compile.

namespace DynamicWind.Network
{
    /// <summary>Empty stub. It lets `using DynamicWind.Network;` and a doc cref resolve.</summary>
    internal sealed class WindFieldState { }
}

namespace DynamicWind.TerrainSystem
{
    /// <summary>Replaces the real TerrainThermal. The tests never set TerrainTempFunc, so the value is not
    /// used.</summary>
    internal static class TerrainThermal
    {
        public const double Amplitude = 6.0;
    }
}
