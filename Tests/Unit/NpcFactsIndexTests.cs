using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;
using static Mutagen.Bethesda.Skyrim.NpcConfiguration;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>How <see cref="NpcFactsIndex"/> reads a load order, and what it does when that changes.</summary>
public class NpcFactsIndexTests
{
    [Fact]
    public async Task ReadsFlagsFactionsPlacementsListsAndQuests()
    {
        var mod = MutagenFixtures.NewMod("World.esp");
        Npc New(string name, Flag flags = 0)
        {
            var npc = MutagenFixtures.NewNpc(mod, name, name);
            npc.Configuration.Flags |= flags;
            return npc;
        }

        var nobody = New("Nobody");
        var essential = New("Essential", Flag.Essential);
        var guarded = New("Protected", Flag.Protected);
        var follower = New("Follower");
        MakeFollower(follower);
        var indoors = New("Indoors");
        PlaceInInterior(mod, indoors);
        var topCell = New("TopCell");
        var outdoors = New("Outdoors");
        var outdoorsRef = PlaceInWorldspace(mod, topCell, outdoors);
        var bandit = New("Bandit");
        AddToLeveledList(mod, bandit);

        var target = New("Target");
        var background = New("Background");
        var spawned = New("Spawned");
        var lender = New("Lender");

        var otherQuest = mod.Quests.AddNew();
        otherQuest.Aliases.Add(UniqueAlias(7, lender));

        var quest = mod.Quests.AddNew();
        var byReference = new QuestAlias { ID = 2 };
        byReference.ForcedReference.SetTo(outdoorsRef);
        var borrowed = new QuestAlias { ID = 4, External = new ExternalAliasReference { AliasID = 7 } };
        borrowed.External.Quest.SetTo(otherQuest);
        var atRuntime = new QuestAlias { ID = 5 };
        quest.Aliases.AddRange([UniqueAlias(0, target), UniqueAlias(1, background), byReference, CreateAlias(3, spawned), borrowed, atRuntime]);
        quest.Objectives.Add(Objective(0, 2));
        quest.Objectives.Add(Objective(4, 5, 99));

        var facts = await BuildAsync(EnvFor(mod));

        facts[nobody.FormKey].Should().Be(new NpcFacts());
        facts[essential.FormKey].Should().Be(new NpcFacts { IsEssential = true });
        facts[guarded.FormKey].Should().Be(new NpcFacts { IsProtected = true });
        facts[follower.FormKey].Should().Be(new NpcFacts { InFollowerFaction = true });
        facts[indoors.FormKey].Should().Be(new NpcFacts { IsPlaced = true });
        facts[topCell.FormKey].Should().Be(new NpcFacts { IsPlaced = true });
        facts[bandit.FormKey].Should().Be(new NpcFacts { InLeveledList = true });
        facts[target.FormKey].Should().Be(new NpcFacts { InQuest = true, IsQuestTarget = true });
        facts[background.FormKey].Should().Be(new NpcFacts { InQuest = true }, "no objective points at its alias");
        facts[outdoors.FormKey].Should().Be(new NpcFacts { IsPlaced = true, InQuest = true, IsQuestTarget = true });
        facts[spawned.FormKey].Should().Be(new NpcFacts { InQuest = true, CreatedByQuest = true });
        facts[lender.FormKey].Should().Be(new NpcFacts { InQuest = true, IsQuestTarget = true },
            "the objective's alias takes its NPC from the other quest");
    }

    [Fact]
    public async Task AliasesThatBorrowFromEachOther_DontHangTheScan()
    {
        var mod = MutagenFixtures.NewMod("Loop.esp");
        var npc = MutagenFixtures.NewNpc(mod, "Npc", "Npc");
        var first = mod.Quests.AddNew();
        var second = mod.Quests.AddNew();
        foreach (var (quest, other) in new[] { (first, second), (second, first) })
        {
            var alias = new QuestAlias { ID = 0, External = new ExternalAliasReference { AliasID = 0 } };
            alias.External.Quest.SetTo(other);
            quest.Aliases.Add(alias);
        }

        (await BuildAsync(EnvFor(mod)))[npc.FormKey].Should().Be(new NpcFacts());
    }

    [Fact]
    public async Task FailedScan_IsNotRepeatedUntilTheEnvironmentChanges()
    {
        var mod = MutagenFixtures.NewMod("Gone.esp");
        var env = EnvFor(ModProxy.Wrap(mod, member =>
        {
            if (member == "get_Npcs") throw new ObjectDisposedException("plugin");
        }));
        using var index = new NpcFactsIndex(env, null);
        index.GetFactsOrStart();
        var build = index.CurrentBuildTask!;
        await build;
        index.Status.Should().Be(NpcFactsIndex.BuildStatus.Failed);
        index.GetFactsOrStart().Should().BeNull();
        index.CurrentBuildTask.Should().BeSameAs(build);

        env.UseInMemoryLoadOrderForTest(LoadOrderOf(mod));
        env.NotifyEnvironmentUpdatedForTest();
        index.GetFactsOrStart();
        await index.CurrentBuildTask!;
        index.Status.Should().Be(NpcFactsIndex.BuildStatus.Ready);
    }

