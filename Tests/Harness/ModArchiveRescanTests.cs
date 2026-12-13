using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

/// <summary>
/// Tiles of one mod share one archive scan (each scan re-reads the load order once per folder),
/// and an archive added mid-session is still found.
/// </summary>
public class ModArchiveRescanTests
{
    [Fact]
    public async Task RepeatedLookups_ScanOnce_AndArchiveAddedLaterIsFound()
    {
        using var dir = new TempDir("mod_archive_rescan");
        var key = ModKey.FromFileName("Mod1.esp");
        var folders = Enumerable.Range(0, 3).Select(i => dir.Dir($"Folder{i}")).ToList();
        BsaFixtureWriter.WriteFiles(Path.Combine(folders[0], "Mod1.bsa"), new[] { @"meshes\first\a.nif" });
        var mod = new ModSetting
        {
            DisplayName = "Mod With Folders", CorrespondingModKeys = new() { key },
            CorrespondingFolderPaths = new List<string>(folders),
        };
        var handler = new BsaHandler(NpcChooserTestEnvironment.Invalid());

        // A page of twelve tiles of this mod, loading at once, then twenty more one by one.
        await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => Task.Run(() => handler.AddMissingModToCache(mod, GameRelease.SkyrimSE))));
        for (int i = 0; i < 20; i++) await handler.AddMissingModToCache(mod, GameRelease.SkyrimSE);
        handler.ModScopeScans.Should().Be(1);
        handler.FileExistsInArchiveAtFolder(@"meshes\first\a.nif", key, folders[0], out _).Should().BeTrue();

        // The user adds an archive to one of the mod's folders while NPC2 runs.
        BsaFixtureWriter.WriteFiles(Path.Combine(folders[2], "Mod1 - Textures.bsa"), new[] { @"textures\later\b.dds" });
        await handler.AddMissingModToCache(mod, GameRelease.SkyrimSE);
        handler.FileExistsInArchiveAtFolder(@"textures\later\b.dds", key, folders[2], out _).Should().BeTrue();
    }
}
