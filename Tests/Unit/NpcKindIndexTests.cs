using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Unit tests for <see cref="NpcKindIndex"/> using <c>UseInMemoryLoadOrderForTest</c>:
/// placements, quest aliases, leveled lists, templates,
/// whole-plugin glossary lines, overrides, stale-result rejection, and broken plugin recovery.
/// </summary>
public class NpcKindIndexTests
{
    internal static EnvironmentStateProvider EnvFor(params ISkyrimModGetter[] mods)
    {
        var lo = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
        foreach (var mod in mods) lo.Add(new ModListing<ISkyrimModGetter>(mod, enabled: true));
        var env = new EnvironmentStateProvider(null);
        env.UseInMemoryLoadOrderForTest(lo);
        return env;
    }

    internal static async Task<IReadOnlyDictionary<FormKey, NpcKind>> BuildIndexAsync(
        EnvironmentStateProvider env, string? resourcesDir = null)
    {
        using var index = new NpcKindIndex(env, resourcesDirectory: resourcesDir ?? string.Empty);
        index.TryGetKinds(out _).Should().BeFalse("index builds lazily on first use");
        await index.CurrentBuildTask!;
        index.TryGetKinds(out var kinds).Should().BeTrue();
        return kinds!;
    }

    internal static PlacedNpc PlaceInInterior(SkyrimMod mod, INpcGetter npc, bool persistent = false)
    {
        var cell = new Cell(mod.GetNextFormKey(), MutagenFixtures.Release);
        var placed = new PlacedNpc(mod.GetNextFormKey(), MutagenFixtures.Release);
        placed.Base.SetTo(npc.FormKey);
        (persistent ? cell.Persistent : cell.Temporary).Add(placed);
        var subBlock = new CellSubBlock();
        subBlock.Cells.Add(cell);
        var block = new CellBlock();
        block.SubBlocks.Add(subBlock);
        mod.Cells.Records.Add(block);
        return placed;
    }

    internal static (PlacedNpc Top, PlacedNpc Sub) PlaceInWorldspace(
        SkyrimMod mod, INpcGetter topNpc, INpcGetter subNpc)
    {
        var ws = mod.Worldspaces.AddNew();
        var topCell = new Cell(mod.GetNextFormKey(), MutagenFixtures.Release);
        var topPlaced = new PlacedNpc(mod.GetNextFormKey(), MutagenFixtures.Release);
        topPlaced.Base.SetTo(topNpc.FormKey);
        topCell.Persistent.Add(topPlaced);
        ws.TopCell = topCell;

        var subCell = new Cell(mod.GetNextFormKey(), MutagenFixtures.Release);
        var subPlaced = new PlacedNpc(mod.GetNextFormKey(), MutagenFixtures.Release);
        subPlaced.Base.SetTo(subNpc.FormKey);
        subCell.Temporary.Add(subPlaced);
        var wsSub = new WorldspaceSubBlock();
        wsSub.Items.Add(subCell);
        var wsBlock = new WorldspaceBlock();
        wsBlock.Items.Add(wsSub);
        ws.SubCells.Add(wsBlock);
        return (topPlaced, subPlaced);
    }

    internal static void AddLeveledEntry(SkyrimMod mod, FormKey npcKey, bool deleted = false)
    {
        var lvln = mod.LeveledNpcs.AddNew();
        lvln.IsDeleted = deleted;
        lvln.Entries = new ExtendedList<LeveledNpcEntry>();
        var entry = new LeveledNpcEntry { Data = new LeveledNpcEntryData() };
        entry.Data.Reference.SetTo(npcKey);
        lvln.Entries.Add(entry);
    }

    internal static void AddFollowerFaction(Npc npc, FormKey faction, sbyte rank = 0)
    {
        var rp = new RankPlacement { Rank = rank };
        rp.Faction.SetTo(faction);
        npc.Factions.Add(rp);
    }

