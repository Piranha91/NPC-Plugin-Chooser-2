using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

[Collection(NPC_Plugin_Chooser_2.Tests.Integration.NpcChooserIntegrationCollection.Name)]
public class NavigationHistoryTests
{
    private static readonly NavigationPlace A = Npc(1), B = Npc(2), C = Npc(3), Mods = new(AppTab.Mods);

    private readonly HashSet<NavigationPlace> _gone = [];
    private NavigationPlace _shownInTargetTab;
    private bool _tabsLocked;

    private static NavigationPlace Npc(uint id) => new(AppTab.Npcs, Npc: new FormKey(ModKey.FromFileName("Skyrim.esm"), id));
    private static NavigationPlace Mod(string name) => new(AppTab.Mods, Mod: name);

    private VM_NavigationHistory Visit(params NavigationPlace[] places)
    {
        var history = new VM_NavigationHistory();
        history.Connect(_ => !_tabsLocked, place => !_gone.Contains(place), _ => _shownInTargetTab);
        foreach (var place in places) history.Observe(place);
        return history;
    }

    private static void Back(VM_NavigationHistory history) => ((ICommand)history.BackCommand).Execute(null);
    private static void Forward(VM_NavigationHistory history) => ((ICommand)history.ForwardCommand).Execute(null);

    private static void ShouldBe(VM_NavigationHistory history, NavigationPlace current, params NavigationPlace[] entries)
    {
        history.Entries.Should().Equal(entries);
        history.IsCurrent(current).Should().BeTrue();
        history.CanGoBack.Should().Be(history.CurrentIndex > 0);
        history.CanGoForward.Should().Be(history.CurrentIndex < entries.Length - 1);
    }

    [Fact]
    public void ANewPlace_ReplacesTheForwardEntries_ButARepeatDoesNot()
    {
        using var guard = new StaticStateGuard();
        var history = Visit(A, B, C);

        Back(history);
        Back(history);
        history.Observe(A);
        ShouldBe(history, A, A, B, C);
        Forward(history);
        ShouldBe(history, B, A, B, C);

        history.Observe(Mod("Alpha"));
        ShouldBe(history, Mod("Alpha"), A, B, Mod("Alpha"));
    }

    [Fact]
    public void ATabWithNothingChosen_GivesWayToTheFirstChoice()
    {
        using var guard = new StaticStateGuard();
        ShouldBe(Visit(A, Mods, Mod("Alpha")), Mod("Alpha"), A, Mod("Alpha"));
    }

    [Fact]
    public void AJump_HidesTheHalfwayView_ButNotAnotherChoice()
    {
        using var guard = new StaticStateGuard();
        var history = Visit(A);
        _shownInTargetTab = Mod("Old");
        history.BeginJump(Mod("Target"));

        history.Observe(Mods);
        history.Observe(Mod("Old"));
        ShouldBe(history, Mod("Target"), A, Mod("Target"));

        history.Observe(Mod("Clicked"));
        history.Observe(Mod("Old"));
        ShouldBe(history, Mod("Old"), A, Mod("Target"), Mod("Clicked"), Mod("Old"));
    }

    [Fact]
    public void EntriesThatAreGone_AreSkippedAndDropped()
    {
        using var guard = new StaticStateGuard();
        var gone = Npc(9);
        var history = Visit(A, B, gone, B, C);
        Back(history);
        _gone.Add(gone);

        Back(history); // Without the gone entry both B's are the same step, so this lands on A.
        ShouldBe(history, A, A, B, C);

        _gone.Add(B);
        Forward(history);
        ShouldBe(history, C, A, C);

        _gone.Add(A);
        Back(history);
        ShouldBe(history, C, C);
    }

    [Fact]
    public void LockedTabs_LoseNothing()
    {
        using var guard = new StaticStateGuard();
        var history = Visit(A, B);

        _tabsLocked = true;
        Back(history);
        ShouldBe(history, B, A, B);

        _tabsLocked = false;
        Back(history);
        ShouldBe(history, A, A, B);
    }

    [Fact]
    public void TheOldestEntries_AreDroppedAtTheLimit()
    {
        using var guard = new StaticStateGuard();
        var places = Enumerable.Range(1, VM_NavigationHistory.MaxEntries + 3).Select(i => Npc((uint)i)).ToArray();
        ShouldBe(Visit(places), places[^1], places[3..]);
    }
}
