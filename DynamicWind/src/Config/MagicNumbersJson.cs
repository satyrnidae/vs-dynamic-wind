// JSON text form of MagicNumbers. It holds the default file text and the parser. It has no game types.

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DynamicWind.Config;

/// <summary>The JSON text form of <see cref="MagicNumbers"/>. It is separate from
/// <see cref="MagicNumbersLoader"/> and has no game types, so the test project can compile it.</summary>
public static class MagicNumbersJson
{
    /// <summary>Line 1 of the file. Newtonsoft skips a comment when it reads the file.</summary>
    public const string HeaderComment =
        "// UNSUPPORTED. These values tune Dynamic Wind internals. Out-of-range values revert to defaults. "
        + "Bad values can break wind, weather or saves. Delete this file to restore the defaults.";

    /// <summary>Returns the default file text. The text is the warning comment and then the defaults as indented
    /// JSON.</summary>
    public static string DefaultFileText() =>
        HeaderComment + Environment.NewLine
        + JsonConvert.SerializeObject(new MagicNumbers(), Formatting.Indented) + Environment.NewLine;

    /// <summary>Parses and validates the file text. Throws if the text is not valid JSON for the
    /// <see cref="MagicNumbers"/> shape. Adds one message to <paramref name="warnings"/> for each unknown key
    /// and each reset value.</summary>
    public static MagicNumbers Parse(string text, List<string> warnings)
    {
        var settings = new JsonLoadSettings { CommentHandling = CommentHandling.Ignore };
        JObject root = JObject.Parse(text, settings);
        JObject known = JObject.FromObject(new MagicNumbers());
        CollectUnknownKeys(root, known, "", warnings);

        var serializer = JsonSerializer.Create(new JsonSerializerSettings
        {
            ObjectCreationHandling = ObjectCreationHandling.Replace,
            MissingMemberHandling = MissingMemberHandling.Ignore,
        });
        var result = new MagicNumbers();
        using (JsonReader reader = root.CreateReader()) serializer.Populate(reader, result);
        result.Validate(warnings);
        return result;
    }

    private static void CollectUnknownKeys(JObject actual, JObject known, string path, List<string> warnings)
    {
        foreach (JProperty p in actual.Properties())
        {
            string name = path.Length == 0 ? p.Name : path + "." + p.Name;
            if (!known.TryGetValue(p.Name, StringComparison.OrdinalIgnoreCase, out JToken? k))
            {
                warnings.Add("Unknown key " + name + " is ignored.");
                continue;
            }
            if (p.Value is JObject childActual && k is JObject childKnown)
            {
                CollectUnknownKeys(childActual, childKnown, name, warnings);
            }
        }
    }
}
