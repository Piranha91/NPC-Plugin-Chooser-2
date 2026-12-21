using System.IO;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Built once from the full scan's plugin listings, including folders without FaceGen.
/// Parallel imports only read the folder map. The subsequent serial cache check also
/// memoizes the resource verdict by physical file, since several folders can ship one key.
/// </summary>
internal sealed class MasterFolderIndex(SkyrimRelease release)
{
    private readonly Dictionary<ModKey, List<string>> _folders = new();
    private readonly Dictionary<string, bool> _resources = new(StringComparer.OrdinalIgnoreCase);

    public void AddFolder(string folder, IEnumerable<ModKey> plugins)
    {
        foreach (var key in plugins)
        {
            if (!_folders.TryGetValue(key, out var folders))
                _folders[key] = folders = new List<string>();
            folders.Add(folder);
        }
    }

    public bool Contains(ModKey key) => _folders.ContainsKey(key);

    public IEnumerable<string> FoldersFor(ModKey key) =>
        _folders.TryGetValue(key, out var folders) ? folders : Array.Empty<string>();

    // Saved entries don't retain the set of SkyPatcher/Recast targets used by folder cleanup.
    // Only repair masters with no NPCs: they cannot be a deliberately excluded NPC source.
    public bool IsResourceOnly(string path)
    {
        if (_resources.TryGetValue(path, out var cached)) return cached;

        try
        {
            using var plugin = SkyrimMod.CreateFromBinaryOverlay(path, release);
            return _resources[path] = plugin.Npcs.Count == 0;
        }
        catch (Exception ex)
        {
            StartupLogger.Log($"Skipping unreadable resource master '{path}': {ex.Message}", "WARN");
            return _resources[path] = false;
        }
    }
}
