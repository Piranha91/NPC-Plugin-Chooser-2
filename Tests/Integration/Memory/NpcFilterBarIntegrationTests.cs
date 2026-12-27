using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.Tests.Unit;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration.Memory;

/// <summary>The filter rows and Combinations on the real <see cref="VM_NpcSelectionBar"/> and
/// <see cref="NpcsView"/>, with an in-memory load order.</summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class NpcFilterBarIntegrationTests(WpfStaFixture sta)
{
    /// <summary>Lydia is an essential follower, Citizen is nothing special, Target is what a quest is about.</summary>
    private sealed class Setup : IDisposable
    {
        private readonly StaticStateGuard _guard = new(immediateSchedulers: false);
        private readonly TempDir _folder = new("npc_filter_bar");
        private readonly FrontendVmHarness _harness;

        public SkyrimMod Mod { get; } = MutagenFixtures.NewMod("Filters.esp");
        public Npc Lydia { get; }
        public Npc Citizen { get; }
        public Npc Target { get; }
        public NpcFactsIndexTests.GatedMod Gate { get; }
        public EnvironmentStateProvider Env { get; } = new(null);
        public VM_NpcSelectionBar Bar { get; }
        public string FilterFolder => Path.Combine(_folder.Path, "NPCFilters");

        public Setup()
        {
            FrontendVmHarness.InstallStaMainThreadScheduler();
            Lydia = MutagenFixtures.NewNpc(Mod, "Lydia", "Lydia");
            Lydia.Configuration.Flags |= NpcConfiguration.Flag.Essential;
            NpcFactsIndexTests.MakeFollower(Lydia);
            Citizen = MutagenFixtures.NewNpc(Mod, "Citizen", "Citizen");
            Target = MutagenFixtures.NewNpc(Mod, "Target", "Target");
            var quest = Mod.Quests.AddNew();
            quest.Aliases.Add(NpcFactsIndexTests.UniqueAlias(0, Target));
            quest.Objectives.Add(NpcFactsIndexTests.Objective(0));
            Gate = new NpcFactsIndexTests.GatedMod(Mod);

            // An empty game folder keeps VM_Settings from reading a real installation.
            var settings = new Settings
            {
                SkyrimRelease = SkyrimRelease.SkyrimSE, SkyrimGamePath = _folder.Path, ShowSingleOptionNpcs = true,
            };
            _harness = new FrontendVmHarness(Env, settings, npcFilterFolder: FilterFolder);
            Bar = _harness.NpcSelectionBar;
            Bar.ConfirmCombinationAction = (_, _) => true;
            Env.UseInMemoryLoadOrderForTest(NpcFactsIndexTests.LoadOrderOf(Gate.Mod));
            var aux = _harness.Container.Resolve<Auxilliary>();
            foreach (var npc in new[] { Lydia, Citizen, Target })
                Bar.AllNpcs.Add(new VM_NpcsMenuSelection(npc.FormKey, Env, Bar, aux, settings) { IsInLoadOrder = true, DisplayName = npc.EditorID! });
            Bar.ApplyFilter(initializing: true);
        }

        public bool Shows(params Npc[] npcs) =>
            Bar.FilteredNpcs.Select(n => n.NpcFormKey).ToHashSet().SetEquals(npcs.Select(n => n.FormKey));

        public void Set(int row, NpcSearchType field, Enum option)
        {
            Bar.FilterRows[row].Kind = NpcFilterKind.For(field);
            Bar.FilterRows[row].Option = option;
        }

        public void Dispose()
        {
            Gate.Dispose();
            _harness.Dispose();
            _folder.Dispose();
            _guard.Dispose();
        }
    }

    private static async Task WaitUntil(Func<bool> condition, string because)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < 5000) await Task.Delay(15);
        condition().Should().BeTrue(because);
    }

    [Fact]
    public Task PluginFilter_LeavesTheListAloneWhileScanning_ThenFollowsEnvironmentUpdates() => sta.RunOnStaAsync(async () =>
    {
        using var s = new Setup();
        s.Bar.FilterRows[0].SearchText = "i"; // Lydia, Citizen
        await WaitUntil(() => s.Shows(s.Lydia, s.Citizen), "a text row filters by itself");

        s.Set(1, NpcSearchType.Protection, ProtectionFilterType.Essential);
        await WaitUntil(() => s.Bar.PluginScanStatus.Length > 0, "the scan starts and says so");
        s.Bar.FilterRows[0].SearchText = "";
        await Task.Delay(700);
        s.Shows(s.Lydia, s.Citizen).Should().BeTrue("showing everybody would mislead 'Add All Visible'");

        s.Gate.Open();
        await WaitUntil(() => s.Shows(s.Lydia), "the finished scan applies the filter");
        s.Bar.PluginScanStatus.Should().BeEmpty();
        s.Set(1, NpcSearchType.QuestRole, QuestRoleFilterType.ObjectiveTarget);
        await WaitUntil(() => s.Shows(s.Target), "quest targets come from the objectives");
        s.Bar.FilterRows[1].Inversion = FilterInversionType.IsNot;
        await WaitUntil(() => s.Shows(s.Lydia, s.Citizen), "Not inverts the row");
        s.Bar.FilterRows[1].Inversion = FilterInversionType.Is;
        s.Set(1, NpcSearchType.Follower, FollowerFilterType.Follower);
        await WaitUntil(() => s.Shows(s.Lydia), "follower faction");

        var patch = MutagenFixtures.NewMod("Patch.esp");
        patch.Npcs.GetOrAddAsOverride(s.Lydia).Factions.Clear();
        NpcFactsIndexTests.MakeFollower(patch.Npcs.GetOrAddAsOverride(s.Citizen));
        s.Env.UseInMemoryLoadOrderForTest(NpcFactsIndexTests.LoadOrderOf(s.Mod, patch));
        s.Env.NotifyEnvironmentUpdatedForTest();
        await WaitUntil(() => s.Shows(s.Citizen), "an environment update rescans by itself");
    });

    [Fact]
    public Task Combination_SaveReuseNestLoadDelete() => sta.RunOnStaAsync(async () =>
    {
        using var s = new Setup();
        s.Gate.Open();
        var bar = s.Bar;
        void Reset() { bar.ClearSearchFilters(); bar.CurrentSearchLogic = SearchLogic.AND; }
        NpcFilterKind Saved(string name) => bar.FilterRows[0].Kinds.Single(k => k.IsSaved && k.Label == name);

        // Essential OR quest target
        s.Set(0, NpcSearchType.Protection, ProtectionFilterType.Essential);
        s.Set(1, NpcSearchType.QuestRole, QuestRoleFilterType.ObjectiveTarget);
        bar.CurrentSearchLogic = SearchLogic.OR;
        await WaitUntil(() => s.Shows(s.Lydia, s.Target), "OR of two rows");
        bar.AskForCombinationName = _ => "Matters";
        bar.SaveCombination();
        bar.Combinations.Should().ContainSingle();

        // Used as one row of an AND search
        Reset();
        await WaitUntil(() => s.Shows(s.Lydia, s.Citizen, s.Target), "clearing shows everybody");
        bar.FilterRows[0].Kind = Saved("Matters");
        await WaitUntil(() => s.Shows(s.Lydia, s.Target), "the Combination alone");
        bar.FilterRows[1].Kind = NpcFilterKind.For(NpcSearchType.Name);
        bar.FilterRows[1].SearchText = "tar";
        await WaitUntil(() => s.Shows(s.Target), "(Essential OR target) AND name");
        bar.FilterRows[0].Inversion = FilterInversionType.IsNot;
        bar.FilterRows[1].SearchText = "";
        await WaitUntil(() => s.Shows(s.Citizen), "an inverted Combination");

        // Nested in another one, which must survive the first being deleted
        bar.FilterRows[1].SearchText = "cit";
        bar.AskForCombinationName = _ => "Nested";
        bar.SaveCombination();
        bar.DeleteCombination(bar.Combinations.Single(c => c.Name == "Matters"));
        await WaitUntil(() => s.Shows(s.Citizen), "the row keeps the deleted Combination's conditions");
        Directory.GetFiles(s.FilterFolder).Should().ContainSingle();

        Reset();
        bar.LoadCombination(bar.Combinations.Single());
        bar.FilterRows.Should().HaveCount(2);
        bar.FilterRows[0].Kind.Label.Should().Be("Matters");
        await WaitUntil(() => s.Shows(s.Citizen), "the loaded Combination filters as it did");

        // Saving suggests the loaded name, and asks before replacing it
        int asked = 0;
        bar.ConfirmCombinationAction = (_, _) => { asked++; return false; };
        bar.AskForCombinationName = suggested => suggested;
        bar.FilterRows[1].SearchText = "citizen";
        bar.SaveCombination();
        asked.Should().Be(1);
        bar.Combinations.Single().Query.Conditions[1].Should().Be(new NpcFilterCondition(NpcSearchType.Name, "cit"));

        bar.ConfirmCombinationAction = (_, _) => true;
        bar.SaveCombination();
        bar.Combinations.Single().Query.Conditions[1].Should().Be(new NpcFilterCondition(NpcSearchType.Name, "citizen"));
    });

    [Fact]
    public Task View_KeepsRowsAndDropdownsInStep_InEveryTheme() => sta.RunOnStaAsync(async () =>
    {
        using var s = new Setup();
        s.Gate.Open();
        var folder = Environment.GetEnvironmentVariable("NPC2_UI_TRACE_DIR") is { Length: > 0 } set
            ? set : Path.Combine(AppContext.BaseDirectory, "ui-traces");
        Directory.CreateDirectory(folder);
        s.Set(0, NpcSearchType.Protection, ProtectionFilterType.Protected);
        s.Set(1, NpcSearchType.QuestRole, QuestRoleFilterType.ObjectiveTarget);
        s.Bar.AskForCombinationName = _ => "Quest people left to do";
        s.Bar.SaveCombination();
        File.WriteAllText(Path.Combine(s.FilterFolder, "Broken.json"), "{ }");

        foreach (var theme in new[] { "Dark", "Light", "GitHub Light", "Tokyo Night" })
        {
            ResourceDictionary resources;
            await using (var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Themes", theme + ".xaml")))
                resources = (ResourceDictionary)XamlReader.Load(stream);
            resources["Lock3DViewToggleStyle"] = new Style(typeof(System.Windows.Controls.Primitives.ToggleButton)); // in App.xaml
            Application.Current.Resources.MergedDictionaries.Add(resources);
            Window? window = null;
            try
            {
                s.Bar.ReloadCombinations();
                s.Bar.ClearSearchFilters();
                while (s.Bar.FilterRows.Count < 4) s.Bar.AddFilterRowCommand.Execute().Subscribe();
                var view = new NpcsView { ViewModel = s.Bar, DataContext = s.Bar };
                window = new Window
                {
                    Content = view, Width = 900, Height = 700, Left = -4000, Top = 0, ShowInTaskbar = false,
                    ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual
                };
                window.SetResourceReference(Control.BackgroundProperty, "PrimaryBackground");
                window.Show();
                await Task.Delay(100);

                var rowList = (ItemsControl)view.FindName("FilterRowList")!;
                List<FrameworkElement> Controls(int row) =>
                    Descendants(rowList.ItemContainerGenerator.ContainerFromIndex(row)).OfType<FrameworkElement>()
                        .Where(c => c is ComboBox or TextBox && c.IsVisible && c.TemplatedParent is not ComboBox).ToList();
                ComboBox Kind(int row) => (ComboBox)Controls(row)[0];

                // Through the real dropdowns: every field shows exactly one value control, and
                // one with a fixed set of values shows the value the row filters by.
                var vm = s.Bar.FilterRows[0];
                foreach (var kind in vm.Kinds.ToList())
                {
                    Kind(0).SelectedItem = kind;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    vm.Kind.Should().BeSameAs(kind);
                    Kind(0).SelectedItem.Should().BeSameAs(kind);
                    Kind(0).SelectionBoxItem.Should().BeSameAs(kind, $"{kind.Label} must be readable in {theme}");
                    var values = Controls(0).Skip(1).ToList();
                    values.Should().HaveCount(kind.IsCombination ? 0 : 1, $"{kind.Label} in {theme}");
                    if (!vm.ShowsOptions) continue;
                    var options = (ComboBox)values[0];
                    options.Items.Count.Should().Be(vm.Options.Count);
                    options.SelectedItem.Should().Be(vm.Option, $"{kind.Label} in {theme}");
                    options.SelectionBoxItem.Should().Be(vm.Option, $"{kind.Label}'s value must be readable in {theme}");
                    options.SelectedItem = vm.Options[^1];
                    vm.Option.Should().Be(vm.Options[^1]);
                }

                // Reloading replaces the lists under the open rows; nobody's choice may be lost.
                vm.Load(new NpcFilterCondition(NpcSearchType.Group, "Someone else's group"));
                s.Set(1, NpcSearchType.Protection, ProtectionFilterType.Protected);
                s.Bar.FilterRows[2].Kind = s.Bar.FilterRows[2].Kinds.Single(k => k.IsSaved);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                s.Bar.ReloadCombinations();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                ((ComboBox)Controls(0)[1]).SelectedItem.Should().Be("Someone else's group");
                vm.ToNode().Should().Be(new NpcFilterCondition(NpcSearchType.Group, "Someone else's group"));
                Kind(1).SelectedItem.Should().BeSameAs(NpcFilterKind.For(NpcSearchType.Protection));
                for (int i = 0; i < 4; i++)
                    Kind(i).SelectionBoxItem.Should().BeSameAs(s.Bar.FilterRows[i].Kind, $"row {i} must be readable in {theme}");
                ((NpcFilterKind)Kind(2).SelectedItem).Label.Should().Be("Quest people left to do");
                s.Bar.FilterRows[2].ToNode().Should().BeOfType<NpcFilterGroup>();
                s.Bar.CombinationProblemDetails.Should().StartWith("Broken.json");

                // A row whose own entry leaves the list in the same step as the row changes.
                s.Bar.FilterRows[3].Load(new NpcFilterGroup(SearchLogic.OR, [new NpcFilterCondition(NpcSearchType.Name, "x")], "Inner"));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Kind(3).SelectionBoxItem.Should().BeSameAs(s.Bar.FilterRows[3].Kind);
                s.Bar.FilterRows[3].Clear();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Kind(3).SelectionBoxItem.Should().BeSameAs(s.Bar.FilterRows[3].Kind);

                await Task.Delay(500);
                var bitmap = new RenderTargetBitmap(900, 700, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(window);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                await using var file = File.Create(Path.Combine(folder, $"npc-filters-{theme.Replace(' ', '-')}.png"));
                encoder.Save(file);
            }
            finally
            {
                window?.Close();
                Application.Current.Resources.MergedDictionaries.Remove(resources);
            }
        }
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
