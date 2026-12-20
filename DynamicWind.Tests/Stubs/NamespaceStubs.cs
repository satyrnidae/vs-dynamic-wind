// WindField.cs imports these namespaces and reads one constant from TerrainSystem. The real types pull in
// game code, so these stubs hold just enough for the linked file to compile.

namespace DynamicWind.Network
{
    /// <summary>Stub. Only exists so `using DynamicWind.Network;` and a doc cref resolve.</summary>
    internal sealed class WindFieldState { }
}

namespace DynamicWind.TerrainSystem
{
    /// <summary>Stub of the real TerrainThermal. Tests never set TerrainTempFunc, so the value is unused.</summary>
    internal static class TerrainThermal
    {
        public const double Amplitude = 6.0;
    }
}
