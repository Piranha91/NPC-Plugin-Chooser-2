using System.IO;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration.Memory;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

/// <summary>
/// <see cref="VM_ModSetting.CheckMergeInSuitability"/> on a mod that already carries a verdict.
/// A base-mod verdict used to be permanent: a later run that found an appearance replacer did
/// nothing, so a verdict reached once (a Toccata de-standalone entry judged while its folders were
/// in flux, 2026-12-10) kept Merge Dependencies off through every refresh. The verdict is withdrawn
/// now when the plugins no longer support it, and a choice the user made without one is left alone.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class MergeInVerdictRefreshTests
{
    private const string StaleTooltip = "N.P.C. has determined that Probe doesn't look like an NPC appearance replacer";

    private readonly WpfStaFixture _sta;
    public MergeInVerdictRefreshTests(WpfStaFixture sta) => _sta = sta;

    /// <summary>One plugin in its own folder. A replacer overrides one Skyrim.esm NPC and carries
    /// a head part; a base mod adds an NPC of its own and nothing that overrides.</summary>
    private static (string Folder, ModKey Key) WritePlugin(TempDir tmp, bool replacer)
    {
        var key = ModKey.FromFileName("Probe.esp");
        var mod = new SkyrimMod(key, SkyrimRelease.SkyrimSE);
        if (replacer)
        {
            mod.Npcs.Add(new Npc(FormKey.Factory("01326A:Skyrim.esm"), SkyrimRelease.SkyrimSE) { EditorID = "Overridden" });
            MutagenFixtures.NewHeadPart(mod, "ProbeHead");
        }
        else
        {
            mod.Npcs.Add(new Npc(new FormKey(key, 0x800), SkyrimRelease.SkyrimSE) { EditorID = "OwnNpc" });
        }

        var folder = tmp.Combine("Probe");
        Directory.CreateDirectory(folder);
        mod.WriteToBinary(Path.Combine(folder, key.FileName));
        return (folder, key);
    }

    private Task Run(bool replacer, ModSetting model, Action<VM_ModSetting> assert) =>
        _sta.RunOnStaAsync(() =>
        {
            using var guard = new StaticStateGuard(immediateSchedulers: true);
            using var tmp = new TempDir("mergeverdict");
            var (folder, key) = WritePlugin(tmp, replacer);
            model.DisplayName = "Probe";
            model.CorrespondingFolderPaths = new List<string> { folder };
            model.CorrespondingModKeys = new List<ModKey> { key };

            using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(),
                new Settings { SkyrimRelease = SkyrimRelease.SkyrimSE });
            var factory = harness.Container.Resolve<VM_ModSetting.FromModelFactory>();
            var vm = factory(model, harness.ModsVm);

            vm.CheckMergeInSuitability(null);
            assert(vm);
        });

    [Fact]
    public Task StaleBaseModVerdict_OnAReplacer_IsWithdrawn() =>
        Run(replacer: true,
            new ModSetting { MergeInDependencyRecords = false, HasAlteredMergeLogic = true, MergeInToolTip = StaleTooltip },
            vm =>
            {
                vm.MergeInDependencyRecords.Should().BeTrue("the plugins now classify as an appearance replacer");
                vm.HasAlteredMergeLogic.Should().BeFalse("the verdict no longer holds, so the label is no longer marked");
                vm.MergeInToolTip.Should().Be(ModSetting.DefaultMergeInTooltip);
            });

    [Fact]
    public Task BaseModVerdict_OnABaseMod_Stays() =>
        Run(replacer: false,
            new ModSetting { MergeInDependencyRecords = false, HasAlteredMergeLogic = true, MergeInToolTip = StaleTooltip },
            vm =>
            {
                vm.MergeInDependencyRecords.Should().BeFalse();
                vm.HasAlteredMergeLogic.Should().BeTrue();
                vm.MergeInToolTip.Should().StartWith("N.P.C. has determined that Probe doesn't look like");
            });

    [Fact]
    public Task UsersOwnUntick_OnAReplacer_IsLeftAlone() =>
        Run(replacer: true,
            new ModSetting { MergeInDependencyRecords = false, HasAlteredMergeLogic = false },
            vm =>
            {
                vm.MergeInDependencyRecords.Should().BeFalse("no verdict was ever made; the user unticked it");
                vm.HasAlteredMergeLogic.Should().BeFalse();
            });
}
