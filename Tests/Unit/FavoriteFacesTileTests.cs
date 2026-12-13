using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Favorites tiles are decoded at tile size and hidden, not rebuilt, by filter changes.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class FavoriteFacesTileTests
{
    private readonly WpfStaFixture _sta;
    public FavoriteFacesTileTests(WpfStaFixture sta) => _sta = sta;

    private sealed class WindowContext
    {
        public BulkObservableCollection<VM_SummaryMugshot> FavoriteMugshots { get; } = new();
    }

    private static string WriteMugshot(string dir, int size)
    {
        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, new byte[size * size * 4], size * 4);
        string path = Path.Combine(dir, $"mugshot{size}.png");
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
        return path;
    }

    private static VM_SummaryMugshot Tile(string imagePath, string name) => new(
        imagePath, FormKey.Null, FormKey.Null, name, "Some Mod", name,
        false, false, false, "", false, "", true,
        null!, null!, null, null!, null!, null!, null!, null!);

    private static async Task WaitForImageAsync(VM_SummaryMugshot tile)
    {
        for (int i = 0; i < 200 && !tile.IsInitialImageLoaded; i++) await Task.Delay(25);
        tile.IsInitialImageLoaded.Should().BeTrue();
    }

    [Fact]
    public async Task FullSizeMugshot_IsKeptAtTileSize_WithItsRealDimensionsForPacking()
    {
        using var dir = new TempDir("fav_thumb");
        string path = WriteMugshot(dir.Path, 750);
        await _sta.RunOnStaAsync(async () =>
        {
            var tile = Tile(path, "Nord");
            await WaitForImageAsync(tile);

            ((BitmapSource)tile.MugshotSource!).PixelWidth.Should().Be(VM_SummaryMugshot.ThumbnailDecodeWidth);
            tile.OriginalPixelWidth.Should().Be(750);
            tile.OriginalDipWidth.Should().Be(750);

            // Few tiles shown: the packer draws this one wider than the reduced decode.
            tile.ImageWidth = 600;
            for (int i = 0; i < 200 && ((BitmapSource)tile.MugshotSource!).PixelWidth != 750; i++) await Task.Delay(25);
            ((BitmapSource)tile.MugshotSource!).PixelWidth.Should().Be(750);
            tile.Dispose();
        });
    }

    [Fact]
    public async Task CropToTheCommonSize_KeepsTheReducedScale_AndPacksAtTheCommonSize()
    {
        using var dir = new TempDir("fav_crop");
        string common = WriteMugshot(dir.Path, 750);
        string wide = Path.Combine(dir.Path, "wide.png");
        var bmp = BitmapSource.Create(900, 750, 96, 96, PixelFormats.Bgra32, null, new byte[900 * 750 * 4], 900 * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using (var fs = File.Create(wide)) enc.Save(fs);

        await _sta.RunOnStaAsync(async () =>
        {
            var tiles = new[] { Tile(common, "a"), Tile(common, "b"), Tile(wide, "c") };
            foreach (var t in tiles) await WaitForImageAsync(t);

            new ImagePacker().FitOriginalImagesToContainer(
                new System.Collections.ObjectModel.ObservableCollection<IHasMugshotImage>(tiles), 500, 500, 5, normalizeAndCropImages: true);

            // Cropped to the common 750x750 shape at the reduced width, not stretched to 750 px.
            var cropped = (BitmapSource)tiles[2].MugshotSource!;
            cropped.PixelWidth.Should().Be(VM_SummaryMugshot.ThumbnailDecodeWidth);
            cropped.PixelHeight.Should().Be(VM_SummaryMugshot.ThumbnailDecodeWidth);
            tiles[2].OriginalPixelWidth.Should().Be(750);
            tiles[2].ImageWidth.Should().Be(tiles[0].ImageWidth);
            tiles[2].CreateFullScreenImage().ImagePath.Should().Be(wide);

            // On zoom, read the original file and preserve the square crop at full resolution.
            tiles[2].ImageWidth = 600;
            for (int i = 0; i < 200 && ReferenceEquals(tiles[2].MugshotSource, cropped); i++) await Task.Delay(25);
            var full = (BitmapSource)tiles[2].MugshotSource!;
            full.PixelWidth.Should().Be(750);
            full.PixelHeight.Should().Be(750);
            tiles[2].CreateFullScreenImage().MugshotSource.Should().BeSameAs(full);
            foreach (var t in tiles) t.Dispose();
        });
    }

    [Fact]
    public async Task FilterChange_HidesTilesWithoutRebuildingThem()
    {
        using var dir = new TempDir("fav_filter");
        string path = WriteMugshot(dir.Path, 64);
        await _sta.RunOnStaAsync(async () =>
        {
            var context = new WindowContext();
            var tiles = Enumerable.Range(0, 6).Select(i => Tile(path, i < 4 ? $"Nord {i}" : $"Elf {i}")).ToList();
            foreach (var t in tiles) await WaitForImageAsync(t);
            context.FavoriteMugshots.ReplaceAll(tiles);

            var window = new FavoriteFacesWindow { DataContext = context, Width = 800, Height = 600, ShowActivated = false };
            window.Show();
            try
            {
                var items = (ItemsControl)window.FindName("FavoritesItemsControl");
                void Settle() => window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Settle();
                var before = tiles.Select(t => items.ItemContainerGenerator.ContainerFromItem(t)).ToList();
                before.Should().OnlyContain(c => c != null);

                foreach (var t in tiles) t.IsFilteredIn = t.NpcDisplayName.StartsWith("Elf");   // switch to elves
                Settle();
                foreach (var t in tiles) t.IsFilteredIn = t.NpcDisplayName.StartsWith("Nord");  // and back
                Settle();

                var after = tiles.Select(t => items.ItemContainerGenerator.ContainerFromItem(t)).ToList();
                after.Should().Equal(before, (a, b) => ReferenceEquals(a, b));
                after.Select(c => ((UIElement)c).Visibility).Should().Equal(
                    Visibility.Visible, Visibility.Visible, Visibility.Visible, Visibility.Visible,
                    Visibility.Collapsed, Visibility.Collapsed);
            }
            finally
            {
                window.Close();
                foreach (var t in tiles) t.Dispose();
            }
        });
    }
}
