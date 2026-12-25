using System.Collections.Generic;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Pure unit tests for <see cref="NpcKindClassifier"/>: every kind, rule precedence,
/// generic-name detection (including the single-person exception), and glossary override
/// precedence. Glossary file/line parsing lives in <see cref="NpcKindGlossaryTests"/>.
/// </summary>
public class NpcKindClassifierTests
{
    private static readonly FormKey NordRace = MutagenFixtures.Fk("013746:Skyrim.esm");
    private static readonly FormKey DarkElfRace = MutagenFixtures.Fk("013742:Skyrim.esm");
    private static readonly FormKey MaleVoice = MutagenFixtures.Fk("013AD2:Skyrim.esm");
    private static readonly FormKey OtherVoice = MutagenFixtures.Fk("013AD3:Skyrim.esm");

    private static FormKey NpcKey(uint id, string plugin = "Test.esp") =>
        new(ModKey.FromFileName(plugin), id);

    private static NpcKindFacts Facts(
        string? name = "NamedNpc",
        FormKey? race = null,
        bool isFemale = false,
        FormKey? voice = null,
        bool isUnique = false,
        bool isEssential = false,
        bool isProtected = false,
        bool hasTraitsTemplate = false,
        bool inFollowerFaction = false,
        int placedRefCount = 0,
        bool inLeveledList = false,
        bool usedByQuest = false,
        bool createdByQuest = false,
        bool usedAsTraitsTemplate = false) =>
        new(
            Name: name,
            Race: race ?? NordRace,
            IsFemale: isFemale,
            VoiceType: voice ?? MaleVoice,
            IsUnique: isUnique,
            IsEssential: isEssential,
            IsProtected: isProtected,
            HasTraitsTemplate: hasTraitsTemplate,
            InFollowerFaction: inFollowerFaction,
            PlacedRefCount: placedRefCount,
            InLeveledList: inLeveledList,
            UsedByQuest: usedByQuest,
            CreatedByQuest: createdByQuest,
            UsedAsTraitsTemplate: usedAsTraitsTemplate);

    private static NpcKind ClassifySingle(FormKey key, NpcKindFacts facts, NpcKindGlossary? glossary = null) =>
        NpcKindClassifier.Classify(new Dictionary<FormKey, NpcKindFacts> { [key] = facts }, glossary)[key];

    // ---- Each kind --------------------------------------------------------------------------

    [Theory]
    [InlineData(1, false, false, false)] // placed
    [InlineData(0, true, false, false)]  // in leveled list
    [InlineData(0, false, true, false)]  // used by quest
    [InlineData(0, false, false, true)]  // created by quest
    public void FollowerFaction_WhenNpcAppears_IsFollower(int placed, bool leveled, bool quest, bool created)
    {
        var fk = NpcKey(0x800);
        ClassifySingle(fk, Facts(inFollowerFaction: true, placedRefCount: placed,
                inLeveledList: leveled, usedByQuest: quest, createdByQuest: created))
            .Should().Be(NpcKind.Follower);
    }

    [Fact]
    public void FollowerFaction_WhenNpcDoesNotAppear_IsNotFollower()
    {
        var fk = NpcKey(0x801);
        ClassifySingle(fk, Facts(inFollowerFaction: true)).Should().Be(NpcKind.NotInGame);
        ClassifySingle(fk, Facts(inFollowerFaction: true, usedAsTraitsTemplate: true)).Should().Be(NpcKind.Random);
    }

    [Fact]
    public void FollowerFactionHelper_RecognizesExactlyTheThreeSkyrimFactions()
    {
        NpcKindClassifier.IsFollowerFaction(MutagenFixtures.Fk("05C84D:Skyrim.esm")).Should().BeTrue();
        NpcKindClassifier.IsFollowerFaction(MutagenFixtures.Fk("05C84E:Skyrim.esm")).Should().BeTrue();
        NpcKindClassifier.IsFollowerFaction(MutagenFixtures.Fk("0BCC9A:Skyrim.esm")).Should().BeTrue();
        NpcKindClassifier.IsFollowerFaction(MutagenFixtures.Fk("05C84D:Other.esp")).Should().BeFalse();
        NpcKindClassifier.IsFollowerFaction(MutagenFixtures.Fk("000010:Skyrim.esm")).Should().BeFalse();
    }

