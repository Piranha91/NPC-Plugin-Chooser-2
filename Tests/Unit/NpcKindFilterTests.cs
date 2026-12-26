using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

public class NpcKindFilterTests
{
    private static VM_NpcsMenuSelection Entry(uint id)
    {
        var vm = Reflect.Uninitialized<VM_NpcsMenuSelection>();
        Reflect.SetField(vm, "NpcFormKey", new FormKey(ModKey.FromFileName("A.esp"), id));
        return vm;
    }

    [Fact]
    public void Predicate_MatchesItsKind_AndCountsUnknownNpcsAsNotInGame()
    {
        var entries = Enum.GetValues<NpcKind>().ToDictionary(kind => kind, kind => Entry((uint)kind + 1));
        var kinds = entries.ToDictionary(p => p.Value.NpcFormKey, p => p.Key);
        var unloaded = Entry(100);

        foreach (var filter in Enum.GetValues<NpcKindFilterType>())
        {
            var matches = VM_NpcSelectionBar.BuildNpcKindPredicate(filter, kinds)!;
            entries.Where(p => matches(p.Value)).Select(p => p.Key.ToString()).Should().Equal(
                filter == NpcKindFilterType.Any ? Enum.GetNames<NpcKind>() : [filter.ToString()]);
            matches(unloaded).Should().Be(filter is NpcKindFilterType.Any or NpcKindFilterType.NotInGame);
        }
    }

    [Fact]
    public void ClearingFilters_KeepsTheNpcKindRow() =>
        Reflect.InvokeStatic<VM_NpcSelectionBar, NpcSearchType>(
            "ClearedSearchType", NpcSearchType.NpcKind, NpcSearchType.Name).Should().Be(NpcSearchType.NpcKind);
}
