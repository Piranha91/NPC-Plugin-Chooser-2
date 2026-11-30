using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FluentAssertions;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;
using Xunit;
using Xunit.Abstractions;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

/// <summary>
/// The override-need prompt (<see cref="OverrideNeedPromptWindow"/>) rendered off screen in every theme,
/// saved under NPC2_UI_TRACE_DIR (or ui-traces beside the test binaries) for review, and its row
/// recommendations checked: race findings recommend Include As New, armature-only findings Include.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class OverrideNeedPromptUiRenderTests
{
    private static readonly string[] Themes = { "Dark", "Light", "GitHub Light", "Tokyo Night" };
    private readonly WpfStaFixture _sta;
    private readonly ITestOutputHelper _output;

    public OverrideNeedPromptUiRenderTests(WpfStaFixture sta, ITestOutputHelper output)
    {
        _sta = sta;
        _output = output;
    }

    private static OverrideNeedFinding F(OverrideNeedKind kind, string npcFk, string npc, string record, string detail) => new()
    {
        Kind = kind, NpcFormKey = MutagenFixtures.Fk(npcFk), NpcLabel = npc,
        RecordFormKey = MutagenFixtures.Fk("013746:Skyrim.esm"), RecordLabel = record, Detail = detail,
    };

    private static IEnumerable<VM_OverrideNeedRow> Rows() => new[]
    {
        new VM_OverrideNeedRow("Nord Faces Overhaul", new[]
        {
            F(OverrideNeedKind.RaceHeadDefaults, "090738:Skyrim.esm", "'Christer' (dunMistwatchChrister)", "'Nord' (NordRace)",
                "race 'Nord' (NordRace): the load order's default head part(s) MaleHeadNord replace the mod's MaleHeadNordHPH"),
            F(OverrideNeedKind.RaceHeadDefaults, "013479:Skyrim.esm", "'Orgnar' (Orgnar)", "'Nord' (NordRace)",
                "race 'Nord' (NordRace): the load order's default head part(s) MaleHeadNord replace the mod's MaleHeadNordHPH"),
        }),
        new VM_OverrideNeedRow("Iron Helm Clones", new[]
        {
            F(OverrideNeedKind.ArmatureRace, "090738:Skyrim.esm", "'Christer' (dunMistwatchChrister)", "'Iron Helmet' (N2B_IronHelmet)",
                "outfit 'Iron Helmet' (N2B_IronHelmet) has no armature for race 'Nord' (N2B_NordCloneRace) without the mod's overrides"),
        }),
    };

    private static void DoEvents()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public async Task Prompt_RenderedInEveryTheme_WithRecommendationsPreselected()
    {
        await _sta.RunOnStaAsync(() =>
        {
            using var guard = new StaticStateGuard(immediateSchedulers: false);
            var folder = Environment.GetEnvironmentVariable("NPC2_UI_TRACE_DIR");
            if (string.IsNullOrWhiteSpace(folder)) folder = Path.Combine(AppContext.BaseDirectory, "ui-traces");
            Directory.CreateDirectory(folder);

            foreach (var themeName in Themes)
            {
                using var theme = new WigHeadgearUiRenderTests.AppliedTheme(themeName);
                var vm = new VM_OverrideNeedPrompt(Rows());
                var window = new OverrideNeedPromptWindow
                {
                    DataContext = vm, WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false,
                };
                window.Show();
                DoEvents();
                try
                {
                    vm.Rows.Select(r => r.SelectedChoice).Should().Equal(
                        OverrideNeedChoice.Include,           // "Iron Helm Clones" sorts first: armature only
                        OverrideNeedChoice.IncludeAsNew);     // race head defaults
                    vm.Rows[1].Reasons.Should().ContainSingle()
                        .Which.Should().StartWith("Dark or missing face").And.Contain("Christer").And.Contain("Orgnar");

                    var client = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
                    int w = (int)Math.Ceiling(client.ActualWidth), h = (int)Math.Ceiling(client.ActualHeight);
                    var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                    var backdrop = new DrawingVisual();
                    using (var dc = backdrop.RenderOpen()) dc.DrawRectangle(theme.Brush("PrimaryBackground"), null, new Rect(0, 0, w, h));
                    bitmap.Render(backdrop);
                    bitmap.Render(window);
                    var path = Path.Combine(folder, $"override-need-prompt-{themeName.Replace(' ', '-')}.png");
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bitmap));
                    using (var s = File.Create(path)) enc.Save(s);
                    _output.WriteLine($"wrote {path} ({w}x{h})");
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }
}
