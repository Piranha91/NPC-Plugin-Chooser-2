using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FluentAssertions;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;
using Xunit;
using Xunit.Abstractions;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

/// <summary>
/// 2.2.7 wig warnings (bench items N6 and N15): renders the new pieces of UI to PNG files in the
/// app's four themes, for someone who cannot run the app, the way
/// <see cref="WigHeadgearUiRenderTests"/> does: the runtime-outfit wig window (real XAML, real view
/// model, shown off-screen, title bar not in the picture), in the normal state and in plain Create
/// output where only Continue and Cancel are offered; and the selected mugshot's border in its
/// three states. The mugshot is NOT the real NpcsView tile (that needs the whole view): it is a
/// Border with the tile's thickness (3) and the production brushes, around a grey stand-in for the
/// picture. Files go to <c>NPC2_UI_TRACE_DIR</c>, else <c>ui-traces</c> beside the test assembly.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class WigWarningsUiRenderTests
{
    private static readonly string[] Themes = { "Dark", "Light", "GitHub Light", "Tokyo Night" };

    private readonly WpfStaFixture _sta;
    private readonly ITestOutputHelper _output;

    public WigWarningsUiRenderTests(WpfStaFixture sta, ITestOutputHelper output)
    {
        _sta = sta;
        _output = output;
    }

    private static string OutputFolder()
    {
        var folder = Environment.GetEnvironmentVariable("NPC2_UI_TRACE_DIR");
        if (string.IsNullOrWhiteSpace(folder)) folder = Path.Combine(AppContext.BaseDirectory, "ui-traces");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string FileName(string what, string theme) => $"{what}-{theme.Replace(' ', '-')}.png";

    private static void DoEvents()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static RenderTargetBitmap Render(Visual visual, int width, int height, Brush? background = null)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        if (background != null)
        {
            var backdrop = new DrawingVisual();
            using (var dc = backdrop.RenderOpen()) dc.DrawRectangle(background, null, new Rect(0, 0, width, height));
            bitmap.Render(backdrop);
        }
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void SavePng(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static Color PixelAt(BitmapSource bitmap, int x, int y)
    {
        var px = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), px, 4, 0);
        return Color.FromArgb(px[3], px[2], px[1], px[0]);
    }

    private static bool Near(Color a, Color b, int tolerance = 8) =>
        Math.Abs(a.R - b.R) <= tolerance && Math.Abs(a.G - b.G) <= tolerance && Math.Abs(a.B - b.B) <= tolerance;

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // The runtime-outfit wig window (N15 c)
    // ---------------------------------------------------------------------------------------------

    private static IReadOnlyList<RuntimeOutfitWigCase> Cases()
    {
        var auri = MutagenFixtures.Fk("000D62:018Auri.esp");
        var lydia = MutagenFixtures.Fk("0A2C94:Skyrim.esm");
        var ysolda = MutagenFixtures.Fk("013BAB:Skyrim.esm");
        var spid = NPC_Plugin_Chooser_2.Tests.Unit.RuntimeOutfitWigUiRulesTests.AuriRisk(npc: auri);
        var sky = NPC_Plugin_Chooser_2.Tests.Unit.RuntimeOutfitWigUiRulesTests.AuriRisk(npc: lydia) with
        {
            WigPieces = new[] { (MutagenFixtures.Fk("000801:High Poly NPC Overhaul.esp"), "HighPoly_Wig_HairFemaleNord03") },
            Distributor = "SkyPatcher: Guards Armor Replacer.ini (line 12)",
            DistributedOutfitLabel = "GuardOutfitWhiterun",
        };
        var suspended = NPC_Plugin_Chooser_2.Tests.Unit.RuntimeOutfitWigUiRulesTests.AuriRisk(lossPredicted: false, npc: ysolda);
        return new[]
        {
            new RuntimeOutfitWigCase(auri, "Auri | 018Auri | 000D62:018Auri.esp", "FoxGlove Auri", spid),
            new RuntimeOutfitWigCase(lydia, "Lydia | HousecarlWhiterun | 0A2C94:Skyrim.esm", "High Poly NPC Overhaul", sky),
            new RuntimeOutfitWigCase(ysolda, "Ysolda | Ysolda | 013BAB:Skyrim.esm", "FoxGlove Auri", suspended),
        };
    }

    private static RuntimeOutfitWigWindow ShowOffScreen(VM_RuntimeOutfitWigWindow vm)
    {
        var window = new RuntimeOutfitWigWindow
        {
            DataContext = vm,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            Height = 520,
        };
        window.Show();
        DoEvents();
        return window;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RuntimeOutfitWigWindow_RenderedInEveryTheme(bool canConvert)
    {
        await _sta.RunOnStaAsync(() =>
        {
            using var guard = new StaticStateGuard(immediateSchedulers: false);
            string folder = OutputFolder();

            foreach (var themeName in Themes)
            {
                using var theme = new WigHeadgearUiRenderTests.AppliedTheme(themeName);
                using var vm = new VM_RuntimeOutfitWigWindow(Cases(), canConvert);
                var window = ShowOffScreen(vm);
                try
                {
                    window.Title.Should().Be(VM_RuntimeOutfitWigWindow.WindowTitle);
                    var content = (FrameworkElement)window.Content;
                    var client = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
                    int width = (int)Math.Ceiling(client.ActualWidth);
                    int height = (int)Math.Ceiling(client.ActualHeight);

                    var bitmap = Render(window, width, height, theme.Brush("PrimaryBackground"));
                    string path = Path.Combine(folder,
                        FileName(canConvert ? "runtime-outfit-wig-window" : "runtime-outfit-wig-window-plain-create", themeName));
                    SavePng(bitmap, path);
                    _output.WriteLine($"wrote {path} ({width}x{height})");

                    var texts = Descendants<TextBlock>(content).Select(t => t.Text).ToList();
                    texts.Should().Contain(VM_RuntimeOutfitWigWindow.ExplanationText);
                    texts.Should().Contain("3 NPCs in 3 groups");
                    texts.Should().Contain(RuntimeOutfitWigGrouping.Describe(Cases()[0].Risk));

                    var note = Descendants<TextBlock>(content).Single(t => t.Text == VM_RuntimeOutfitWigWindow.CannotConvertText);
                    note.Visibility.Should().Be(canConvert ? Visibility.Collapsed : Visibility.Visible);

                    Descendants<HelpButton>(content).Single().TopicId.Should()
                        .Be(NPC_Plugin_Chooser_2.View_Models.Help.HelpTopicIds.WigsAndRuntimeOutfits);
                    var buttons = Descendants<Button>(content).Where(b => b is not HelpButton).ToList();
                    buttons.Select(b => b.Content as string).Should().Equal(
                        "Continue (the wig may be lost)", "Forward the wig to the skin", "Convert to Headparts", "Cancel run");
                    buttons.Should().NotContain(b => b.IsDefault, "Enter must not choose for the user");
                    buttons[1].IsEnabled.Should().Be(canConvert);
                    buttons[2].IsEnabled.Should().Be(canConvert);
                    buttons[0].IsEnabled.Should().BeTrue();
                    buttons[3].IsEnabled.Should().BeTrue();

                    Descendants<CheckBox>(content).Single().Content.Should().Be("Remember this choice for these NPCs");
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }

    // ---------------------------------------------------------------------------------------------
    // The selected mugshot's border (N15 b)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task MugshotBorder_ThreeStates_RenderedInEveryTheme()
    {
        await _sta.RunOnStaAsync(() =>
        {
            using var guard = new StaticStateGuard();
            string folder = OutputFolder();
            var green = Colors.LimeGreen;
            var orange = NpcSelectionIndicatorRules.FallbackOrange;

            foreach (var themeName in Themes)
            {
                using var theme = new WigHeadgearUiRenderTests.AppliedTheme(themeName);
                var background = theme.Brush("SecondaryBackground");

                var tiles = new List<(string Label, Brush Brush, Border Tile)>();
                Border Tile(string label, Brush brush)
                {
                    var tile = new Border
                    {
                        BorderThickness = new Thickness(3),
                        BorderBrush = brush,
                        Width = 120,
                        Height = 150,
                        Margin = new Thickness(0, 0, 16, 0),
                        Child = new Border { Background = new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x70)) },
                    };
                    tiles.Add((label, brush, tile));
                    var column = new StackPanel();
                    column.Children.Add(tile);
                    column.Children.Add(new TextBlock { Text = label, Width = 120, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 16, 0) });
                    return new Border { Child = column };
                }

                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(Tile("Selected", new SolidColorBrush(green)));
                row.Children.Add(Tile("Selected; the wig rides an outfit a distributor replaces",
                    NpcSelectionIndicatorRules.SelectedMugshotWithOutfitWigRiskBrush));
                row.Children.Add(Tile("Not selected", Brushes.Transparent));

                var content = new StackPanel();
                content.Children.Add(new TextBlock
                {
                    Text = $"Mugshot border, theme '{themeName}'", FontSize = 15, FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 0, 10),
                });
                content.Children.Add(row);
                var zoomed = new Border
                {
                    Child = new Border
                    {
                        BorderThickness = new Thickness(3), Width = 40, Height = 30,
                        BorderBrush = NpcSelectionIndicatorRules.SelectedMugshotWithOutfitWigRiskBrush,
                    },
                    LayoutTransform = new ScaleTransform(6, 6), Margin = new Thickness(0, 14, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                content.Children.Add(new TextBlock { Text = "Hatched border, enlarged 6x", Margin = new Thickness(0, 14, 0, 0) });
                content.Children.Add(zoomed);

                var root = new Border { Background = background, Padding = new Thickness(16), Child = content, UseLayoutRounding = true, SnapsToDevicePixels = true };
                System.Windows.Documents.TextElement.SetForeground(root, theme.Brush("PrimaryForeground"));
                root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                root.Arrange(new Rect(root.DesiredSize));
                root.UpdateLayout();

                int width = (int)Math.Ceiling(root.ActualWidth);
                int height = (int)Math.Ceiling(root.ActualHeight);
                var bitmap = Render(root, width, height);
                string path = Path.Combine(folder, FileName("mugshot-border", themeName));
                SavePng(bitmap, path);
                _output.WriteLine($"wrote {path} ({width}x{height})");

                // The hatched tile's left border carries both colours, about evenly.
                var hatched = tiles[1].Tile;
                var origin = hatched.TranslatePoint(new Point(0, 0), root);
                int left = (int)Math.Round(origin.X), top = (int)Math.Round(origin.Y);
                var seen = new List<Color>();
                for (int y = top + 4; y < top + (int)hatched.ActualHeight - 4; y++)
                for (int x = left; x < left + 3; x++)
                    seen.Add(PixelAt(bitmap, x, y));
                seen.Should().Contain(c => Near(c, green), $"[{themeName}] the selected green stays");
                seen.Should().Contain(c => Near(c, orange), $"[{themeName}] with orange hatches");
                double share = seen.Count(c => Near(c, orange)) / (double)seen.Count;
                share.Should().BeInRange(0.2, 0.8);

                // The plain selected tile is one flat green, as before.
                var plain = tiles[0].Tile;
                var o2 = plain.TranslatePoint(new Point(0, 0), root);
                for (int y = (int)o2.Y + 4; y < (int)o2.Y + 40; y++)
                    PixelAt(bitmap, (int)Math.Round(o2.X) + 1, y).Should().Be(green);
            }
        });
    }
}
