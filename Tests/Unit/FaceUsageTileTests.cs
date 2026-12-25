using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.Themes;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;
using Xunit;
using static NPC_Plugin_Chooser_2.Tests.Unit.FaceUsageTestBar;
using Size = System.Windows.Size;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// The "Used by" data on a tile: names and counts, coalesced refresh, invalidation when a template
/// flag is pruned, and the rendering of the jump submenu.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class FaceUsageTileTests(WpfStaFixture sta)
{
    [Fact]
    public Task TileRefresh_SortsByName_IncludesFormKeys_AndExcludesCurrentNpc() => sta.RunOnStaAsync(() =>
    {
        using var _ = new StaticStateGuard();
        var donor = NpcKey(0x801);
        var bandit1 = NpcKey(0x802);
        var bandit2 = NpcKey(0x803);
        var aela = NpcKey(0x804);

        var settings = new Settings();
        var mod = MakeMod("Alpha");
        var (bar, provider, _) = MakeBar(settings,
            MakeNpc(donor, "Lydia", mods: mod),
            MakeNpc(bandit1, "Bandit", mods: mod),
            MakeNpc(bandit2, "Bandit", mods: mod),
            MakeNpc(aela, "Aela", mods: mod));

        provider.SetSelectedMod(donor, "Alpha", donor);
        provider.SetSelectedMod(bandit2, "Alpha", donor);
        provider.SetSelectedMod(bandit1, "Alpha", donor);
        provider.SetSelectedMod(aela, "Alpha", donor);

        // Guest tile shown on Bandit1: counts Aela, Bandit2, and donor (Lydia), excludes Bandit1 itself.
        var guestTile = MakeTile(bar, provider, targetNpc: bandit1, sourceNpc: donor, modName: "Alpha");
        guestTile.RefreshFaceUsage();

        guestTile.UsedByOtherCount.Should().Be(3);
        guestTile.HasOtherFaceUsers.Should().BeTrue();
        guestTile.UsedByTooltipText.Should().Be("Used by 3: Aela, Bandit, Lydia");
        guestTile.JumpToFaceUsersHeader.Should().Be("Jump to NPC Using This Face (3)");
        guestTile.UsedByEntries.Select(e => (e.DisplayText, e.NpcFormKey)).Should().Equal(
            ($"Aela ({aela})", aela),
            ($"Bandit ({bandit2})", bandit2),
            ($"Lydia ({donor})", donor));

        // Own tile shown on donor when only donor uses it -> badge hidden.
        provider.ClearSelectedMod(bandit1);
        provider.ClearSelectedMod(bandit2);
        provider.ClearSelectedMod(aela);
        var ownTile = MakeTile(bar, provider, targetNpc: donor, sourceNpc: donor, modName: "Alpha");
        ownTile.RefreshFaceUsage();

        ownTile.UsedByOtherCount.Should().Be(0);
        ownTile.HasOtherFaceUsers.Should().BeFalse();
        ownTile.UsedByTooltipText.Should().BeEmpty();
        ownTile.UsedByEntries.Should().BeEmpty();
    });

    [Fact]
    public Task TileRefresh_UsersWithSameDisplayName_AreOrderedByFormKey() => sta.RunOnStaAsync(() =>
    {
        using var _ = new StaticStateGuard();
        var viewer = NpcKey(0x900);
        var banditLow = NpcKey(0x901);
        var banditHigh = NpcKey(0x902);
        var donor = NpcKey(0x903);

        var mod = MakeMod("Alpha");
        var (bar, provider, _) = MakeBar(new Settings(),
            MakeNpc(viewer, "Viewer", mods: mod),
            MakeNpc(banditHigh, "Bandit", mods: mod),
            MakeNpc(banditLow, "Bandit", mods: mod),
            MakeNpc(donor, "Donor", mods: mod));

        // Insert higher FormKey first so entry order cannot come from dictionary insertion order.
        provider.SetSelectedMod(banditHigh, "Alpha", donor);
        provider.SetSelectedMod(banditLow, "Alpha", donor);

        var tile = MakeTile(bar, provider, targetNpc: viewer, sourceNpc: donor, modName: "Alpha");
        tile.RefreshFaceUsage();

        tile.UsedByEntries.Select(e => (e.DisplayText, e.NpcFormKey)).Should().Equal(
            ($"Bandit ({banditLow})", banditLow),
            ($"Bandit ({banditHigh})", banditHigh));
    });

    [Fact]
    public Task BulkSelectionBurst_CoalescesIntoSingleIndexBuildAndTileRefresh() => sta.RunOnStaAsync(async () =>
    {
        using var guard = new StaticStateGuard(immediateSchedulers: false);
        var dispatcherScheduler = new DispatcherScheduler(Dispatcher.CurrentDispatcher);
        ReactiveUI.RxSchedulers.MainThreadScheduler = dispatcherScheduler;

        var settings = new Settings();
        var mod = MakeMod("Faces");
        var donor = NpcKey(0x1000);
        var currentNpc = NpcKey(0x1001);
        var allNpcs = new List<VM_NpcsMenuSelection>
        {
            MakeNpc(donor, "Donor", mods: mod),
            MakeNpc(currentNpc, "Current", mods: mod)
        };
        var extraUsers = new List<FormKey>();
        for (uint i = 1; i <= 40; i++)
        {
            var fk = NpcKey(0x2000 + i);
            extraUsers.Add(fk);
            allNpcs.Add(MakeNpc(fk, $"User{i:D2}", mods: mod));
        }

        var (bar, provider, _) = MakeBar(settings, allNpcs.ToArray());

        // Create 20 tiles for currentNpc; only tile 0 represents (donor, "Faces").
        var tiles = new List<VM_NpcsMenuMugshot>
        {
            MakeTile(bar, provider, targetNpc: currentNpc, sourceNpc: donor, modName: "Faces")
        };
        for (uint i = 1; i < 20; i++)
        {
            tiles.Add(MakeTile(bar, provider, targetNpc: currentNpc, sourceNpc: currentNpc, modName: $"OtherMod{i}"));
        }

        int refreshPasses = 0;
        using var sub = bar.SubscribeFaceUsageRefresh(dispatcherScheduler, () =>
        {
            refreshPasses++;
            return tiles;
        });

        // Bulk burst: 40 rapid selection events (plus currentNpc itself -> 41 events).
        provider.SetSelectedMod(currentNpc, "Faces", donor);
        foreach (var fk in extraUsers)
        {
            provider.SetSelectedMod(fk, "Faces", donor);
        }

        // Wait for the 50ms throttle to fire once, then let any un-coalesced callbacks drain.
        for (int i = 0; i < 60 && tiles[0].UsedByOtherCount != 40; i++)
            await Task.Delay(25);
        await Task.Delay(100);

        tiles[0].UsedByOtherCount.Should().Be(40, "currentNpc is excluded, 40 other users remain");
        tiles[0].UsedByTooltipText.Should().StartWith("Used by 40: User01, ").And.EndWith("and 20 more");
        tiles[0].UsedByEntries.Should().HaveCount(40);
        refreshPasses.Should().Be(1,
            "41 rapid NpcSelectionChanged events must coalesce via .Throttle into a single tile refresh pass");
        provider.FaceUsage.BuildCount.Should().Be(1,
            "41 rapid NpcSelectionChanged events across 20 tiles must coalesce into ONE lazy index build");

        // ClearAll fires 41 more events synchronously; must coalesce into one rebuild and one refresh pass.
        provider.ClearAllSelections();
        for (int i = 0; i < 60 && tiles[0].UsedByOtherCount != 0; i++)
            await Task.Delay(25);
        await Task.Delay(100);

        tiles[0].UsedByOtherCount.Should().Be(0);
        tiles[0].HasOtherFaceUsers.Should().BeFalse();
        tiles[0].UsedByEntries.Should().BeEmpty();
        refreshPasses.Should().Be(2,
            "ClearAllSelections must coalesce into a single additional tile refresh pass");
        provider.FaceUsage.BuildCount.Should().Be(2,
            "ClearAllSelections must trigger only one index rebuild after coalescing");
    });

    [Fact]
    public Task PruneStaleGuestAppearances_RemovingSkyPatcherTemplate_InvalidatesFaceUsageIndex() => sta.RunOnStaAsync(() =>
    {
        using var _ = new StaticStateGuard();
        var donor = NpcKey(0x950);
        var recipient = NpcKey(0x951);
        var mod = MakeMod("Alpha");

        var settings = new Settings();
        settings.CachedSkyPatcherTemplates.Add(donor);
        settings.SelectedAppearanceMods[donor] = ("Alpha", donor);
        settings.GuestAppearances[recipient] = new HashSet<(string, FormKey, string)>
        {
            ("Alpha", donor, "Donor")
        };

        var (bar, provider, _) = MakeBar(settings,
            MakeNpc(donor, "Donor", mods: mod),
            MakeNpc(recipient, "Recipient", mods: mod));

        provider.FaceUsage.IsFaceUsed(donor, "Alpha").Should().BeFalse(
            "surrogate self-selection is ignored while flagged in CachedSkyPatcherTemplates");
        provider.FaceUsage.BuildCount.Should().Be(1);

        int pruned = bar.PruneStaleGuestAppearances(
            "Alpha",
            liveDonorKeys: new HashSet<FormKey>(),
            freshDonorKeys: new HashSet<FormKey>(),
            freshImportPairs: new HashSet<(FormKey, FormKey)>());

        pruned.Should().Be(1);
        settings.CachedSkyPatcherTemplates.Should().NotContain(donor);
        provider.FaceUsage.IsFaceUsed(donor, "Alpha").Should().BeTrue(
            "removing the template flag must invalidate FaceUsageIndex so the donor's own pick counts");
        provider.FaceUsage.BuildCount.Should().Be(2);
    });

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

    [Fact]
    public Task JumpSubmenu_PreservesUnderscoresInEntryTextVerbatim() => sta.RunOnStaAsync(() =>
    {
        using var guard = new StaticStateGuard();
        bool hadLockStyle = Application.Current.Resources.Contains("Lock3DViewToggleStyle");
        object? prevLockStyle = hadLockStyle ? Application.Current.Resources["Lock3DViewToggleStyle"] : null;
        if (!hadLockStyle)
            Application.Current.Resources["Lock3DViewToggleStyle"] = new Style(typeof(ToggleButton));

        try
        {
            using var theme = new WigHeadgearUiRenderTests.AppliedTheme("Dark");
            var view = new NpcsView();
            var tileBorder = (Border)view.AppearanceModsItemsControl.ItemTemplate.LoadContent();
            var contextMenu = tileBorder.ContextMenu;
            contextMenu.Should().NotBeNull();

            var jumpSubmenu = contextMenu!.Items.OfType<MenuItem>().Single(mi =>
                BindingOperations.GetBinding(mi, ItemsControl.ItemsSourceProperty)?.Path?.Path ==
                nameof(VM_NpcsMenuMugshot.UsedByEntries));

            const string expectedLabel = "Bandit (000800:My_Mod.esp)";
            var entry = new VM_NpcsMenuMugshot.FaceUserEntry(expectedLabel, MutagenFixtures.Fk("000800:My_Mod.esp"));
            var item = new MenuItem
            {
                Style = jumpSubmenu.ItemContainerStyle,
                DataContext = entry
            };
            item.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            item.ApplyTemplate();
            item.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            item.Arrange(new Rect(item.DesiredSize));
            item.UpdateLayout();

            entry.DisplayText.Should().Be(expectedLabel, "FaceUserEntry.DisplayText must stay the verbatim text");
            item.Header.Should().Be(expectedLabel);
            Descendants<AccessText>(item).Should().BeEmpty(
                "submenu entries must render via a verbatim TextBlock HeaderTemplate instead of AccessText");
            Descendants<TextBlock>(item).Select(tb => tb.Text).Should().Contain(expectedLabel,
                "underscores in mod/NPC names must render verbatim instead of being eaten as access keys");
        }
        finally
        {
            if (hadLockStyle) Application.Current.Resources["Lock3DViewToggleStyle"] = prevLockStyle;
            else Application.Current.Resources.Remove("Lock3DViewToggleStyle");
        }
    });

    [Fact]
    public Task SubmenuPopup_InAllThemes_CapsHeightAtSubmenuMaxHeightAndScrolls() => sta.RunOnStaAsync(() =>
    {
        using var guard = new StaticStateGuard();
        bool hadSubmenuCap = Application.Current.Resources.Contains(ThemeManager.SubmenuMaxHeightKey);
        object? prevSubmenuCap = hadSubmenuCap ? Application.Current.Resources[ThemeManager.SubmenuMaxHeightKey] : null;
        bool hadTooltipWidth = Application.Current.Resources.Contains(ThemeManager.ToolTipMaxWidthKey);
        object? prevTooltipWidth = hadTooltipWidth ? Application.Current.Resources[ThemeManager.ToolTipMaxWidthKey] : null;

        try
        {
            Application.Current.Resources.Remove(ThemeManager.SubmenuMaxHeightKey);
            ThemeManager.PublishToolTipMetrics();

            Application.Current.Resources.Contains(ThemeManager.SubmenuMaxHeightKey).Should().BeTrue(
                "ThemeManager.PublishToolTipMetrics must publish SubmenuMaxHeight");
            double cap = (double)Application.Current.Resources[ThemeManager.SubmenuMaxHeightKey];
            cap.Should().BeGreaterThan(0);

            foreach (var themeName in new[] { "Dark", "Light", "GitHub Light", "Tokyo Night" })
            {
                using var theme = new WigHeadgearUiRenderTests.AppliedTheme(themeName);

                var parent = new MenuItem { Header = "Jump to NPC Using This Face (60)" };
                for (int i = 0; i < 60; i++)
                {
                    parent.Items.Add(new MenuItem { Header = $"Bandit {i:D2} ({0x000800 + i:X6}:Skyrim.esm)" });
                }

                parent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                parent.ApplyTemplate();

                var popup = parent.Template?.FindName("PART_Popup", parent) as Popup;
                popup.Should().NotBeNull($"[{themeName}] MenuItem template must contain PART_Popup");

                var popupChild = popup!.Child as Border;
                popupChild.Should().NotBeNull($"[{themeName}] PART_Popup child must be a Border");

                popupChild!.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                popupChild.Arrange(new Rect(popupChild.DesiredSize));
                popupChild.UpdateLayout();

                popupChild.DesiredSize.Height.Should().BeGreaterThan(0,
                    $"[{themeName}] submenu popup must have positive measured height");
                popupChild.DesiredSize.Height.Should().BeLessThanOrEqualTo(cap,
                    $"[{themeName}] submenu popup height must be capped at SubmenuMaxHeight");

                var scrollViewer = popupChild.Child as ScrollViewer;
                scrollViewer.Should().NotBeNull($"[{themeName}] PART_Popup Border must contain a ScrollViewer");
                scrollViewer!.ExtentHeight.Should().BeGreaterThan(scrollViewer.ViewportHeight,
                    $"[{themeName}] 60 submenu children must overflow the capped viewport");
                scrollViewer.ScrollableHeight.Should().BeGreaterThan(0,
                    $"[{themeName}] submenu ScrollViewer must be scrollable");
                scrollViewer.ComputedVerticalScrollBarVisibility.Should().Be(Visibility.Visible,
                    $"[{themeName}] vertical scrollbar must be visible when submenu overflows");
            }
        }
        finally
        {
            if (hadSubmenuCap) Application.Current.Resources[ThemeManager.SubmenuMaxHeightKey] = prevSubmenuCap;
            else Application.Current.Resources.Remove(ThemeManager.SubmenuMaxHeightKey);

            if (hadTooltipWidth) Application.Current.Resources[ThemeManager.ToolTipMaxWidthKey] = prevTooltipWidth;
            else Application.Current.Resources.Remove(ThemeManager.ToolTipMaxWidthKey);
        }
    });
}
