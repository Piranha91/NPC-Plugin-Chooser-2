using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.Tests.Unit;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration.Memory;

/// <summary>The NPC Kind filter on the real <see cref="VM_NpcSelectionBar"/>, with an in-memory load order.</summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class NpcKindBarIntegrationTests
{
    private readonly WpfStaFixture _sta;

    public NpcKindBarIntegrationTests(WpfStaFixture sta) => _sta = sta;

    private static async Task WaitUntil(Func<bool> condition, string because)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < 5000) await Task.Delay(15);
        condition().Should().BeTrue(because);
    }

    [Fact]
    public Task Filter_WaitsForTheIndex_ThenFollowsEnvironmentUpdates() => _sta.RunOnStaAsync(async () =>
    {
        using var _ = new StaticStateGuard(immediateSchedulers: false);
        FrontendVmHarness.InstallStaMainThreadScheduler();
        // An empty game folder keeps VM_Settings from reading a real installation.
        using var emptyData = new TempDir("npc_kind_bar");
        var settings = new Settings
        {
            SkyrimRelease = SkyrimRelease.SkyrimSE,
            SkyrimGamePath = emptyData.Path,
            ShowSingleOptionNpcs = true,
        };
        var env = new EnvironmentStateProvider(null);
        using var harness = new FrontendVmHarness(env, settings);
        var bar = harness.NpcSelectionBar;
        var aux = harness.Container.Resolve<Auxilliary>();

        var mod = MutagenFixtures.NewMod("Kinds.esp");
        var follower = MutagenFixtures.NewNpc(mod, "Lydia", "Lydia");
        NpcKindIndexTests.MakeFollower(follower);
        NpcKindIndexTests.PlaceInInterior(mod, follower);
        var citizen = MutagenFixtures.NewNpc(mod, "Citizen", "Citizen");
        NpcKindIndexTests.PlaceInInterior(mod, citizen);
        using var gate = new NpcKindIndexTests.GatedMod(mod);
        env.UseInMemoryLoadOrderForTest(NpcKindIndexTests.LoadOrderOf(gate.Mod));

        foreach (var npc in new[] { follower, citizen })
            bar.AllNpcs.Add(new VM_NpcsMenuSelection(npc.FormKey, env, bar, aux, settings) { IsInLoadOrder = true });
        bool Shows(params Npc[] npcs) =>
            bar.FilteredNpcs.Select(n => n.NpcFormKey).ToHashSet().SetEquals(npcs.Select(n => n.FormKey));

        bar.SearchType1 = NpcSearchType.NpcKind;
        await WaitUntil(() => bar.IsSortingNpcKinds, "choosing NPC Kind starts the scan");
        foreach (var inversion in new[] { FilterInversionType.IsNot, FilterInversionType.Is })
        {
            bar.SearchInversion1 = inversion;
            bar.ApplyFilter(initializing: true);
            Shows(follower, citizen).Should().BeTrue("nothing is filtered while the scan runs");
        }

        await Task.Delay(300); // Let the throttled filter runs of the changes above pass.
        gate.Open();
        await WaitUntil(() => !bar.IsSortingNpcKinds && Shows(follower), "the finished scan applies the filter");
        bar.SearchInversion1 = FilterInversionType.IsNot;
        await WaitUntil(() => Shows(citizen), "Is Not inverts the row");
        bar.SelectedNpcKindFilter1 = NpcKindFilterType.Unimportant;
        await WaitUntil(() => Shows(follower), "changing the kind re-applies the filter");
        bar.SearchInversion1 = FilterInversionType.Is;
        await WaitUntil(() => Shows(citizen), "Is keeps the kind");
        await Task.Delay(300);

        var patch = MutagenFixtures.NewMod("Patch.esp");
        patch.Npcs.GetOrAddAsOverride(follower).Factions.Clear();
        NpcKindIndexTests.MakeFollower(patch.Npcs.GetOrAddAsOverride(citizen));
        env.UseInMemoryLoadOrderForTest(NpcKindIndexTests.LoadOrderOf(mod, patch));
        env.NotifyEnvironmentUpdatedForTest();
        await WaitUntil(() => Shows(follower), "an environment update rebuilds the kinds by itself");
    });
}
