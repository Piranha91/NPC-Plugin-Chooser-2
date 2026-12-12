using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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

    private static VM_FavoriteFaces Window(Settings settings, string imagePath)
    {
        var mods = Reflect.Uninitialized<VM_Mods>();
        Reflect.SetField(mods, "_allModSettingsInternal", new List<VM_ModSetting>());
        var bar = Reflect.Uninitialized<VM_NpcSelectionBar>();
        Reflect.SetField(bar, "_lazyModsVm", new Lazy<VM_Mods>(() => mods));
        Reflect.SetField(bar, "_downloadedMugshotData", new Dictionary<FormKey, List<(string, string)>>());
        Reflect.SetField(bar, "<AllNpcs>k__BackingField", new List<VM_NpcsMenuSelection>());

        var vm = Reflect.Uninitialized<VM_FavoriteFaces>();
        Reflect.SetField(vm, "_settings", settings);
        Reflect.SetField(vm, "_npcsViewModel", bar);
        Reflect.SetField(vm, "_modsViewModel", mods);
        Reflect.SetField(vm, "_tileSizeWatch", new SerialDisposable());
        Reflect.SetField(vm, "_refreshImageSizesSubject", new Subject<System.Reactive.Unit>());
        Reflect.SetField(vm, "<FavoriteMugshots>k__BackingField", new BulkObservableCollection<VM_SummaryMugshot>());
        Reflect.SetField(vm, "_favoriteMugshotFactory", new VM_FavoriteFaces.FavoriteMugshotFactory(
            (_, target, source, name, mod, sourceName, guest, amb, issue, issueText, noData, noDataText, _, modSetting) =>
                new VM_SummaryMugshot(imagePath, target, source, name, mod, sourceName, guest, amb, issue, issueText,
                    noData, noDataText, hasMugshot: true, null!, null!, modSetting, null!, null!, null!, null!, null!)));
        return vm;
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
        var vm = Window(settings, WriteMugshot(dir.Path));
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
}