    [Fact]
    public void TraitsTemplate_IsTemplate()
    {
        ClassifySingle(NpcKey(0x802), Facts(hasTraitsTemplate: true, placedRefCount: 1, isUnique: true, isEssential: true))
            .Should().Be(NpcKind.Template);
    }

    [Theory]
    [InlineData(true, false, false, true, 2, "Balgruuf")]  // quest + unique
    [InlineData(false, true, false, true, 1, "Balgruuf")]  // essential + unique
    [InlineData(false, false, true, true, 1, "Balgruuf")]  // protected + unique
    [InlineData(true, false, false, false, 1, "Balgruuf")] // non-unique, single placement + name + quest
    [InlineData(false, true, false, false, 1, "Balgruuf")] // non-unique, single placement + name + essential
    [InlineData(false, false, true, false, 1, "Balgruuf")] // non-unique, single placement + name + protected
    public void Important_QualifyingCombinations_AreImportant(
        bool quest, bool essential, bool protectedFlag, bool unique, int placed, string? name)
    {
        ClassifySingle(NpcKey(0x810), Facts(
                name: name, isUnique: unique, isEssential: essential,
                isProtected: protectedFlag, placedRefCount: placed, usedByQuest: quest))
            .Should().Be(NpcKind.Important);
    }

    [Theory]
    [InlineData(false, false, false, true, 1, "Ordinary")]  // neither quest nor essential/protected
    [InlineData(true, false, false, false, 2, "Twin")]      // non-unique with 2 placements
    [InlineData(false, true, false, false, 1, null)]        // non-unique with no name
    [InlineData(false, true, false, false, 1, "   ")]       // non-unique with whitespace name
    public void PlacedNpc_MissingImportantCriteria_IsUnimportant(
        bool quest, bool essential, bool protectedFlag, bool unique, int placed, string? name)
    {
        ClassifySingle(NpcKey(0x811), Facts(
                name: name, isUnique: unique, isEssential: essential,
                isProtected: protectedFlag, placedRefCount: placed, usedByQuest: quest))
            .Should().Be(NpcKind.Unimportant);
    }

    [Fact]
    public void UnplacedNpc_InLeveledListUsedAsTemplateOrCreatedByQuest_IsRandom()
    {
        ClassifySingle(NpcKey(0x820), Facts(inLeveledList: true)).Should().Be(NpcKind.Random);
        ClassifySingle(NpcKey(0x821), Facts(usedAsTraitsTemplate: true)).Should().Be(NpcKind.Random);
        ClassifySingle(NpcKey(0x822), Facts(usedByQuest: true, createdByQuest: true))
            .Should().Be(NpcKind.Random, "CreateReferenceToObject spawns the NPC in game");
    }

    [Fact]
    public void UnplacedNpc_UniqueActorQuestAliasOnlyOrUnused_IsNotInGame()
    {
        ClassifySingle(NpcKey(0x830), Facts()).Should().Be(NpcKind.NotInGame);
        ClassifySingle(NpcKey(0x831), Facts(usedByQuest: true, createdByQuest: false, isUnique: true, isEssential: true))
            .Should().Be(NpcKind.NotInGame, "a UniqueActor-only alias does not create a placed reference");
    }

    // ---- Precedence & glossary rules --------------------------------------------------------

