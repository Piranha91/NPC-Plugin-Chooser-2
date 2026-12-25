using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Unit tests for the NPC Kind filter wiring in <see cref="VM_NpcSelectionBar"/>:
/// <see cref="VM_NpcSelectionBar.BuildNpcKindPredicate"/>, <c>ClearedSearchType</c>,
/// <c>AreAnyFiltersActive</c>, and <c>ApplyFilter</c> with Is/Is Not while building,
/// once ready, and across an environment update.
/// </summary>
public class NpcKindFilterTests
{
    private static VM_NpcsMenuSelection Entry(FormKey fk, bool inLoadOrder = true)
    {
        var vm = Reflect.Uninitialized<VM_NpcsMenuSelection>();
        Reflect.SetField(vm, "NpcFormKey", fk);
        Reflect.SetField(vm, "TreeGuides", Array.Empty<bool>());
        vm.IsInLoadOrder = inLoadOrder;
        return vm;
    }

    private static VM_NpcSelectionBar CreateBar(NpcKindIndex index, List<VM_NpcsMenuSelection> allNpcs)
    {
        var bar = Reflect.Uninitialized<VM_NpcSelectionBar>();
        Reflect.SetField(bar, "_settings", new Settings());
        Reflect.SetField(bar, "_npcKindIndex", index);
        Reflect.SetField(bar, "ShowSingleOptionNpcs", true);
        Reflect.SetField(bar, "ShowUnloadedNpcs", true);
        Reflect.SetField(bar, "ShowSkyPatcherTemplates", true);
        Reflect.SetField(bar, "AllNpcs", allNpcs);
        Reflect.SetField(bar, "FilteredNpcs", new ObservableCollection<VM_NpcsMenuSelection>());
        Reflect.SetField(bar, "SearchType1", NpcSearchType.NpcKind);
        Reflect.SetField(bar, "SelectedNpcKindFilter1", NpcKindFilterType.Follower);
        return bar;
    }

    [Fact]
    public void BuildNpcKindPredicate_WhenIndexNotReady_ReturnsNull()
    {
        VM_NpcSelectionBar.BuildNpcKindPredicate(NpcKindFilterType.Follower, null)
            .Should().BeNull("while sorting, the row must contribute no criterion even under IsNot");
    }

    [Fact]
    public void BuildNpcKindPredicate_MatchesEachKind_Any_AndUnloadedFallback()
    {
        var followerFk = MutagenFixtures.Fk("000801:A.esp");
        var templateFk = MutagenFixtures.Fk("000802:A.esp");
        var importantFk = MutagenFixtures.Fk("000803:A.esp");
        var unimportantFk = MutagenFixtures.Fk("000804:A.esp");
        var randomFk = MutagenFixtures.Fk("000805:A.esp");
        var notInGameFk = MutagenFixtures.Fk("000806:A.esp");
        var unloadedFk = MutagenFixtures.Fk("000807:Unloaded.esp");

        var kinds = new Dictionary<FormKey, NpcKind>
        {
            [followerFk] = NpcKind.Follower,
            [templateFk] = NpcKind.Template,
            [importantFk] = NpcKind.Important,
            [unimportantFk] = NpcKind.Unimportant,
            [randomFk] = NpcKind.Random,
            [notInGameFk] = NpcKind.NotInGame,
        };

        var entries = new[]
        {
            Entry(followerFk), Entry(templateFk), Entry(importantFk),
            Entry(unimportantFk), Entry(randomFk), Entry(notInGameFk), Entry(unloadedFk, inLoadOrder: false),
        };

        entries.Should().OnlyContain(e => VM_NpcSelectionBar.BuildNpcKindPredicate(NpcKindFilterType.Any, kinds)!(e));
        entries.Where(VM_NpcSelectionBar.BuildNpcKindPredicate(NpcKindFilterType.Follower, kinds)!)
            .Select(e => e.NpcFormKey).Should().Equal(followerFk);
        entries.Where(VM_NpcSelectionBar.BuildNpcKindPredicate(NpcKindFilterType.Template, kinds)!)
            .Select(e => e.NpcFormKey).Should().Equal(templateFk);
        entries.Where(VM_NpcSelectionBar.BuildNpcKindPredicate(NpcKindFilterType.Important, kinds)!)
            .Select(e => e.NpcFormKey).Should().Equal(importantFk);
        entries.Where(VM_NpcSelectionBar.BuildNpcKindPredicate(NpcKindFilterType.Unimportant, kinds)!)
            .Select(e => e.NpcFormKey).Should().Equal(unimportantFk);
        entries.Where(VM_NpcSelectionBar.BuildNpcKindPredicate(NpcKindFilterType.Random, kinds)!)
            .Select(e => e.NpcFormKey).Should().Equal(randomFk);
        entries.Where(VM_NpcSelectionBar.BuildNpcKindPredicate(NpcKindFilterType.NotInGame, kinds)!)
            .Select(e => e.NpcFormKey).Should().BeEquivalentTo(new[] { notInGameFk, unloadedFk });
    }

