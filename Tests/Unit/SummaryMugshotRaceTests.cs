using System.IO;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// A real image set while the placeholder decodes is not overwritten by the placeholder.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class SummaryMugshotRaceTests
{
    private readonly WpfStaFixture _sta;
    public SummaryMugshotRaceTests(WpfStaFixture sta) => _sta = sta;

    [Fact]
    public Task RealImage_SetWhilePlaceholderDecodes_IsNotOverwritten() => _sta.RunOnStaAsync(async () =>
    {
        using var dir = new TempDir("summary_race");
        string real = Path.Combine(dir.Path, "real.png");
        var bmp = BitmapSource.Create(8, 6, 96, 96, PixelFormats.Bgra32, null, new byte[8 * 6 * 4], 8 * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using (var fs = File.Create(real)) enc.Save(fs);

        var npc = new FormKey(ModKey.FromFileName("Faces.esp"), 0x801);
        // No mugshot yet: the constructor starts decoding the placeholder.
        var tile = new VM_SummaryMugshot(Path.Combine(dir.Path, "missing.png"), npc, npc, "Iona", "Alt Face 1",
            "Iona", false, false, false, "", false, "", hasMugshot: false,
            null!, null!, null, null!, null!, null!, null!, null!);

        // The generated image is found before that decode finishes.
        Reflect.InvokeVoid(tile, "SetImageSource", real);

        for (int i = 0; i < 100 && !tile.IsInitialImageLoaded; i++) await Task.Delay(20);
        await Task.Delay(200); // let a late placeholder decode land, if any

        ((BitmapSource)tile.MugshotSource!).PixelWidth.Should().Be(8, "the placeholder (750 px) must not replace the real image");
        tile.HasMugshot.Should().BeTrue();
        tile.OriginalPixelWidth.Should().Be(8, "packing needs the real image's size");
        tile.IsInitialImageLoaded.Should().BeTrue("the Favorites window refits when a tile's image has loaded");
        tile.Dispose();
    });
}
