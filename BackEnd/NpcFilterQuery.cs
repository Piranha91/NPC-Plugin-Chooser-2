using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mutagen.Bethesda.Plugins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NPC_Plugin_Chooser_2.View_Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>One part of an NPC filter: a condition, a fixed list of NPCs, or a group of parts.</summary>
public abstract record NpcFilterNode(bool Not);

/// <summary>A field and its value. For a field with a fixed set of values, <paramref name="Value"/>
/// is the member name of that field's enum (see <see cref="NpcFilterFields"/>).</summary>
public sealed record NpcFilterCondition(NpcSearchType Field, string Value, bool Not = false) : NpcFilterNode(Not);

/// <summary>Matches the listed NPCs, and every NPC defined by one of the listed plugins.</summary>
public sealed record NpcFilterList(
    IReadOnlyList<FormKey> Npcs, IReadOnlyList<ModKey> Plugins, bool Not = false) : NpcFilterNode(Not);

public sealed record NpcFilterGroup(
    SearchLogic Match, IReadOnlyList<NpcFilterNode> Conditions, string? Name = null, bool Not = false) : NpcFilterNode(Not);

/// <summary>Which filter fields offer a fixed set of values, and what those are.</summary>
public static class NpcFilterFields
{
    private static readonly Dictionary<NpcSearchType, (Enum Default, Enum Cleared)> OptionFields = new()
    {
        [NpcSearchType.SelectionState] = (SelectionStateFilterType.NotMade, SelectionStateFilterType.NotMade),
        [NpcSearchType.ShareStatus] = (ShareStatusFilterType.Any, ShareStatusFilterType.Any),
        [NpcSearchType.Uniqueness] = (UniquenessFilterType.Unique, UniquenessFilterType.Any),
        [NpcSearchType.Gender] = (GenderFilterType.Female, GenderFilterType.Any),
        [NpcSearchType.Template] = (TemplateFilterType.BaseHasTemplate, TemplateFilterType.BaseHasTemplate),
        [NpcSearchType.Protection] = (ProtectionFilterType.Essential, ProtectionFilterType.Essential),
        [NpcSearchType.QuestRole] = (QuestRoleFilterType.ObjectiveTarget, QuestRoleFilterType.ObjectiveTarget),
        [NpcSearchType.Placement] = (PlacementFilterType.Placed, PlacementFilterType.Placed),
        [NpcSearchType.Follower] = (FollowerFilterType.Follower, FollowerFilterType.Follower),
    };

    public static bool HasOptions(NpcSearchType field) => OptionFields.ContainsKey(field);

    public static IReadOnlyList<Enum> Options(NpcSearchType field) =>
        OptionFields.TryGetValue(field, out var option)
            ? Enum.GetValues(option.Default.GetType()).Cast<Enum>().ToList()
            : [];

    public static Enum? DefaultOption(NpcSearchType field) =>
        OptionFields.TryGetValue(field, out var option) ? option.Default : null;

    /// <summary>The value "clear filters" sets. Only Gender and Uniqueness have one that lets every
    /// NPC through; see <see cref="CanBeCleared"/>.</summary>
    public static Enum? ClearedOption(NpcSearchType field) =>
        OptionFields.TryGetValue(field, out var option) ? option.Cleared : null;

    /// <summary>False when every value of the field filters something, so that only changing the
    /// field itself switches the row off. ShareStatus's "Any" is one of those: it means "involved
    /// in sharing at all".</summary>
    public static bool CanBeCleared(NpcSearchType field) =>
        !HasOptions(field) || field is NpcSearchType.Gender or NpcSearchType.Uniqueness;

    public static Enum? ParseOption(NpcSearchType field, string value) =>
        Options(field).FirstOrDefault(o => o.ToString().Equals(value, StringComparison.OrdinalIgnoreCase));

    /// <summary>Fields answered by <see cref="NpcFactsIndex"/>, which has to scan the plugins first.</summary>
    public static bool NeedsPluginScan(NpcSearchType field) => field is
        NpcSearchType.Protection or NpcSearchType.QuestRole or NpcSearchType.Placement or NpcSearchType.Follower;

    public static bool NeedsPluginScan(NpcFilterNode node) => node switch
    {
        NpcFilterCondition condition => NeedsPluginScan(condition.Field),
        NpcFilterGroup group => group.Conditions.Any(NeedsPluginScan),
        _ => false
    };
}

/// <summary>
/// The JSON form of a saved filter. Reading is strict: a file with anything this version doesn't
/// understand is refused as a whole, because leaving out one condition would silently change
/// which NPCs it finds.
/// </summary>
public static class NpcFilterJson
{
    private const string ListField = "NpcList";

    public static string Write(string name, NpcFilterGroup query)
    {
        var root = new JObject { ["name"] = name };
        AddGroup(root, query);
        return root.ToString(Formatting.Indented);
    }

    private static void AddGroup(JObject target, NpcFilterGroup group)
    {
        target["match"] = group.Match == SearchLogic.AND ? "All" : "Any";
        target["conditions"] = new JArray(group.Conditions.Select(WriteNode));
    }

