using System.IO;
using System.Reactive.Linq;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows;
using Autofac;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration.Memory;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;
using ReactiveUI;
using SkyRender;
using SkyRender.Character;
using SkyRender.Character.Views;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

[Collection(NpcChooserIntegrationCollection.Name)]
public class RerenderWithLoggingMenuTests(WpfStaFixture sta)
{
    [Fact]
    public Task PreviewButtonFollowsShaderToggleAndBindsToItsWindow() => sta.RunOnStaAsync(() =>
    {
        var window = new FullScreen3DPreviewView();
        try
        {
            var preview = (UC_InternalMugshotPreview)window.FindName("PreviewControl");
            var panel = (UC_CharacterViewerRenderPanel)preview.FindName("RenderPanel");
            var shader = (CheckBox)panel.FindName("ShaderTroubleshootingCheck");
            var row = (Panel)shader.Parent;
            var button = Assert.IsType<Button>(row.Children[row.Children.IndexOf(shader) + 1]);
            Assert.Equal("Re-render with logging", button.Content);

            using var command = ReactiveCommand.Create(() => { });
            preview.DataContext = new Commands(command);
            button.GetBindingExpression(Button.CommandProperty)!.UpdateTarget();
            Assert.Same(command, button.Command);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task GalleryMenuBindsOnlyForGeneratedMugshots(bool modsTab) => sta.RunOnStaAsync(async () =>
    {
        var resources = new ResourceDictionary
        {
            ["Lock3DViewToggleStyle"] = new Style(typeof(ToggleButton)),
            [typeof(MenuItem)] = new Style(typeof(MenuItem))
        };
        Application.Current.Resources.MergedDictionaries.Add(resources);
        try
        {
            FrameworkElement view = modsTab ? new ModsView() : new NpcsView();
            var gallery = (ItemsControl)view.FindName(modsTab ? "MugshotsItemsControl" : "AppearanceModsItemsControl");
            var tile = (Border)gallery.ItemTemplate.LoadContent();
            var menu = tile.ContextMenu;
            menu.PlacementTarget = tile;
            using var command = ReactiveCommand.Create(() => { });
            var action = menu.Items.OfType<MenuItem>().Single(x => Equals(x.Header, "Re-render with logging"));
            menu.DataContext = new Commands(command, true);
            menu.Opacity = 0;
            menu.IsOpen = true;
            try
            {
                await menu.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                Assert.Same(command, action.Command);
                Assert.Equal(Visibility.Visible, action.Visibility);
                if (!modsTab)
                    Assert.Equal("Delete Mugshot", ((MenuItem)menu.Items[menu.Items.IndexOf(action) - 1]).Header);
                menu.DataContext = new Commands(command, false);
                await menu.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                Assert.Equal(Visibility.Collapsed, action.Visibility);
            }
            finally { menu.IsOpen = false; }
        }
        finally { Application.Current.Resources.MergedDictionaries.Remove(resources); }
    });

    [Fact]
    public Task FailedPreviewCanBeRetriedWithLoggingJustForItsSource() => sta.RunOnStaAsync(async () =>
    {
        using var guard = new StaticStateGuard();
        var settings = new Settings();
        using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(), settings);
        using var vm = harness.Container.Resolve<VM_InternalMugshotPreview>();
        var npc = new FormKey(ModKey.FromNameAndExtension("Source.esp"), 0x801);
        var target = new FormKey(ModKey.FromNameAndExtension("Target.esp"), 0x802);
        var mod = new ModSetting { DisplayName = "PreviewTest-" + Guid.NewGuid().ToString("N") };
        string folder = Path.Combine(AppContext.BaseDirectory, "RenderLogs");
        string pattern = mod.DisplayName + "_*_Preview.txt";
        await vm.LoadAsync(npc, mod, target);
        Assert.True(((ICommand)vm.RerenderWithLoggingCommand).CanExecute(null));
        Assert.Empty(Directory.Exists(folder) ? Directory.GetFiles(folder, pattern) : Array.Empty<string>());
        try
        {
            await vm.RerenderWithLoggingCommand.Execute();
            string file = Assert.Single(Directory.GetFiles(folder, pattern));
            string trace = File.ReadAllText(file);
            Assert.Contains($"Mod=[{mod.DisplayName}] NPC=[{npc}]", trace);
            Assert.Contains("Ended:", trace);
            Assert.False(settings.InternalMugshot.LogRenderLogic);
        }
        finally
        {
            if (Directory.Exists(folder))
                foreach (string file in Directory.GetFiles(folder, pattern)) File.Delete(file);
        }
    });

    [Fact]
    public Task CreatingAnotherViewerKeepsVerboseDiagnosticsUntilCaptureEnds() => sta.RunOnStaAsync(() =>
    {
        using var guard = new StaticStateGuard();
        using var temp = new TempDir();
        var settings = new Settings();
        using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(), settings);
        var logs = harness.Container.Resolve<RenderLogCapture>();
        var gate = harness.Container.Resolve<RenderLogGate>();

        using var capture = Assert.IsType<RenderLogCapture.Session>(logs.Open(temp.Combine("Mugshot.txt"), "Mugshot", verbose: true));
        // SkyRender creates a viewer on its GL thread for every offscreen portrait.
        using var viewer = harness.Container.Resolve<VM_CharacterViewer>();
        Assert.True(gate.Verbose);
        Assert.False(settings.InternalMugshot.VerboseLog);
        capture.Dispose();
        Assert.False(gate.Verbose);
        Assert.False(viewer.VerboseLog);
        return Task.CompletedTask;
    });

    public sealed record Commands(ICommand RerenderWithLoggingCommand, bool CanRerenderWithLogging = true)
    {
        public string DeleteMugshotHeader => "Delete Mugshot";
    }
}