    [Fact]
    public async Task Index_ClassifiesInteriorWorldspaceQuestLeveledAndTemplateNpcs()
    {
        var mod = MutagenFixtures.NewMod("World.esp");

        var interiorPlain = MutagenFixtures.NewNpc(mod, "InteriorPlain", "Villager");
        PlaceInInterior(mod, interiorPlain);

        var worldTop = MutagenFixtures.NewNpc(mod, "WorldTop", "Jarl");
        worldTop.Configuration.Flags |= NpcConfiguration.Flag.Unique | NpcConfiguration.Flag.Essential;
        var worldSub = MutagenFixtures.NewNpc(mod, "WorldSub", "Scout");
        var (_, worldSubRef) = PlaceInWorldspace(mod, worldTop, worldSub);

        var questUniqueOnly = MutagenFixtures.NewNpc(mod, "QuestOnly", "Ghost");
        questUniqueOnly.Configuration.Flags |= NpcConfiguration.Flag.Unique;

        var questCreatedTraveller = MutagenFixtures.NewNpc(mod, "RoadTraveller", "Traveller");
        var questCreatedFollower = MutagenFixtures.NewNpc(mod, "CreatedFollower", "SummonedPal");
        AddFollowerFaction(questCreatedFollower, NpcKindClassifier.PotentialFollowerFaction);

        var quest = mod.Quests.AddNew();
        var forced = new QuestAlias();
        forced.ForcedReference.SetTo(worldSubRef.FormKey);
        quest.Aliases.Add(forced);
        var unique = new QuestAlias();
        unique.UniqueActor.SetTo(questUniqueOnly.FormKey);
        quest.Aliases.Add(unique);
        var cr1 = new CreateReferenceToObject();
        cr1.Object.SetTo(questCreatedTraveller.FormKey);
        quest.Aliases.Add(new QuestAlias { CreateReferenceToObject = cr1 });
        var cr2 = new CreateReferenceToObject();
        cr2.Object.SetTo(questCreatedFollower.FormKey);
        quest.Aliases.Add(new QuestAlias { CreateReferenceToObject = cr2 });

        var leveledNpc = MutagenFixtures.NewNpc(mod, "LeveledBandit", "Bandit");
        AddLeveledEntry(mod, leveledNpc.FormKey);

        var templateSource = MutagenFixtures.NewNpc(mod, "TemplateBase", "GuardBase");
        var templatedUser = MutagenFixtures.NewNpc(mod, "TemplatedUser", "Guard",
            traitsTemplate: true, template: templateSource);
        PlaceInInterior(mod, templatedUser, persistent: true);

        var kinds = await BuildIndexAsync(EnvFor(mod));

        kinds[interiorPlain.FormKey].Should().Be(NpcKind.Unimportant);
        kinds[worldTop.FormKey].Should().Be(NpcKind.Important);
        kinds[worldSub.FormKey].Should().Be(NpcKind.Important);
        kinds[questUniqueOnly.FormKey].Should().Be(NpcKind.NotInGame);
        kinds[questCreatedTraveller.FormKey].Should().Be(NpcKind.Random);
        kinds[questCreatedFollower.FormKey].Should().Be(NpcKind.Follower);
        kinds[leveledNpc.FormKey].Should().Be(NpcKind.Random);
        kinds[templateSource.FormKey].Should().Be(NpcKind.Random);
        kinds[templatedUser.FormKey].Should().Be(NpcKind.Template);
    }

    [Fact]
    public async Task Index_AppliesWholePluginGlossaryLineOnlyToNotInGameNpcsFromThatPlugin()
    {
        var fertilityMod = new SkyrimMod(ModKey.FromFileName("Fertility Mode.esm"), MutagenFixtures.Release);
        var scriptChild = MutagenFixtures.NewNpc(fertilityMod, "PlayerChild", "Child");
        var placedNurse = MutagenFixtures.NewNpc(fertilityMod, "Nurse", "Nurse");
        PlaceInInterior(fertilityMod, placedNurse);

        var otherMod = MutagenFixtures.NewMod("Other.esp");
        var otherUnused = MutagenFixtures.NewNpc(otherMod, "Unused", "Unused");

        using var dir = new TempDir("npc_kind_plugin_glossary");
        File.WriteAllText(Path.Combine(dir.Path, "NpcKinds.txt"),
            "Fertility Mode.esm = Follower ; script-created children\r\n");

        var kinds = await BuildIndexAsync(EnvFor(fertilityMod, otherMod), resourcesDir: dir.Path);

        kinds[scriptChild.FormKey].Should().Be(NpcKind.Follower);
        kinds[placedNurse.FormKey].Should().Be(NpcKind.Unimportant);
        kinds[otherUnused.FormKey].Should().Be(NpcKind.NotInGame);
    }

    [Fact]
    public async Task Index_LaterPluginOverrideWins_AndDeletedPlacementRemovesPlacement()
    {
        var baseMod = MutagenFixtures.NewMod("Base.esp");
        var promoted = MutagenFixtures.NewNpc(baseMod, "OrdinaryCitizen", "Citizen");
        PlaceInInterior(baseMod, promoted);
        var removed = MutagenFixtures.NewNpc(baseMod, "RemovedCitizen", "Removed");
        var removedRef = PlaceInInterior(baseMod, removed);
        var deleted = MutagenFixtures.NewNpc(baseMod, "DeletedCitizen", "Gone");
        PlaceInInterior(baseMod, deleted);

        var patchMod = MutagenFixtures.NewMod("Patch.esp");
        AddFollowerFaction(patchMod.Npcs.GetOrAddAsOverride(promoted), NpcKindClassifier.CurrentFollowerFaction, -1);
        patchMod.Npcs.GetOrAddAsOverride(deleted).IsDeleted = true;

        var cell = new Cell(patchMod.GetNextFormKey(), MutagenFixtures.Release);
        var delRef = new PlacedNpc(removedRef.FormKey, MutagenFixtures.Release) { IsDeleted = true };
        delRef.Base.SetTo(removed.FormKey);
        cell.Temporary.Add(delRef);
        var sub = new CellSubBlock();
        sub.Cells.Add(cell);
        var blk = new CellBlock();
        blk.SubBlocks.Add(sub);
        patchMod.Cells.Records.Add(blk);

        var kinds = await BuildIndexAsync(EnvFor(baseMod, patchMod));

        kinds[promoted.FormKey].Should().Be(NpcKind.Follower);
        kinds[removed.FormKey].Should().Be(NpcKind.NotInGame);
        kinds.Should().NotContainKey(deleted.FormKey);
    }