    [Fact]
    public void ClearedSearchType_KeepsNpcKind_LikeUniqueness()
    {
        Reflect.InvokeStatic<VM_NpcSelectionBar, NpcSearchType>(
                "ClearedSearchType", NpcSearchType.NpcKind, NpcSearchType.Name)
            .Should().Be(NpcSearchType.NpcKind,
                "NpcKindFilterType has an Any value, so clearing resets the value rather than the row type");
    }

    [Fact]
    public async Task ApplyFilter_NpcKind_SupportsIsAndIsNot_AndIsInactiveWhileIndexBuilds()
    {
        var mod = MutagenFixtures.NewMod("Filter.esp");
        var follower = MutagenFixtures.NewNpc(mod, "FollowerNpc", "Lydia");
        var rank = new RankPlacement { Rank = 0 };
        rank.Faction.SetTo(NpcKindClassifier.PotentialFollowerFaction);
        follower.Factions.Add(rank);
        NpcKindIndexTests.PlaceInInterior(mod, follower);

        var plain = MutagenFixtures.NewNpc(mod, "PlainNpc", "Citizen");
        NpcKindIndexTests.PlaceInInterior(mod, plain);

        var unloadedKey = MutagenFixtures.Fk("000999:NotLoaded.esp");

        using var releaseScan = new ManualResetEventSlim(false);
        bool armed = false;
        var gatedMod = NpcKindIndexTests.ModTestProxy.Wrap(mod, onMember: member =>
        {
            if (Volatile.Read(ref armed) && member == "get_Npcs")
                releaseScan.Wait(TimeSpan.FromSeconds(5));
        });

        var env = NpcKindIndexTests.EnvFor(gatedMod);
        using var index = new NpcKindIndex(env, resourcesDirectory: string.Empty);

        var bar = CreateBar(index, new List<VM_NpcsMenuSelection>
        {
            Entry(follower.FormKey, true),
            Entry(plain.FormKey, true),
            Entry(unloadedKey, false),
        });

        // While the index is building, both Is and IsNot keep every NPC visible.
        Volatile.Write(ref armed, true);
        Reflect.SetField(bar, "SearchInversion1", FilterInversionType.Is);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Should().HaveCount(3);

        Reflect.SetField(bar, "SearchInversion1", FilterInversionType.IsNot);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Should().HaveCount(3,
            "inverting an inactive not-yet-ready NPC Kind row must still show all NPCs");

        // Let the scan finish and re-apply.
        releaseScan.Set();
        await index.CurrentBuildTask!;

        Reflect.SetField(bar, "SearchInversion1", FilterInversionType.Is);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Select(n => n.NpcFormKey).Should().Equal(follower.FormKey);

        Reflect.SetField(bar, "SearchInversion1", FilterInversionType.IsNot);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Select(n => n.NpcFormKey)
            .Should().BeEquivalentTo(new[] { plain.FormKey, unloadedKey });

        Reflect.SetField(bar, "SearchInversion1", FilterInversionType.Is);
        Reflect.SetField(bar, "SelectedNpcKindFilter1", NpcKindFilterType.NotInGame);
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Select(n => n.NpcFormKey).Should().Equal(unloadedKey);

        Reflect.Invoke<bool>(bar, "AreAnyFiltersActive").Should().BeTrue();
        Reflect.SetField(bar, "SelectedNpcKindFilter1", NpcKindFilterType.Any);
        Reflect.Invoke<bool>(bar, "AreAnyFiltersActive").Should().BeFalse();
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Should().HaveCount(3);
    }

    [Fact]
    public async Task ApplyFilter_AfterEnvironmentUpdate_RestartsIndexAndUsesNewLoadOrder()
    {
        var mod1 = MutagenFixtures.NewMod("Env1.esp");
        var npc = MutagenFixtures.NewNpc(mod1, "Hero", "Hero");
        NpcKindIndexTests.PlaceInInterior(mod1, npc);

        var env = NpcKindIndexTests.EnvFor(mod1);
        using var index = new NpcKindIndex(env, resourcesDirectory: string.Empty);
        var bar = CreateBar(index, new List<VM_NpcsMenuSelection> { Entry(npc.FormKey) });

        bar.ApplyFilter(initializing: true);
        await index.CurrentBuildTask!;
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Should().BeEmpty("Hero is not yet a follower in Env1");

        // Update environment: Hero is now in PotentialFollowerFaction.
        var patch = MutagenFixtures.NewMod("Env2.esp");
        var ov = patch.Npcs.GetOrAddAsOverride(npc);
        var rank = new RankPlacement { Rank = 0 };
        rank.Faction.SetTo(NpcKindClassifier.PotentialFollowerFaction);
        ov.Factions.Add(rank);

        var newLo = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
        newLo.Add(new ModListing<ISkyrimModGetter>(mod1, enabled: true));
        newLo.Add(new ModListing<ISkyrimModGetter>(patch, enabled: true));
        env.UseInMemoryLoadOrderForTest(newLo);
        env.NotifyEnvironmentUpdatedForTest();

        index.IsReady.Should().BeFalse();

        // Re-applying the filter restarts the build against the updated environment.
        bar.ApplyFilter(initializing: true);
        await index.CurrentBuildTask!;
        bar.ApplyFilter(initializing: true);
        bar.FilteredNpcs.Select(n => n.NpcFormKey).Should().Equal(npc.FormKey);
    }
}