    [Fact]
    public async Task UsesWinningRecords_AndIgnoresDeletedOnesAndDisabledPlugins()
    {
        var mod = MutagenFixtures.NewMod("Base.esp");
        var promoted = MutagenFixtures.NewNpc(mod, "Promoted", "Promoted");
        PlaceInInterior(mod, promoted);
        var removed = MutagenFixtures.NewNpc(mod, "Removed", "Removed");
        var removedRef = PlaceInInterior(mod, removed);
        var deleted = MutagenFixtures.NewNpc(mod, "Deleted", "Deleted");
        var unlisted = MutagenFixtures.NewNpc(mod, "Unlisted", "Unlisted");
        var list = AddToLeveledList(mod, unlisted);

        var patch = MutagenFixtures.NewMod("Patch.esp");
        MakeFollower(patch.Npcs.GetOrAddAsOverride(promoted));
        patch.Npcs.GetOrAddAsOverride(deleted).IsDeleted = true;
        patch.LeveledNpcs.GetOrAddAsOverride(list).IsDeleted = true;
        PlaceInInterior(patch, removed, removedRef).IsDeleted = true;

        var disabled = MutagenFixtures.NewMod("Disabled.esp");
        disabled.Npcs.GetOrAddAsOverride(promoted);

        var env = EnvFor(mod, patch);
        var loadOrder = new LoadOrder<IModListingGetter<ISkyrimModGetter>>(
        [
            new ModListing<ISkyrimModGetter>(mod, enabled: true), new ModListing<ISkyrimModGetter>(patch, enabled: true),
            new ModListing<ISkyrimModGetter>(disabled, enabled: false),
        ]);
        env.UseInMemoryLoadOrderForTest(loadOrder);
        var facts = await BuildAsync(env);

        facts[promoted.FormKey].InFollowerFaction.Should().BeTrue();
        facts[removed.FormKey].Should().Be(new NpcFacts());
        facts[unlisted.FormKey].Should().Be(new NpcFacts());
        facts.Should().NotContainKey(deleted.FormKey);
    }

    [Fact]
    public async Task EnvironmentUpdateDuringScan_DropsTheStaleResult()
    {
        var oldMod = MutagenFixtures.NewMod("Old.esp");
        MutagenFixtures.NewNpc(oldMod, "OldNpc", "Old");
        using var gate = new GatedMod(oldMod);
        var env = EnvFor(gate.Mod);
        using var index = new NpcFactsIndex(env, null);

        index.GetFactsOrStart().Should().BeNull();
        var staleBuild = index.CurrentBuildTask!;
        gate.WaitUntilScanning();

        var newMod = MutagenFixtures.NewMod("New.esp");
        var newNpc = MutagenFixtures.NewNpc(newMod, "NewNpc", "New");
        env.UseInMemoryLoadOrderForTest(LoadOrderOf(newMod));
        env.NotifyEnvironmentUpdatedForTest();
        gate.Open();
        await staleBuild;
        index.Status.Should().Be(NpcFactsIndex.BuildStatus.NotStarted);

        index.GetFactsOrStart();
        await index.CurrentBuildTask!;
        index.GetFactsOrStart()!.Keys.Should().Equal(newNpc.FormKey);
    }

    [Fact]
    public async Task UnreadablePartOfAPlugin_CostsOnlyThatPart()
    {
        var broken = MutagenFixtures.NewMod("Broken.esp");
        var hero = MutagenFixtures.NewNpc(broken, "Hero", "Hero");
        hero.Configuration.Flags |= Flag.Essential;
        PlaceInWorldspace(broken, topCellNpc: hero, subCellNpc: MutagenFixtures.NewNpc(broken, "Other", "Other"));
        var good = MutagenFixtures.NewMod("Good.esp");
        var citizen = MutagenFixtures.NewNpc(good, "Citizen", "Citizen");
        PlaceInInterior(good, citizen);

        var unreadable = ModProxy.Wrap(broken, member =>
        {
            if (member == "get_Cells") throw new InvalidOperationException("unreadable");
        });
        var facts = await BuildAsync(EnvFor(unreadable, good));

        facts[hero.FormKey].Should().Be(new NpcFacts { IsEssential = true, IsPlaced = true });
        facts[citizen.FormKey].Should().Be(new NpcFacts { IsPlaced = true });
    }

