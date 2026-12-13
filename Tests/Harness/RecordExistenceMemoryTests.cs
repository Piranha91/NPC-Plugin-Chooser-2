using System;
using System.IO;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

/// <summary>
/// Existence checks for untyped links (script properties) must not make Mutagen index and keep
/// every record in the load order.
/// </summary>
[Collection(DiscoveryMetricsCollection.Name)]
public class RecordExistenceMemoryTests(ITestOutputHelper output)
{
    private const int PlacedObjects = 30_000;
    private static readonly ModKey Plugin = ModKey.FromFileName("World.esp");

    private static (FormKey Placed, FormKey Npc) WritePlugin(string path)
    {
        var mod = new SkyrimMod(Plugin, SkyrimRelease.SkyrimSE);
        var stat = mod.Statics.AddNew();
        var cell = new Cell(mod.GetNextFormKey(), SkyrimRelease.SkyrimSE);
        FormKey placed = default;
        for (int i = 0; i < PlacedObjects; i++)
        {
            var obj = new PlacedObject(mod.GetNextFormKey(), SkyrimRelease.SkyrimSE);
            obj.Base.SetTo(stat);
            cell.Temporary.Add(obj);
            placed = obj.FormKey;
        }
        var subBlock = new CellSubBlock();
        subBlock.Cells.Add(cell);
        var block = new CellBlock();
        block.SubBlocks.Add(subBlock);
        mod.Cells.Records.Add(block);
        var npc = mod.Npcs.AddNew();
        mod.WriteToBinary(path);
        return (placed, npc.FormKey);
    }

    private static EnvironmentStateProvider EnvFor(ISkyrimModGetter mod)
    {
        var lo = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
        lo.Add(new ModListing<ISkyrimModGetter>(mod, enabled: true));
        var env = new EnvironmentStateProvider(null);
        env.UseInMemoryLoadOrderForTest(lo);
        return env;
    }

    [Fact]
    public void ExistenceCheck_AnswersLikeTheLinkCache()
    {
        using var dir = new TempDir("record_exists");
        var path = Path.Combine(dir.Path, Plugin.FileName);
        var (placed, npc) = WritePlugin(path);
        using (var mod = SkyrimMod.CreateFromBinaryOverlay(path, SkyrimRelease.SkyrimSE))
        {
            var env = EnvFor(mod);
            var missing = new FormKey(Plugin, 0xFFFFF);

            env.RecordExistsInLoadOrder(placed, typeof(ISkyrimMajorRecordGetter)).Should().BeTrue();
            env.RecordExistsInLoadOrder(placed, null).Should().BeTrue();
            env.RecordExistsInLoadOrder(npc, typeof(INpcGetter)).Should().BeTrue();
            env.RecordExistsInLoadOrder(placed, typeof(INpcGetter)).Should().BeFalse("it is not an NPC");
            env.RecordExistsInLoadOrder(missing, typeof(ISkyrimMajorRecordGetter)).Should().BeFalse();
            env.RecordExistsInLoadOrder(missing, null).Should().BeFalse();
        }
    }

    [Fact]
    public void AnyRecordExistenceCheck_DoesNotKeepTheRecords()
    {
        using var dir = new TempDir("record_exists_mem");
        var path = Path.Combine(dir.Path, Plugin.FileName);
        WritePlugin(path);
        using var mod = SkyrimMod.CreateFromBinaryOverlay(path, SkyrimRelease.SkyrimSE);
        var env = EnvFor(mod);
        var missing = new FormKey(Plugin, 0xFFFFF);

        long before = MemoryProbe.GcBytesAfterCollect();
        env.RecordExistsInLoadOrder(missing, typeof(ISkyrimMajorRecordGetter));
        long identifierIndex = MemoryProbe.GcBytesAfterCollect() - before;

        before = MemoryProbe.GcBytesAfterCollect();
        env.LinkCache!.TryResolve(missing, typeof(ISkyrimMajorRecordGetter), out _);
        long recordIndex = MemoryProbe.GcBytesAfterCollect() - before;
        GC.KeepAlive(env);
        output.WriteLine($"{PlacedObjects:N0} placed objects: identifier index {identifierIndex:N0} bytes, record index {recordIndex:N0} bytes");

        recordIndex.Should().BeGreaterThan(PlacedObjects * 200L,
            "the old check kept every placed object (measured: {0:N0} bytes)", recordIndex);
        identifierIndex.Should().BeLessThan(recordIndex / 4,
            "the identifier-only index keeps no record objects ({0:N0} against {1:N0} bytes)",
            identifierIndex, recordIndex);
    }
}
