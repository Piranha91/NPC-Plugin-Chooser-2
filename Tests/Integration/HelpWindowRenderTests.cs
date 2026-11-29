using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FluentAssertions;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models.Help;
using NPC_Plugin_Chooser_2.Views;
using Xunit;
using Xunit.Abstractions;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

/// <summary>
/// Renders the in-app help window (real XAML, real catalog text, pictures from the copied
/// <c>Help\</c> folder) to PNG in the app's four themes, the way <see cref="WigWarningsUiRenderTests"/>
/// renders the pre-run windows: shown off-screen, title bar not in the picture. One text-only
/// topic and every topic that has pictures. Files go to <c>NPC2_UI_TRACE_DIR</c>, else
/// <c>ui-traces</c> beside the test assembly.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class HelpWindowRenderTests
{
    private static readonly string[] Themes = { "Dark", "Light", "GitHub Light", "Tokyo Night" };

    private readonly WpfStaFixture _sta;
    private readonly ITestOutputHelper _output;

    public HelpWindowRenderTests(WpfStaFixture sta, ITestOutputHelper output)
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

    private static void DoEvents()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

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

    public static IEnumerable<object[]> Topics() =>
        new[] { HelpTopicIds.PatchingMode, HelpTopicIds.WigsAndRuntimeOutfits }
            .Concat(HelpTopicCatalog.All.Where(t => t.Pictures.Count > 0).Select(t => t.Id))
            .Select(id => new object[] { id });

    [Theory]
    [MemberData(nameof(Topics))]
    public async Task HelpWindow_RenderedInEveryTheme(string topicId)
    {
        await _sta.RunOnStaAsync(() =>
        {
            using var guard = new StaticStateGuard(immediateSchedulers: false);
            string folder = OutputFolder();
            var topic = HelpTopicCatalog.Get(topicId);

            foreach (var themeName in Themes)
            {
                using var theme = new WigHeadgearUiRenderTests.AppliedTheme(themeName);
                var window = new HelpWindow
                {
                    DataContext = new VM_HelpWindow(topic),
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -32000,
                    Top = -32000,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Width = 760,
                    Height = 2400, // tall enough that nothing is scrolled away in the picture
                };
                window.Show();
                DoEvents();
                try
                {
                    window.Title.Should().Be(topic.Title);
                    var content = (FrameworkElement)window.Content;
                    var stack = Descendants<StackPanel>(content).First();
                    var client = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
                    int width = (int)Math.Ceiling(client.ActualWidth);
                    // Down to the bottom of the text and pictures, plus the Close button row.
                    int height = Math.Min((int)Math.Ceiling(client.ActualHeight),
                        (int)Math.Ceiling(stack.ActualHeight + stack.Margin.Top + stack.Margin.Bottom + 48));

                    var bitmap = new RenderTargetBitmap(width, (int)Math.Ceiling(client.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    var backdrop = new DrawingVisual();
                    using (var dc = backdrop.RenderOpen())
                        dc.DrawRectangle(theme.Brush("PrimaryBackground"), null, new Rect(0, 0, width, client.ActualHeight));
                    bitmap.Render(backdrop);
                    bitmap.Render(window);
                    var cropped = new CroppedBitmap(bitmap, new Int32Rect(0, 0, width, height));

                    string path = Path.Combine(folder, $"help-{topicId}-{themeName.Replace(' ', '-')}.png");
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(cropped));
                    using (var stream = File.Create(path)) encoder.Save(stream);
                    _output.WriteLine($"wrote {path} ({width}x{height})");

                    var texts = Descendants<TextBlock>(content).Select(t => t.Text).ToList();
                    texts.Should().Contain(topic.Title);
                    var expectedPictures = topic.Pictures.Count(p =>
                        File.Exists(Path.Combine(VM_HelpWindow.PictureFolder, p.FileName)));
                    Descendants<Image>(content).Count().Should().Be(expectedPictures);
                    _output.WriteLine($"{topic.Code}: {expectedPictures} of {topic.Pictures.Count} pictures found");
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }
}
