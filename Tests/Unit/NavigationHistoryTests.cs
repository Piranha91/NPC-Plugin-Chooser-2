using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Standalone unit tests for <see cref="VM_NavigationHistory"/> covering recording, back/forward,
/// truncation, pending async jumps, vanished-entry skipping, capacity capping, and blocked openers.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class NavigationHistoryTests
{
    private static readonly ModKey Skyrim = ModKey.FromFileName("Skyrim.esm");
    private static NavigationPlace Npc(uint id) => new(AppTab.Npcs, Npc: new FormKey(Skyrim, id));
    private static NavigationPlace Mod(string? name) => new(AppTab.Mods, Mod: name);

    private static bool Execute(ICommand command)
    {
        if (!command.CanExecute(null)) return false;
        command.Execute(null);
        return true;
    }

    [Fact]
    public void AFailingOpener_IsHandledByTheCommands()
    {
        using var _ = new StaticStateGuard();
        using var history = new VM_NavigationHistory();
        history.SetOpener(_ => throw new InvalidOperationException("boom"));
        history.Observe(Npc(0x801));
        history.Observe(Npc(0x802));

        var back = () => Execute(history.BackCommand);

        back.Should().NotThrow();
    }

    [Fact]
    public void Record_Back_Forward_AndTruncateForwardOnNewObservation()
    {
        using var _ = new StaticStateGuard();
        using var history = new VM_NavigationHistory();
        var opened = new List<NavigationPlace>();
        history.SetOpener(place =>
        {
            opened.Add(place);
            return true;
        });

        var a = Npc(0x801);
        var b = Npc(0x802);
        var c = Mod("Alpha");
        var d = new NavigationPlace(AppTab.Summary);

        history.CanGoBack.Should().BeFalse();
        history.CanGoForward.Should().BeFalse();

        history.Observe(a);
        history.Observe(b);
        history.Observe(c);

        history.Entries.Should().Equal(a, b, c);
        history.CurrentIndex.Should().Be(2);
        history.CanGoBack.Should().BeTrue();
        history.CanGoForward.Should().BeFalse();

        Execute(history.BackCommand).Should().BeTrue();
        history.Current.Should().Be(b);
        history.CurrentIndex.Should().Be(1);
        history.CanGoBack.Should().BeTrue();
        history.CanGoForward.Should().BeTrue();

        Execute(history.BackCommand).Should().BeTrue();
        history.Current.Should().Be(a);
        history.CurrentIndex.Should().Be(0);
        history.CanGoBack.Should().BeFalse();
        history.CanGoForward.Should().BeTrue();
        Execute(history.BackCommand).Should().BeFalse();

        Execute(history.ForwardCommand).Should().BeTrue();
        history.Current.Should().Be(b);
        history.CurrentIndex.Should().Be(1);

        // Observing a new place truncates the forward entry (c).
        history.Observe(d);
        history.Entries.Should().Equal(a, b, d);
        history.CurrentIndex.Should().Be(2);
        history.CanGoForward.Should().BeFalse();
        opened.Should().Equal(b, a, b);
    }

    [Fact]
    public void Observe_RepeatOfCurrentEntry_IsIgnoredWithoutTruncatingForward_AndModNameIsCaseInsensitive()
    {
        using var _ = new StaticStateGuard();
        using var history = new VM_NavigationHistory();
        history.SetOpener(_ => true);

        var a = Npc(0x801);
        var modUpper = Mod("AlphaMod");
        var modLower = Mod("alphamod");
        var summary = new NavigationPlace(AppTab.Summary);

        history.Observe(a);
        history.Observe(modUpper);
        history.Observe(summary);

        Execute(history.BackCommand).Should().BeTrue();
        history.Current.Should().Be(modUpper);
        history.CanGoForward.Should().BeTrue();

        // Repeating the current entry (with different casing) must not duplicate or drop forward history.
        history.Observe(modLower);
        history.Entries.Should().Equal(a, modUpper, summary);
        history.CurrentIndex.Should().Be(1);
        history.CanGoForward.Should().BeTrue();
    }

    [Fact]
    public void Observe_SelectionInSameBareTab_ReplacesBareEntry()
    {
        using var _ = new StaticStateGuard();
        using var history = new VM_NavigationHistory();

        var a = Npc(0x801);
        var bareMods = Mod(null);
        var chosenMod = Mod("AlphaMod");

        history.Observe(a);
        history.Observe(bareMods);
        history.Observe(chosenMod);

        history.Entries.Should().Equal(a, chosenMod);
        history.CurrentIndex.Should().Be(1);
    }

    [Fact]
    public void BeginJump_IgnoresHalfWayPlacesInTargetTab_UntilTargetArrives()
    {
        using var _ = new StaticStateGuard();
        using var history = new VM_NavigationHistory();

        var a = Npc(0x801);
        var staleMod = Mod("OldMod");
        var targetMod = Mod("TargetMod");
        var nextMod = Mod("NextMod");

        history.Observe(a);
        history.BeginJump(targetMod, shownInTargetTab: staleMod);

        history.Entries.Should().Equal(a, targetMod);
        history.CurrentIndex.Should().Be(1);

        // Both a bare Mods tab and the previously-shown mod in Mods tab must be ignored while pending.
        history.Observe(Mod(null));
        history.Observe(staleMod);
        history.Observe(Mod("oldmod"));
        history.Entries.Should().Equal(a, targetMod);

        // Target arriving ends pending without adding a duplicate.
        history.Observe(targetMod);
        history.Entries.Should().Equal(a, targetMod);

        // Subsequent observations are recorded normally (including returning to staleMod).
        history.Observe(staleMod);
        history.Observe(nextMod);
        history.Entries.Should().Equal(a, targetMod, staleMod, nextMod);
    }

    [Fact]
    public void BeginJump_DifferentUserChoiceWhilePending_EndsPendingAndIsRecorded()
    {
        using var _ = new StaticStateGuard();
        using var history = new VM_NavigationHistory();

        var a = Npc(0x801);
        var staleMod = Mod("OldMod");
        var targetMod = Mod("TargetMod");
        var userChoice = Mod("UserPickedMod");

        history.Observe(a);
        history.BeginJump(targetMod, shownInTargetTab: staleMod);

        // Half-way bare place ignored.
        history.Observe(Mod(null));
        history.Entries.Should().Equal(a, targetMod);

        // User clicks a different mod before TargetMod loads -> ends pending and records normally.
        history.Observe(userChoice);
        history.Entries.Should().Equal(a, targetMod, userChoice);
        history.CurrentIndex.Should().Be(2);

        // Because pending ended, a later observation of staleMod is recorded normally too.
        history.Observe(staleMod);
        history.Entries.Should().Equal(a, targetMod, userChoice, staleMod);
    }

    [Fact]
    public void VanishedEntries_AreSkippedInBothDirections_AndEqualNeighboursAreCollapsed()
    {
        using var _ = new StaticStateGuard();
        using var history = new VM_NavigationHistory();

        var a = Npc(0x801);
        var b = Npc(0x802);
        var c = Npc(0x803);
        var vanished = Npc(0x999);
        var vanishedSet = new HashSet<NavigationPlace>();
        var opened = new List<NavigationPlace>();

        history.SetOpener(place =>
        {
            if (vanishedSet.Contains(place)) return false;
            opened.Add(place);
            return true;
        });

        // Build [a, b, vanished, b, c]
        history.Observe(a);
        history.Observe(b);
        history.Observe(vanished);
        history.Observe(b);
        history.Observe(c);
        history.Entries.Should().Equal(a, b, vanished, b, c);

        // Back from c to second b (still exists).
        Execute(history.BackCommand).Should().BeTrue();
        history.Current.Should().Be(b);
        history.CurrentIndex.Should().Be(3);

        // Now mark `vanished` missing. Going Back from second b removes `vanished`,
        // collapses the two adjacent `b` entries into one, and lands on `a` instead of bouncing to `b`.
        vanishedSet.Add(vanished);
        opened.Clear();

        Execute(history.BackCommand).Should().BeTrue();
        opened.Should().Equal(a);
        history.Entries.Should().Equal(a, b, c);
        history.Current.Should().Be(a);
        history.CurrentIndex.Should().Be(0);

        // Forward direction: mark `b` vanished too. Forward from `a` skips `b` and lands on `c`.
        vanishedSet.Add(b);
        opened.Clear();

        Execute(history.ForwardCommand).Should().BeTrue();
        opened.Should().Equal(c);
        history.Entries.Should().Equal(a, c);
        history.Current.Should().Be(c);
        history.CurrentIndex.Should().Be(1);
    }

    [Fact]
    public void VanishedEntries_WhenAllOthersVanish_StaysPutWithValidIndex()
    {
        using var _ = new StaticStateGuard();

        var dead1 = Npc(0x901);
        var dead2 = Npc(0x902);
        var alive = Npc(0x801);
        var dead3 = Npc(0x903);
        var dead4 = Npc(0x904);

        using var backHistory = new VM_NavigationHistory();
        backHistory.SetOpener(place => place.Equals(alive));
        backHistory.Observe(dead1);
        backHistory.Observe(dead2);
        backHistory.Observe(alive);

        Execute(backHistory.BackCommand).Should().BeTrue();
        backHistory.Entries.Should().Equal(alive);
        backHistory.Current.Should().Be(alive);
        backHistory.CurrentIndex.Should().Be(0);
        backHistory.CanGoBack.Should().BeFalse();

        using var forwardHistory = new VM_NavigationHistory();
        bool allowAll = true;
        forwardHistory.SetOpener(place => allowAll || place.Equals(alive));
        forwardHistory.Observe(alive);
        forwardHistory.Observe(dead3);
        forwardHistory.Observe(dead4);
        Execute(forwardHistory.BackCommand).Should().BeTrue();
        Execute(forwardHistory.BackCommand).Should().BeTrue();
        forwardHistory.Current.Should().Be(alive);

        allowAll = false;
        Execute(forwardHistory.ForwardCommand).Should().BeTrue();
        forwardHistory.Entries.Should().Equal(alive);
        forwardHistory.Current.Should().Be(alive);
        forwardHistory.CurrentIndex.Should().Be(0);
        forwardHistory.CanGoForward.Should().BeFalse();
    }

    [Fact]
    public void Cap_DropsOldestEntriesAndKeepsIndexValid()
    {
        using var _ = new StaticStateGuard();
        using var history = new VM_NavigationHistory(maxEntries: 4);
        history.SetOpener(_ => true);

        var places = Enumerable.Range(1, 7).Select(i => Npc((uint)(0x800 + i))).ToArray();
        foreach (var place in places)
        {
            history.Observe(place);
        }

        history.Count.Should().Be(4);
        history.Entries.Should().Equal(places.Skip(3));
        history.CurrentIndex.Should().Be(3);
        history.Current.Should().Be(places[6]);

        Execute(history.BackCommand).Should().BeTrue();
        history.Current.Should().Be(places[5]);
        Execute(history.BackCommand).Should().BeTrue();
        history.Current.Should().Be(places[4]);
        Execute(history.BackCommand).Should().BeTrue();
        history.Current.Should().Be(places[3]);
        history.CanGoBack.Should().BeFalse();
    }

    [Fact]
    public void BlockedOpener_DoesNothingAndLosesNothing()
    {
        using var _ = new StaticStateGuard();
        using var history = new VM_NavigationHistory();

        bool tabsEnabled = false;
        var opened = new List<NavigationPlace>();
        history.SetOpener(
            place =>
            {
                opened.Add(place);
                return true;
            },
            canOpen: place => tabsEnabled || place.Tab == AppTab.Settings);

        var npc = Npc(0x801);
        var settings = new NavigationPlace(AppTab.Settings);

        history.Observe(npc);
        history.Observe(settings);

        // Attempting to go back while other tabs are disabled must neither open nor remove the NPC entry.
        Execute(history.BackCommand).Should().BeTrue();
        opened.Should().BeEmpty();
        history.Entries.Should().Equal(npc, settings);
        history.CurrentIndex.Should().Be(1);
        history.Current.Should().Be(settings);
        history.CanGoBack.Should().BeTrue();

        // Once tabs are enabled again, Back reaches the preserved entry.
        tabsEnabled = true;
        Execute(history.BackCommand).Should().BeTrue();
        opened.Should().Equal(npc);
        history.CurrentIndex.Should().Be(0);
        history.Current.Should().Be(npc);
    }

    [Fact]
    public void ReentrantBeginJumpInsideOpener_PreservesForwardHistoryAndIgnoresHalfWayPlace()
    {
        using var _ = new StaticStateGuard();
        using var history = new VM_NavigationHistory();

        var npc = Npc(0x801);
        var mod = Mod("Alpha");
        var summary = new NavigationPlace(AppTab.Summary);

        history.SetOpener(place =>
        {
            if (place.Equals(mod))
            {
                // Mirrors VM_MainWindow.OpenPlace -> VM_Mods.NavigateToMod calling BeginJump.
                history.BeginJump(mod, shownInTargetTab: Mod(null));
            }
            return true;
        });

        history.Observe(npc);
        history.Observe(mod);
        history.Observe(summary);

        Execute(history.BackCommand).Should().BeTrue();
        history.Entries.Should().Equal(npc, mod, summary);
        history.CurrentIndex.Should().Be(1);
        history.CanGoForward.Should().BeTrue();

        // Half-way bare Mods tab observed before mod loads must not truncate forward history.
        history.Observe(Mod(null));
        history.Entries.Should().Equal(npc, mod, summary);
        history.CurrentIndex.Should().Be(1);
        history.CanGoForward.Should().BeTrue();

        // Target arrives -> ends pending cleanly.
        history.Observe(mod);
        history.Entries.Should().Equal(npc, mod, summary);
        history.CurrentIndex.Should().Be(1);
        history.CanGoForward.Should().BeTrue();
    }
}
