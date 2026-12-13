using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// A cancelled tile load (a quick mod switch) disposes the tiles it built.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class CancelledTileLoadTests
{
    private readonly WpfStaFixture _sta;
    public CancelledTileLoadTests(WpfStaFixture sta) => _sta = sta;

    private static (VM_ModsMenuMugshot Tile, CompositeDisposable Subscriptions) Tile()
    {
        var tile = Reflect.Uninitialized<VM_ModsMenuMugshot>();
        var subscriptions = new CompositeDisposable();
        Reflect.SetField(tile, "_disposables", subscriptions);
        return (tile, subscriptions);
    }

    private static VM_Mods ModsVm(out ObservableCollection<VM_ModsMenuMugshot> shown)
    {
        var vm = Reflect.Uninitialized<VM_Mods>();
        shown = new ObservableCollection<VM_ModsMenuMugshot>();
        Reflect.SetField(vm, "<CurrentModNpcMugshots>k__BackingField", shown);
        return vm;
    }

    [Fact]
    public async Task CancelledLoad_DisposesTheTilesItBuilt()
    {
        var vm = ModsVm(out var shown);
        var (a, aSubs) = Tile();
        var (b, bSubs) = Tile();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task> add = () => vm.AddTilesOrDisposeAsync(new List<VM_ModsMenuMugshot> { a, b }, cts.Token);

        await add.Should().ThrowAsync<OperationCanceledException>();
        shown.Should().BeEmpty();
        aSubs.IsDisposed.Should().BeTrue();
        bSubs.IsDisposed.Should().BeTrue();
    }
}
