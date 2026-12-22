// Tests for the synced config.

using System.Linq;
using System.Reflection;
using DynamicWind.Config;
using Xunit;

namespace DynamicWind.Tests;

public class DynamicWindConfigTests
{
    [Fact]
    public void CopyFromCopiesEveryProperty()
    {
        var source = new DynamicWindConfig();
        PropertyInfo[] properties = [.. typeof(DynamicWindConfig).GetProperties().Where(p => p.CanWrite)];
        foreach (PropertyInfo p in properties)
        {
            if (p.PropertyType == typeof(bool)) p.SetValue(source, !(bool)p.GetValue(source)!);
            else p.SetValue(source, (int)p.GetValue(source)! + 1);
        }

        var target = new DynamicWindConfig();
        target.CopyFrom(source);

        foreach (PropertyInfo p in properties) Assert.Equal(p.GetValue(source), p.GetValue(target));
    }
}