    [Fact]
    public async Task Index_EnvironmentUpdateDuringScan_DropsStaleResult()
    {
        var oldMod = MutagenFixtures.NewMod("Old.esp");
        var oldNpc = MutagenFixtures.NewNpc(oldMod, "OldNpc", "Old");
        PlaceInInterior(oldMod, oldNpc);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        bool armed = false;
        var slowOld = ModTestProxy.Wrap(oldMod, onMember: m =>
        {
            if (Volatile.Read(ref armed) && m == "get_Npcs")
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
        });

        var env = EnvFor(slowOld);
        using var index = new NpcKindIndex(env, resourcesDirectory: string.Empty);
        int readyCount = 0;
        using var sub = index.StateChanged.Subscribe(_ => { if (index.IsReady) Interlocked.Increment(ref readyCount); });

        Volatile.Write(ref armed, true);
        index.EnsureStarted();
        var staleTask = index.CurrentBuildTask!;
        entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

        var newMod = MutagenFixtures.NewMod("New.esp");
        var newNpc = MutagenFixtures.NewNpc(newMod, "NewNpc", "New");
        PlaceInInterior(newMod, newNpc);
        var newLo = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
        newLo.Add(new ModListing<ISkyrimModGetter>(newMod, enabled: true));
        env.UseInMemoryLoadOrderForTest(newLo);
        env.NotifyEnvironmentUpdatedForTest();

        release.Set();
        await staleTask;

        index.IsReady.Should().BeFalse();
        readyCount.Should().Be(0);

        index.EnsureStarted();
        await index.CurrentBuildTask!;
        index.TryGetKinds(out var kinds).Should().BeTrue();
        kinds.Should().ContainKey(newNpc.FormKey).And.NotContainKey(oldNpc.FormKey);
        readyCount.Should().Be(1);
    }

    [Fact]
    public async Task Index_BrokenPluginPartThrows_SkipsOnlyThatPart()
    {
        var brokenMod = MutagenFixtures.NewMod("Broken.esp");
        var brokenWorld = MutagenFixtures.NewNpc(brokenMod, "WorldNpc", "WorldHero");
        brokenWorld.Configuration.Flags |= NpcConfiguration.Flag.Unique | NpcConfiguration.Flag.Essential;
        PlaceInWorldspace(brokenMod, brokenWorld, MutagenFixtures.NewNpc(brokenMod, "Other", "Other"));

        var goodMod = MutagenFixtures.NewMod("Good.esp");
        var goodNpc = MutagenFixtures.NewNpc(goodMod, "GoodNpc", "GoodCitizen");
        PlaceInInterior(goodMod, goodNpc);

        var kinds = await BuildIndexAsync(EnvFor(ModTestProxy.Wrap(brokenMod, new[] { "get_Cells" }), goodMod));

        kinds[brokenWorld.FormKey].Should().Be(NpcKind.Important);
        kinds[goodNpc.FormKey].Should().Be(NpcKind.Unimportant);
    }

    public class ModTestProxy : DispatchProxy
    {
        private ISkyrimModGetter _inner = null!;
        private HashSet<string> _throwing = new(StringComparer.Ordinal);
        private Action<string>? _onMember;

        public static ISkyrimModGetter Wrap(
            ISkyrimModGetter inner, IEnumerable<string>? throwingMembers = null, Action<string>? onMember = null)
        {
            var proxy = Create<ISkyrimModGetter, ModTestProxy>();
            var impl = (ModTestProxy)(object)proxy;
            impl._inner = inner;
            impl._throwing = throwingMembers != null ? new(throwingMembers, StringComparer.Ordinal) : new(StringComparer.Ordinal);
            impl._onMember = onMember;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null) return null;
            _onMember?.Invoke(targetMethod.Name);
            if (_throwing.Contains(targetMethod.Name))
                throw new InvalidOperationException($"Simulated plugin error on {targetMethod.Name}");
            try { return targetMethod.Invoke(_inner, args); }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
