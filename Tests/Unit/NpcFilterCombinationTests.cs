using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>The files of saved NPC filters, and the filter row they are loaded into.</summary>
public class NpcFilterCombinationTests
{
    private static readonly NpcFilterGroup Sample = new(SearchLogic.AND,
    [
        new NpcFilterCondition(NpcSearchType.QuestRole, nameof(QuestRoleFilterType.ObjectiveTarget)),
        new NpcFilterCondition(NpcSearchType.Name, "2026-12-26", Not: true),
        new NpcFilterGroup(SearchLogic.OR,
        [
            new NpcFilterCondition(NpcSearchType.Protection, nameof(ProtectionFilterType.Essential)),
            new NpcFilterCondition(NpcSearchType.Group, "My \"group\"")
        ], "Inner", Not: true),
        new NpcFilterList([FormKey.Factory("000D62:Inigo.esp")], [ModKey.FromFileName("Fertility Mode.esm")])
    ]);

    [Fact]
    public void Json_RoundTrips()
    {
        var text = NpcFilterJson.Write("Everything", Sample);
        var (name, query) = NpcFilterJson.Read(text);
        name.Should().Be("Everything");
        query.Should().BeEquivalentTo(Sample, o => o.RespectingRuntimeTypes().WithStrictOrdering());
        NpcFilterJson.Write(name, query).Should().Be(text);
    }

    [Fact]
    public void Json_EveryOptionOfEveryFieldRoundTrips()
    {
        foreach (var field in Enum.GetValues<NpcSearchType>())
        foreach (var value in NpcFilterFields.Options(field).Select(o => o.ToString()).DefaultIfEmpty("text"))
            NpcFilterJson.Read(NpcFilterJson.Write("x", new(SearchLogic.OR, [new NpcFilterCondition(field, value)])))
                .Query.Conditions.Should().Equal(new NpcFilterCondition(field, value));
    }

    [Fact]
    public void Json_AcceptsHandWrittenListWithoutMatchAndWithComments() =>
        NpcFilterJson.Read("""
            // my followers
            { "name": "Followers", "conditions": [ { "field": "npclist", "npcs": ["000D62:Inigo.esp", "000D62:Inigo.esp"] } ] }
            """).Query.Conditions.Should().ContainSingle().Which.Should().BeOfType<NpcFilterList>()
            .Which.Npcs.Should().Equal(FormKey.Factory("000D62:Inigo.esp"));

    [Theory]
    [InlineData("", "JSON")]
    [InlineData("[]", "object")]
    [InlineData("{", "JSON")]
    [InlineData("""{ "name": "a", "conditions": [{ "field": "Name", "value": "b" }] } {}""", "JSON")]
    [InlineData("""{ "conditions": [{ "field": "Name", "value": "b" }] }""", "name")]
    [InlineData("""{ "name": "a", "conditions": [] }""", "conditions")]
    [InlineData("""{ "name": "a", "match": "Some", "conditions": [{ "field": "Name", "value": "b" }] }""", "Some")]
    [InlineData("""{ "name": "a", "conditions": [{ "field": "Height", "value": "b" }] }""", "Height")]
    [InlineData("""{ "name": "a", "conditions": [{ "field": "1", "value": "b" }] }""", "field")]
    [InlineData("""{ "name": "a", "conditions": [{ "field": "Gender", "value": "Cat" }] }""", "Cat")]
    [InlineData("""{ "name": "a", "conditions": [{ "field": "Gender", "value": "1" }] }""", "Gender")]
    [InlineData("""{ "name": "a", "conditions": [{ "field": "Name" }] }""", "value")]
    [InlineData("""{ "name": "a", "conditions": [{ "field": "Name", "value": "b", "exact": true }] }""", "exact")]
    [InlineData("""{ "name": "a", "conditions": [{ "field": "Name", "value": "b", "not": "yes" }] }""", "yes")]
    [InlineData("""{ "name": "a", "conditions": [{ "field": "NpcList", "npcs": ["Lydia"] }] }""", "Lydia")]
    [InlineData("""{ "name": "a", "conditions": [{ "field": "NpcList" }] }""", "npcs")]
    [InlineData("""{ "name": "a", "name": "b", "conditions": [{ "field": "Name", "value": "b" }] }""", "JSON")]
    public void Json_RefusesWhatItCantReadCompletely(string text, string reason) =>
        FluentActions.Invoking(() => NpcFilterJson.Read(text)).Should().Throw<FormatException>().WithMessage($"*{reason}*");

    [Fact]
    public void Store_SkipsBadFilesWithAReason_AndKeepsTheRest()
    {
        using var folder = new TempDir("npc_filters");
        var store = new NpcFilterStore(folder.Path);
        store.Save("Good", Sample);
        folder.WriteText("Bad.json", "{ }");
        folder.WriteText("Z copy.json", NpcFilterJson.Write("good", Sample));
        store.Reload();

        store.Combinations.Should().ContainSingle().Which.Name.Should().Be("Good");
        store.Problems.Should().HaveCount(2);
        store.Problems[0].Should().StartWith("Bad.json: ");
        store.Problems[1].Should().StartWith("Z copy.json: ").And.Contain("Good.json");
    }

    [Theory]
    [InlineData("a/b: c?")]
    [InlineData("..\\..\\outside")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("...")]
    [InlineData("名前")]
    public void Store_SavesAnyNameInsideItsFolder(string name)
    {
        using var folder = new TempDir("npc_filters");
        var store = new NpcFilterStore(folder.Combine("NPCFilters", ""));
        store.Save(name, Sample);
        store.Combinations.Should().ContainSingle().Which.Name.Should().Be(name);
        Directory.GetFiles(folder.Path, "*", SearchOption.AllDirectories).Should().ContainSingle()
            .Which.Should().StartWith(Path.Combine(folder.Path, "NPCFilters"));
    }

