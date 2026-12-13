using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

/// <summary>
/// Archive discovery for a mod registered with hundreds of plugins AND many folders (a merged
/// output such as "ESLifier Output", which keeps the folders of the mods it was built from).
/// <see cref="BsaHandler.GetBsaPathsForPluginsInDirs"/> asks "which archives does this plugin
/// own in this folder" for every plugin-folder pair; measured on a user's install 2026-12-01,
/// 532 plugins x 161 folders took 263 s per pass, and the start-up walk makes two passes.
/// Archives are matched by file NAME only, so empty stub files are enough here.
/// </summary>
[Collection(TimedTestsCollection.Name)]
public class ArchiveDiscoveryManyPluginsTests
{
    private readonly ITestOutputHelper _output;
    public ArchiveDiscoveryManyPluginsTests(ITestOutputHelper output) => _output = output;

    private static BsaHandler MakeHandler() => new(NpcChooserTestEnvironment.Invalid());
    private static ModKey Mk(string fileName) => ModKey.FromFileName(fileName);

    /// <summary>What the lookup answered before plugin lists were batched: one
    /// <see cref="BsaHandler.GetBsaPathsForPluginInDir"/> per plugin-folder pair.</summary>
    private static Dictionary<ModKey, HashSet<string>> PerPairReference(BsaHandler handler,
        IReadOnlyList<ModKey> keys, IReadOnlyList<string> folders)
    {
        var expected = new Dictionary<ModKey, HashSet<string>>();
        foreach (var key in keys.Distinct())
        {
            var set = new HashSet<string>();
            foreach (var folder in folders)
                set.UnionWith(handler.GetBsaPathsForPluginInDir(key, folder, GameRelease.SkyrimSE));
            expected.Add(key, set);
        }
        return expected;
    }

    private static void AssertSameAnswer(Dictionary<ModKey, HashSet<string>> actual,
        Dictionary<ModKey, HashSet<string>> expected)
    {
        actual.Keys.Should().BeEquivalentTo(expected.Keys);
        foreach (var (key, paths) in expected)
        {
            // Ordinal: these strings key the archive index and the reader cache.
            actual[key].OrderBy(p => p, StringComparer.Ordinal).Should()
                .Equal(paths.OrderBy(p => p, StringComparer.Ordinal), $"archives of {key.FileName}");
        }
    }

    [Fact]
    public void ManyPluginsManyFolders_DiscoveryStaysCheap()
    {
        const int pluginCount = 300, folderCount = 80;
        using var dir = new TempDir("archive_discovery_many");
        var keys = Enumerable.Range(0, pluginCount).Select(i => Mk($"Merged{i:D4}.esp")).ToList();
        var folders = new List<string>(folderCount);
        var owned = new Dictionary<ModKey, HashSet<string>>();
        for (int f = 0; f < folderCount; f++)
        {
            string folder = dir.Dir($"Mod{f:D3}");
            folders.Add(folder);
            dir.WriteText(Path.Combine($"Mod{f:D3}", "readme.txt"), "");
            // Every fifth folder ships archives for one plugin: a main archive, and for every
            // tenth folder a textures archive beside it.
            if (f % 5 != 0) continue;
            var key = keys[f];
            var set = owned[key] = new HashSet<string>();
            set.Add(dir.WriteText(Path.Combine($"Mod{f:D3}", $"Merged{f:D4}.bsa"), ""));
            if (f % 10 == 0)
                set.Add(dir.WriteText(Path.Combine($"Mod{f:D3}", $"Merged{f:D4} - Textures.bsa"), ""));
        }

        var handler = MakeHandler();
        var sw = Stopwatch.StartNew();
        var found = handler.GetBsaPathsForPluginsInDirs(keys, folders, GameRelease.SkyrimSE);
        sw.Stop();

        _output.WriteLine($"{pluginCount} plugins x {folderCount} folders " +
                          $"({pluginCount * folderCount} plugin-folder pairs): {sw.ElapsedMilliseconds} ms");

        found.Should().HaveCount(pluginCount);
        foreach (var key in keys)
        {
            found[key].Should().BeEquivalentTo(owned.TryGetValue(key, out var set) ? set : new HashSet<string>(),
                $"archives of {key.FileName}");
        }

        // Measured 2026-12-01 on the development machine with one query per plugin-folder
        // pair: 7.2 s (the user's install was ten times slower per query). The bound only
        // catches a return to that shape.
        sw.ElapsedMilliseconds.Should().BeLessThan(2000);
    }

