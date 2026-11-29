using System.IO;
using System.Text;
using Autofac;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration.Benchmark;
using NPC_Plugin_Chooser_2.Tests.Integration.Memory;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using SkyRender;
using SkyRender.Character;
using Xunit;
using Xunit.Abstractions;

namespace NPC_Plugin_Chooser_2.Tests.Integration.Lab;

/// <summary>
/// What the 3D preview's converted-wig hair color toggle (Auto / On / Off) hands the renderer, and
/// the tint the renderer then picks for each hair-tint shape of the wig — computed by the same rule
/// as <c>VM_CharacterViewer.ApplyTexturesToGlMesh</c>: for a worn hair-slot item with a host tint,
/// the FaceGen's own head hair tint, else the host's record-derived tint; otherwise the mesh's baked
/// tint. The real GL renderer cannot run under the test host (it pins to the app's main thread), so
/// this stops one step short of pixels: everything the shader's plain multiply receives.
///
/// <para>Makes the preview's two resolver calls (<see cref="NpcMeshResolver.Resolve(FormKey, ModSetting?, bool?, FormKey?)"/>
/// with the toggle's override, then <see cref="NpcMeshResolver.ResolveAttireMeshOverrides"/> with
/// the outfit on and headgear off) against a Mod Organizer profile, and builds every mesh with
/// SkyRender's own <see cref="NifMeshBuilder"/>. Read-only: no output, nothing written to the
/// instance.</para>
///
/// <para>Opt-in: does nothing unless <c>NPC2_WIG_TINT_PROBE=1</c>. Optional:
/// <c>NPC2_WIG_TINT_INSTANCE</c> (default <c>S:\Skyrim NPC Selection</c>),
/// <c>NPC2_WIG_TINT_PROFILE</c> (default <c>NPC Test</c>), <c>NPC2_WIG_TINT_SETTINGS</c> (default:
/// the Debug build's Settings.json), <c>NPC2_WIG_TINT_MOD</c> (part of the mod entry's display name,
/// default "Classic Red - With Warpaint"), <c>NPC2_WIG_TINT_NPC</c> (default Auri,
/// <c>000D63:018Auri.esp</c>), <c>NPC2_WIG_TINT_OUT</c> (a text file; test output only when unset).</para>
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class WigHairTintPreviewDiagnostic
{
    private readonly WpfStaFixture _sta;
    private readonly ITestOutputHelper _output;

    public WigHairTintPreviewDiagnostic(WpfStaFixture sta, ITestOutputHelper output)
    {
        _sta = sta;
        _output = output;
    }

    private static string Env(string name, string fallback)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? fallback : v;
    }

    private sealed class SilentLogger : IRenderLogger
    {
        public void LogMessage(string message) { }
        public void LogError(string message) { }
        public void LogError(string message, Exception ex) { }
    }

    private static string Fmt((float R, float G, float B)? c) =>
        c is { } v ? $"({v.R:0.000}, {v.G:0.000}, {v.B:0.000})" : "none";

    [Fact]
    public async Task ReportsTheTintEachWigShapeGets_OnAndOff()
    {
        if (Environment.GetEnvironmentVariable("NPC2_WIG_TINT_PROBE") != "1")
        {
            _output.WriteLine("SKIPPED: set NPC2_WIG_TINT_PROBE=1 to report the preview's wig hair tints.");
            return;
        }

        string instance = Env("NPC2_WIG_TINT_INSTANCE", @"S:\Skyrim NPC Selection");
        string profile = Env("NPC2_WIG_TINT_PROFILE", "NPC Test");
        string settingsPath = Env("NPC2_WIG_TINT_SETTINGS",
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\bin\Debug\net10.0-windows10.0.19041.0\Settings.json")));
        string modPart = Env("NPC2_WIG_TINT_MOD", "Classic Red - With Warpaint");
        var npc = FormKey.Factory(Env("NPC2_WIG_TINT_NPC", "000D63:018Auri.esp"));

        // Read the user's settings; never saved back.
        var settings = JSONhandler<Settings>.LoadJSONFile(settingsPath, out var loaded, out var loadError);
        loaded.Should().BeTrue(loadError);
        settings!.OutputDirectory = Path.Combine(Path.GetTempPath(), "npc2-wig-tint-diagnostic");

        Mo2ProfileEnvironment.TryBuild(instance, profile, settings.OutputPluginName, out var mo2, out var failure)
            .Should().BeTrue(failure);

        var report = new StringBuilder();
        void Line(string s) { report.AppendLine(s); _output.WriteLine(s); }

        await _sta.RunOnStaAsync(() =>
        {
            using var guard = new StaticStateGuard(immediateSchedulers: false);
            FrontendVmHarness.InstallStaMainThreadScheduler();
            using var harness = new FrontendVmHarness(mo2!.Provider, settings);
            // VM_Settings re-resolves the environment on construction; put the profile's back.
            harness.Container.Resolve<VM_Settings>();
            mo2.Reapply();
            harness.Container.Resolve<PluginProvider>().VirtualDataPluginPaths = mo2.VirtualDataPlugins;
            harness.Container.Resolve<RaceMenuDetector>().DataRelativeFileResolver = mo2.ResolveVirtualDataFile;

            var resolver = harness.Container.Resolve<NpcMeshResolver>();
            var mod = settings.ModSettings.Single(m => m.DisplayName.Contains(modPart, StringComparison.OrdinalIgnoreCase));
            var builder = new NifMeshBuilder(new SilentLogger(), new RenderLogGate());

            string? Disk(string? path, string root)
            {
                if (string.IsNullOrWhiteSpace(path)) return null;
                if (Path.IsPathRooted(path)) return File.Exists(path) ? path : null;
                string rel = path.Replace('/', '\\');
                if (!rel.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) rel = root + "\\" + rel;
                var hit = mo2.ResolveVirtualDataFile(rel);
                if (hit != null) return hit;
                foreach (var folder in mod.CorrespondingFolderPaths)
                {
                    var candidate = Path.Combine(folder, rel);
                    if (File.Exists(candidate)) return candidate;
                }
                return null;
            }

            Line($"NPC {npc}, mod '{mod.DisplayName}'");
            Line($"effective wig mode {settings.GetEffectiveWigMode(mod)}; profile '{profile}' at {instance}");

            foreach (bool? toggle in new bool?[] { false, true })
            {
                Line("");
                Line($"===== toggle {(toggle == true ? "On (tint applied)" : "Off (authored tint)")} =====");
                var paths = resolver.Resolve(npc, mod, toggle, npc);
                paths.Should().NotBeNull("the resolver must find the NPC");
                Line($"HairColorRgb (record) {Fmt(paths!.HairColorRgb)}");
                Line($"WornHairSlotTintRgb (host) {Fmt(paths.WornHairSlotTintRgb)}");
                // The preview recolors in place from this; it must equal what a full resolve gives.
                resolver.WornHairSlotTintFor(toggle, paths.HairColorRgb).Should().Be(paths.WornHairSlotTintRgb,
                    "the in-place recolor must hand the renderer the same tint as a full reload");
                Line($"HairMeshPath {paths.HairMeshPath ?? "none"}");

                // The FaceGen's own head hair tint, as ComputeFaceGenHairTint reads it.
                (float R, float G, float B)? faceGenTint = null;
                var headDisk = Disk(paths.HeadMeshPath, "meshes");
                Line($"HeadMeshPath {paths.HeadMeshPath} -> {headDisk ?? "NOT FOUND"}");
                if (headDisk != null)
                {
                    foreach (var shape in builder.BuildFromFile(headDisk))
                    {
                        if (!shape.IsHairTintShader || shape.HairTintColor is not { } t) continue;
                        if (t.R >= 0.98f && t.G >= 0.98f && t.B >= 0.98f) continue;
                        faceGenTint = t;
                        break;
                    }
                }
                Line($"FaceGen head hair tint {Fmt(faceGenTint)}");

                var attire = resolver.ResolveAttireMeshOverrides(npc, mod, true, false, npc, out _, showModOutfit: false);
                Line($"attire overrides: {attire.Count}");
                foreach (var ov in attire)
                {
                    var meshDisk = Disk(ov.MeshPath, "meshes");
                    Line($"  [{ov.Kind}] key={ov.Key} slots={ov.BipedSlots} wornHairSlot={ov.IsWornHairSlotItem}");
                    Line($"    mesh {ov.MeshPath} -> {meshDisk ?? "NOT FOUND"}");
                    if (meshDisk == null) continue;
                    foreach (var shape in builder.BuildFromFile(meshDisk))
                    {
                        if (!shape.IsHairTintShader) continue;
                        var worn = ov.IsWornHairSlotItem && paths.WornHairSlotTintRgb.HasValue
                            ? (faceGenTint ?? paths.WornHairSlotTintRgb)
                            : null;
                        var used = worn ?? shape.HairTintColor ?? paths.HairColorRgb;
                        string source = worn.HasValue
                            ? (faceGenTint.HasValue ? "FaceGen hair tint" : "host record tint")
                            : shape.HairTintColor.HasValue ? "mesh's baked tint" : "record HCLR";
                        Line($"    shape '{shape.ShapeName}' baked {Fmt(shape.HairTintColor)} -> USED {Fmt(used)} ({source})");
                    }
                }
            }
        });

        var outPath = Environment.GetEnvironmentVariable("NPC2_WIG_TINT_OUT");
        if (!string.IsNullOrWhiteSpace(outPath)) File.WriteAllText(outPath, report.ToString());
    }
}
