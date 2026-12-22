using System.IO;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration.Memory;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

/// <summary>
/// Children of the First with a matching curated mugshot folder skipped master discovery.
/// Reproduce the same direct NPC -> head part link with two tiny plugins outside the load order.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class ResourceMasterDiscoveryTests(WpfStaFixture sta)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task MatchingPictures_ResolveDisabledMaster_EvenAfterACachedImport(bool installLater, bool upgrade) =>
        sta.RunOnStaAsync(async () =>
        {
            using var guard = new StaticStateGuard(immediateSchedulers: false);
            FrontendVmHarness.InstallStaMainThreadScheduler();
            using var tmp = new TempDir("resource-master");
            var settings = new Settings
            {
                ModsFolder = tmp.Dir("mods"),
                MugshotsFolder = tmp.Dir("pictures"),
                SkyrimRelease = SkyrimRelease.SkyrimSE,
                OutputPluginName = "TestOutput.esp",
                SuppressPopupWarnings = true
            };
            var pictures = tmp.Dir(@"pictures\Elves");
            var primary = tmp.Dir(@"mods\Elves");
            var resources = tmp.Dir(@"mods\Shared heads");
            var master = MutagenFixtures.NewMod("Shared");
            var head = MutagenFixtures.NewHeadPart(master, "SharedHead");
            var elves = MutagenFixtures.NewMod("ElfVisuals");
            var race = MutagenFixtures.NewRace(elves, "ElfRace");
            race.Flags |= Race.Flag.FaceGenHead;
            var donor = MutagenFixtures.NewNpc(elves, "ElfDonor", race: race);
            donor.HeadParts.Add(new FormLink<IHeadPartGetter>(head.FormKey));
            elves.WriteToBinary(Path.Combine(primary, elves.ModKey.FileName));
            tmp.WriteText($@"mods\Elves\meshes\actors\character\facegendata\facegeom\ElfVisuals.esp\{donor.FormKey.ID:X8}.nif", "");
            void Install() => master.WriteToBinary(Path.Combine(resources, master.ModKey.FileName));
            if (!installLater) Install();

            if (upgrade && !installLater)
            {
                // 2.2.8 rejected the overhaul before the user installed its missing resource pack.
                settings.ProgramVersion = "2.2.8";
                settings.CachedNonAppearanceMods[primary] = "Missing master";
                settings.CachedMissingMasterMods[primary] = new() { master.ModKey.FileName.String };
                await new UpdateHandler(settings).InitialCheckForUpdatesAndPatch();
            }

            var env = NpcChooserTestEnvironment.Invalid();
            using var harness = new FrontendVmHarness(env, settings);
            harness.Container.Resolve<VM_Settings>();
            env.UseInMemoryLoadOrderForTest(new LoadOrder<IModListingGetter<ISkyrimModGetter>>());
            Reflect.SetField(env, "DataFolderPath", new Noggog.DirectoryPath(tmp.Dir("Data")));
            var mods = harness.ModsVm;
            VM_ModSetting Entry() => mods.AllModSettings.Single(v => v.DisplayName == "Elves");
            bool Resolves() => Reflect.Invoke<bool>(harness.NpcSelectionBar,
                "CandidateAppearanceDependenciesAreResolvable", donor.FormKey, Entry(), null);

            await mods.PopulateModSettingsAsync(null);
            if (installLater)
            {
                Entry().CorrespondingModKeys.Should().Equal(elves.ModKey);
                Entry().LastKnownState.Should().NotBeNull();
                Resolves().Should().BeFalse("a missing master must still fail batch screening");
                mods.SaveModSettingsToModel();
                Install();
                if (upgrade)
                {
                    // 2.2.8 saved the mod but missed its resource. The unchanged analysis snapshot
                    // must not prevent startup from finding the resource without a manual refresh.
                    settings.ProgramVersion = "2.2.8";
                    var saved = settings.ModSettings.Single(m => m.DisplayName == "Elves");
                    saved.CopyAssets = false;
                    await new UpdateHandler(settings).InitialCheckForUpdatesAndPatch();
                    saved.LastKnownState.Should().NotBeNull();
                }
                await mods.PopulateModSettingsAsync(null);
            }

            void Verify()
            {
                var vm = Entry();
                vm.MugShotFolderPaths.Should().Equal(pictures);
                if (upgrade && installLater) vm.CopyAssets.Should().BeFalse();
                vm.CorrespondingFolderPaths.Should().Equal(resources, primary);
                vm.CorrespondingModKeys.Should().Equal(master.ModKey, elves.ModKey);
                vm.ResourceOnlyModKeys.Should().BeEquivalentTo(new[] { master.ModKey });
                vm.NpcFormKeys.Should().Contain(donor.FormKey);
                Resolves().Should().BeTrue();
            }

            Verify();
            Entry().LastKnownState!.PluginSnapshots.Should().HaveCount(2);
            mods.SaveModSettingsToModel();
            await mods.PopulateModSettingsAsync(null);
            Verify();
            (await mods.RefreshSingleModSettingAsync(Entry())).Success.Should().BeTrue();
            Verify();
        });

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public Task SavedEntry_DoesNotAdoptActiveMaster_NpcSource_OrOwnOutput(
        bool active, bool suppliesNpcs, bool ownOutput) =>
        sta.RunOnStaAsync(async () =>
        {
            using var guard = new StaticStateGuard(immediateSchedulers: false);
            FrontendVmHarness.InstallStaMainThreadScheduler();
            using var tmp = new TempDir("excluded-master");
            var primary = tmp.Dir(@"mods\Elves");
            var resources = tmp.Dir(@"mods\Shared heads");
            var master = MutagenFixtures.NewMod("Shared");
            var head = MutagenFixtures.NewHeadPart(master, "SharedHead");
            if (suppliesNpcs) MutagenFixtures.NewNpc(master, "OriginalNpc");
            if (ownOutput) tmp.WriteText(@"mods\Shared heads\NPC_Token.json", "{}");
            master.WriteToBinary(Path.Combine(resources, master.ModKey.FileName));
            var elves = MutagenFixtures.NewMod("ElfVisuals");
            var donor = MutagenFixtures.NewNpc(elves, "ElfDonor");
            donor.HeadParts.Add(new FormLink<IHeadPartGetter>(head.FormKey));
            elves.WriteToBinary(Path.Combine(primary, elves.ModKey.FileName));

            var settings = new Settings
            {
                ModsFolder = tmp.Dir("mods"),
                SkyrimRelease = SkyrimRelease.SkyrimSE,
                OutputPluginName = "TestOutput.esp",
                SuppressPopupWarnings = true,
                ModSettings = new List<ModSetting>
                {
                    new() { DisplayName = "Elves", CorrespondingModKeys = new() { elves.ModKey },
                        CorrespondingFolderPaths = new() { primary } }
                }
            };
            var env = NpcChooserTestEnvironment.Invalid();
            using var harness = new FrontendVmHarness(env, settings);
            harness.Container.Resolve<VM_Settings>();
            var order = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
            if (active) order.Add(new ModListing<ISkyrimModGetter>(master, enabled: true));
            env.UseInMemoryLoadOrderForTest(order);
            Reflect.SetField(env, "DataFolderPath", new Noggog.DirectoryPath(tmp.Dir("Data")));
            await harness.ModsVm.PopulateModSettingsAsync(null);
            var entry = harness.ModsVm.AllModSettings.Single(v => v.DisplayName == "Elves");
            entry.CorrespondingFolderPaths.Should().Equal(primary);
            entry.CorrespondingModKeys.Should().Equal(elves.ModKey);
        });
}
