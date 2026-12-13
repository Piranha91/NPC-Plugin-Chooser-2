using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

/// <summary>
/// Record lookups scoped to a mod with hundreds of plugins (a merged output folder such as
/// "ESLifier Output"). Every record a mugshot needs is looked up across the mod's whole plugin
/// list, and most of them (race, head parts, skin, outfit pieces) are vanilla records none of
/// those plugins carries, so the lookup walks the full list. Real plugin files through a real
/// PluginProvider, like <see cref="NPC_Plugin_Chooser_2.Tests.Unit.RecordHandlerOriginFamilyTests"/>.
/// </summary>
[Collection(DiscoveryMetricsCollection.Name)]
public class RecordLookupManyPluginsTests
{
    private const int PluginCount = 600;
    private const int Lookups = 300;

    private readonly ITestOutputHelper _output;
    public RecordLookupManyPluginsTests(ITestOutputHelper output) => _output = output;

    private static RecordHandler MakeHandler()
    {
        var settings = new Settings();
        var env = Reflect.Uninitialized<EnvironmentStateProvider>();
        Reflect.SetField(env, "SkyrimVersion", SkyrimRelease.SkyrimSE);
        return new RecordHandler(env, new PluginProvider(env, settings), settings);
    }

    private static ModKey PluginKey(int i) => ModKey.FromFileName($"Merged{i:D4}.esp");
    private static FormKey OwnNpc(int i) => new(PluginKey(i), 0x800);

    /// <summary>One folder of <see cref="PluginCount"/> plugins, each with one NPC of its own.
    /// Plugin 0 also overrides a Skyrim.esm NPC.</summary>
    private static (string Folder, List<ModKey> Keys, FormKey Overridden) BuildFolder(TempDir dir)
    {
        var overridden = FormKey.Factory("0FABC0:Skyrim.esm");
        var keys = new List<ModKey>(PluginCount);
        for (int i = 0; i < PluginCount; i++)
        {
            var mod = new SkyrimMod(PluginKey(i), SkyrimRelease.SkyrimSE);
            mod.Npcs.Add(new Npc(OwnNpc(i), SkyrimRelease.SkyrimSE) { EditorID = "Own" + i });
            if (i == 0) mod.Npcs.Add(new Npc(overridden, SkyrimRelease.SkyrimSE) { EditorID = "Override0" });
            mod.WriteToBinary(Path.Combine(dir.Path, PluginKey(i).FileName));
            keys.Add(PluginKey(i));
        }
        return (dir.Path, keys, overridden);
    }

    [Fact]
    public void ManyPluginMod_LookupsStayCorrectAndCheap()
    {
        using var dir = new TempDir("manyplugins");
        var (folder, keys, overridden) = BuildFolder(dir);
        var folders = new HashSet<string>(new[] { folder }, StringComparer.OrdinalIgnoreCase);
        var handler = MakeHandler();

        IMajorRecordGetter? Lookup(FormKey fk)
        {
            handler.TryGetRecordFromMods(fk.ToLinkGetter<INpcGetter>(), keys, folders,
                RecordHandler.RecordLookupFallBack.None, out var record, reverseOrder: true);
            return record;
        }

        // First pass opens every plugin: not what is measured.
        var cold = Stopwatch.StartNew();
        Lookup(FormKey.Factory("0AAAAA:Skyrim.esm")).Should().BeNull();
        cold.Stop();

        // A record no plugin carries: the full walk, as for a vanilla race or head part.
        var miss = Stopwatch.StartNew();
        for (int i = 0; i < Lookups; i++)
            Lookup(new FormKey(ModKey.FromFileName("Skyrim.esm"), (uint)(0x100000 + i))).Should().BeNull();
        miss.Stop();

        // A record only the FIRST plugin carries: the reverse walk reaches it last.
        var hit = Stopwatch.StartNew();
        for (int i = 0; i < Lookups; i++)
            Lookup(overridden)!.EditorID.Should().Be("Override0");
        hit.Stop();

        // Each plugin's own record, found in that plugin.
        for (int i = 0; i < PluginCount; i += 37)
            Lookup(OwnNpc(i))!.EditorID.Should().Be("Own" + i);

        _output.WriteLine($"{PluginCount} plugins: cold first lookup {cold.ElapsedMilliseconds} ms; " +
                          $"{Lookups} misses {miss.ElapsedMilliseconds} ms ({miss.Elapsed.TotalMilliseconds / Lookups:F2} ms each); " +
                          $"{Lookups} last-in-walk hits {hit.ElapsedMilliseconds} ms ({hit.Elapsed.TotalMilliseconds / Lookups:F2} ms each)");

        // Measured 2026-11-30 on the per-plugin path: 11.6 s for the misses, 14.9 s for the
        // hits. With the scope snapshot: 65 ms and 48 ms. The bound only catches a return to
        // a file-system call per plugin per lookup.
        miss.ElapsedMilliseconds.Should().BeLessThan(3000);
        hit.ElapsedMilliseconds.Should().BeLessThan(3000);
    }

