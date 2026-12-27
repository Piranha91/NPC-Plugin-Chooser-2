using System.Collections.ObjectModel;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

[Collection(NpcChooserIntegrationCollection.Name)]
public class NpcAppearanceModSearchTests(WpfStaFixture sta)
{
    [Fact]
    public Task SingleOptionModAddedNpc_IsAlwaysAvailableAsAShareTarget() => sta.RunOnStaAsync(() =>
    {
        var npc = Entry("000801:NewFollower.esp", "New Follower");
        var bar = MakeBar(new Settings(), npc);
        Reflect.SetField(bar, "ShowSingleOptionNpcs", false);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Should().BeEmpty();

        using var picker = new VM_NpcShareTargetSelector(bar.AllNpcs, MutagenFixtures.Fk("000802:Faces.esp"));
        picker.FilteredNpcs.Should().ContainSingle().Which.Should().BeSameAs(npc);

        Reflect.SetField(bar, "ShowSingleOptionNpcs", true);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Should().ContainSingle().Which.Should().BeSameAs(npc);
    });

    [Fact]
    public Task InAppearanceMod_FindsSkyPatcherRecipientWhenSingleOptionDonorIsHidden() => sta.RunOnStaAsync(() =>
    {
        const string modName = "【NPC美化】SOGS-NPCs Overhaul - SkyPatcher";
        var donor = Entry("000BA9:SOGS.esp", modName);
        var recipient = Entry("01325C:Skyrim.esm", "Base Game");
        var settings = new Settings();
        settings.CachedSkyPatcherTemplates.Add(donor.NpcFormKey);
        settings.GuestAppearances[recipient.NpcFormKey] = [(modName, donor.NpcFormKey, "Donor")];
        var bar = MakeBar(settings, donor, recipient);
        var row = new VM_NpcFilterRow(NpcSearchType.InAppearanceMod, _ => null) { SearchText = "sogs" };
        bar.FilterRows.Add(row);

        // The reported combination hides the single-option donor even with templates enabled.
        Reflect.SetField(bar, "ShowSingleOptionNpcs", false);
        Reflect.SetField(bar, "ShowSkyPatcherTemplates", true);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Select(npc => npc.NpcFormKey).Should().Equal(recipient.NpcFormKey);

        Reflect.SetField(bar, "ShowSingleOptionNpcs", true);
        Reflect.SetField(bar, "ShowSkyPatcherTemplates", false);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Select(npc => npc.NpcFormKey).Should().Equal(recipient.NpcFormKey);

        Reflect.SetField(bar, "ShowSkyPatcherTemplates", true);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Select(npc => npc.NpcFormKey).Should()
            .BeEquivalentTo(new[] { donor.NpcFormKey, recipient.NpcFormKey });

        row.Kind = NpcFilterKind.For(NpcSearchType.ChosenInMod);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Should().BeEmpty("the guest is available but has not been selected");
    });

    [Fact]
    public Task InAppearanceMod_SuggestsModsAvailableOnlyThroughGuests() => sta.RunOnStaAsync(() =>
    {
        var recipient = Entry("01325C:Skyrim.esm", "Base Game");
        var settings = new Settings();
        settings.GuestAppearances[recipient.NpcFormKey] = [("Guest mod", MutagenFixtures.Fk("000BA9:Guest.esp"), "Donor")];
        var bar = MakeBar(settings, recipient);

        var options = Reflect.Invoke<Func<IEnumerable<string?>>>(bar, "GetSearchOptions", NpcSearchType.InAppearanceMod);
        options!().Should().Contain("Guest mod");
    });

    // Exercise the real visibility and search predicates without loading a game environment.
    private static VM_NpcSelectionBar MakeBar(Settings settings, params VM_NpcsMenuSelection[] npcs)
    {
        var mods = Reflect.Uninitialized<VM_Mods>();
        Reflect.SetField(mods, "_allModSettingsInternal", npcs.SelectMany(npc => npc.AppearanceMods).ToList());
        var bar = Reflect.Uninitialized<VM_NpcSelectionBar>();
        Reflect.SetField(bar, "_settings", settings);
        Reflect.SetField(bar, "_lazyModsVm", new Lazy<VM_Mods>(() => mods));
        Reflect.SetField(bar, "_consistencyProvider", new NpcConsistencyProvider(settings, new Lazy<VM_Settings>(() => null!)));
        Reflect.SetField(bar, "_hiddenModNames", new HashSet<string>());
        Reflect.SetField(bar, "_hiddenModsPerNpc", new Dictionary<FormKey, HashSet<string>>());
        Reflect.SetField(bar, "_downloadedMugshotData", new Dictionary<FormKey, List<(string, string)>>());
        Reflect.SetField(bar, "AllNpcs", npcs.ToList());
        Reflect.SetField(bar, "FilteredNpcs", new ObservableCollection<VM_NpcsMenuSelection>());
        Reflect.SetField(bar, "FilterRows", new ObservableCollection<VM_NpcFilterRow>());
        return bar;
    }

    private static VM_NpcsMenuSelection Entry(string key, string modName)
    {
        var mod = Reflect.Uninitialized<VM_ModSetting>();
        Reflect.SetField(mod, "DisplayName", modName);
        Reflect.SetField(mod, "CorrespondingFolderPaths", new ObservableCollection<string> { modName });
        var npc = Reflect.Uninitialized<VM_NpcsMenuSelection>();
        Reflect.SetField(npc, "NpcFormKey", MutagenFixtures.Fk(key));
        mod.NpcFormKeysToDisplayName = new() { [npc.NpcFormKey] = key };
        Reflect.SetField(npc, "AppearanceMods", new ObservableCollection<VM_ModSetting> { mod });
        npc.IsInLoadOrder = true;
        return npc;
    }
}
