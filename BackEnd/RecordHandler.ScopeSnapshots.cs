using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache.Internals.Implementations;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;

namespace NPC_Plugin_Chooser_2.BackEnd;

// Record lookups across a mod with many plugins.
//
// TryGetRecordFromMods asks each of the mod's plugins in turn, and each ask goes through
// TryAddPluginToCaches: a File.Exists per folder, two path normalizations and a lock, before
// the link cache is consulted at all. For the usual mod (one to five plugins) that is nothing.
// For a merged output folder registered as one mod (several hundred plugins), a mugshot's few
// hundred record lookups each walk the whole list, mostly for vanilla records none of the
// plugins carries: tens of seconds per NPC, and worse through a mod manager's virtual file
// system, which intercepts every one of those file checks.
//
// A scope snapshot is the result of that per-plugin preparation for one (plugin list, folder
// list) pair: the link cache each plugin resolved to. While it is valid a lookup is one
// link-cache query per plugin and no file-system call per plugin.
public partial class RecordHandler
{
    /// <summary>Plugin lists shorter than this take the per-plugin path unchanged.</summary>
    internal const int ScopeSnapshotMinPlugins = 8;

    /// <summary>Snapshots kept at once. Each holds its plugins' link caches alive, so the set
    /// is dropped whole when it grows past this (a batch works through one mod at a time).</summary>
    private const int ScopeSnapshotMaxCount = 32;

    /// <summary>A snapshot older than this is rebuilt whatever the folders report: the backstop
    /// for a file system that does not update a directory's write time.</summary>
    private static readonly long ScopeSnapshotMaxAgeTicks = Stopwatch.Frequency * 10;

    /// <summary>Raised by every removal of a <see cref="_modLinkCaches"/> entry and every rebuild
    /// of a cache. A snapshot taken under an earlier value may hold a stale link cache. Repointing
    /// an entry to another file's existing cache does not raise it.</summary>
    private long _linkCacheGeneration;

    private readonly ConcurrentDictionary<ScopeKey, ScopeSnapshot> _scopeSnapshots = new();

    // Bound lock storage even when the user browses thousands of distinct scopes.
    // Only a cold or expired snapshot needs to take a lock.
    private readonly object[] _scopeBuildLocks = Enumerable.Range(0, ScopeSnapshotMaxCount)
        .Select(_ => new object()).ToArray();

    private void InvalidateScopeSnapshots()
    {
        Interlocked.Increment(ref _linkCacheGeneration);
        _scopeSnapshots.Clear();
    }

    /// <summary>The plugins in walk order and the folders in the order path resolution tries
    /// them (the last folder that has the file wins, so order is part of the identity).</summary>
    private readonly struct ScopeKey : IEquatable<ScopeKey>
    {
        public readonly ModKey[] Plugins;
        public readonly string[] Folders;
        private readonly int _hash;

        public ScopeKey(ModKey[] plugins, string[] folders)
        {
            Plugins = plugins;
            Folders = folders;
            var hash = new HashCode();
            foreach (var p in plugins) hash.Add(p);
            foreach (var f in folders) hash.Add(f, StringComparer.Ordinal);
            _hash = hash.ToHashCode();
        }

        public bool Equals(ScopeKey other)
        {
            if (_hash != other._hash || Plugins.Length != other.Plugins.Length ||
                Folders.Length != other.Folders.Length) return false;
            for (int i = 0; i < Plugins.Length; i++)
                if (Plugins[i] != other.Plugins[i]) return false;
            for (int i = 0; i < Folders.Length; i++)
                if (!string.Equals(Folders[i], other.Folders[i], StringComparison.Ordinal)) return false;
            return true;
        }

        public override bool Equals(object? obj) => obj is ScopeKey other && Equals(other);
        public override int GetHashCode() => _hash;
    }

    private sealed class ScopeSnapshot
    {
        /// <summary>Per plugin of the key, the link cache it resolved to; null when the plugin
        /// could not be loaded from the scope's folders or the data folder.</summary>
        public required ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>?[] Caches;
        public required long Generation;
        public required long BuiltAt;
        /// <summary>The directories whose contents decided each plugin's path, and their write
        /// times when the snapshot was taken. A plugin added to or removed from one of them
        /// changes its write time.</summary>
        public required string[] Directories;
        public required long[] DirectoryStamps;
    }

    private static long DirectoryStamp(string directory)
    {
        try { return Directory.GetLastWriteTimeUtc(directory).Ticks; }
        catch { return 0; }
    }