    [Fact]
    public void Precedence_GlossaryBeatsTemplate_AndTemplateBeatsFollowerFaction()
    {
        var templatedFollower = NpcKey(0x900);
        var glossaryFollower = NpcKey(0x901);

        var facts = new Dictionary<FormKey, NpcKindFacts>
        {
            [templatedFollower] = Facts(hasTraitsTemplate: true, inFollowerFaction: true, placedRefCount: 1),
            [glossaryFollower] = Facts(hasTraitsTemplate: true, inFollowerFaction: false, placedRefCount: 0),
        };
        var glossary = new NpcKindGlossary();
        glossary.ByNpc[glossaryFollower] = NpcKind.Follower;

        var result = NpcKindClassifier.Classify(facts, glossary);

        result[templatedFollower].Should().Be(NpcKind.Template, "Template beats the follower faction rule");
        result[glossaryFollower].Should().Be(NpcKind.Follower, "per-NPC glossary wins over Template");
    }

    [Fact]
    public void Precedence_FollowerBeatsImportant_AndPlacedUnimportantBeatsRandom()
    {
        var followerAlsoImportant = NpcKey(0x902);
        var placedAlsoLeveled = NpcKey(0x903);

        var facts = new Dictionary<FormKey, NpcKindFacts>
        {
            [followerAlsoImportant] = Facts(inFollowerFaction: true, placedRefCount: 1,
                usedByQuest: true, isUnique: true, isEssential: true),
            [placedAlsoLeveled] = Facts(placedRefCount: 1, inLeveledList: true,
                usedAsTraitsTemplate: true, createdByQuest: true),
        };

        var result = NpcKindClassifier.Classify(facts);
        result[followerAlsoImportant].Should().Be(NpcKind.Follower);
        result[placedAlsoLeveled].Should().Be(NpcKind.Unimportant);
    }

    [Fact]
    public void PluginGlossaryLine_AppliesOnlyToNotInGameNpcsDefinedByThatPlugin_AndNpcLineWins()
    {
        var scriptChild = NpcKey(0x910, "Fertility Mode.esm");
        var placedNpc = NpcKey(0x911, "Fertility Mode.esm");
        var templatedNpc = NpcKey(0x912, "Fertility Mode.esm");
        var npcLineOverride = NpcKey(0x913, "Fertility Mode.esm");
        var otherPluginUnused = NpcKey(0x914, "Other.esp");

        var facts = new Dictionary<FormKey, NpcKindFacts>
        {
            [scriptChild] = Facts(),
            [placedNpc] = Facts(placedRefCount: 1),
            [templatedNpc] = Facts(hasTraitsTemplate: true),
            [npcLineOverride] = Facts(),
            [otherPluginUnused] = Facts(),
        };

        var glossary = new NpcKindGlossary();
        glossary.ByPlugin[ModKey.FromFileName("Fertility Mode.esm")] = NpcKind.Follower;
        glossary.ByNpc[npcLineOverride] = NpcKind.Important;

        var result = NpcKindClassifier.Classify(facts, glossary);

        result[scriptChild].Should().Be(NpcKind.Follower, "plugin line rescues NotInGame NPCs defined by that plugin");
        result[placedNpc].Should().Be(NpcKind.Unimportant, "plugin line does not override placed NPCs");
        result[templatedNpc].Should().Be(NpcKind.Template, "plugin line does not override templated NPCs");
        result[npcLineOverride].Should().Be(NpcKind.Important, "per-NPC line wins over the plugin line");
        result[otherPluginUnused].Should().Be(NpcKind.NotInGame, "plugin line does not affect other plugins");
    }

    [Fact]
    public void GlossaryEntry_ForNpcNotInFacts_IsIgnored()
    {
        var inLoadOrder = NpcKey(0x904);
        var absent = NpcKey(0x905, "Missing.esp");
        var glossary = new NpcKindGlossary();
        glossary.ByNpc[absent] = NpcKind.Follower;

        var result = NpcKindClassifier.Classify(
            new Dictionary<FormKey, NpcKindFacts> { [inLoadOrder] = Facts(placedRefCount: 1) }, glossary);

        result.Should().ContainKey(inLoadOrder);
        result.Should().NotContainKey(absent);
    }

