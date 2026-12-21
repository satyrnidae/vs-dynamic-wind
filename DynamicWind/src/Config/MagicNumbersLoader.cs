// Reads ModConfig/dynamicwind/magicnumbers.json and moves the old config files into ModConfig/dynamicwind/.

using System;
using System.Collections.Generic;
using System.IO;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace DynamicWind.Config;

/// <summary>
/// Loads <see cref="MagicNumbers"/> from <see cref="ConfigPaths.MagicNumbers"/> and moves the files of older
/// versions into <see cref="ConfigPaths.Folder"/>.
///
/// Fallback rules:
/// 1. If the file does not exist, the loader writes the default file and uses the defaults.
/// 2. If the file does not parse, the loader logs one error and uses the defaults. It does not change the file.
/// 3. A missing key keeps its default.
/// 4. An unknown key gets one warning.
/// 5. A value out of range goes back to its default (see <see cref="MagicNumbers.Validate"/>).
///
/// The loader never writes a file that exists. A write through <c>StoreModConfig</c> would drop the warning
/// comment on line 1.
/// </summary>
public static class MagicNumbersLoader
{
    private static string FullPath(string relative) =>
        Path.Combine(GamePaths.ModConfig, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Moves or copies <c>ModConfig/<paramref name="oldName"/></c> to
    /// <c>ModConfig/<paramref name="newName"/></c> if the new file does not exist yet. An existing new file is
    /// never overwritten. The class that loads the new file ignores the keys of the other class, and the
    /// next store removes them.</summary>
    public static void MigrateLegacyFile(string oldName, string newName, ILogger logger, bool copy = false)
    {
        try
        {
            string oldPath = FullPath(oldName);
            string newPath = FullPath(newName);
            if (!File.Exists(oldPath) || File.Exists(newPath)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
            if (copy) File.Copy(oldPath, newPath);
            else File.Move(oldPath, newPath);
            logger.Notification("[dynamicwind] {0} ModConfig/{1} to ModConfig/{2}.", copy ? "Copied" : "Moved", oldName, newName);
        }
        catch (Exception e)
        {
            logger.Warning("[dynamicwind] Could not migrate ModConfig/{0} to ModConfig/{1}: {2}", oldName, newName, e);
        }
    }

    /// <summary>Reads, validates and returns the magic numbers. It never throws.</summary>
    public static MagicNumbers Load(ILogger logger)
    {
        string path = FullPath(ConfigPaths.MagicNumbers);
        if (!File.Exists(path))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, MagicNumbersJson.DefaultFileText());
            }
            catch (Exception e)
            {
                logger.Warning("[dynamicwind] Could not write ModConfig/{0}: {1}", ConfigPaths.MagicNumbers, e);
            }
            return new MagicNumbers();
        }

        MagicNumbers result;
        var warnings = new List<string>();
        try
        {
            result = MagicNumbersJson.Parse(File.ReadAllText(path), warnings);
        }
        catch (Exception e)
        {
            logger.Error("[dynamicwind] ModConfig/{0} does not parse. All defaults are used. {1}", ConfigPaths.MagicNumbers, e.Message);
            return new MagicNumbers();
        }
        foreach (string w in warnings) logger.Warning("[dynamicwind] ModConfig/{0}: {1}", ConfigPaths.MagicNumbers, w);
        return result;
    }

}
