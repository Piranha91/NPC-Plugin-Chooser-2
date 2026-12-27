using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration.Memory;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;
using ReactiveUI;
using Splat;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

/// <summary>
/// The "used by" tile data, jumps to NPCs, and Back/Forward, on the app's real view models with
/// four made-up NPCs and three mods. Every test starts on Lydia in the NPCs tab.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class FaceUsersAndNavigationTests(WpfStaFixture sta)
{
    private static readonly string[] NpcNames = ["Lydia", "Aela", "Farkas", "Ria"];

    private sealed record App(VM_MainWindow Main, VM_NpcSelectionBar Npcs, VM_Mods Mods, NpcConsistencyProvider Picks, Settings Settings)
    {
        public VM_NavigationHistory History => Main.Navigation;
        public VM_NpcsMenuSelection Npc(string name) => Npcs.AllNpcs.Single(n => n.DisplayName == name);
        public VM_ModSetting Mod(string name) => Mods.AllModSettings.Single(m => m.DisplayName == name);
        public NavigationPlace At(string npc) => new(AppTab.Npcs, Npc: Npc(npc).NpcFormKey);

        public VM_NpcsMenuMugshot Tile(string npc, string sourceNpc, string mod)
        {
            var tile = Reflect.Uninitialized<VM_NpcsMenuMugshot>();
            Reflect.SetField(tile, "_vmNpcSelectionBar", Npcs);
            Reflect.SetField(tile, "_consistencyProvider", Picks);
            Reflect.SetField(tile, "_targetNpcFormKey", Npc(npc).NpcFormKey);
            Reflect.SetField(tile, "<SourceNpcFormKey>k__BackingField", Npc(sourceNpc).NpcFormKey);
            Reflect.SetField(tile, "<ModName>k__BackingField", mod);
            tile.RefreshFaceUsage();
            return tile;
        }

        public void Use(string npc, string sourceNpc, string mod) =>
            Picks.SetSelectedMod(Npc(npc).NpcFormKey, mod, Npc(sourceNpc).NpcFormKey, suppressSaveRequest: true);
    }

    private Task RunAsync(Func<App, Task> test) => sta.RunOnStaAsync(async () =>
    {
        using var guard = new StaticStateGuard(immediateSchedulers: false);
        FrontendVmHarness.InstallStaMainThreadScheduler();
        var settings = new Settings
        {
            SkyrimRelease = SkyrimRelease.SkyrimSE,
            UseFaceFinderFallback = false,
            UsePortraitCreatorFallback = false,
            EnableFaceGenAnalysis = false
        };
        using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(), settings);
        var app = new App(harness.Container.Resolve<VM_MainWindow>(), harness.NpcSelectionBar, harness.ModsVm,
            harness.ConsistencyProvider, settings);
        typeof(VM_MainWindow).GetProperty(nameof(VM_MainWindow.AreOtherTabsEnabled))!.SetValue(app.Main, true);

        for (uint i = 0; i < NpcNames.Length; i++)
            app.Npcs.AllNpcs.Add(MakeNpc(new FormKey(ModKey.FromFileName("Skyrim.esm"), 0x801 + i), NpcNames[i]));
        Reflect.SetField(app.Npcs, "_npcVmLookup", app.Npcs.AllNpcs.ToDictionary(n => n.NpcFormKey));

        var allMods = Reflect.GetField<List<VM_ModSetting>>(app.Mods, "_allModSettingsInternal");
        foreach (var name in new[] { "Alpha", "Beta", "Gamma" })
        {
            var mod = Reflect.Uninitialized<VM_ModSetting>();
            Reflect.SetField(mod, "DisplayName", name);
            Reflect.SetField(mod, "CorrespondingFolderPaths", new ObservableCollection<string> { name });
            mod.NpcFormKeysToDisplayName = new();
            mod.NpcFormKeysToNotifications = new();
            allMods.Add(mod);
            app.Mods.ModSettingsList.Add(mod);
        }

        app.Npcs.ApplyFilter(initializing: false, preserveSelection: false);
        app.Npcs.SelectedNpc = app.Npc("Lydia");
        app.Main.SelectTab(AppTab.Npcs);
        await WaitAsync(200);
        await test(app);
    });

    private static VM_NpcsMenuSelection MakeNpc(FormKey key, string name)
    {
        var npc = Reflect.Uninitialized<VM_NpcsMenuSelection>();
        Reflect.SetField(npc, "<NpcFormKey>k__BackingField", key);
        Reflect.SetField(npc, "<NpcFormKeyString>k__BackingField", key.ToString());
        Reflect.SetField(npc, "DisplayName", name);
        Reflect.SetField(npc, "NpcName", name);
        Reflect.SetField(npc, "NpcEditorId", name);
        Reflect.SetField(npc, "FormIdString", key.IDString());
        Reflect.SetField(npc, "TreeGuides", Array.Empty<bool>());
        Reflect.SetField(npc, "AppearanceMods", new ObservableCollection<VM_ModSetting>());
        npc.IsInLoadOrder = true;
        npc.NpcData = new NpcDisplayData { FormKey = key, EditorID = name, IsInLoadOrder = true };
        return npc;
    }

    private static async Task WaitAsync(int milliseconds)
    {
        for (int waited = 0; waited < milliseconds; waited += 25)
        {
            await Task.Delay(25);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
    }

    [Fact]
    public Task Tile_ListsTheOtherUsersOfItsFace() => RunAsync(app =>
    {
        app.Use("Lydia", "Lydia", "Alpha");
        app.Use("Ria", "Lydia", "Alpha");
        app.Use("Farkas", "Lydia", "Alpha");
        app.Use("Aela", "Lydia", "Beta"); // Another mod's Lydia is another face.

        var tile = app.Tile("Ria", "Lydia", "Alpha");

        tile.HasFaceUsers.Should().BeTrue();
        tile.FaceUsersTooltip.Should().Be("Used by 2: Farkas, Lydia");
        tile.JumpToFaceUsersHeader.Should().Be("Jump to NPC Using This Face (2)");
        tile.FaceUsers.Select(u => u.MenuText).Should().Equal("Farkas (000803:Skyrim.esm)", "Lydia (000801:Skyrim.esm)");
        app.Tile("Aela", "Lydia", "Beta").HasFaceUsers.Should().BeFalse("only the shown NPC uses that one");

        for (uint i = 0; i < 20; i++)
            app.Picks.SetSelectedMod(new FormKey(ModKey.FromFileName("Skyrim.esm"), 0x901 + i), "Alpha",
                app.Npc("Lydia").NpcFormKey, suppressSaveRequest: true);
        tile.RefreshFaceUsage();
        tile.FaceUsersTooltip.Should().StartWith("Used by 22: 000901:Skyrim.esm, ")
            .And.EndWith("000914:Skyrim.esm, and 2 more");
        return Task.CompletedTask;
    });

    [Fact]
    public Task ShownTiles_FollowSelectionChanges() => RunAsync(async app =>
    {
        var tile = app.Tile("Lydia", "Lydia", "Alpha");
        app.Npcs.CurrentNpcAppearanceMods!.Add(tile);

        app.Use("Aela", "Lydia", "Alpha");
        await WaitAsync(200);
        tile.FaceUsers.Should().ContainSingle();

        app.Picks.ClearSelectedMod(app.Npc("Aela").NpcFormKey);
        await WaitAsync(200);
        tile.HasFaceUsers.Should().BeFalse();
        app.Npcs.CurrentNpcAppearanceMods.Clear(); // The app would dispose this half-built tile.
    });

    [Fact]
    public Task JumpToNpc_ClearsFiltersOnlyWhenTheyHideTheTarget() => RunAsync(async app =>
    {
        var bar = app.Npcs;
        bar.FilterRows[0].Kind = NpcFilterKind.For(NpcSearchType.Name);
        bar.FilterRows[0].SearchText = "a";
        await WaitAsync(500);
        bar.FilteredNpcs.Should().HaveCount(4);

        bar.JumpToNpc(app.Npc("Aela").NpcFormKey);
        bar.SelectedNpc.Should().BeSameAs(app.Npc("Aela"));
        bar.FilterRows[0].SearchText.Should().Be("a", "the target was in the list already");

        bar.FilterRows[0].SearchText = "Aela";
        await WaitAsync(500);
        bar.JumpToNpc(app.Npc("Ria").NpcFormKey);
        await WaitAsync(500); // The cleared filter is applied once more, with a delay.

        bar.SelectedNpc.Should().BeSameAs(app.Npc("Ria"));
        bar.FilteredNpcs.Should().HaveCount(4);
    });

    [Fact]
    public Task JumpToNpc_SwitchesOnOnlyTheOptionsTheTargetNeeds() => RunAsync(async app =>
    {
        var bar = app.Npcs;
        app.Npc("Farkas").IsInLoadOrder = false;
        app.Settings.CachedSkyPatcherTemplates.Add(app.Npc("Ria").NpcFormKey);
        bar.ShowUnloadedNpcs = false;
        await WaitAsync(100);
        bar.FilteredNpcs.Should().HaveCount(2);

        bar.JumpToNpc(app.Npc("Farkas").NpcFormKey);
        bar.SelectedNpc.Should().BeSameAs(app.Npc("Farkas"));
        (bar.ShowUnloadedNpcs, bar.ShowSkyPatcherTemplates).Should().Be((true, false));

        bar.JumpToNpc(app.Npc("Ria").NpcFormKey);
        bar.SelectedNpc.Should().BeSameAs(app.Npc("Ria"));
        bar.ShowSkyPatcherTemplates.Should().BeTrue();

        bar.ShowSingleOptionNpcs = false;
        await WaitAsync(100);
        bar.FilteredNpcs.Should().BeEmpty("none of these NPCs has two appearances");
        bar.JumpToNpc(app.Npc("Aela").NpcFormKey);
        bar.SelectedNpc.Should().BeSameAs(app.Npc("Aela"));
        bar.ShowSingleOptionNpcs.Should().BeTrue();
    });

    [Fact]
    public Task BackAndForward_CrossTabsAndReopenTheNpcOrMod() => RunAsync(async app =>
    {
        app.Npcs.JumpToNpc(app.Npc("Aela").NpcFormKey);
        app.Npcs.JumpToMod(app.Tile("Aela", "Aela", "Beta"));
        await WaitAsync(300);
        app.Main.CurrentViewModel.Should().BeSameAs(app.Mods);
        app.Mods.SelectedModForMugshots.Should().BeSameAs(app.Mod("Beta"));
        app.Npcs.SelectedNpc = app.Npc("Ria"); // So that Back has to change both the tab and the NPC.
        var visited = app.History.Entries.ToList();
        visited.Should().Equal(app.At("Lydia"), app.At("Aela"), new NavigationPlace(AppTab.Mods, Mod: "Beta"));

        await app.History.BackCommand.Execute();
        app.Main.CurrentViewModel.Should().BeSameAs(app.Npcs);
        app.Npcs.SelectedNpc.Should().BeSameAs(app.Npc("Aela"));

        await app.History.BackCommand.Execute();
        app.Npcs.SelectedNpc.Should().BeSameAs(app.Npc("Lydia"));
        app.History.CanGoBack.Should().BeFalse();

        await app.History.ForwardCommand.Execute();
        await app.History.ForwardCommand.Execute();
        await WaitAsync(300);
        app.Main.CurrentViewModel.Should().BeSameAs(app.Mods);
        app.Mods.SelectedModForMugshots.Should().BeSameAs(app.Mod("Beta"));
        app.History.Entries.Should().Equal(visited);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BackWhileAModIsStillOpening_KeepsTheForwardEntries(bool fromTile) => RunAsync(async app =>
    {
        app.Mods.NavigateToMod(app.Mod("Alpha"));
        await WaitAsync(300);
        if (fromTile)
            app.Npcs.JumpToMod(app.Tile("Lydia", "Lydia", "Beta"));
        else
            app.Mods.NavigateToMod(app.Mod("Beta"));
        var visited = app.History.Entries.ToList();
        visited.Should().HaveCount(3);

        await app.History.BackCommand.Execute(); // Beta opens after 100 ms, so it is still waiting.
        await WaitAsync(400);

        app.Mods.SelectedModForMugshots.Should().BeSameAs(app.Mod("Alpha"));
        app.History.Entries.Should().Equal(visited);
        app.History.CurrentIndex.Should().Be(1);
    });

    [Fact]
    public Task BackWhileAnNpcIsStillOpening_StaysOnTheEarlierNpc() => RunAsync(async app =>
    {
        app.Mods.NavigateToNpc(app.Npc("Aela").NpcFormKey);
        await WaitAsync(200); // It selects the NPC only after about 450 ms.
        await app.History.BackCommand.Execute();
        await WaitAsync(700);

        app.Npcs.SelectedNpc.Should().BeSameAs(app.Npc("Lydia"));
        app.Npcs.IsProgrammaticNavigationInProgress.Should().BeFalse();
        app.History.Entries.Should().Equal(app.At("Lydia"), app.At("Aela"));
    });

    [Fact]
    public Task RebuildingTheNpcList_KeepsTheForwardEntries() => RunAsync(async app =>
    {
        // Bound like NpcsView: refilling the list makes the ListBox write null into SelectedNpc.
        var listBox = new ListBox { DataContext = app.Npcs };
        listBox.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(app.Npcs.FilteredNpcs)));
        listBox.SetBinding(Selector.SelectedItemProperty,
            new Binding(nameof(app.Npcs.SelectedNpc)) { Mode = BindingMode.TwoWay });
        int nullWrites = 0;
        using var watch = app.Npcs.WhenAnyValue(x => x.SelectedNpc).Where(n => n == null).Subscribe(_ => nullWrites++);

        app.Npcs.JumpToNpc(app.Npc("Aela").NpcFormKey);
        app.Npcs.JumpToNpc(app.Npc("Farkas").NpcFormKey);
        await app.History.BackCommand.Execute();
        app.Npcs.IsSortReversed = true;
        await WaitAsync(600);

        GC.KeepAlive(listBox); // Bindings hold it weakly.
        nullWrites.Should().BePositive("the test must exercise the rebuild");
        app.Npcs.SelectedNpc.Should().BeSameAs(app.Npc("Aela"));
        app.History.Entries.Should().Equal(app.At("Lydia"), app.At("Aela"), app.At("Farkas"));
    });

    [Fact]
    public Task MouseSideButtons_GoBackAndForward() => RunAsync(app =>
    {
        app.Npcs.JumpToNpc(app.Npc("Aela").NpcFormKey);
        using var theme = new WigHeadgearUiRenderTests.AppliedTheme("Dark");
        Locator.CurrentMutable.Register(() => app.Main, typeof(VM_MainWindow));
        Locator.CurrentMutable.Register(() => app.Settings, typeof(Settings));
        try
        {
            var window = new MainWindow();
            bool Press(MouseButton button)
            {
                var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button) { RoutedEvent = Mouse.PreviewMouseDownEvent };
                window.RaiseEvent(args);
                return args.Handled;
            }

            Press(MouseButton.XButton1).Should().BeTrue();
            app.Npcs.SelectedNpc.Should().BeSameAs(app.Npc("Lydia"));
            Press(MouseButton.XButton1).Should().BeFalse("there is nothing further back");
            Press(MouseButton.XButton2).Should().BeTrue();
            app.Npcs.SelectedNpc.Should().BeSameAs(app.Npc("Aela"));
        }
        finally
        {
            Locator.CurrentMutable.UnregisterCurrent(typeof(VM_MainWindow));
            Locator.CurrentMutable.UnregisterCurrent(typeof(Settings));
        }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    [InlineData("GitHub Light")]
    [InlineData("Tokyo Night")]
    public Task LongSubmenus_Scroll(string themeName) => sta.RunOnStaAsync(() =>
    {
        using var theme = new WigHeadgearUiRenderTests.AppliedTheme(themeName);
        var menu = new MenuItem();
        for (int i = 1; i <= 60; i++) menu.Items.Add(new MenuItem { Header = $"Bandit {i}" });
        menu.Measure(new System.Windows.Size(500, 300));
        menu.ApplyTemplate();
        var content = (FrameworkElement)((Popup)menu.Template.FindName("PART_Popup", menu)).Child;

        content.Measure(new System.Windows.Size(500, 300)); // Popups give their content at most the screen's height.
        content.Arrange(new Rect(0, 0, 500, 300));
        content.UpdateLayout();

        var scroller = (ScrollViewer)((Border)content).Child;
        scroller.ScrollableHeight.Should().BePositive();
    });
}