    private static JObject WriteNode(NpcFilterNode node)
    {
        var json = new JObject();
        switch (node)
        {
            case NpcFilterCondition condition:
                json["field"] = condition.Field.ToString();
                json["value"] = condition.Value;
                break;
            case NpcFilterList list:
                json["field"] = ListField;
                if (list.Npcs.Count > 0) json["npcs"] = new JArray(list.Npcs.Select(n => n.ToString()));
                if (list.Plugins.Count > 0) json["plugins"] = new JArray(list.Plugins.Select(p => p.FileName.String));
                break;
            case NpcFilterGroup group:
                if (!string.IsNullOrWhiteSpace(group.Name)) json["name"] = group.Name;
                AddGroup(json, group);
                break;
        }
        if (node.Not) json["not"] = true;
        return json;
    }

    /// <exception cref="FormatException">The text is not a filter this version can read. The message is for the user.</exception>
    public static (string Name, NpcFilterGroup Query) Read(string text)
    {
        JToken token;
        try
        {
            // Dates off: a name or search text that looks like a date must stay the text it is.
            using var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None };
            token = JToken.ReadFrom(reader, new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
            });
            while (reader.Read()) { } // Throws when more than comments follow.
        }
        catch (JsonException ex)
        {
            throw new FormatException(L.F("Npcs.Combinations.Problem.InvalidJson", ex.Message), ex);
        }

        if (token is not JObject root) throw new FormatException(L.T("Npcs.Combinations.Problem.NotAnObject"));
        CheckProperties(root, "name", "match", "conditions");
        return (ReadText(root, "name").Trim(), ReadGroup(root, name: null, not: false));
    }

    private static NpcFilterGroup ReadGroup(JObject json, string? name, bool not)
    {
        var match = SearchLogic.AND;
        if (json.ContainsKey("match"))
        {
            var text = ReadText(json, "match");
            match = text.ToUpperInvariant() switch
            {
                "ALL" => SearchLogic.AND,
                "ANY" => SearchLogic.OR,
                _ => throw BadValue("match", text)
            };
        }

        if (json["conditions"] is not JArray { Count: > 0 } conditions)
            throw new FormatException(L.F("Npcs.Combinations.Problem.Missing", "conditions"));
        return new NpcFilterGroup(match, conditions.Select(ReadNode).ToList(), name, not);
    }

    private static NpcFilterNode ReadNode(JToken token)
    {
        if (token is not JObject json) throw new FormatException(L.T("Npcs.Combinations.Problem.NotAnObject"));

        bool not = false;
        if (json.TryGetValue("not", out var notToken))
            not = notToken.Type == JTokenType.Boolean ? notToken.Value<bool>() : throw BadValue("not", notToken.ToString());

        if (json.ContainsKey("conditions"))
        {
            CheckProperties(json, "name", "match", "conditions", "not");
            return ReadGroup(json, json.ContainsKey("name") ? ReadText(json, "name").Trim() : null, not);
        }

        var fieldName = ReadText(json, "field");
        if (fieldName.Equals(ListField, StringComparison.OrdinalIgnoreCase))
        {
            CheckProperties(json, "field", "npcs", "plugins", "not");
            var npcs = ReadList(json, "npcs", text =>
                FormKey.TryFactory(text, out var key) && !key.IsNull ? key : throw BadValue("npcs", text));
            var plugins = ReadList(json, "plugins", text =>
                ModKey.TryFromFileName(text) is { IsNull: false } key ? key : throw BadValue("plugins", text));
            if (npcs.Count + plugins.Count == 0)
                throw new FormatException(L.F("Npcs.Combinations.Problem.Missing", "npcs"));
            return new NpcFilterList(npcs, plugins, not);
        }

        CheckProperties(json, "field", "value", "not");
        // By name only: Enum.TryParse would also take a number.
        var fields = Enum.GetValues<NpcSearchType>()
            .Where(f => f.ToString().Equals(fieldName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (fields.Count == 0) throw BadValue("field", fieldName);
        var field = fields[0];

        var value = ReadText(json, "value");
        if (NpcFilterFields.HasOptions(field))
            value = NpcFilterFields.ParseOption(field, value)?.ToString() ?? throw BadValue(field.ToString(), value);
        return new NpcFilterCondition(field, value, not);
    }

    private static List<T> ReadList<T>(JObject json, string property, Func<string, T> parse)
    {
        if (!json.TryGetValue(property, out var token)) return [];
        if (token is not JArray array) throw BadValue(property, token.ToString());
        return array.Select(item => item.Type == JTokenType.String
            ? parse(item.Value<string>()!.Trim())
            : throw BadValue(property, item.ToString())).Distinct().ToList();
    }

    private static string ReadText(JObject json, string property)
    {
        if (json.TryGetValue(property, out var token))
        {
            if (token.Type != JTokenType.String) throw BadValue(property, token.ToString());
            var text = token.Value<string>();
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        throw new FormatException(L.F("Npcs.Combinations.Problem.Missing", property));
    }

    private static void CheckProperties(JObject json, params string[] known)
    {
        var unknown = json.Properties().FirstOrDefault(p => !known.Contains(p.Name));
        if (unknown != null) throw new FormatException(L.F("Npcs.Combinations.Problem.Unknown", unknown.Name));
    }

    private static FormatException BadValue(string property, string value) =>
        new(L.F("Npcs.Combinations.Problem.BadValue", property, value));
}