    // ---- building blocks, shared with NpcFilterBarIntegrationTests ----------------------------

    internal static LoadOrder<IModListingGetter<ISkyrimModGetter>> LoadOrderOf(params ISkyrimModGetter[] mods) =>
        new(mods.Select(mod => new ModListing<ISkyrimModGetter>(mod, enabled: true)));

    private static EnvironmentStateProvider EnvFor(params ISkyrimModGetter[] mods)
    {
        var env = new EnvironmentStateProvider(null);
        env.UseInMemoryLoadOrderForTest(LoadOrderOf(mods));
        return env;
    }

    private static async Task<IReadOnlyDictionary<FormKey, NpcFacts>> BuildAsync(EnvironmentStateProvider env)
    {
        using var index = new NpcFactsIndex(env, null);
        index.GetFactsOrStart().Should().BeNull();
        await index.CurrentBuildTask!;
        return index.GetFactsOrStart()!;
    }

    internal static void MakeFollower(Npc npc)
    {
        var rank = new RankPlacement();
        rank.Faction.SetTo(NpcFactsIndex.PotentialFollowerFaction);
        npc.Factions.Add(rank);
    }

    internal static PlacedNpc PlaceInInterior(SkyrimMod mod, INpcGetter npc, PlacedNpc? existing = null)
    {
        var cell = NewCell(mod, npc, out var placed, existing);
        mod.Cells.Records.Add(new CellBlock { SubBlocks = { new CellSubBlock { Cells = { cell } } } });
        return placed;
    }

    /// <summary>Returns the reference in the sub-cell.</summary>
    private static PlacedNpc PlaceInWorldspace(SkyrimMod mod, INpcGetter topCellNpc, INpcGetter subCellNpc)
    {
        var world = mod.Worldspaces.AddNew();
        world.TopCell = NewCell(mod, topCellNpc, out _);
        var cell = NewCell(mod, subCellNpc, out var placed);
        world.SubCells.Add(new WorldspaceBlock { Items = { new WorldspaceSubBlock { Items = { cell } } } });
        return placed;
    }

    private static Cell NewCell(SkyrimMod mod, INpcGetter npc, out PlacedNpc placed, PlacedNpc? existing = null)
    {
        placed = new PlacedNpc(existing?.FormKey ?? mod.GetNextFormKey(), MutagenFixtures.Release);
        placed.Base.SetTo(npc);
        return new Cell(mod.GetNextFormKey(), MutagenFixtures.Release) { Temporary = { placed } };
    }

    private static LeveledNpc AddToLeveledList(SkyrimMod mod, INpcGetter npc)
    {
        var entry = new LeveledNpcEntry { Data = new LeveledNpcEntryData() };
        entry.Data.Reference.SetTo(npc);
        var list = mod.LeveledNpcs.AddNew();
        list.Entries = [entry];
        return list;
    }

    private static QuestAlias CreateAlias(uint id, INpcGetter npc)
    {
        var create = new CreateReferenceToObject();
        create.Object.SetTo(npc);
        return new QuestAlias { ID = id, CreateReferenceToObject = create };
    }

    internal static QuestAlias UniqueAlias(uint id, INpcGetter npc)
    {
        var alias = new QuestAlias { ID = id };
        alias.UniqueActor.SetTo(npc);
        return alias;
    }

    internal static QuestObjective Objective(params int[] aliasIds)
    {
        var objective = new QuestObjective();
        objective.Targets.AddRange(aliasIds.Select(id => new QuestObjectiveTarget { AliasID = id }));
        return objective;
    }

    /// <summary>A plugin whose NPC list can't be read until <see cref="Open"/> is called.</summary>
    internal sealed class GatedMod : IDisposable
    {
        private readonly ManualResetEventSlim _reached = new(), _open = new();

        public GatedMod(ISkyrimModGetter mod) => Mod = ModProxy.Wrap(mod, member =>
        {
            if (member != "get_Npcs") return;
            _reached.Set();
            _open.Wait(TimeSpan.FromSeconds(10));
        });

        public ISkyrimModGetter Mod { get; }
        public void WaitUntilScanning() => _reached.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        public void Open() => _open.Set();
        public void Dispose() => _open.Set();
    }

    /// <summary>Runs a callback before each member access on a plugin.</summary>
    public class ModProxy : DispatchProxy
    {
        private ISkyrimModGetter _inner = null!;
        private Action<string> _before = null!;

        public static ISkyrimModGetter Wrap(ISkyrimModGetter inner, Action<string> before)
        {
            var mod = Create<ISkyrimModGetter, ModProxy>();
            ((ModProxy)(object)mod)._inner = inner;
            ((ModProxy)(object)mod)._before = before;
            return mod;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            _before(method!.Name);
            return method.Invoke(_inner, args);
        }
    }
}
