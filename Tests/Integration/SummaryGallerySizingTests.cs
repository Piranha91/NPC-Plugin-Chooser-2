using System.IO;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration.Memory;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;
using Splat;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

[Collection(NpcChooserIntegrationCollection.Name)]
public class SummaryGallerySizingTests(WpfStaFixture sta)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task LateMugshot_UsesCurrentGalleryZoomWithoutReset(bool locked, bool manual) => sta.RunOnStaAsync(async () =>
    {
        using var guard = new StaticStateGuard(immediateSchedulers: false);
        FrontendVmHarness.InstallStaMainThreadScheduler();
        using var dir = new TempDir("summary_zoom");
        const int pageSize = 50;
        var settings = new Settings
        {
            SummaryViewIsZoomLocked = locked, SummaryViewZoomLevel = 20, MaxNpcsPerPageSummaryView = pageSize
        };
        var plugin = ModKey.FromFileName("Faces.esp");
        var late = new FormKey(plugin, 0x800 + pageSize - 1);
        for (uint i = 0; i <= pageSize; i++)
        {
            var key = new FormKey(plugin, 0x800 + i);
            settings.SelectedAppearanceMods[key] = ("Faces", key);
        }
        using var harness = new FrontendVmHarness(NpcChooserTestEnvironment.Invalid(), settings);
        // Leave one file empty until after the first layout, regardless of decode speed.
        var path = dir.WriteText("late.png", "");
        Reflect.GetField<Dictionary<FormKey, List<(string, string)>>>(harness.NpcSelectionBar,
            "_downloadedMugshotData")[late] = [("Faces", path)];
        var vm = harness.Container.Resolve<VM_Summary>();
        // Let the initial throttled page change finish before activating the view.
        await vm.RefreshImageSizesObservable.FirstAsync().ToTask().WaitAsync(TimeSpan.FromSeconds(5));

        var resources = new ResourceDictionary { [typeof(MenuItem)] = new Style(typeof(MenuItem)) };
        Application.Current.Resources.MergedDictionaries.Add(resources);
        Locator.CurrentMutable.Register(() => vm, typeof(VM_Summary));
        Locator.CurrentMutable.Register(() => harness.Container.Resolve<ImagePacker>(), typeof(ImagePacker));
        var window = new Window
        {
            Width = 1920, Height = 955, Left = -32000, Top = -32000,
            ShowInTaskbar = false, ShowActivated = false
        };
        try
        {
            window.Content = new SummaryView();
            window.Show();
            vm.GalleryItems.Should().HaveCount(pageSize);
            var ready = vm.GalleryItems.First();
            var pending = vm.GalleryItems.Single(t => t.TargetNpcFormKey == late);
            await WaitUntilAsync(() => vm.GalleryItems.Count(t => t.IsInitialImageLoaded) == pageSize - 1 && !pending.HasMugshot);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            ready.ImageWidth.Should().BeInRange(1, ready.OriginalDipWidth - 1);
            pending.IsInitialImageLoaded.Should().BeFalse();

            if (manual)
            {
                vm.SummaryViewHasUserManuallyZoomed = true;
                vm.SummaryViewZoomLevel = 20;
                await WaitUntilAsync(() => Math.Abs(ready.ImageWidth - ready.OriginalDipWidth * 0.2) < 0.001);
            }

            File.Copy(ready.ImagePath, path, overwrite: true);
            await pending.LoadInitialImageAsync();
            pending.IsInitialImageLoaded.Should().BeTrue();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            vm.GalleryItems.Should().OnlyContain(t => t.ImageWidth == ready.ImageWidth && t.ImageHeight == ready.ImageHeight);
            if (locked || manual)
            {
                vm.SummaryViewZoomLevel.Should().Be(20);
                pending.ImageWidth.Should().BeApproximately(pending.OriginalDipWidth * 0.2, 0.001);
            }

            vm.CurrentPage = 2;
            await WaitUntilAsync(() => vm.GalleryItems.Count == 1 && vm.GalleryItems[0].IsInitialImageLoaded);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var last = vm.GalleryItems.Single();
            if (locked) last.ImageWidth.Should().BeApproximately(ready.ImageWidth, 0.001);
            else
            {
                last.ImageWidth.Should().BeGreaterThan(ready.ImageWidth);
                last.ImageWidth.Should().NotBe(last.OriginalDipWidth);
            }
        }
        finally
        {
            window.Close();
            Locator.CurrentMutable.UnregisterCurrent(typeof(ImagePacker));
            Locator.CurrentMutable.UnregisterCurrent(typeof(VM_Summary));
            Application.Current.Resources.MergedDictionaries.Remove(resources);
        }
    });

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        condition().Should().BeTrue("the gallery should finish loading and sizing within five seconds");
    }
}
