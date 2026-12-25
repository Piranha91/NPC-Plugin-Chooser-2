using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;
using Xunit.Abstractions;

namespace NPC_Plugin_Chooser_2.Tests.Integration.Memory;

/// <summary>
/// Constructor-wiring regression on <see cref="FrontendVmHarness"/>: verifies that the real
/// <see cref="VM_NpcSelectionBar"/> constructor wires <c>SubscribeFaceUsageRefresh</c> and the
/// real <see cref="VM_NpcsMenuMugshot"/> constructor calls <c>RefreshFaceUsage</c>.
///
/// <para>Uses purely in-memory <see cref="Settings"/> with settings saves suppressed so no
/// <c>Settings.json</c> is ever written. Gracefully skips when no Skyrim SE install is present,
/// matching <see cref="NpcBrowseMemoryTests"/>.</para>
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class FaceUsageWiringTests
{
    private static readonly PropertyInfo SuppressSavesProp =
        typeof(VM_Settings).GetProperty(nameof(VM_Settings.SuppressSettingsSaves),
            BindingFlags.Static | BindingFlags.NonPublic)!;

    private readonly WpfStaFixture _sta;
    private readonly ITestOutputHelper _out;

    public FaceUsageWiringTests(WpfStaFixture sta, ITestOutputHelper output)
    {
        _sta = sta;
        _out = output;
    }

    [Fact]
    public async Task BarAndTileConstructors_WireLiveFaceUsageRefreshAndInitialCount()
    {
        if (!NpcChooserTestEnvironment.TryBuild(out var env, out var skip))
        {
            _out.WriteLine("SKIP: " + skip);
            return;
        }

        await _sta.RunOnStaAsync(async () =>
        {
            bool prevSuppress = VM_Settings.SuppressSettingsSaves;
            SuppressSavesProp.SetValue(null, true);
            try
            {
                using var _ = new StaticStateGuard(immediateSchedulers: false);
                FrontendVmHarness.InstallStaMainThreadScheduler();
                using var harness = new FrontendVmHarness(
                    env!.Provider,
                    new Settings { SkyrimRelease = SkyrimRelease.SkyrimSE });

                await harness.DriveStartupPopulationAsync();
                var bar = harness.NpcSelectionBar;

                // Find an NPC that yields at least one tile.
                VM_NpcsMenuSelection? target = null;
                VM_NpcsMenuMugshot? firstTile = null;
                int scanned = 0;
                foreach (var npc in bar.AllNpcs)
                {
                    if (scanned++ >= 100) break;
                    var tiles = await harness.SelectAndWaitAsync(npc);
                    var candidate = tiles?.FirstOrDefault(t =>
                        !string.IsNullOrEmpty(t.ModName) && !t.SourceNpcFormKey.IsNull);
                    if (candidate != null)
                    {
                        target = npc;
                        firstTile = candidate;
                        break;
                    }
                }

                if (target == null || firstTile == null)
                {
                    _out.WriteLine($"SKIP: no NPC yielded tiles ({scanned} scanned).");
                    return;
                }

                var other = bar.AllNpcs.FirstOrDefault(n =>
                    !n.NpcFormKey.Equals(target.NpcFormKey) &&
                    !n.NpcFormKey.Equals(firstTile.SourceNpcFormKey));
                if (other == null)
                {
                    _out.WriteLine("SKIP: fewer than two distinct NPCs in AllNpcs.");
                    return;
                }

                string faceMod = firstTile.ModName;
                var faceSource = firstTile.SourceNpcFormKey;

                firstTile.UsedByOtherCount.Should().Be(0, "in-memory Settings starts with no selections");

                // 1. Live refresh wired in VM_NpcSelectionBar's constructor.
                harness.ConsistencyProvider.SetSelectedMod(other.NpcFormKey, faceMod, faceSource, suppressSaveRequest: true);
                for (int i = 0; i < 80 && firstTile.UsedByOtherCount != 1; i++)
                    await Task.Delay(25);

                firstTile.UsedByOtherCount.Should().Be(1,
                    "VM_NpcSelectionBar constructor must wire SubscribeFaceUsageRefresh");
                firstTile.HasOtherFaceUsers.Should().BeTrue();

                // 2. Initial count wired in VM_NpcsMenuMugshot's constructor on reselect.
                await harness.SelectAndWaitAsync(other);
                var reselectedTiles = await harness.SelectAndWaitAsync(target);
                reselectedTiles.Should().NotBeNull();
                var reselectedTile = reselectedTiles!.FirstOrDefault(t =>
                    t.ModName == faceMod && t.SourceNpcFormKey.Equals(faceSource));
                reselectedTile.Should().NotBeNull();

                reselectedTile!.UsedByOtherCount.Should().Be(1,
                    "VM_NpcsMenuMugshot constructor must populate initial face usage count immediately");

                // 3. Clearing drops the live count back to 0.
                // VM_Settings.SuppressSettingsSaves is true for the lifetime of harness, and harness.Dispose()
                // disposes VM_Settings (cancelling its throttled save subscription) before finally restores it.
                harness.ConsistencyProvider.ClearSelectedMod(other.NpcFormKey);
                for (int i = 0; i < 80 && reselectedTile.UsedByOtherCount != 0; i++)
                    await Task.Delay(25);

                reselectedTile.UsedByOtherCount.Should().Be(0);
                reselectedTile.HasOtherFaceUsers.Should().BeFalse();
            }
            finally
            {
                SuppressSavesProp.SetValue(null, prevSuppress);
            }
        });
    }
}
