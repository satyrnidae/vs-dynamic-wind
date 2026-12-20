// Checks that hand-copied stub constants match the real mod sources that the test project cannot link.

using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace DynamicWind.Tests;

public class StubSyncTests
{
    private static string FindRepoFile(string relative)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            string candidate = Path.Combine(dir, relative);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException(relative);
    }

    [Fact]
    public void TerrainThermalAmplitudeStubMatchesRealConstant()
    {
        string source = File.ReadAllText(FindRepoFile(Path.Combine("DynamicWind", "src", "TerrainSystem", "TerrainThermal.cs")));
        Match m = Regex.Match(source, @"const\s+double\s+Amplitude\s*=\s*([0-9.]+)\s*;");
        Assert.True(m.Success, "Amplitude constant not found in TerrainThermal.cs");
        double real = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        double stub = DynamicWind.TerrainSystem.TerrainThermal.Amplitude;
        Assert.Equal(real, stub);
    }
}
