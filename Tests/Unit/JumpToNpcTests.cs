using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using ReactiveUI;
using Xunit;
using static NPC_Plugin_Chooser_2.Tests.Unit.FaceUsageTestBar;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// <see cref="VM_NpcSelectionBar.JumpToNpc"/>: non-text filters, toggles, collapsed template tree,
/// missing and still-hidden warnings, and survival past the throttled filter pipeline.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class JumpToNpcTests(WpfStaFixture sta)
{
    [Fact]
    public Task JumpToNpc_ClearsNonTextFiltersAndOnlyRequiredToggles() => sta.RunOnStaAsync(() =>
    {
        using var _ = new StaticStateGuard();
        var modA = MakeMod("ModA");
        var modB = MakeMod("ModB");
        var visibleNpc = MakeNpc(NpcKey(0x801), "Visible Female", gender: Gender.Female, mods: new[] { modA, modB });
        var hiddenMale = MakeNpc(NpcKey(0x802), "Hidden Male", gender: Gender.Male, mods: new[] { modA, modB });
        var unloadedSingle = MakeNpc(NpcKey(0x803), "Unloaded Single", isInLoadOrder: false, gender: Gender.Male, mods: modA);
        var surrogate = MakeNpc(NpcKey(0x804), "Surrogate", gender: Gender.Female, mods: modA);

        var settings = new Settings();
        settings.CachedSkyPatcherTemplates.Add(surrogate.NpcFormKey);
        var (bar, provider, scrolled) = MakeBar(settings, visibleNpc, hiddenMale, unloadedSingle, surrogate);
        provider.SetSelectedMod(visibleNpc.NpcFormKey, "ModA", visibleNpc.NpcFormKey);

        // Active non-text filters: SelectionState=Made AND Gender=IsNot Male, plus toggles off.
        bar.SearchType1 = NpcSearchType.SelectionState;
        bar.SelectedStateFilter1 = SelectionStateFilterType.Made;
        bar.SearchType2 = NpcSearchType.Gender;
        bar.SelectedGenderFilter2 = GenderFilterType.Male;
        bar.SearchInversion2 = FilterInversionType.IsNot;
        bar.ShowSingleOptionNpcs = false;
        bar.ShowUnloadedNpcs = false;
        bar.ShowSkyPatcherTemplates = false;
        bar.ApplyFilter(initializing: false);

        bar.FilteredNpcs.Should().Equal(visibleNpc);

        // 1. Jump to hiddenMale (loaded, non-surrogate, 2 options): clears search filters without flipping toggles.
        bar.JumpToNpc(hiddenMale.NpcFormKey);

        bar.SelectedNpc.Should().BeSameAs(hiddenMale);
        bar.FilteredNpcs.Should().Contain(hiddenMale);
        bar.ShowUnloadedNpcs.Should().BeFalse("target is loaded, so ShowUnloadedNpcs need not change");
        bar.ShowSkyPatcherTemplates.Should().BeFalse("target is not a surrogate, so ShowSkyPatcherTemplates need not change");
        bar.ShowSingleOptionNpcs.Should().BeFalse("target has two options, so ShowSingleOptionNpcs need not change");
        scrolled.Should().Contain(hiddenMale);

        // 2. Jump to unloadedSingle: flips ShowUnloadedNpcs and ShowSingleOptionNpcs, still leaves ShowSkyPatcherTemplates off.
        bar.JumpToNpc(unloadedSingle.NpcFormKey);
        bar.SelectedNpc.Should().BeSameAs(unloadedSingle);
        bar.FilteredNpcs.Should().Contain(unloadedSingle);
        bar.ShowUnloadedNpcs.Should().BeTrue();
        bar.ShowSingleOptionNpcs.Should().BeTrue();
        bar.ShowSkyPatcherTemplates.Should().BeFalse();

        // 3. Jump to surrogate: flips ShowSkyPatcherTemplates.
        bar.JumpToNpc(surrogate.NpcFormKey);
        bar.SelectedNpc.Should().BeSameAs(surrogate);
        bar.FilteredNpcs.Should().Contain(surrogate);
        bar.ShowSkyPatcherTemplates.Should().BeTrue();
    });

    [Fact]
    public Task JumpToNpc_CollapsedTemplateTree_ExpandsAncestorAndKeepsMatchingSearchFilter() => sta.RunOnStaAsync(() =>
    {
        using var _ = new StaticStateGuard();
        var mod = MakeMod("ModA");
        var parent = MakeNpc(NpcKey(0x810), "Bandit Leader", mods: mod);
        var child = MakeNpc(NpcKey(0x811), "Bandit Thug", templateFormKey: parent.NpcFormKey, mods: mod);
        parent.IsTreeExpanded = false;

        var (bar, _, _) = MakeBar(new Settings(), parent, child);
        bar.GroupTemplatedNpcsInList = true;
        bar.SearchType1 = NpcSearchType.Name;
        bar.SearchText1 = "Bandit";
        bar.ApplyFilter(initializing: false);

        bar.FilteredNpcs.Should().Equal(parent);

        bar.JumpToNpc(child.NpcFormKey);

        parent.IsTreeExpanded.Should().BeTrue();
        bar.FilteredNpcs.Should().Contain(child);
        bar.SelectedNpc.Should().BeSameAs(child);
        bar.SearchText1.Should().Be("Bandit", "search filter already matched target, so it stays intact");
    });

    [Fact]
    public Task JumpToNpc_TargetAlreadyInFilteredList_DoesNotTouchFilters() => sta.RunOnStaAsync(() =>
    {
        using var _ = new StaticStateGuard();
        var mod = MakeMod("ModA");
        var first = MakeNpc(NpcKey(0x820), "Bandit One", mods: mod);
        var second = MakeNpc(NpcKey(0x821), "Bandit Two", mods: mod);
        var other = MakeNpc(NpcKey(0x822), "Lydia", mods: mod);

        var (bar, _, _) = MakeBar(new Settings(), first, second, other);
        bar.SearchType1 = NpcSearchType.Name;
        bar.SearchText1 = "Bandit";
        bar.ApplyFilter(initializing: false);
        bar.SelectedNpc = first;

        bar.JumpToNpc(second.NpcFormKey);

        bar.SelectedNpc.Should().BeSameAs(second);
        bar.SearchText1.Should().Be("Bandit", "target was already visible, so filters must not be touched");
        bar.FilteredNpcs.Should().NotContain(other);
    });

    [Fact]
    public Task JumpToNpc_MissingFromAllNpcs_ShowsWarningAndDoesNotTouchState() => sta.RunOnStaAsync(() =>
    {
        using var _ = new StaticStateGuard();
        var mod = MakeMod("ModA");
        var npc = MakeNpc(NpcKey(0x830), "Lydia", mods: mod);
        var missing = NpcKey(0x999);

        var (bar, _, _) = MakeBar(new Settings(), npc);
        bar.SearchType1 = NpcSearchType.Name;
        bar.SearchText1 = "Lydia";
        bar.ApplyFilter(initializing: false);
        bar.SelectedNpc = npc;

        string? shownMessage = null;
        string? shownTitle = null;
        bar.NavigationWarningHandler = (msg, title) => { shownMessage = msg; shownTitle = title; };

        bar.JumpToNpc(missing);

        shownMessage.Should().NotBeNullOrWhiteSpace().And.Contain(missing.ToString());
        shownTitle.Should().Be("NPC Not Found");
        bar.SelectedNpc.Should().BeSameAs(npc);
        bar.SearchText1.Should().Be("Lydia");
    });

    [Fact]
    public Task JumpToNpc_TargetCannotBeRevealed_ShowsStillHiddenWarning() => sta.RunOnStaAsync(() =>
    {
        using var _ = new StaticStateGuard();
        var mod = MakeMod("ModA");
        var visible = MakeNpc(NpcKey(0x835), "Lydia", mods: mod);
        var unrevealable = MakeNpc(NpcKey(0x836), "Ghost", mods: mod);

        var (bar, _, _) = MakeBar(new Settings(), visible);
        // Lookup resolves the VM, but it is absent from AllNpcs so EnsureNpcVisible cannot surface it.
        var lookup = Reflect.GetField<Dictionary<FormKey, VM_NpcsMenuSelection>>(bar, "_npcVmLookup");
        lookup[unrevealable.NpcFormKey] = unrevealable;
        bar.ApplyFilter(initializing: false);
        bar.SelectedNpc = visible;

        string? shownMessage = null;
        string? shownTitle = null;
        bar.NavigationWarningHandler = (msg, title) => { shownMessage = msg; shownTitle = title; };

        bar.JumpToNpc(unrevealable.NpcFormKey);

        shownTitle.Should().Be("NPC Is Still Hidden");
        shownMessage.Should().Contain("Ghost").And.Contain(unrevealable.NpcFormKey.ToString());
        bar.SelectedNpc.Should().BeSameAs(visible);
    });

    [Fact]
    public Task JumpToNpc_SelectedNpcSurvivesDelayedThrottledFilterPipeline() => sta.RunOnStaAsync(async () =>
    {
        using var guard = new StaticStateGuard(immediateSchedulers: false);
        var dispatcherScheduler = new DispatcherScheduler(Dispatcher.CurrentDispatcher);
        ReactiveUI.RxSchedulers.MainThreadScheduler = dispatcherScheduler;

        var modA = MakeMod("ModA");
        var modB = MakeMod("ModB");
        var first = MakeNpc(NpcKey(0x840), "Aela", gender: Gender.Female, mods: new[] { modA, modB });
        var target = MakeNpc(NpcKey(0x841), "Vilkas", gender: Gender.Male, mods: new[] { modA, modB });

        var (bar, _, _) = MakeBar(new Settings(), first, target);
        bar.SearchType1 = NpcSearchType.Gender;
        bar.SelectedGenderFilter1 = GenderFilterType.Female;
        bar.ApplyFilter(initializing: false);
        bar.SelectedNpc = first;

        // Wire the same throttled filter pipeline as VM_NpcSelectionBar's constructor.
        int delayedApplies = 0;
        var throttleSub = bar.WhenAnyValue(
                x => x.SearchText1, x => x.SearchType1, x => x.SelectedGenderFilter1, x => x.SearchInversion1,
                (_, _, _, _) => System.Reactive.Unit.Default)
            .Skip(1)
            .Throttle(TimeSpan.FromMilliseconds(100), dispatcherScheduler)
            .ObserveOn(dispatcherScheduler)
            .Subscribe(_ =>
            {
                delayedApplies++;
                bar.ApplyFilter(false);
            });

        // Simulate WPF ListBox TwoWay binding dropping SelectedNpc to null if FilteredNpcs is cleared.
        var selectionHistory = new List<VM_NpcsMenuSelection?>();
        bar.FilteredNpcs.CollectionChanged += (_, _) =>
        {
            if (bar.FilteredNpcs.Count == 0)
                bar.SelectedNpc = null;
        };
        using var selSub = bar.WhenAnyValue(x => x.SelectedNpc).Skip(1).Subscribe(selectionHistory.Add);
        using var _sub = throttleSub;

        bar.JumpToNpc(target.NpcFormKey);
        bar.SelectedNpc.Should().BeSameAs(target);
        selectionHistory.Clear();

        // Wait past the 100ms throttle window so the delayed ApplyFilter runs.
        for (int i = 0; i < 40 && delayedApplies == 0; i++)
            await Task.Delay(25);

        delayedApplies.Should().Be(1, "the throttled filter pipeline must actually have fired");
        bar.SelectedNpc.Should().BeSameAs(target, "SelectedNpc must survive the delayed ApplyFilter pass");
        selectionHistory.Should().BeEmpty("delayed ApplyFilter must not bounce SelectedNpc through null");
    });
}
