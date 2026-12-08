using System.IO;
using System.Linq;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration.Memory;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;
using Xunit.Abstractions;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

/// <summary>
/// FaceGen Analysis on a plugin-free mod (loose FaceGen for another plugin's NPCs, no plugin of its
/// own — Botox, Female NPC Beautification, Fresh Faces). Such an entry has an empty
/// <c>CorrespondingModKeys</c>; <see cref="PortraitCreator.FindNpcNifPath"/> called <c>.Last()</c> on
/// it, threw, and <see cref="FaceGenAnalysisCache.Get"/> swallowed the throw as "no NIF", so those
/// tiles never got an overlay (Nexus bug report, 2.2.8). Both tests run over an Invalid environment:
/// with no link cache the template hop passes the key through, and a loose NIF never reaches the BSA
/// branch, so no Skyrim install is needed.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class PluginFreeFaceGenAnalysisTests
{
    private const string FreshFacesFolder = @"S:\Skyrim NPC Selection\mods\Fresh Faces - SSE";

    private readonly WpfStaFixture _sta;
    private readonly ITestOutputHelper _out;

    public PluginFreeFaceGenAnalysisTests(WpfStaFixture sta, ITestOutputHelper output)
    {
        _sta = sta;
        _out = output;
    }

    private static VM_ModSetting BuildPluginFreeEntry(FrontendVmHarness harness, string folder, FormKey npc)
    {
        var model = new ModSetting
        {
            DisplayName = "Plugin-Free Probe",
            CorrespondingFolderPaths = new() { folder },
            IsFaceGenOnlyEntry = true,
        };
        model.FaceGenOnlyNpcFormKeys.Add(npc);
        var vm = harness.Container.Resolve<VM_ModSetting.FromModelFactory>()(model, harness.ModsVm);
        vm.CorrespondingModKeys.Should().BeEmpty("the probe models a mod that ships no plugin");
        return vm;
    }

    [Fact]
    public async Task FindNpcNifPath_FindsLooseFaceGen_InAModWithNoPlugin()
    {
        var npc = FormKey.Factory("013BA1:Skyrim.esm");
        var root = Path.Combine(Path.GetTempPath(), "npc2-pluginfree-" + Guid.NewGuid().ToString("N"));
        var nif = Path.Combine(root, "Meshes", "actors", "character", "facegendata", "facegeom",
            "Skyrim.esm", "00013BA1.nif");
        Directory.CreateDirectory(Path.GetDirectoryName(nif)!);
        File.WriteAllBytes(nif, new byte[] { 0 });

        try
        {
            await _sta.RunOnStaAsync(async () =>
            {
                using var _ = new StaticStateGuard(immediateSchedulers: false);
                FrontendVmHarness.InstallStaMainThreadScheduler();
                using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(),
                    new Settings { SkyrimRelease = SkyrimRelease.SkyrimSE });

                var vm = BuildPluginFreeEntry(harness, root, npc);
                var path = await harness.Container.Resolve<PortraitCreator>().FindNpcNifPath(npc, vm);

                path.Should().Be(nif, "the mod's loose FaceGen is the NIF to analyse, plugin or not");
            });
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* temp */ }
        }
    }

    /// <summary>Real-data check against an installed plugin-free mod; skips without it.</summary>
    [Fact]
    public async Task FaceGenAnalysis_ReturnsStats_ForRealPluginFreeMod()
    {
        var facegeom = Path.Combine(FreshFacesFolder, "meshes", "actors", "character", "facegendata",
            "facegeom", "Skyrim.esm");
        var nif = Directory.Exists(facegeom)
            ? Directory.EnumerateFiles(facegeom, "*.nif", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive })
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
            : null;
        if (nif == null)
        {
            _out.WriteLine("SKIPPED: Fresh Faces - SSE is not installed at " + FreshFacesFolder);
            return;
        }

        var npc = FormKey.Factory(Path.GetFileNameWithoutExtension(nif).Substring(2) + ":Skyrim.esm");

        await _sta.RunOnStaAsync(() =>
        {
            using var _ = new StaticStateGuard(immediateSchedulers: false);
            FrontendVmHarness.InstallStaMainThreadScheduler();
            using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(),
                new Settings { SkyrimRelease = SkyrimRelease.SkyrimSE });

            var vm = BuildPluginFreeEntry(harness, FreshFacesFolder, npc);
            var stats = harness.Container.Resolve<FaceGenAnalysisCache>().Get(vm, npc, measureGeometry: true);

            _out.WriteLine($"{npc} <- {nif}: {stats}");
            stats.Should().NotBeNull("a plugin-free mod's loose FaceGen must be analysed");
            stats!.Value.LoadOk.Should().BeTrue();
            stats.Value.TotalTriangles.Should().BeGreaterThan(0);
            stats.Value.FileSizeBytes.Should().Be(new FileInfo(nif).Length);
            return Task.CompletedTask;
        });
    }
}
