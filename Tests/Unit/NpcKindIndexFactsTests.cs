using System.Collections.Generic;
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
using static NPC_Plugin_Chooser_2.Tests.Unit.NpcKindIndexTests;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>How <see cref="NpcKindIndex"/> turns records into the facts the classifier sees.</summary>
public class NpcKindIndexFactsTests
{
    [Fact]
    public async Task Index_MapsAllRecordFactsAndSkipsDisabledAndDeletedRecords()
    {
        var mod = MutagenFixtures.NewMod("Facts.esp");
        var raceA = MutagenFixtures.Fk("013746:Skyrim.esm");
        var raceB = MutagenFixtures.Fk("013742:Skyrim.esm");
        var voiceA = MutagenFixtures.Fk("013AD2:Skyrim.esm");
        var voiceB = MutagenFixtures.Fk("013AD3:Skyrim.esm");

        // IsUnique (placed twice + Essential) and IsProtected (Protected only).
        var uniqueMulti = MutagenFixtures.NewNpc(mod, "UniqueTwice", "UniqueTwice");
        uniqueMulti.Configuration.Flags |= NpcConfiguration.Flag.Unique | NpcConfiguration.Flag.Essential;
        PlaceInInterior(mod, uniqueMulti);
        PlaceInInterior(mod, uniqueMulti);

        var protectedOnly = MutagenFixtures.NewNpc(mod, "ProtectedOnly", "ProtectedOnly");
        protectedOnly.Configuration.Flags |= NpcConfiguration.Flag.Unique | NpcConfiguration.Flag.Protected;
        PlaceInInterior(mod, protectedOnly);

        // Template link without Traits flag must not mark either NPC as Template or Random.
        var statsBase = MutagenFixtures.NewNpc(mod, "StatsBase", "StatsBase");
        var statsUser = MutagenFixtures.NewNpc(mod, "StatsUser", "StatsUser");
        statsUser.Template.SetTo(statsBase);
        statsUser.Configuration.TemplateFlags = NpcConfiguration.TemplateFlag.Stats;
        PlaceInInterior(mod, statsUser);

        // Race, IsFemale, VoiceType: one mismatch among 4 Unique+Essential NPCs makes the name generic.
        Npc GroupNpc(string name, FormKey race, bool female, FormKey voice)
        {
            var n = MutagenFixtures.NewNpc(mod, null, name, female: female);
            n.Configuration.Flags |= NpcConfiguration.Flag.Unique | NpcConfiguration.Flag.Essential;
            n.Race.SetTo(race);
            n.Voice.SetTo(voice);
            PlaceInInterior(mod, n);
            return n;
        }
        var raceDiff = GroupNpc("SplitRace", raceA, false, voiceA);
        for (int i = 0; i < 2; i++) GroupNpc("SplitRace", raceA, false, voiceA);
        GroupNpc("SplitRace", raceB, false, voiceA);

        var sexDiff = GroupNpc("SplitSex", raceA, false, voiceA);
        for (int i = 0; i < 2; i++) GroupNpc("SplitSex", raceA, false, voiceA);
        GroupNpc("SplitSex", raceA, true, voiceA);

        var voiceDiff = GroupNpc("SplitVoice", raceA, false, voiceA);
        for (int i = 0; i < 2; i++) GroupNpc("SplitVoice", raceA, false, voiceA);
        GroupNpc("SplitVoice", raceA, false, voiceB);

        // Quest UniqueActor and CreateReferenceToObject both count as UsedByQuest on placed NPCs.
        var placedUa = MutagenFixtures.NewNpc(mod, "QuestActor", "QuestActor");
        placedUa.Configuration.Flags |= NpcConfiguration.Flag.Unique;
        PlaceInInterior(mod, placedUa);

        var placedCr = MutagenFixtures.NewNpc(mod, "QuestCreatedPlaced", "QuestCreatedPlaced");
        placedCr.Configuration.Flags |= NpcConfiguration.Flag.Unique;
        PlaceInInterior(mod, placedCr);

        var liveQuest = mod.Quests.AddNew();
        var ua = new QuestAlias();
        ua.UniqueActor.SetTo(placedUa.FormKey);
        liveQuest.Aliases.Add(ua);
        var cr = new CreateReferenceToObject();
        cr.Object.SetTo(placedCr.FormKey);
        liveQuest.Aliases.Add(new QuestAlias { CreateReferenceToObject = cr });

        // Deleted leveled list and deleted quest must be skipped.
        var deletedLvlnNpc = MutagenFixtures.NewNpc(mod, "DelLvln", "DelLvln");
        AddLeveledEntry(mod, deletedLvlnNpc.FormKey, deleted: true);

        var deletedQuestNpc = MutagenFixtures.NewNpc(mod, "DelQuest", "DelQuest");
        deletedQuestNpc.Configuration.Flags |= NpcConfiguration.Flag.Unique;
        PlaceInInterior(mod, deletedQuestNpc);
        var delQuest = mod.Quests.AddNew();
        delQuest.IsDeleted = true;
        var dqAlias = new QuestAlias();
        dqAlias.UniqueActor.SetTo(deletedQuestNpc.FormKey);
        delQuest.Aliases.Add(dqAlias);

        // Disabled listing must be skipped (own NPC absent, override ignored).
        var enabledPlain = MutagenFixtures.NewNpc(mod, "EnabledPlain", "EnabledPlain");
        PlaceInInterior(mod, enabledPlain);
        var disabledMod = MutagenFixtures.NewMod("Disabled.esp");
        var disabledOnly = MutagenFixtures.NewNpc(disabledMod, "DisabledOnly", "DisabledOnly");
        AddFollowerFaction(disabledMod.Npcs.GetOrAddAsOverride(enabledPlain), NpcKindClassifier.PotentialFollowerFaction);

        var lo = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
        lo.Add(new ModListing<ISkyrimModGetter>(mod, enabled: true));
        lo.Add(new ModListing<ISkyrimModGetter>(disabledMod, enabled: false));
        var env = new EnvironmentStateProvider(null);
        env.UseInMemoryLoadOrderForTest(lo);

        var kinds = await BuildIndexAsync(env);

        kinds[uniqueMulti.FormKey].Should().Be(NpcKind.Important);
        kinds[protectedOnly.FormKey].Should().Be(NpcKind.Important);
        kinds[statsUser.FormKey].Should().Be(NpcKind.Unimportant);
        kinds[statsBase.FormKey].Should().Be(NpcKind.NotInGame);
        kinds[raceDiff.FormKey].Should().Be(NpcKind.Unimportant);
        kinds[sexDiff.FormKey].Should().Be(NpcKind.Unimportant);
        kinds[voiceDiff.FormKey].Should().Be(NpcKind.Unimportant);
        kinds[placedUa.FormKey].Should().Be(NpcKind.Important);
        kinds[placedCr.FormKey].Should().Be(NpcKind.Important);
        kinds[deletedLvlnNpc.FormKey].Should().Be(NpcKind.NotInGame);
        kinds[deletedQuestNpc.FormKey].Should().Be(NpcKind.Unimportant);
        kinds[enabledPlain.FormKey].Should().Be(NpcKind.Unimportant);
        kinds.Should().NotContainKey(disabledOnly.FormKey);
    }
}
