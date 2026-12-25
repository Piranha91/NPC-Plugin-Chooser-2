using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration.Memory;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.Tests.Unit;
using NPC_Plugin_Chooser_2.View_Models;
using ReactiveUI;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

/// <summary>
/// Exercises window-wide Back/Forward navigation over the real <see cref="VM_MainWindow"/>,
/// <see cref="VM_NpcSelectionBar"/>, <see cref="VM_Mods"/>, and <see cref="VM_NavigationHistory"/>
/// Autofac graph without showing a window or requiring a Skyrim install.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class MainWindowNavigationTests(WpfStaFixture sta)
{
    private static Settings BuildSettings() => new()
    {
        SkyrimRelease = SkyrimRelease.SkyrimSE,
        UseFaceFinderFallback = false,
        UsePortraitCreatorFallback = false,
        EnableFaceGenAnalysis = false
    };

    private static void DoEvents()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void SetOtherTabsEnabled(VM_MainWindow vmMain, bool enabled)
    {
        typeof(VM_MainWindow)
            .GetProperty(nameof(VM_MainWindow.AreOtherTabsEnabled))!
            .SetValue(vmMain, enabled);
    }

    [Fact]
    public Task FaceJumpThenJumpToMod_BackTwiceGivesBThenA_ForwardTwiceReturnsToMod() => sta.RunOnStaAsync(async () =>
    {
        using var guard = new StaticStateGuard(immediateSchedulers: false);
        FrontendVmHarness.InstallStaMainThreadScheduler();

        var settings = BuildSettings();
        using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(), settings);

        var vmMain = harness.Container.Resolve<VM_MainWindow>();
        var npcsVm = harness.Container.Resolve<VM_NpcSelectionBar>();
        var modsVm = harness.Container.Resolve<VM_Mods>();
        var history = harness.Container.Resolve<VM_NavigationHistory>();
        var provider = harness.Container.Resolve<NpcConsistencyProvider>();

        SetOtherTabsEnabled(vmMain, true);

        var npcA = FaceUsageTestBar.MakeNpc(FaceUsageTestBar.NpcKey(0x801), "Lydia");
        var npcB = FaceUsageTestBar.MakeNpc(FaceUsageTestBar.NpcKey(0x802), "Aela");
        var modM = FaceUsageTestBar.MakeMod("AlphaOverhaul");

        npcsVm.AllNpcs.Add(npcA);
        npcsVm.AllNpcs.Add(npcB);
        npcsVm.FilteredNpcs.Add(npcA);
        npcsVm.FilteredNpcs.Add(npcB);

        var npcLookup = Reflect.GetField<Dictionary<FormKey, VM_NpcsMenuSelection>?>(npcsVm, "_npcVmLookup");
        if (npcLookup == null)
        {
            npcLookup = new Dictionary<FormKey, VM_NpcsMenuSelection>();
            Reflect.SetField(npcsVm, "_npcVmLookup", npcLookup);
        }
        npcLookup[npcA.NpcFormKey] = npcA;
        npcLookup[npcB.NpcFormKey] = npcB;
        npcsVm.NavigationWarningHandler = (msg, title) =>
            throw new InvalidOperationException($"Unexpected navigation warning: {title}: {msg}");

        var allMods = Reflect.GetField<List<VM_ModSetting>>(modsVm, "_allModSettingsInternal");
        allMods.Add(modM);
        modsVm.ModSettingsList.Add(modM);

        // 1. Start on NPC A in the NPCs tab.
        npcsVm.SelectedNpc = npcA;
        vmMain.SelectTab(AppTab.Npcs);
        DoEvents();

        vmMain.CurrentViewModel.Should().BeSameAs(npcsVm);
        npcsVm.SelectedNpc.Should().BeSameAs(npcA);
        history.Entries.Should().Equal(new NavigationPlace(AppTab.Npcs, Npc: npcA.NpcFormKey));

        // 2. Face jump to NPC B.
        npcsVm.JumpToNpc(npcB.NpcFormKey);
        DoEvents();

        vmMain.CurrentViewModel.Should().BeSameAs(npcsVm);
        npcsVm.SelectedNpc.Should().BeSameAs(npcB);
        history.Entries.Should().Equal(
            new NavigationPlace(AppTab.Npcs, Npc: npcA.NpcFormKey),
            new NavigationPlace(AppTab.Npcs, Npc: npcB.NpcFormKey));

        // 3. Jump to Mod M (async: switches tab now, selects mod after 100ms).
        var tileForModM = FaceUsageTestBar.MakeTile(npcsVm, provider, npcB.NpcFormKey, npcB.NpcFormKey, modM.DisplayName);
        npcsVm.JumpToMod(tileForModM);

        for (int i = 0; i < 80 && !ReferenceEquals(modsVm.SelectedModForMugshots, modM); i++)
        {
            await Task.Delay(25);
            DoEvents();
        }
        DoEvents();

        vmMain.CurrentViewModel.Should().BeSameAs(modsVm);
        vmMain.IsModsTabSelected.Should().BeTrue();
        vmMain.IsNpcsTabSelected.Should().BeFalse();
        modsVm.SelectedModForMugshots.Should().BeSameAs(modM);
        history.Entries.Should().Equal(
            new NavigationPlace(AppTab.Npcs, Npc: npcA.NpcFormKey),
            new NavigationPlace(AppTab.Npcs, Npc: npcB.NpcFormKey),
            new NavigationPlace(AppTab.Mods, Mod: modM.DisplayName));

        // 4. Back once -> NPC B in NPCs tab.
        history.CanGoBack.Should().BeTrue();
        await history.BackCommand.Execute();
        DoEvents();

        vmMain.CurrentViewModel.Should().BeSameAs(npcsVm);
        vmMain.IsNpcsTabSelected.Should().BeTrue();
        vmMain.IsModsTabSelected.Should().BeFalse();
        npcsVm.SelectedNpc.Should().BeSameAs(npcB);
        history.CurrentIndex.Should().Be(1);

        // 5. Back again -> NPC A in NPCs tab.
        history.CanGoBack.Should().BeTrue();
        await history.BackCommand.Execute();
        DoEvents();

        vmMain.CurrentViewModel.Should().BeSameAs(npcsVm);
        vmMain.IsNpcsTabSelected.Should().BeTrue();
        npcsVm.SelectedNpc.Should().BeSameAs(npcA);
        history.CurrentIndex.Should().Be(0);
        history.CanGoBack.Should().BeFalse();

        // 6. Forward once -> NPC B in NPCs tab.
        history.CanGoForward.Should().BeTrue();
        await history.ForwardCommand.Execute();
        DoEvents();

        vmMain.CurrentViewModel.Should().BeSameAs(npcsVm);
        vmMain.IsNpcsTabSelected.Should().BeTrue();
        npcsVm.SelectedNpc.Should().BeSameAs(npcB);
        history.CurrentIndex.Should().Be(1);

        // 7. Forward again -> Mod M in Mods tab.
        history.CanGoForward.Should().BeTrue();
        await history.ForwardCommand.Execute();
        DoEvents();

        vmMain.CurrentViewModel.Should().BeSameAs(modsVm);
        vmMain.IsModsTabSelected.Should().BeTrue();
        vmMain.IsNpcsTabSelected.Should().BeFalse();
        modsVm.SelectedModForMugshots.Should().BeSameAs(modM);
        history.CurrentIndex.Should().Be(2);
        history.CanGoForward.Should().BeFalse();
    });

    [Fact]
    public Task WhenOtherTabsDisabled_BackDoesNothingAndPreservesHistory() => sta.RunOnStaAsync(async () =>
    {
        using var guard = new StaticStateGuard(immediateSchedulers: false);
        FrontendVmHarness.InstallStaMainThreadScheduler();

        var settings = BuildSettings();
        using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(), settings);

        var vmMain = harness.Container.Resolve<VM_MainWindow>();
        var npcsVm = harness.Container.Resolve<VM_NpcSelectionBar>();
        var settingsVm = harness.Container.Resolve<VM_Settings>();
        var history = harness.Container.Resolve<VM_NavigationHistory>();

        SetOtherTabsEnabled(vmMain, true);

        var npcA = FaceUsageTestBar.MakeNpc(FaceUsageTestBar.NpcKey(0x801), "Lydia");
        npcsVm.AllNpcs.Add(npcA);
        npcsVm.FilteredNpcs.Add(npcA);
        npcsVm.SelectedNpc = npcA;
        vmMain.SelectTab(AppTab.Npcs);
        DoEvents();

        vmMain.SelectTab(AppTab.Settings);
        DoEvents();

        history.Entries.Should().Equal(
            new NavigationPlace(AppTab.Npcs, Npc: npcA.NpcFormKey),
            new NavigationPlace(AppTab.Settings));

        // Disable other tabs (as happens when folders are invalid or loading).
        SetOtherTabsEnabled(vmMain, false);
        DoEvents();

        await history.BackCommand.Execute();
        DoEvents();

        vmMain.CurrentViewModel.Should().BeSameAs(settingsVm);
        history.Entries.Should().Equal(
            new NavigationPlace(AppTab.Npcs, Npc: npcA.NpcFormKey),
            new NavigationPlace(AppTab.Settings));
        history.CurrentIndex.Should().Be(1);
    });

    private static readonly string[] NpcNames = ["Lydia", "Aela", "Farkas", "Ria"];
    private static readonly string[] ModNames = ["Alpha", "Beta", "Gamma"];

    /// <summary>Four NPCs and three mods in the real view models, starting on Lydia in the NPCs tab.</summary>
    private static async Task RunNavigationAsync(
        Func<VM_MainWindow, VM_NpcSelectionBar, VM_Mods, VM_NavigationHistory, Task> test)
    {
        using var guard = new StaticStateGuard(immediateSchedulers: false);
        FrontendVmHarness.InstallStaMainThreadScheduler();
        using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(), BuildSettings());

        var vmMain = harness.Container.Resolve<VM_MainWindow>();
        var npcsVm = harness.Container.Resolve<VM_NpcSelectionBar>();
        var modsVm = harness.Container.Resolve<VM_Mods>();
        SetOtherTabsEnabled(vmMain, true);

        for (uint i = 0; i < NpcNames.Length; i++)
            npcsVm.AllNpcs.Add(FaceUsageTestBar.MakeNpc(FaceUsageTestBar.NpcKey(0x801 + i), NpcNames[i]));
        Reflect.SetField(npcsVm, "_npcVmLookup", npcsVm.AllNpcs.ToDictionary(n => n.NpcFormKey));

        var allMods = Reflect.GetField<List<VM_ModSetting>>(modsVm, "_allModSettingsInternal");
        foreach (var name in ModNames)
        {
            allMods.Add(FaceUsageTestBar.MakeMod(name));
            modsVm.ModSettingsList.Add(allMods[^1]);
        }

        npcsVm.ApplyFilter(initializing: false, preserveSelection: false);
        npcsVm.SelectedNpc = npcsVm.AllNpcs[0];
        vmMain.SelectTab(AppTab.Npcs);
        await WaitAsync(200);

        await test(vmMain, npcsVm, modsVm, harness.Container.Resolve<VM_NavigationHistory>());
    }

    private static async Task WaitAsync(int milliseconds)
    {
        for (int waited = 0; waited < milliseconds; waited += 25)
        {
            await Task.Delay(25);
            DoEvents();
        }
    }

    [Fact]
    public Task BackTwiceWithinTheDelayOfAModJump_KeepsTheForwardEntries() => sta.RunOnStaAsync(() =>
        RunNavigationAsync(async (_, _, modsVm, history) =>
        {
            foreach (var mod in modsVm.AllModSettings.ToList())
            {
                modsVm.NavigateToMod(mod);
                await WaitAsync(300);
            }
            var visited = history.Entries.ToList();
            visited.Should().HaveCount(4);

            await history.BackCommand.Execute();
            await WaitAsync(50); // The jump to Beta opens after 100 ms, so it is still waiting.
            await history.BackCommand.Execute();
            await WaitAsync(400);

            history.Entries.Should().Equal(visited);
            history.CurrentIndex.Should().Be(1);
            modsVm.SelectedModForMugshots!.DisplayName.Should().Be("Alpha");
        }));

    [Fact]
    public Task BackTwiceWithinTheDelayOfJumpToMod_KeepsTheForwardEntries() => sta.RunOnStaAsync(() =>
        RunNavigationAsync(async (vmMain, npcsVm, modsVm, history) =>
        {
            modsVm.NavigateToMod(modsVm.AllModSettings.Single(m => m.DisplayName == "Alpha"));
            await WaitAsync(300);
            vmMain.SelectTab(AppTab.Npcs);
            await WaitAsync(200);
            var provider = Reflect.GetField<NpcConsistencyProvider>(npcsVm, "_consistencyProvider");
            var lydia = npcsVm.AllNpcs[0].NpcFormKey;
            npcsVm.JumpToMod(FaceUsageTestBar.MakeTile(npcsVm, provider, lydia, lydia, "Beta"));
            var visited = history.Entries.ToList();
            visited.Should().HaveCount(4);

            await history.BackCommand.Execute();
            await WaitAsync(50); // The jump opens Beta after 100 ms, so it is still waiting.
            await history.BackCommand.Execute();
            await WaitAsync(400);

            history.Entries.Should().Equal(visited);
            history.CurrentIndex.Should().Be(1);
            modsVm.SelectedModForMugshots!.DisplayName.Should().Be("Alpha");
        }));

    [Fact]
    public Task BackWhileAJumpToAnNpcIsWaiting_StaysOnTheEarlierNpc() => sta.RunOnStaAsync(() =>
        RunNavigationAsync(async (_, npcsVm, modsVm, history) =>
        {
            modsVm.NavigateToNpc(npcsVm.AllNpcs[1].NpcFormKey);
            await WaitAsync(200); // It selects the NPC only after about 450 ms.
            await history.BackCommand.Execute();
            await WaitAsync(700);

            npcsVm.SelectedNpc.Should().BeSameAs(npcsVm.AllNpcs[0]);
            history.CurrentIndex.Should().Be(0);
            history.Count.Should().Be(2);
            npcsVm.IsProgrammaticNavigationInProgress.Should().BeFalse();
        }));

    [Fact]
    public Task ListRebuildAfterBack_KeepsTheForwardEntries() => sta.RunOnStaAsync(() =>
        RunNavigationAsync(async (_, npcsVm, _, history) =>
        {
            // Bound like NpcsView: rebuilding the list makes the ListBox write null into SelectedNpc.
            var listBox = new ListBox { DataContext = npcsVm };
            listBox.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(npcsVm.FilteredNpcs)));
            listBox.SetBinding(Selector.SelectedItemProperty,
                new Binding(nameof(npcsVm.SelectedNpc)) { Mode = BindingMode.TwoWay });
            int nullWrites = 0;
            using var watch = npcsVm.WhenAnyValue(x => x.SelectedNpc).Where(n => n == null).Subscribe(_ => nullWrites++);

            npcsVm.JumpToNpc(npcsVm.AllNpcs[1].NpcFormKey);
            npcsVm.JumpToNpc(npcsVm.AllNpcs[2].NpcFormKey);
            await WaitAsync(300);
            var visited = history.Entries.ToList();
            visited.Should().HaveCount(3);
            await history.BackCommand.Execute();
            await WaitAsync(300);

            npcsVm.IsSortReversed = true;
            await WaitAsync(600);

            GC.KeepAlive(listBox); // Bindings hold it weakly.
            nullWrites.Should().BePositive("the test must exercise the rebuild");
            npcsVm.SelectedNpc.Should().BeSameAs(npcsVm.AllNpcs[1]);
            history.Entries.Should().Equal(visited);
            history.CurrentIndex.Should().Be(1);
        }));
}