    /// <summary>The batched lookup must give exactly the per-pair answer, path strings
    /// included, across the naming cases the matching rules distinguish.</summary>
    [Fact]
    public void BatchedLookup_MatchesPerPairLookup()
    {
        using var dir = new TempDir("archive_discovery_same");
        string a = dir.Dir("A"), b = dir.Dir("B"), c = dir.Dir("C"), empty = dir.Dir("Empty");

        // A: a plugin with a main archive only; one with main + textures; an unrelated archive.
        dir.WriteText(@"A\Solo.bsa", "");
        dir.WriteText(@"A\Pair.bsa", "");
        dir.WriteText(@"A\Pair - Textures.bsa", "");
        dir.WriteText(@"A\Nobody.bsa", "");
        // B: the same plugin name as in A (two mods shipping one plugin name); a textures-only
        // archive; an upper-case extension; an archive one folder down (not a top-level file).
        dir.WriteText(@"B\Solo.bsa", "");
        dir.WriteText(@"B\TexOnly - Textures.bsa", "");
        dir.WriteText(@"B\Upper.BSA", "");
        dir.WriteText(@"B\Nested\Solo.bsa", "");
        // C: names that only look related. "Foo Bar.bsa" is not Foo's; "Foo - A - B.bsa" is
        // "Foo - A"'s; a plugin whose own name contains the " - " separator; a vanilla archive
        // name of the kind the game's INI lists.
        dir.WriteText(@"C\Foo.bsa", "");
        dir.WriteText(@"C\Foo Bar.bsa", "");
        dir.WriteText(@"C\Foo - A - B.bsa", "");
        dir.WriteText(@"C\Dash - Name.bsa", "");
        dir.WriteText(@"C\Skyrim - Misc.bsa", "");
        dir.WriteText(@"C\notanarchive.bsa.txt", "");

        var keys = new[]
        {
            "Solo.esp", "Pair.esp", "Nobody.esm", "TexOnly.esp", "Upper.esl", "Foo.esp", "Foo Bar.esp",
            "Foo - A.esp", "Dash - Name.esp", "Skyrim.esm", "Absent.esp", "Solo.esp",
        }.Select(Mk).ToList();
        // Enough filler to take the batched path whatever its threshold is.
        keys.AddRange(Enumerable.Range(0, 40).Select(i => Mk($"Filler{i:D2}.esp")));

        var folders = new List<string>
        {
            a,
            b + Path.DirectorySeparatorChar,            // trailing separator
            c.Replace('\\', '/'),                       // forward slashes
            empty,
            Path.Combine(dir.Path, "DoesNotExist"),
            a.ToUpperInvariant(),                       // the same folder, spelled differently
        };

        var handler = MakeHandler();
        var expected = PerPairReference(handler, keys, folders);
        var actual = handler.GetBsaPathsForPluginsInDirs(keys, folders, GameRelease.SkyrimSE);

        AssertSameAnswer(actual, expected);

        // The reference itself must have found something, or the comparison proves nothing.
        // (No claim about what a plugin with no archive gets: a machine whose game INI lists
        // "Skyrim - Misc.bsa" returns folder C's copy for every plugin.)
        expected[Mk("Solo.esp")].Should().Contain(Path.Combine(a, "Solo.bsa"))
            .And.Contain(Path.Combine(b, "Solo.bsa"));
        expected[Mk("Solo.esp")].Should().NotContain(p => p.Contains("Nested"));
        expected[Mk("Pair.esp")].Should().HaveCountGreaterThanOrEqualTo(2);
        expected[Mk("Foo.esp")].Should().NotContain(p => p.EndsWith("Foo Bar.bsa"));
        _output.WriteLine(string.Join(Environment.NewLine, expected
            .Where(kv => !kv.Key.FileName.String.StartsWith("Filler"))
            .Select(kv => $"{kv.Key.FileName}: {string.Join(" | ", kv.Value.Select(Path.GetFileName))}")));
    }

    /// <summary>Each call reads the folders as they are now: an archive added between two
    /// calls is found by the second.</summary>
    [Fact]
    public void ArchiveAddedBetweenCalls_IsFound()
    {
        using var dir = new TempDir("archive_discovery_added");
        string folder = dir.Dir("A");
        var keys = Enumerable.Range(0, 40).Select(i => Mk($"Plugin{i:D2}.esp")).ToList();
        var folders = new List<string> { folder };
        var handler = MakeHandler();

        handler.GetBsaPathsForPluginsInDirs(keys, folders, GameRelease.SkyrimSE)[Mk("Plugin07.esp")]
            .Should().BeEmpty();

        string added = dir.WriteText(@"A\Plugin07.bsa", "");

        handler.GetBsaPathsForPluginsInDirs(keys, folders, GameRelease.SkyrimSE)[Mk("Plugin07.esp")]
            .Should().BeEquivalentTo(new[] { added });
    }
}

/// <summary>
/// Tests that assert a wall-clock bound. They run alone, after the parallel tests: alongside them
/// the 80-folder discovery above took 2.1 to 3.7 s against its own 0.5 s.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimedTestsCollection
{
    public const string Name = "TimedTests";
}
