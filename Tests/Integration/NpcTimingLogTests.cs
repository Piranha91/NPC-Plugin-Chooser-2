using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using NPC_Plugin_Chooser_2.Views;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration.Memory;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

[Collection(NpcChooserIntegrationCollection.Name)]
public class NpcTimingLogTests(WpfStaFixture sta)
{
    private static string ReadLiveReport(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void MissingTriggerPreservesPreviousReportAndUnwritableLogIsHarmless()
    {
        using var dir = new TempDir();
        string report = dir.WriteText("NpcTimings.html", "previous run");
        NpcTimingLog.OpenIfEnabled(dir.Path).Should().BeNull();
        dir.WriteText("LogNpcTimings.txt", "");
        using (File.Open(report, FileMode.Open, FileAccess.Read, FileShare.None))
            NpcTimingLog.OpenIfEnabled(dir.Path).Should().BeNull();
        File.ReadAllText(report).Should().Be("previous run");
    }

    [Fact]
    public void ConcurrentTilesKeepTheirSelectionAndEscapeNamesEvenAfterAnotherSelection()
    {
        using var dir = new TempDir();
        dir.WriteText("LogNpcTimings.txt", "");
        using var log = NpcTimingLog.OpenIfEnabled(dir.Path)!;
        var first = log.Start("First", "");
        var second = log.Start("Second", "");
        Parallel.For(0, 40, i => (i % 2 == 0 ? first : second).Fork($"<mod {i}>").Mark("Tile done"));

        // A partial report must be readable before the application exits.
        var rows = ReadLiveReport(dir.Combine("NpcTimings.html")).Split('\n').Where(l => l.Contains("Tile done")).ToArray();
        rows.Should().HaveCount(40);
        for (int i = 0; i < 40; i++)
        {
            var row = rows.Single(l => l.Contains($"&lt;mod {i}&gt;"));
            row.Should().Contain(i % 2 == 0 ? "#1</td><td>First" : "#2</td><td>Second");
        }

        log.Dispose();
        first.Mark("Late completion");
        File.ReadAllText(dir.Combine("NpcTimings.html")).Should().NotContain("Late completion");
    }

    // Use the real selection pipeline and Autofac tile factory without a game, GPU or network.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BrowseWithGenerationDisabledShowsInstalledChoiceAndFiltersMugshotOnlyChoice(bool enabled) =>
        sta.RunOnStaAsync(async () =>
        {
            using var guard = new StaticStateGuard(immediateSchedulers: false);
            FrontendVmHarness.InstallStaMainThreadScheduler();
            using var dir = new TempDir();
            if (enabled) dir.WriteText("LogNpcTimings.txt", "");
            using var log = NpcTimingLog.OpenIfEnabled(dir.Path);
            var settings = new Settings
            {
                SkyrimRelease = SkyrimRelease.SkyrimSE,
                ShowUninstalledMods = false,
                ShowNpcDescriptions = false
            };
            using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(), settings);
            var bar = harness.NpcSelectionBar;
            Reflect.SetField(bar, "_timingLog", log);
            var npc = new VM_NpcsMenuSelection(FormKey.Factory("012345:Skyrim.esm"), harness.Environment,
                bar, harness.Container.Resolve<Auxilliary>(), settings);
            var factory = harness.Container.Resolve<VM_ModSetting.FromModelFactory>();
            var mods = Reflect.GetField<List<VM_ModSetting>>(harness.ModsVm, "_allModSettingsInternal");
            var installed = factory(new ModSetting
            {
                DisplayName = "Local replacer", CorrespondingFolderPaths = [dir.Dir("local")]
            }, harness.ModsVm);
            var pack = factory(new ModSetting { DisplayName = "Mugshot only" }, harness.ModsVm);
            mods.AddRange([installed, pack]);
            npc.AppearanceMods.Add(installed);
            npc.AppearanceMods.Add(pack);

            // Let the throttled filter populate the real list before binding the view.
            // A pending Clear() would otherwise reset the ListBox's two-way selection
            // while the gallery is measuring its first tile.
            bar.IsProgrammaticNavigationInProgress = true;
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            bar.AllNpcs.Add(npc);
            bar.IsSortReversed = !bar.IsSortReversed;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (!bar.FilteredNpcs.Contains(npc))
                await Task.Delay(20, timeout.Token);
            bar.IsProgrammaticNavigationInProgress = false;

            var tiles = (await harness.SelectAndWaitAsync(npc))!;
            var report = dir.Combine("NpcTimings.html");
            tiles.Should().HaveCount(2);
            while (tiles.Any(t => t.MugshotSource == null) || tiles.Count(t => t.IsVisible) != 1 ||
                   (enabled && !ReadLiveReport(report).Contains("Apply visibility filters")))
                await Task.Delay(20, timeout.Token);

            tiles.Single(t => t.IsVisible).ModName.Should().Be("Local replacer");
            File.Exists(report).Should().Be(enabled);
            if (!enabled) return;
            ReadLiveReport(report).Should()
                .Contain("auto-generate=False").And.Contain("FaceFinder=False")
                .And.Contain("Total=2, installed=1, uninstalled=1")
                .And.Contain("Visible=1/2").And.Contain("Read and decode bitmap")
                .And.Contain("Apply image and dimensions").And.NotContain("Wait for FaceFinder")
                .And.NotContain(dir.Path);
            await CheckLayoutAsync(bar, report);
        });

    // Run the compiled gallery template in an off-screen window. Lock zoom so the test
    // doesn't need the application's global Splat registration for the image packer.
    private static async Task CheckLayoutAsync(VM_NpcSelectionBar bar, string report)
    {
        var resources = new ResourceDictionary
        {
            ["Lock3DViewToggleStyle"] = new Style(typeof(ToggleButton)),
            [typeof(MenuItem)] = new Style(typeof(MenuItem))
        };
        Application.Current.Resources.MergedDictionaries.Add(resources);
        var window = new Window
        {
            ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None,
            Width = 1200, Height = 800, Left = -32000, Top = -32000, Opacity = 0
        };
        try
        {
            bar.NpcsViewIsZoomLocked = true;
            window.Content = new NpcsView { ViewModel = bar, DataContext = bar };
            window.Show();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            ReadLiveReport(report).Should().Contain("Gallery layout check")
                .And.Contain("First tile visible and sized=True");
        }
        finally
        {
            window.Close();
            Application.Current.Resources.MergedDictionaries.Remove(resources);
        }
    }
}
