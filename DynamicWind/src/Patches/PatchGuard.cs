// Process-wide record that lets a patch that both sides apply attach only once.

using System.Collections.Generic;

namespace DynamicWind.Patches;

/// <summary>
/// Records, for the whole process, which Harmony instance owns each patch that both sides apply.
/// Singleplayer runs the server and the client in one process, and Harmony patches apply to the whole
/// process. Such a patch must therefore attach only once. A claim must also end when its owner unpatches.
/// If it does not end, the next world in the same game session finds a stale claim and skips the patch.
/// </summary>
internal static class PatchGuard
{
    private static readonly Dictionary<string, string> owners = new();
    private static readonly object sync = new();

    /// <summary>Claims <paramref name="patchKey"/> for <paramref name="harmonyId"/>. Returns false if
    /// another Harmony instance holds the key, or if this instance holds it already.</summary>
    public static bool TryClaim(string patchKey, string harmonyId)
    {
        lock (sync)
        {
            if (owners.ContainsKey(patchKey)) return false;
            owners[patchKey] = harmonyId;
            return true;
        }
    }

    /// <summary>Releases one claim after a patch attempt fails. Does nothing if another Harmony instance
    /// holds the key.</summary>
    public static void Unclaim(string patchKey, string harmonyId)
    {
        lock (sync)
        {
            if (owners.TryGetValue(patchKey, out string? owner) && owner == harmonyId) owners.Remove(patchKey);
        }
    }

    /// <summary>Releases every claim that <paramref name="harmonyId"/> holds. Call it together with
    /// <c>UnpatchAll</c> for the same Harmony id.</summary>
    public static void Release(string harmonyId)
    {
        lock (sync)
        {
            var mine = new List<string>();
            foreach (KeyValuePair<string, string> kv in owners)
            {
                if (kv.Value == harmonyId) mine.Add(kv.Key);
            }
            foreach (string key in mine) owners.Remove(key);
        }
    }
}
