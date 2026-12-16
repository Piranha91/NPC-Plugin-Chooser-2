using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Favorites changed elsewhere appear and disappear in an open window; other tiles are kept.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class FavoriteFacesSyncTests
{
    private readonly WpfStaFixture _sta;
    public FavoriteFacesSyncTests(WpfStaFixture sta) => _sta = sta;

    private static readonly ModKey Plugin = ModKey.FromFileName("Faces.esp");
    private static FormKey Npc(uint id) => new(Plugin, id);

    private static string WriteMugshot(string dir)
    {
        var bmp = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, new byte[8 * 8 * 4], 8 * 4);
        string path = Path.Combine(dir, "mugshot.png");
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
        return path;
    }

    private static VM_FavoriteFaces Window(Settings settings, string imagePath,
        NpcConsistencyProvider? selections = null, VM_FavoriteFaces.FavoriteFacesMode mode = VM_FavoriteFaces.FavoriteFacesMode.Share)
    {
        var mods = Reflect.Uninitialized<VM_Mods>();
        Reflect.SetField(mods, "_allModSettingsInternal", new List<VM_ModSetting>());
        var bar = Reflect.Uninitialized<VM_NpcSelectionBar>();
        Reflect.SetField(bar, "_lazyModsVm", new Lazy<VM_Mods>(() => mods));
        Reflect.SetField(bar, "_downloadedMugshotData", new Dictionary<FormKey, List<(string, string)>>());
        Reflect.SetField(bar, "<AllNpcs>k__BackingField", new List<VM_NpcsMenuSelection>());

        selections ??= new NpcConsistencyProvider(settings, new Lazy<VM_Settings>(() => null!));
        return new VM_FavoriteFaces(settings, null!, selections, bar, mods, null!, mode, null,
            (_, target, source, name, mod, sourceName, guest, amb, issue, issueText, noData, noDataText, _, modSetting) =>
                new VM_SummaryMugshot(imagePath, target, source, name, mod, sourceName, guest, amb, issue, issueText,
                    noData, noDataText, hasMugshot: true, null!, null!, modSetting, null!, null!, null!, null!, null!));
    }

    private static List<(FormKey, string)> Shown(VM_FavoriteFaces vm) =>
        vm.FavoriteMugshots.Select(m => (m.TargetNpcFormKey, m.ModDisplayName)).ToList();

    [Fact]
    public Task FavoritesToggledElsewhere_AppearAndDisappear_KeepingTheOtherTiles() => _sta.RunOnStaAsync(() =>
    {
        using var dir = new TempDir("favorite_sync");
        var settings = new Settings();
        settings.FavoriteFaces.Add((Npc(0x801), "Alpha Faces"));
        settings.FavoriteFaces.Add((Npc(0x803), "Gamma Faces"));
        using var vm = Window(settings, WriteMugshot(dir.Path));
        Reflect.InvokeVoid(vm, "SyncWithSettings"); // the open window's first list
        var alpha = vm.FavoriteMugshots[0];

        // Heart clicked on two mugshots in the NPC view, one on, one off.
        settings.FavoriteFaces.Add((Npc(0x802), "Beta Faces"));
        settings.FavoriteFaces.Remove((Npc(0x803), "Gamma Faces"));
        Reflect.InvokeVoid(vm, "SyncWithSettings");

        Shown(vm).Should().Equal((Npc(0x801), "Alpha Faces"), (Npc(0x802), "Beta Faces"));
        vm.FavoriteMugshots[0].Should().BeSameAs(alpha, "tiles already shown are kept, not rebuilt");

        // A single heart click: inserted in list order.
        settings.FavoriteFaces.Add((Npc(0x800), "Beta Faces"));
        Reflect.InvokeVoid(vm, "SyncWithSettings");
        Shown(vm).Should().Equal((Npc(0x801), "Alpha Faces"), (Npc(0x800), "Beta Faces"), (Npc(0x802), "Beta Faces"));
        vm.FavoriteMugshots[0].Should().BeSameAs(alpha);

        // "Add all from mod" in another Favorites window: applied as one list update.
        for (uint id = 0x900; id < 0x905; id++) settings.FavoriteFaces.Add((Npc(id), "Delta Faces"));
        Reflect.InvokeVoid(vm, "SyncWithSettings");
        Shown(vm).Should().HaveCount(8);
        Shown(vm).Skip(3).Should().OnlyContain(f => f.Item2 == "Delta Faces");
        Shown(vm).Skip(3).Select(f => f.Item1.ID).Should().BeInAscendingOrder();
        vm.FavoriteMugshots[0].Should().BeSameAs(alpha);
    });

    [Fact]
    public Task HideUsedFaces_MatchesSourceAndMod_AndSurvivesClearAndReopen() => _sta.RunOnStaAsync(() =>
    {
        using var dir = new TempDir("favorite_used");
        var path = WriteMugshot(dir.Path);
        var settings = new Settings();
        var source = Npc(0x801);
        var other = Npc(0x802);
        settings.FavoriteFaces.UnionWith([(source, "Alpha"), (source, "Beta"), (other, "Alpha")]);
        settings.SelectedAppearanceMods[source] = ("Alpha", source);
        settings.GuestAppearances[other] = [("Beta", source, "Donor")];

        using (var vm = Window(settings, path))
        {
            Reflect.InvokeVoid(vm, "SyncWithSettings");
            vm.HideUsedFaces.Should().BeFalse();
            vm.FilteredFavoriteMugshots.Should().HaveCount(3);
            vm.CurrentSearchLogic = SearchLogic.OR;
            vm.SearchText2 = "Alpha";
            vm.HideUsedFaces = true;
            vm.FilteredFavoriteMugshots.Should().ContainSingle().Which.SourceNpcFormKey.Should().Be(other);
            vm.ClearSearchFilters();
            vm.HideUsedFaces.Should().BeTrue();
        }

        using var reopened = Window(settings, path, mode: VM_FavoriteFaces.FavoriteFacesMode.Apply);
        Reflect.InvokeVoid(reopened, "SyncWithSettings");
        reopened.HideUsedFaces.Should().BeTrue();
        reopened.FilteredFavoriteMugshots.Select(m => (m.SourceNpcFormKey, m.ModDisplayName))
            .Should().Equal((other, "Alpha"), (source, "Beta"));
        reopened.HideUsedFaces = false;
        reopened.FilteredFavoriteMugshots.Should().HaveCount(3);
        settings.HideUsedFavoriteFaces.Should().BeFalse();
    });

    [Fact]
    public Task HideUsedFaces_IgnoresSurrogateSelfSelection_AndFollowsRecipientsLive() => _sta.RunOnStaAsync(async () =>
    {
        // As in App startup, deliver throttled notifications to this window's dispatcher.
        using var guard = new StaticStateGuard(immediateSchedulers: false);
        ReactiveUI.RxSchedulers.MainThreadScheduler = new DispatcherScheduler(Dispatcher.CurrentDispatcher);
        using var dir = new TempDir("favorite_surrogate");
        var settings = new Settings { HideUsedFavoriteFaces = true };
        var donor = Npc(0x801);
        var first = Npc(0x802);
        var second = Npc(0x803);
        settings.FavoriteFaces.Add((donor, "Faces"));
        settings.CachedSkyPatcherTemplates.Add(donor);
        settings.SelectedAppearanceMods[donor] = ("Faces", donor);
        var selections = new NpcConsistencyProvider(settings, new Lazy<VM_Settings>(() => null!));
        using var vm = Window(settings, WriteMugshot(dir.Path), selections);
        Reflect.InvokeVoid(vm, "SyncWithSettings");
        var tile = vm.FilteredFavoriteMugshots.Should().ContainSingle().Which;
        vm.SelectedMugshot = tile;
        tile.IsSelected = true;

        selections.SetSelectedMod(first, "Faces", donor);
        await WaitForVisibility(false);
        vm.SelectedMugshot.Should().BeNull();
        tile.IsSelected.Should().BeFalse();
        selections.SetSelectedMod(second, "Faces", donor);
        selections.ClearSelectedMod(first);
        Reflect.InvokeVoid(vm, "ApplyFilters");
        vm.FilteredFavoriteMugshots.Should().BeEmpty("the second recipient still uses this face");
        selections.SetSelectedMod(second, "Faces", second);
        await WaitForVisibility(true);
        vm.FilteredFavoriteMugshots.Should().ContainSingle().Which.Should().BeSameAs(tile);

        async Task WaitForVisibility(bool visible)
        {
            for (int i = 0; i < 100 && tile.IsFilteredIn != visible; i++) await Task.Delay(25);
            tile.IsFilteredIn.Should().Be(visible);
        }
    });
}