    private static List<ModKey> WriteVariant(string folder, int count, string editorIdPrefix, int skip = -1)
    {
        Directory.CreateDirectory(folder);
        var keys = new List<ModKey>(count);
        for (int i = 0; i < count; i++)
        {
            keys.Add(PluginKey(i));
            if (i == skip) continue;
            var mod = new SkyrimMod(PluginKey(i), SkyrimRelease.SkyrimSE);
            mod.Npcs.Add(new Npc(OwnNpc(i), SkyrimRelease.SkyrimSE) { EditorID = editorIdPrefix + i });
            mod.WriteToBinary(Path.Combine(folder, PluginKey(i).FileName));
        }
        return keys;
    }

    private static string? EditorIdOf(RecordHandler handler, FormKey fk, List<ModKey> keys, string folder)
    {
        handler.TryGetRecordFromMods(fk.ToLinkGetter<INpcGetter>(), keys,
            new HashSet<string>(new[] { folder }, StringComparer.OrdinalIgnoreCase),
            RecordHandler.RecordLookupFallBack.None, out var record, reverseOrder: true);
        return record?.EditorID;
    }

    /// <summary>Two mods ship plugins with the same file names and different contents (the
    /// 2026-07 "Auri wig" shape). Each lookup must answer from its own mod's folder however the
    /// two are interleaved.</summary>
    [Fact]
    public void TwoModsSharingPluginNames_EachAnswersFromItsOwnFolder()
    {
        using var dir = new TempDir("manyplugins_twin");
        string folderA = Path.Combine(dir.Path, "A"), folderB = Path.Combine(dir.Path, "B");
        var keys = WriteVariant(folderA, 12, "A");
        WriteVariant(folderB, 12, "B");
        var handler = MakeHandler();

        for (int round = 0; round < 3; round++)
        {
            EditorIdOf(handler, OwnNpc(3), keys, folderA).Should().Be("A3");
            EditorIdOf(handler, OwnNpc(7), keys, folderA).Should().Be("A7");
            EditorIdOf(handler, OwnNpc(3), keys, folderB).Should().Be("B3");
            EditorIdOf(handler, OwnNpc(7), keys, folderB).Should().Be("B7");
        }
    }

    /// <summary>A plugin that is listed but not on disk takes part once its file appears. The
    /// late plugin overrides ANOTHER plugin's record: a lookup of its own record would reach it
    /// through the cold-ESL retry on the per-plugin path and prove nothing about the snapshot.</summary>
    [Fact]
    public void PluginAddedToFolderAfterFirstLookup_IsFound()
    {
        using var dir = new TempDir("manyplugins_added");
        var keys = WriteVariant(dir.Path, 12, "A", skip: 5);
        var handler = MakeHandler();

        // Plugin 5 comes before plugin 2 in the reverse walk, and is not there yet.
        EditorIdOf(handler, OwnNpc(2), keys, dir.Path).Should().Be("A2");

        var late = new SkyrimMod(PluginKey(5), SkyrimRelease.SkyrimSE);
        late.Npcs.Add(new Npc(OwnNpc(2), SkyrimRelease.SkyrimSE) { EditorID = "Late5OverridesA2" });
        late.WriteToBinary(Path.Combine(dir.Path, PluginKey(5).FileName));

        EditorIdOf(handler, OwnNpc(2), keys, dir.Path).Should().Be("Late5OverridesA2");
    }

