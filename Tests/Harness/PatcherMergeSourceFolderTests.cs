using System.IO;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

/// <summary>
/// Two installed mods can hold different plugins under one file name (an old and a new version of a
/// face pack, or a loose copy in another mod's folder). The patcher must read the selected mod's own
/// file: if the other one lacks the NPC, the output gets the base game's head parts next to the mod's
/// face mesh. A resource plugin that only the other mod has must still be found.
/// </summary>
public class PatcherMergeSourceFolderTests
{
    [Fact]
    public void PluginNameSharedByTwoMods_ResolvesToTheSelectedModsOwnFile()
    {
        var root = Directory.CreateTempSubdirectory("npc2-same-name-").FullName;
        try
        {
            var faces = ModKey.FromFileName("Faces.esp");
            var resource = ModKey.FromFileName("Resource.esp");
            var ownBase = Directory.CreateDirectory(Path.Combine(root, "Faces 2.0")).FullName;
            var ownUpdate = Directory.CreateDirectory(Path.Combine(root, "Faces 2.0 update")).FullName;
            var other = Directory.CreateDirectory(Path.Combine(root, "Faces 1.0")).FullName;
            foreach (var folder in new[] { ownBase, ownUpdate, other })
                File.WriteAllText(Path.Combine(folder, "Faces.esp"), "");
            File.WriteAllText(Path.Combine(other, "Resource.esp"), "");

            var patcher = Reflect.Uninitialized<Patcher>();
            Reflect.SetField(patcher, "_ownerFolderPathsByPlugin", new Dictionary<ModKey, List<string>>
            {
                [faces] = new() { ownBase, ownUpdate, other },
                [resource] = new() { other }
            });

            var folders = Reflect.Invoke<HashSet<string>>(patcher, "BuildMergeSourceFolderPaths",
                new HashSet<string> { ownBase, ownUpdate }, new[] { faces, resource })!;

            var provider = Reflect.Uninitialized<PluginProvider>();
            provider.ResolvePluginPath(faces, folders).Should().Be(Path.Combine(ownUpdate, "Faces.esp"));
            provider.ResolvePluginPath(resource, folders).Should().Be(Path.Combine(other, "Resource.esp"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
