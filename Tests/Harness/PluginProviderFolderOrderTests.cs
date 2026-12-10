using System.IO;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

/// <summary>
/// One mod entry, two folders, one plugin name in both: the LAST folder's copy is the one read,
/// the same rule loose files follow. Found with a de-standalone follower conversion (2026-12-10)
/// whose folder ships a slimmed copy of the original's plugin under the original's name; with the
/// original folder listed first, the original's NPC record (and its custom skin) was read instead.
/// </summary>
public class PluginProviderFolderOrderTests
{
    private static async Task<(ModKey Key, string Path)> WritePlugin(TempDir tmp, string folder,
        string fileName, string npcEditorId)
    {
        var mod = MutagenFixtures.NewMod(fileName);
        MutagenFixtures.NewNpc(mod, editorId: npcEditorId);
        var path = tmp.Combine(folder, fileName);
        await mod.BeginWrite.ToPath(path).WithLoadOrderFromHeaderMasters().WithNoDataFolder().WriteAsync();
        return (mod.ModKey, path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SamePluginInTwoFolders_TheLastFolderWins(bool swapOrder)
    {
        using var tmp = new TempDir("folderorder");
        var (key, basePath) = await WritePlugin(tmp, "Base", "Shared.esp", "FromBase");
        var (_, overridePath) = await WritePlugin(tmp, "Override", "Shared.esp", "FromOverride");
        var baseFolder = Path.GetDirectoryName(basePath)!;
        var overrideFolder = Path.GetDirectoryName(overridePath)!;

        var folders = swapOrder
            ? new List<string> { overrideFolder, baseFolder }
            : new List<string> { baseFolder, overrideFolder };
        var expectedPath = swapOrder ? basePath : overridePath;
        var expectedEditorId = swapOrder ? "FromBase" : "FromOverride";

        using var provider = new PluginProvider(NpcChooserTestEnvironment.Invalid(), new Settings());

        provider.TryGetPlugin(key, folders.ToHashSet(), out var plugin, out var source).Should().BeTrue();
        source.Should().Be(expectedPath, "the later folder overrides the earlier one");
        plugin!.Npcs.Should().ContainSingle().Which.EditorID.Should().Be(expectedEditorId);

        var loaded = provider.LoadPlugins(new[] { key }, folders.ToHashSet(), out var loadedPaths);
        loadedPaths.Should().ContainSingle().Which.Should().Be(expectedPath);
        loaded.Should().ContainSingle().Which.Npcs.Should().ContainSingle()
            .Which.EditorID.Should().Be(expectedEditorId);
        provider.UnloadPlugins(loadedPaths);
    }
}