    /// <summary>Clearing a mod's link caches (a rescan) drops what its lookups resolved to.</summary>
    [Fact]
    public void ClearLinkCachesFor_NextLookupReadsThePluginAgain()
    {
        using var dir = new TempDir("manyplugins_clear");
        var keys = WriteVariant(dir.Path, 12, "A");
        var handler = MakeHandler();
        EditorIdOf(handler, OwnNpc(2), keys, dir.Path).Should().Be("A2");

        handler.ClearLinkCachesFor(keys);

        Reflect.GetField<System.Collections.Concurrent.ConcurrentDictionary<ModKey,
                Mutagen.Bethesda.Plugins.Cache.Internals.Implementations.ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>>>(
                handler, "_modLinkCaches").Should().BeEmpty();
        EditorIdOf(handler, OwnNpc(2), keys, dir.Path).Should().Be("A2");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    public void ConcurrentSameNamedPlugins_UseTheRequestedFolder(int count)
    {
        using var dir = new TempDir("portrait-twins");
        var a = dir.Dir("A");
        var b = dir.Dir("B");
        var keys = WriteVariant(a, count, "A");
        WriteVariant(b, count, "B");
        var handler = MakeHandler();

        Parallel.For(0, 48, i =>
        {
            bool first = i % 2 == 0;
            EditorIdOf(handler, OwnNpc(0), keys, first ? a : b).Should().Be(first ? "A0" : "B0");
        });
    }

    // The same lookup runs in mesh resolution, FaceGen consistency and tile notices, sometimes
    // on multiple workers. Count actual overlay loads, independent of the machine's I/O speed.
    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    public void ParallelLookups_OpenEachPluginOnceUntilCleared(int count)
    {
        using var dir = new TempDir("portrait-lookups");
        var keys = WriteVariant(dir.Path, count, "A");
        var handler = MakeHandler();
        var unrelated = ModKey.FromFileName("Unrelated.esp");
        DiscoveryMetrics.Reset();
        DiscoveryMetrics.Enabled = true;
        try
        {
            // The first lookup is cold. Invalidate the many-plugin snapshot between rounds
            // without removing any of its own link caches (e.g. a different mod was refreshed).
            for (int round = 0; round < 4; round++)
            {
                handler.ClearLinkCachesFor(new[] { unrelated });
                Parallel.For(0, 8, i =>
                {
                    EditorIdOf(handler, OwnNpc(0), keys, dir.Path).Should().Be("A0");
                    EditorIdOf(handler, FormKey.Factory("0AAAAA:Skyrim.esm"), keys, dir.Path).Should().BeNull();
                });
            }
            long loads = DiscoveryMetrics.SnapshotCounters()["PluginLoads"];
            _output.WriteLine($"Plugins: {count}, lookups: 64, overlay loads: {loads}");
            loads.Should().Be(count);

            handler.ClearLinkCachesFor(keys);
            EditorIdOf(handler, OwnNpc(0), keys, dir.Path).Should().Be("A0");
            DiscoveryMetrics.SnapshotCounters()["PluginLoads"].Should().Be(2 * count);
        }
        finally
        {
            DiscoveryMetrics.Enabled = false;
            DiscoveryMetrics.Reset();
        }
    }

    [Fact]
    public void Logging_InspectsTheSamePluginAsTheLookup()
    {
        using var dir = new TempDir("portrait-log");
        var keys = WriteVariant(dir.Path, 1, "A");
        var handler = MakeHandler();
        using var session = new RenderLogCapture.Session(new StreamWriter(Stream.Null), null);
        using var capture = RenderLogCapture.Bind(session);
        DiscoveryMetrics.Reset();
        DiscoveryMetrics.Enabled = true;
        try
        {
            for (int i = 0; i < 10; i++)
                EditorIdOf(handler, OwnNpc(0), keys, dir.Path).Should().Be("A0");
            DiscoveryMetrics.SnapshotCounters()["PluginLoads"].Should().Be(1);
        }
        finally
        {
            DiscoveryMetrics.Enabled = false;
            DiscoveryMetrics.Reset();
        }
    }
}
