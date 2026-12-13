using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd
{
    public class PluginProvider : IDisposable
    {
        // Helper class to hold the plugin and its usage count
        private class CachedPlugin
        {
            public ISkyrimModGetter Plugin { get; }
            public ModKey ModKey { get; }
            public string SourcePath { get; }
            public int ReferenceCount { get; set; }

            public CachedPlugin(ISkyrimModGetter plugin, ModKey modKey, string sourcePath)
            {
                Plugin = plugin;
                ModKey = modKey;
                SourcePath = sourcePath;
                ReferenceCount = 1; // Start with one reference upon creation
            }
        }

        // --- State ---
        // Cache key is now the normalized (case-insensitive) full file path
        private readonly ConcurrentDictionary<string, CachedPlugin> _pluginCache = new();
        private readonly object _cacheLock = new(); // Used to synchronize access to ReferenceCount
        private bool _disposed = false;

        private readonly EnvironmentStateProvider _environmentStateProvider;
        private readonly Settings _settings;

        public PluginProvider(EnvironmentStateProvider environmentStateProvider, Settings settings)
        {
            _environmentStateProvider = environmentStateProvider;
            _settings = settings;
        }

        /// <summary>
        /// Test seam, never set by the app. Launched through a mod manager, the game Data folder
        /// is a virtual one that shows every enabled mod's plugins, so the Data-folder lookup in
        /// <see cref="ResolveModKeyToPath"/> finds a plugin that lives in another mod's folder
        /// (a follower's own plugin, the original of a record an appearance mod overrides).
        /// A headless build has only the real Data folder; a test supplies here where each such
        /// plugin really is, and the lookup consults it just before the Data folder.
        /// </summary>
        internal IReadOnlyDictionary<ModKey, string>? VirtualDataPluginPaths { get; set; }

        /// <summary>
        /// Normalizes a file path to be used as a cache key (case-insensitive).
        /// </summary>
        private static string NormalizePath(string path)
        {
            return Path.GetFullPath(path).ToUpperInvariant();
        }

        /// <summary>
        /// Resolves a ModKey to its full file path by searching the provided folders and the data folder.
        /// Returns null if the file is not found.
        /// <para>When several of the folders ship a plugin with the same file name, the LAST folder
        /// wins, the same rule loose files follow (AssetHandler, OutputValidator): a mod entry lists its
        /// base folder first and override folders after it, e.g. a de-standalone conversion that ships
        /// a slimmed copy of the original's plugin under the same name. Callers build the set from
        /// <c>ModSetting.CorrespondingFolderPaths</c>, so its enumeration order is that list's order.</para>
        /// </summary>
        private string? ResolveModKeyToPath(ModKey modKey, HashSet<string>? fallBackModFolderPaths)
        {
            if (fallBackModFolderPaths != null)
            {
                foreach (var modFolderPath in fallBackModFolderPaths.Reverse())
                {
                    var candidatePath = Path.Combine(modFolderPath, modKey.ToString());
                    if (File.Exists(candidatePath))
                    {
                        return candidatePath;
                    }
                }
            }

            if (VirtualDataPluginPaths != null &&
                VirtualDataPluginPaths.TryGetValue(modKey, out var virtualPath) &&
                File.Exists(virtualPath))
            {
                return virtualPath;
            }

            if (_environmentStateProvider.DataFolderPath.Exists)
            {
                var candidatePath = Path.Combine(_environmentStateProvider.DataFolderPath, modKey.ToString());
                if (File.Exists(candidatePath))
                {
                    return candidatePath;
                }
            }

            return null;
        }

        /// <summary>The file TryGetPlugin would load for this key, without opening it.</summary>
        public string? ResolvePluginPath(ModKey modKey, HashSet<string>? fallBackModFolderPaths)
        {
            return ResolveModKeyToPath(modKey, fallBackModFolderPaths);
        }

        /// <summary>True for a plugin LoadPlugins holds (UnloadPlugins disposes it).</summary>
        internal bool HoldsPlugin(string normalizedPath, ISkyrimModGetter plugin) =>
            _pluginCache.TryGetValue(normalizedPath, out var entry) && ReferenceEquals(entry.Plugin, plugin);

        /// <summary>
        /// Gets a set of plugins for the given keys.
        /// It increments the reference count for each returned plugin.
        /// Returns both the plugins and their resolved paths for use with UnloadPlugins.
        /// </summary>
        public HashSet<ISkyrimModGetter> LoadPlugins(IEnumerable<ModKey> keys, HashSet<string> modFolderNames, out HashSet<string> loadedPaths, bool asReadOnly = true)
        {
            // Reference equality is required here. Mutagen's mod classes define CONTENT-based
            // Equals/GetHashCode, which walk the mod header lazily; a technically-malformed but
            // game-accepted header (e.g. DynamicAnimalVariantsPlus.esp ships a zero-length INCC
            // subrecord) makes GetHashCode throw ArgumentOutOfRangeException on HashSet.Add.
            // Identity semantics is also what this set means: distinct loaded plugin instances.
            var plugins = new HashSet<ISkyrimModGetter>(ReferenceEqualityComparer.Instance);
            loadedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (keys == null) return plugins;

            lock (_cacheLock)
            {
                foreach (var key in keys.Distinct())
                {
                    // First, resolve the ModKey to a full path
                    var resolvedPath = ResolveModKeyToPath(key, modFolderNames);
                    if (resolvedPath == null) continue;

                    var cacheKey = NormalizePath(resolvedPath);

                    if (_pluginCache.TryGetValue(cacheKey, out var entry))
                    {
                        // Plugin exists at this path, increment its reference count
                        entry.ReferenceCount++;
                        plugins.Add(entry.Plugin);
                        loadedPaths.Add(resolvedPath);
                    }
                    else
                    {
                        // Plugin not in cache, load it from disk
                        if (TryLoadPluginFromPath(resolvedPath, key, out var plugin, asReadOnly) && plugin != null)
                        {
                            var newEntry = new CachedPlugin(plugin, key, resolvedPath);
                            _pluginCache[cacheKey] = newEntry; // Adds with ReferenceCount = 1
                            plugins.Add(plugin);
                            loadedPaths.Add(resolvedPath);
                        }
                    }
                }
            }
            return plugins;
        }

        /// <summary>
        /// Gets a set of plugins for the given keys.
        /// It increments the reference count for each returned plugin.
        /// </summary>
        public HashSet<ISkyrimModGetter> LoadPlugins(IEnumerable<ModKey> keys, HashSet<string> modFolderNames, bool asReadOnly = true)
        {
            return LoadPlugins(keys, modFolderNames, out _, asReadOnly);
        }

        /// <summary>
        /// Decrements the reference count for plugins at the specified paths.
        /// If a plugin's reference count reaches zero, it is disposed and removed from the cache.
        /// </summary>
        public void UnloadPlugins(IEnumerable<string> pluginPaths)
        {
            if (pluginPaths == null) return;

            lock (_cacheLock)
            {
                foreach (var path in pluginPaths.Distinct())
                {
                    var cacheKey = NormalizePath(path);
                    
                    if (_pluginCache.TryGetValue(cacheKey, out var entry))
                    {
                        entry.ReferenceCount--;
                        if (entry.ReferenceCount <= 0)
                        {
                            // No more references, safe to dispose
                            _pluginCache.TryRemove(cacheKey, out _);
                            (entry.Plugin as IDisposable)?.Dispose();
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Decrements the reference count for plugins with the given ModKeys.
        /// Requires the same modFolderNames used during loading to resolve paths correctly.
        /// If a plugin's reference count reaches zero, it is disposed and removed from the cache.
        /// </summary>
        public void UnloadPlugins(IEnumerable<ModKey> keys, HashSet<string> modFolderNames)
        {
            if (keys == null) return;

            var pathsToUnload = new List<string>();
            foreach (var key in keys.Distinct())
            {
                var resolvedPath = ResolveModKeyToPath(key, modFolderNames);
                if (resolvedPath != null)
                {
                    pathsToUnload.Add(resolvedPath);
                }
            }

            UnloadPlugins(pathsToUnload);
        }

        /// <summary>
        /// Loads a plugin from a specific path without reference counting.
        /// </summary>
        private bool TryLoadPluginFromPath(string path, ModKey modKey, out ISkyrimModGetter? plugin, bool asReadOnly = true)
        {
            plugin = null;
            
            try
            {
                DiscoveryMetrics.Add(DiscoveryMetrics.Counter.PluginLoads);
                PluginActivityLog.PluginLoad();
                plugin = asReadOnly
                    ? SkyrimMod.CreateFromBinaryOverlay(path, _environmentStateProvider.SkyrimVersion)
                    : SkyrimMod.CreateFromBinary(path, _environmentStateProvider.SkyrimVersion);

                return plugin != null;
            }
            catch (Exception e)
            {
                throw new Exception($"Failed to load plugin from: {path}", e);
            }
        }

        /// <summary>
        /// Tries to get a plugin, checking the cache first, then loading from disk if not found.
        /// Note: This does NOT increment the reference count. Use LoadPlugins for managed access.
        /// </summary>
        public bool TryGetPlugin(ModKey modKey, HashSet<string>? fallBackModFolderPaths, out ISkyrimModGetter? plugin, out string? pluginSourcePath, bool asReadOnly = true)
        {
            var resolvedPath = ResolveModKeyToPath(modKey, fallBackModFolderPaths);
            if (resolvedPath != null)
                return TryGetPluginAtPath(modKey, resolvedPath, out plugin, out pluginSourcePath, asReadOnly);

            plugin = null;
            pluginSourcePath = null;
            return false;
        }

        // RecordHandler checks the selected file against its own link cache before it needs
        // an overlay. Open that exact path on a miss, without repeating the folder search.
        internal bool TryGetPluginAtPath(ModKey modKey, string resolvedPath, out ISkyrimModGetter? plugin,
            out string? pluginSourcePath, bool asReadOnly = true)
        {
            pluginSourcePath = null;
            lock (_cacheLock)
            {
                var cacheKey = NormalizePath(resolvedPath);

                if (_pluginCache.TryGetValue(cacheKey, out var entry))
                {
                    plugin = entry.Plugin;
                    pluginSourcePath = entry.SourcePath;
                    return true;
                }
                else
                {
                    if (TryLoadPluginFromPath(resolvedPath, modKey, out plugin, asReadOnly))
                    {
                        pluginSourcePath = resolvedPath;
                        return true;
                    }
                    return false;
                }
            }
        }

        public bool TryGetPlugin(ModKey modKey, HashSet<string>? fallBackModFolderPaths, out ISkyrimModGetter? plugin, bool asReadOnly = true)
        {
            return TryGetPlugin(modKey, fallBackModFolderPaths, out plugin, out _, asReadOnly);
        }

        public HashSet<ModKey> GetMasterPlugins(ModKey modKey, IEnumerable<string>? fallBackModFolderPaths)
        {
            var masterPlugins = new HashSet<ModKey>();
            if (TryGetPlugin(modKey, fallBackModFolderPaths?.ToHashSet(), out var plugin, out _) && plugin != null)
            {
                masterPlugins.UnionWith(plugin.ModHeader.MasterReferences.Select(x => x.Master));
            }
            return masterPlugins;
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;
            if (disposing)
            {
                lock (_cacheLock)
                {
                    foreach (var kvp in _pluginCache)
                    {
                        (kvp.Value.Plugin as IDisposable)?.Dispose();
                    }
                    _pluginCache.Clear();
                }
            }
            _disposed = true;
        }

        public string GetStatusReport()
        {
            lock (_cacheLock)
            {
                if (_pluginCache.IsEmpty)
                {
                    return "No plugins currently cached.";
                }
                else
                {
                    return "Cached Plugins: " + Environment.NewLine + 
                           string.Join(Environment.NewLine, _pluginCache.Select(x => 
                               $"\t{x.Value.ModKey} @ {x.Value.SourcePath} (Ref Count: {x.Value.ReferenceCount})"));
                }
            }
        }
    }
}