using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>The rules that sort NPCs into kinds, and the glossary files that override them.</summary>
public class NpcKindClassifierTests
{
    private static readonly ModKey Plugin = ModKey.FromFileName("Test.esp");

    /// <summary>Classifies NPCs keyed 1, 2, 3... of <see cref="Plugin"/>.</summary>
    private static List<NpcKind> Classify(NpcKindGlossary? glossary, params NpcKindFacts[] facts)
    {
        var byKey = facts.Select((f, i) => (Key: new FormKey(Plugin, (uint)i + 1), f)).ToDictionary(p => p.Key, p => p.f);
        var kinds = NpcKindClassifier.Classify(byKey, glossary ?? new NpcKindGlossary());
        return byKey.Keys.Select(k => kinds[k]).ToList();
    }

    private static readonly NpcKindFacts Unused = new() { Name = "Name" };
    private static readonly NpcKindFacts Placed = Unused with { PlacedRefCount = 1 };
    private static readonly NpcKindFacts Hero = Placed with { IsUnique = true, IsEssential = true };

    public static TheoryData<string, NpcKindFacts, NpcKind> SingleNpcCases => new()
    {
        { "placed follower", Hero with { InFollowerFaction = true }, NpcKind.Follower },
        { "follower from a leveled list", Unused with { InFollowerFaction = true, InLeveledList = true }, NpcKind.Follower },
        { "follower known only to a quest", Unused with { InFollowerFaction = true, UsedByQuest = true }, NpcKind.Follower },
        { "follower that never appears", Unused with { InFollowerFaction = true }, NpcKind.NotInGame },
        { "copies another NPC's look", Hero with { HasTraitsTemplate = true, InFollowerFaction = true }, NpcKind.Template },
        { "unique, essential", Hero with { PlacedRefCount = 2 }, NpcKind.Important },
        { "named, placed once, protected", Placed with { IsProtected = true }, NpcKind.Important },
        { "named, placed once, in a quest", Placed with { UsedByQuest = true }, NpcKind.Important },
        { "unique but nothing more", Placed with { IsUnique = true }, NpcKind.Unimportant },
        { "essential, placed twice, not unique", Placed with { IsEssential = true, PlacedRefCount = 2 }, NpcKind.Unimportant },
        { "essential without a name", Placed with { IsEssential = true, Name = " " }, NpcKind.Unimportant },
        { "placed and in a leveled list", Placed with { InLeveledList = true, CreatedByQuest = true }, NpcKind.Unimportant },
        { "leveled list only", Unused with { InLeveledList = true }, NpcKind.Random },
        { "face source only", Unused with { UsedAsTraitsTemplate = true }, NpcKind.Random },
        { "spawned by a quest", Unused with { UsedByQuest = true, CreatedByQuest = true }, NpcKind.Random },
        { "only named by a quest", Unused with { UsedByQuest = true, IsUnique = true }, NpcKind.NotInGame },
        { "unused", Unused, NpcKind.NotInGame },
    };

    [Theory]
    [MemberData(nameof(SingleNpcCases))]
    public void SingleNpc(string why, NpcKindFacts facts, NpcKind expected) =>
        Classify(null, facts).Should().Equal([expected], why);

    [Fact]
    public void NameSharedByFourAppearingNpcs_IsNotImportant()
    {
        var soldier = Placed with { Name = "Imperial Soldier", UsedByQuest = true };
        Classify(null, soldier, soldier, soldier, soldier with { PlacedRefCount = 0, UsedByQuest = false })
            .Take(3).Should().OnlyContain(k => k == NpcKind.Important, "the fourth never appears");
        Classify(null, soldier, soldier, soldier, soldier with { Name = "imperial soldier " })
            .Should().OnlyContain(k => k == NpcKind.Unimportant);
    }

    [Fact]
    public void NameSharedByRecordsOfOnePerson_StaysImportant()
    {
        Classify(null, Hero, Hero, Hero, Hero).Should().OnlyContain(k => k == NpcKind.Important);

        var other = MutagenFixtures.Fk("000001:Other.esp");
        foreach (var stranger in new[]
                 {
                     Hero with { IsUnique = false }, Hero with { Race = other },
                     Hero with { IsFemale = true }, Hero with { VoiceType = other },
                 })
            Classify(null, Hero, Hero, Hero, stranger).Should().OnlyContain(k => k == NpcKind.Unimportant);
    }

    [Fact]
    public void Glossary_NpcEntryAlwaysWins_PluginEntryOnlyRescuesUnusedNpcs()
    {
        var glossary = new NpcKindGlossary();
        glossary.ByPlugin[Plugin] = NpcKind.Follower;
        glossary.ByNpc[new FormKey(Plugin, 1)] = NpcKind.Important;

        Classify(glossary, Unused with { HasTraitsTemplate = true }, Placed, Unused)
            .Should().Equal(NpcKind.Important, NpcKind.Unimportant, NpcKind.Follower);

        glossary = new NpcKindGlossary();
        glossary.ByPlugin[ModKey.FromFileName("Other.esp")] = NpcKind.Follower;
        Classify(glossary, Unused).Should().Equal(NpcKind.NotInGame);
    }

    [Fact]
    public void LoadGlossary_ReadsEveryFile_LaterFilesWin_BadLinesAreReported()
    {
        using var dir = new TempDir("npc_kinds");
        File.WriteAllLines(Path.Combine(dir.Path, "NpcKinds.txt"),
        [
            "; comment", "", "000D62:Inigo.esp = Follower ; Inigo", "002B6C:Dawnguard.esm=important",
            "Fertility Mode.esm = Follower",
            "nonsense", "badkey = Follower", "000000:Skyrim.esm = Follower", "000801:Mod.esp = Unknown", "000802:Mod.esp = 0",
        ]);
        // '-' sorts before '.', yet the default file must still be read first.
        File.WriteAllText(Path.Combine(dir.Path, "NpcKinds-user.txt"), "000D62:Inigo.esp = Random");
        File.WriteAllText(Path.Combine(dir.Path, "Other.txt"), "002B6C:Dawnguard.esm = Random");

        var warnings = new List<string>();
        var glossary = NpcKindClassifier.LoadGlossary(dir.Path, warnings.Add);

        glossary.ByNpc.Should().BeEquivalentTo(new Dictionary<FormKey, NpcKind>
        {
            [MutagenFixtures.Fk("000D62:Inigo.esp")] = NpcKind.Random,
            [MutagenFixtures.Fk("002B6C:Dawnguard.esm")] = NpcKind.Important,
        });
        glossary.ByPlugin.Should().Equal(new Dictionary<ModKey, NpcKind>
            { [ModKey.FromFileName("Fertility Mode.esm")] = NpcKind.Follower });
        warnings.Should().HaveCount(5);
    }

    [Fact]
    public void ShippedGlossary_HasNoBadLines()
    {
        var warnings = new List<string>();
        var glossary = NpcKindClassifier.LoadGlossary(Path.Combine(AppContext.BaseDirectory, "Resources"), warnings.Add);

        warnings.Should().BeEmpty();
        glossary.ByNpc.Should().Contain(MutagenFixtures.Fk("000D62:Inigo.esp"), NpcKind.Follower);
        glossary.ByPlugin.Should().NotBeEmpty();
    }
}