    [Fact]
    public void Store_ReplacesByName_AndNeverAnotherFiltersFile()
    {
        using var folder = new TempDir("npc_filters");
        var store = new NpcFilterStore(folder.Path);
        store.Save("a?", Sample);
        store.Save("a*", Sample);
        store.Save("A?", new(SearchLogic.OR, [new NpcFilterCondition(NpcSearchType.Name, "x")]));
        store.Combinations.Select(c => c.Name).Should().BeEquivalentTo("a*", "A?");
        store.Find("a?")!.Query.Match.Should().Be(SearchLogic.OR);

        store.Delete(store.Find("a*")!);
        Directory.GetFiles(folder.Path).Should().ContainSingle();
    }

    // ---- the row ----

    private static VM_NpcFilterRow Row(NpcSearchType type = NpcSearchType.Name) => new(type, _ => null);

    [Fact]
    public void Row_WithNoValue_FiltersNothing_EvenInverted()
    {
        foreach (var type in new[] { NpcSearchType.Name, NpcSearchType.Group })
        {
            var row = Row(type);
            row.ToNode().Should().BeNull();
            row.Inversion = FilterInversionType.IsNot;
            row.ToNode().Should().BeNull();
        }
        var group = Row(NpcSearchType.Group);
        group.Group = VM_NpcFilterRow.AllNpcsGroup;
        group.ToNode().Should().BeNull();
    }

    [Fact]
    public void Row_LoadsWhatItWrote()
    {
        foreach (var condition in Sample.Conditions)
        {
            var row = Row();
            row.Load(condition);
            row.ToNode().Should().BeEquivalentTo(condition, o => o.RespectingRuntimeTypes());
        }
    }

    [Fact]
    public void Row_IgnoresTheNullsAComboBoxWrites_AndKeepsEachFieldsValue()
    {
        var row = Row(NpcSearchType.Gender);
        row.Option = GenderFilterType.Male;
        row.Option = null;
        row.Kind = null!;
        row.Option.Should().Be(GenderFilterType.Male);
        row.Kind = NpcFilterKind.For(NpcSearchType.Protection);
        row.Option = GenderFilterType.Female; // late write of the previous list
        row.Option.Should().Be(ProtectionFilterType.Essential);
        row.Kind = NpcFilterKind.For(NpcSearchType.Gender);
        row.Option.Should().Be(GenderFilterType.Male);
    }

    [Fact]
    public void Row_Clear_LeavesNoFieldFiltering()
    {
        foreach (var type in Enum.GetValues<NpcSearchType>())
        {
            var row = Row();
            row.Kind = NpcFilterKind.For(type);
            row.Inversion = FilterInversionType.IsNot;
            row.Clear();
            var node = row.ToNode();
            if (node != null) node.Should().Be(new NpcFilterCondition(type, "Any"));
        }
        var combination = Row(NpcSearchType.Group);
        combination.Kind = new NpcFilterKind("Saved", Sample, isSaved: true);
        combination.Clear();
        combination.Type.Should().Be(NpcSearchType.Group);
    }

    [Fact]
    public void Row_FollowsItsCombination_AndKeepsTheConditionsWhenItIsDeleted()
    {
        var row = Row();
        var kinds = NpcFilterKind.Refresh(NpcFilterKind.Fields, [new("Saved", Sample, "")]);
        row.SetSharedKinds(kinds);
        row.Kind = kinds[^1];
        var changed = new NpcFilterGroup(SearchLogic.OR, Sample.Conditions, "Saved");
        kinds = NpcFilterKind.Refresh(kinds, [new("Saved", changed, "")]);
        row.SetSharedKinds(kinds);
        row.ToNode().Should().Be(changed);

        kinds = NpcFilterKind.Refresh(kinds, []);
        kinds.Should().Equal(NpcFilterKind.Fields);
        row.SetSharedKinds(kinds);
        row.ToNode().Should().Be(changed);
        row.Kinds.Should().Contain(row.Kind);
    }

    [Fact]
    public void Row_DropsAGroupThatWasRemoved_ButKeepsOneItNeverKnew()
    {
        var row = Row(NpcSearchType.Group);
        row.SetSharedGroups(["Mine"]);
        row.Group = "Mine";
        row.SetSharedGroups([]);
        row.ToNode().Should().BeNull();

        row.Load(new NpcFilterCondition(NpcSearchType.Group, "Theirs"));
        row.SetSharedGroups(["Mine"]);
        row.ToNode().Should().Be(new NpcFilterCondition(NpcSearchType.Group, "Theirs"));
        row.Groups.Should().Equal("Mine", "Theirs");
    }

    [Theory]
    [InlineData(true, true, ProtectionFilterType.Essential)]
    [InlineData(true, false, ProtectionFilterType.Essential)]
    [InlineData(false, true, ProtectionFilterType.Protected)]
    [InlineData(false, false, ProtectionFilterType.Neither)]
    public void Protection_PutsEveryNpcInExactlyOneValue(bool essential, bool isProtected, ProtectionFilterType expected)
    {
        var facts = new NpcFacts { IsEssential = essential, IsProtected = isProtected };
        Enum.GetValues<ProtectionFilterType>().Where(v => VM_NpcSelectionBar.CheckFact(facts, v)).Should().Equal(expected);
    }
}