    // ---- Generic names & one-person exception -----------------------------------------------

    [Fact]
    public void GenericName_ThresholdIsFourAppearingNpcs()
    {
        var three = new Dictionary<FormKey, NpcKindFacts>();
        for (uint i = 0; i < 3; i++)
            three[NpcKey(0xA00 + i)] = Facts(name: "Imperial Soldier", placedRefCount: 1, usedByQuest: true);

        NpcKindClassifier.Classify(three).Values.Should().OnlyContain(k => k == NpcKind.Important);

        three[NpcKey(0xA03)] = Facts(name: "imperial soldier", inLeveledList: true);
        var classified = NpcKindClassifier.Classify(three);
        classified[NpcKey(0xA00)].Should().Be(NpcKind.Unimportant);
        classified[NpcKey(0xA01)].Should().Be(NpcKind.Unimportant);
        classified[NpcKey(0xA02)].Should().Be(NpcKind.Unimportant);
        classified[NpcKey(0xA03)].Should().Be(NpcKind.Random);
    }

    [Fact]
    public void GenericName_NonAppearingNpcsDoNotCountTowardThreshold()
    {
        var facts = new Dictionary<FormKey, NpcKindFacts>
        {
            [NpcKey(0xA10)] = Facts(name: "Patron", placedRefCount: 1, isEssential: true),
            [NpcKey(0xA11)] = Facts(name: "Patron"),
            [NpcKey(0xA12)] = Facts(name: "Patron"),
            [NpcKey(0xA13)] = Facts(name: "Patron"),
            [NpcKey(0xA14)] = Facts(name: "Patron"),
        };

        NpcKindClassifier.Classify(facts)[NpcKey(0xA10)].Should().Be(NpcKind.Important);
    }

    [Fact]
    public void GenericName_FourPlusUniqueRecordsOfOnePerson_StayImportant()
    {
        var facts = new Dictionary<FormKey, NpcKindFacts>();
        for (uint i = 0; i < 5; i++)
        {
            facts[NpcKey(0xA20 + i)] = Facts(
                name: "Teldryn Sero", race: DarkElfRace, isFemale: false, voice: MaleVoice,
                isUnique: true, isEssential: true, placedRefCount: i == 0 ? 1 : 0, usedByQuest: true);
        }

        NpcKindClassifier.FindGenericNames(facts).Should().BeEmpty();
        NpcKindClassifier.Classify(facts)[NpcKey(0xA20)].Should().Be(NpcKind.Important);
    }

    [Theory]
    [InlineData("notUnique")]
    [InlineData("differentRace")]
    [InlineData("differentSex")]
    [InlineData("differentVoice")]
    public void GenericName_OneMismatchedRecordBreaksOnePersonException(string mismatch)
    {
        var facts = new Dictionary<FormKey, NpcKindFacts>();
        for (uint i = 0; i < 3; i++)
        {
            facts[NpcKey(0xA30 + i)] = Facts(
                name: "Auryen Morellus", race: NordRace, isFemale: false, voice: MaleVoice,
                isUnique: true, isEssential: true, placedRefCount: 1);
        }

        facts[NpcKey(0xA33)] = Facts(
            name: "Auryen Morellus",
            race: mismatch == "differentRace" ? DarkElfRace : NordRace,
            isFemale: mismatch == "differentSex",
            voice: mismatch == "differentVoice" ? OtherVoice : MaleVoice,
            isUnique: mismatch != "notUnique",
            isEssential: true,
            placedRefCount: 1);

        NpcKindClassifier.FindGenericNames(facts).Should().Contain("Auryen Morellus");
        NpcKindClassifier.Classify(facts)[NpcKey(0xA30)].Should().Be(NpcKind.Unimportant);
    }
}