    private bool IsCurrent(ScopeSnapshot snapshot)
    {
        if (snapshot.Generation != Interlocked.Read(ref _linkCacheGeneration)) return false;
        if (Stopwatch.GetTimestamp() - snapshot.BuiltAt > ScopeSnapshotMaxAgeTicks) return false;
        for (int i = 0; i < snapshot.Directories.Length; i++)
            if (DirectoryStamp(snapshot.Directories[i]) != snapshot.DirectoryStamps[i]) return false;
        return true;
    }

    /// <summary>
    /// The link caches of <paramref name="plugins"/> as resolved against
    /// <paramref name="fallBackModFolderNames"/>, from a current snapshot or built now through
    /// <see cref="TryAddPluginToCaches"/> (which loads, and evicts a same-named plugin cached
    /// from another mod's folder, exactly as a per-plugin lookup would).
    /// </summary>
    private ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>?[] GetScopeLinkCaches(
        ModKey[] plugins, HashSet<string> fallBackModFolderNames)
    {
        var key = new ScopeKey(plugins, fallBackModFolderNames?.ToArray() ?? Array.Empty<string>());
        if (_scopeSnapshots.TryGetValue(key, out var existing) && IsCurrent(existing))
        {
            return existing.Caches;
        }

        lock (_scopeBuildLocks[(uint)key.GetHashCode() % _scopeBuildLocks.Length])
        {
            if (_scopeSnapshots.TryGetValue(key, out existing) && IsCurrent(existing))
                return existing.Caches;
            return BuildScopeLinkCaches(key, fallBackModFolderNames);
        }
    }

    private ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>?[] BuildScopeLinkCaches(
        ScopeKey key, HashSet<string>? fallBackModFolderNames)
    {
        PluginActivityLog.ScopeBuild();
        var plugins = key.Plugins;
        // Stamps are read before the plugins are resolved: a change that lands while this
        // builds leaves a stamp that no longer matches, and the next lookup rebuilds.
        var directories = new List<string>(key.Folders);
        string dataFolder = _environmentStateProvider.DataFolderPath.Path;
        if (!string.IsNullOrEmpty(dataFolder)) directories.Add(dataFolder);
        var stamps = new long[directories.Count];
        for (int i = 0; i < stamps.Length; i++) stamps[i] = DirectoryStamp(directories[i]);

        // Each slot is the cache this scope's folders resolve to, so another mod repointing the
        // shared entry changes nothing: keep the snapshot unless the generation moved.
        long generation = Interlocked.Read(ref _linkCacheGeneration);
        var caches = new ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>?[plugins.Length];
        for (int i = 0; i < plugins.Length; i++)
        {
            caches[i] = TryAddPluginToCaches(plugins[i], fallBackModFolderNames!, out var cache)
                ? cache
                : null;
        }
        if (Interlocked.Read(ref _linkCacheGeneration) != generation) return caches;

        if (_scopeSnapshots.Count >= ScopeSnapshotMaxCount) _scopeSnapshots.Clear();
        _scopeSnapshots[key] = new ScopeSnapshot
        {
            Caches = caches,
            Generation = generation,
            // A large cold scope may take longer than the expiry period to build.
            BuiltAt = Stopwatch.GetTimestamp(),
            Directories = directories.ToArray(),
            DirectoryStamps = stamps,
        };
        return caches;
    }

    /// <summary>
    /// The walk of <see cref="TryGetRecordFromMods"/> over a many-plugin list: the first plugin
    /// in <paramref name="toSearch"/> order whose link cache resolves the link. Same answer as
    /// asking each plugin through <see cref="TryGetRecordGetterFromMod"/> with no fallback.
    /// </summary>
    private bool TryResolveAcrossScope(IFormLinkGetter formLink, ModKey[] toSearch,
        HashSet<string> fallBackModFolderNames, out IMajorRecordGetter? record)
    {
        var caches = GetScopeLinkCaches(toSearch, fallBackModFolderNames);
        for (int i = 0; i < toSearch.Length; i++)
        {
            var cache = caches[i];
            if (cache != null && cache.TryResolve(formLink, out var found) && found is not null)
            {
                record = found;
                return true;
            }

            // A miss in the plugin that defines the FormKey may be the cold-ESL lazy-parse
            // case: the per-plugin path warms the plugin once and retries. After that one
            // attempt (either outcome) a miss here is a real one.
            if (formLink.FormKey.ModKey == toSearch[i] && !_warmedPlugins.ContainsKey(toSearch[i]) &&
                TryGetRecordGetterFromMod(formLink, toSearch[i], fallBackModFolderNames,
                    RecordLookupFallBack.None, out record) && record != null)
            {
                return true;
            }
        }

        record = null;
        return false;
    }
}
