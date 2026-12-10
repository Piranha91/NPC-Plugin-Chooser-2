using System.IO;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost.Adapters;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using SkyRender;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

public class RenderLogCaptureTests
{
    [Fact]
    public async Task OverlappingRendersRouteOnlyTheirOwnWorkAndReleaseTheSharedGate()
    {
        using var tmp = new TempDir();
        var settings = new Settings();
        var gate = new RenderLogGate();
        var adapter = new NpcChooserSettingsAdapter(settings, new(() => null!), gate);
        var logs = new RenderLogCapture(settings, adapter, new(() => null!));
        string previewPath = tmp.Combine("Preview.txt"), mugshotPath = tmp.Combine("Mugshot.txt");
        using var preview = Assert.IsType<RenderLogCapture.Session>(logs.Open(previewPath, "Preview", verbose: true));
        using var mugshot = Assert.IsType<RenderLogCapture.Session>(logs.Open(mugshotPath, "Mugshot", verbose: true));

        Action<string> rendererThread;
        using (RenderLogCapture.Bind(mugshot))
        {
            rendererThread = Assert.IsType<Action<string>>(RenderLogCapture.SnapshotWriter());
            await Task.Run(() => RenderLogCapture.Write("mugshot resolve"));
        }
        Assert.False(RenderLogCapture.IsCapturing);
        RenderLogCapture.Write("unrelated tile");
        using (RenderLogCapture.Bind(preview))
        {
            rendererThread("mugshot GL");
            RenderLogCapture.Write("preview GL");
        }
        preview.Dispose(); // opened first, finishes first
        Assert.True(gate.Verbose);
        mugshot.Dispose();
        Assert.False(gate.Verbose);
        Assert.False(settings.InternalMugshot.LogRenderLogic);
        rendererThread("late callback");

        string a = File.ReadAllText(previewPath), b = File.ReadAllText(mugshotPath);
        Assert.Contains("preview GL", a);
        Assert.DoesNotContain("mugshot", a);
        Assert.Contains("mugshot resolve", b);
        Assert.Contains("mugshot GL", b);
        Assert.DoesNotContain("preview GL", b);
        Assert.DoesNotContain("unrelated tile", a + b);
        Assert.DoesNotContain("late callback", b);
    }
}
