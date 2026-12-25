using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.Tests.Unit;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration.Memory;

/// <summary>
/// Integration test for <see cref="VM_NpcSelectionBar"/>'s constructor-wired NPC Kind
/// subscriptions (<see cref="NpcKindIndex.StateChanged"/> and
/// <see cref="EnvironmentStateProvider.OnEnvironmentUpdated"/>), driving the real bar
/// resolved from <see cref="FrontendVmHarness"/> on the WPF STA thread with an in-memory
/// load order (no game install required).
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class NpcKindBarIntegrationTests
{
    private readonly WpfStaFixture _sta;

    public NpcKindBarIntegrationTests(WpfStaFixture sta) => _sta = sta;

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(15);
        }
        return condition();
    }

    [Fact]
    public async Task SelectingNpcKind_TogglesSortingAndFilters_AndEnvironmentUpdateRebuildsWithoutTouchingRow()
    {
        await _sta.RunOnStaAsync(async () =>
        {
            using var _ = new StaticStateGuard(immediateSchedulers: false);
            FrontendVmHarness.InstallStaMainThreadScheduler();
            using var emptyData = new TempDir("npc_kind_bar_empty_data");

            // Point SkyrimGamePath at an empty directory so VM_Settings' constructor fails
            // fast instead of scanning a real Skyrim install before we swap in the test LO.
            var settings = new Settings
            {
                SkyrimRelease = SkyrimRelease.SkyrimSE,
                SkyrimGamePath = emptyData.Path,
                ShowSingleOptionNpcs = true,
                ShowUnloadedNpcs = true,
                ShowSkyPatcherTemplates = true,
            };

            var env = new EnvironmentStateProvider(null);
            using var harness = new FrontendVmHarness(env, settings);
            var bar = harness.NpcSelectionBar;
            var index = harness.Container.Resolve<NpcKindIndex>();
            var aux = harness.Container.Resolve<Auxilliary>();

            // Build LoadOrder #1: followerNpc is a Follower, plainNpc is Unimportant.
            var mod1 = MutagenFixtures.NewMod("Wiring.esp");
            var followerNpc = MutagenFixtures.NewNpc(mod1, "FollowerNpc", "Lydia");
            var rank = new RankPlacement { Rank = 0 };
            rank.Faction.SetTo(NpcKindClassifier.PotentialFollowerFaction);
            followerNpc.Factions.Add(rank);
            NpcKindIndexTests.PlaceInInterior(mod1, followerNpc);

            var plainNpc = MutagenFixtures.NewNpc(mod1, "PlainNpc", "Citizen");
            NpcKindIndexTests.PlaceInInterior(mod1, plainNpc);

            using var enteredScan = new ManualResetEventSlim(false);
            using var releaseScan = new ManualResetEventSlim(false);
            bool gateArmed = false;

            var gatedMod1 = NpcKindIndexTests.ModTestProxy.Wrap(mod1, onMember: member =>
            {
                if (Volatile.Read(ref gateArmed) && member == "get_Npcs")
                {
                    enteredScan.Set();
                    releaseScan.Wait(TimeSpan.FromSeconds(5));
                }
            });

            var lo1 = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
            lo1.Add(new ModListing<ISkyrimModGetter>(gatedMod1, enabled: true));
            env.UseInMemoryLoadOrderForTest(lo1);

            bar.AllNpcs.Add(new VM_NpcsMenuSelection(followerNpc.FormKey, env, bar, aux, settings) { IsInLoadOrder = true });
            bar.AllNpcs.Add(new VM_NpcsMenuSelection(plainNpc.FormKey, env, bar, aux, settings) { IsInLoadOrder = true });
            bar.ApplyFilter(initializing: true);
            bar.FilteredNpcs.Should().HaveCount(2);

            try
            {
                // 1. Selecting NPC Kind starts the background scan, sets IsSortingNpcKinds=true,
                //    and keeps all NPCs visible past the 100ms filter throttle while sorting.
                Volatile.Write(ref gateArmed, true);
                bar.SearchType1 = NpcSearchType.NpcKind;

                (await WaitUntilAsync(() => enteredScan.IsSet && bar.IsSortingNpcKinds))
                    .Should().BeTrue("StateChanged subscription must flip IsSortingNpcKinds to true while building");
                bar.ShowNpcKindSorting1.Should().BeTrue();
                bar.ShowNpcKindCombo1.Should().BeFalse();

                await Task.Delay(150);
                bar.FilteredNpcs.Should().HaveCount(2, "all NPCs stay visible while the index is building");

                // 2. Releasing the scan finishes the build; StateChanged clears IsSortingNpcKinds
                //    and re-applies the filter (SelectedNpcKindFilter1 defaults to Follower).
                releaseScan.Set();

                (await WaitUntilAsync(() => !bar.IsSortingNpcKinds && bar.FilteredNpcs.Count == 1))
                    .Should().BeTrue("StateChanged subscription must clear IsSortingNpcKinds and apply the filter");
                bar.IsSortingNpcKinds.Should().BeFalse();
                bar.ShowNpcKindCombo1.Should().BeTrue();
                bar.FilteredNpcs.Select(n => n.NpcFormKey).Should().Equal(followerNpc.FormKey);
            }
            finally
            {
                releaseScan.Set();
            }

            // 3. Environment update alone (without touching any property on the bar):
            //    promote plainNpc to Follower and turn followerNpc into a Template.
            Volatile.Write(ref gateArmed, false);
            var patchMod = MutagenFixtures.NewMod("WiringPatch.esp");
            var plainOverride = patchMod.Npcs.GetOrAddAsOverride(plainNpc);
            var plainRank = new RankPlacement { Rank = 0 };
            plainRank.Faction.SetTo(NpcKindClassifier.PotentialFollowerFaction);
            plainOverride.Factions.Add(plainRank);

            var templateBase = MutagenFixtures.NewNpc(patchMod, "TemplateBase", "Base");
            var followerOverride = patchMod.Npcs.GetOrAddAsOverride(followerNpc);
            followerOverride.Template.SetTo(templateBase);
            followerOverride.Configuration.TemplateFlags |= NpcConfiguration.TemplateFlag.Traits;

            var lo2 = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
            lo2.Add(new ModListing<ISkyrimModGetter>(mod1, enabled: true));
            lo2.Add(new ModListing<ISkyrimModGetter>(patchMod, enabled: true));
            env.UseInMemoryLoadOrderForTest(lo2);
            env.NotifyEnvironmentUpdatedForTest();

            (await WaitUntilAsync(() =>
                index.IsReady &&
                !bar.IsSortingNpcKinds &&
                bar.FilteredNpcs.Count == 1 &&
                bar.FilteredNpcs[0].NpcFormKey == plainNpc.FormKey))
                .Should().BeTrue("OnEnvironmentUpdated subscription must trigger a rebuild and re-filter automatically");

            bar.FilteredNpcs.Select(n => n.NpcFormKey).Should().Equal(plainNpc.FormKey);
        });
    }
}
