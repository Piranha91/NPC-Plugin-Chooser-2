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

/// <summary>How <see cref="NpcKindIndex"/> reads a load order, and what it does when that changes.</summary>
public class NpcKindIndexTests
{
    [Fact]
    public async Task ReadsPlacementsQuestsListsAndTemplates()
    {
        var mod = MutagenFixtures.NewMod("World.esp");
        Npc New(string name, Flag flags = 0)
        {
            var npc = MutagenFixtures.NewNpc(mod, name, name);
            npc.Configuration.Flags |= flags;
            return npc;
        }

        var villager = New("Villager");
        PlaceInInterior(mod, villager);
        var essential = New("Essential", Flag.Unique | Flag.Essential);
        var questGiver = New("QuestGiver");
        var questGiverRef = PlaceInWorldspace(mod, topCellNpc: essential, subCellNpc: questGiver);
        var protectedTwice = New("Protected", Flag.Unique | Flag.Protected);
        PlaceInInterior(mod, protectedTwice);
        PlaceInInterior(mod, protectedTwice);

        var questUnique = New("QuestUnique", Flag.Unique);
        PlaceInInterior(mod, questUnique);
        var traveller = New("Traveller");
        var follower = New("Follower");
        MakeFollower(follower);
        var forcedAlias = new QuestAlias();
        forcedAlias.ForcedReference.SetTo(questGiverRef);
        var uniqueAlias = new QuestAlias();
        uniqueAlias.UniqueActor.SetTo(questUnique);
        mod.Quests.AddNew().Aliases.AddRange([forcedAlias, uniqueAlias, CreateAlias(traveller), CreateAlias(follower)]);

        var bandit = New("Bandit");
        AddToLeveledList(mod, bandit);
        var guardFace = New("GuardFace");
        var guard = MutagenFixtures.NewNpc(mod, "Guard", "Guard", traitsTemplate: true, template: guardFace);
        PlaceInInterior(mod, guard);
        var statsSource = New("StatsSource");
        villager.Template.SetTo(statsSource);
        villager.Configuration.TemplateFlags = TemplateFlag.Stats;

        // Race, sex and voice reach the "several records of one person" rule.
        var twins = new[] { "Race", "Sex", "Voice" }.ToDictionary(difference => difference, difference =>
        {
            var records = Enumerable.Range(0, 4).Select(_ => New("Twin" + difference, Flag.Unique | Flag.Essential)).ToList();
            records.ForEach(npc => PlaceInInterior(mod, npc));
            if (difference == "Race") records[3].Race.SetTo(MutagenFixtures.Fk("013742:Skyrim.esm"));
            if (difference == "Sex") records[3].Configuration.Flags |= Flag.Female;
            if (difference == "Voice") records[3].Voice.SetTo(MutagenFixtures.Fk("013AD3:Skyrim.esm"));
            return records[0];
        });

        var kinds = await BuildAsync(EnvFor(mod));

        kinds[villager.FormKey].Should().Be(NpcKind.Unimportant);
        kinds[essential.FormKey].Should().Be(NpcKind.Important);
        kinds[questGiver.FormKey].Should().Be(NpcKind.Important);
        kinds[protectedTwice.FormKey].Should().Be(NpcKind.Important);
        kinds[questUnique.FormKey].Should().Be(NpcKind.Important);
        kinds[traveller.FormKey].Should().Be(NpcKind.Random);
        kinds[follower.FormKey].Should().Be(NpcKind.Follower);
        kinds[bandit.FormKey].Should().Be(NpcKind.Random);
        kinds[guardFace.FormKey].Should().Be(NpcKind.Random);
        kinds[guard.FormKey].Should().Be(NpcKind.Template);
        kinds[statsSource.FormKey].Should().Be(NpcKind.NotInGame, "sharing stats doesn't share the face");
        foreach (var (difference, npc) in twins)
            kinds[npc.FormKey].Should().Be(NpcKind.Unimportant, difference);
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
        var kinds = await BuildAsync(env);

        kinds[promoted.FormKey].Should().Be(NpcKind.Follower);
        kinds[removed.FormKey].Should().Be(NpcKind.NotInGame);
        kinds[unlisted.FormKey].Should().Be(NpcKind.NotInGame);
        kinds.Should().NotContainKey(deleted.FormKey);
    }

    [Fact]
    public async Task EnvironmentUpdateDuringScan_DropsTheStaleResult()
    {
        var oldMod = MutagenFixtures.NewMod("Old.esp");
        MutagenFixtures.NewNpc(oldMod, "OldNpc", "Old");
        using var gate = new GatedMod(oldMod);
        var env = EnvFor(gate.Mod);
        using var index = new NpcKindIndex(env, resourcesDirectory: string.Empty);

        index.GetKindsOrStart().Should().BeNull();
        var staleBuild = index.CurrentBuildTask!;
        gate.WaitUntilScanning();

        var newMod = MutagenFixtures.NewMod("New.esp");
        var newNpc = MutagenFixtures.NewNpc(newMod, "NewNpc", "New");
        env.UseInMemoryLoadOrderForTest(LoadOrderOf(newMod));
        env.NotifyEnvironmentUpdatedForTest();
        gate.Open();
        await staleBuild;
        index.IsReady.Should().BeFalse();

        index.GetKindsOrStart();
        await index.CurrentBuildTask!;
        index.GetKindsOrStart()!.Keys.Should().Equal(newNpc.FormKey);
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
        var kinds = await BuildAsync(EnvFor(unreadable, good));

        kinds[hero.FormKey].Should().Be(NpcKind.Important);
        kinds[citizen.FormKey].Should().Be(NpcKind.Unimportant);
    }

    // ---- building blocks, shared with NpcKindBarIntegrationTests ----------------------------

    internal static LoadOrder<IModListingGetter<ISkyrimModGetter>> LoadOrderOf(params ISkyrimModGetter[] mods) =>
        new(mods.Select(mod => new ModListing<ISkyrimModGetter>(mod, enabled: true)));

    private static EnvironmentStateProvider EnvFor(params ISkyrimModGetter[] mods)
    {
        var env = new EnvironmentStateProvider(null);
        env.UseInMemoryLoadOrderForTest(LoadOrderOf(mods));
        return env;
    }

    private static async Task<IReadOnlyDictionary<FormKey, NpcKind>> BuildAsync(EnvironmentStateProvider env)
    {
        using var index = new NpcKindIndex(env, resourcesDirectory: string.Empty);
        index.GetKindsOrStart().Should().BeNull();
        await index.CurrentBuildTask!;
        return index.GetKindsOrStart()!;
    }

    internal static void MakeFollower(Npc npc)
    {
        var rank = new RankPlacement();
        rank.Faction.SetTo(NpcKindClassifier.PotentialFollowerFaction);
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

    private static QuestAlias CreateAlias(INpcGetter npc)
    {
        var create = new CreateReferenceToObject();
        create.Object.SetTo(npc);
        return new QuestAlias { CreateReferenceToObject = create };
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
