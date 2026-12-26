using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mutagen.Bethesda.Plugins;

namespace NPC_Plugin_Chooser_2.BackEnd;

public enum NpcKind
{
    Follower,
    Template,
    Important,
    Unimportant,
    Random,
    NotInGame
}

/// <summary>What <see cref="NpcKindClassifier"/> needs to know about one NPC.</summary>
public readonly record struct NpcKindFacts(
    string? Name,
    FormKey Race,
    bool IsFemale,
    FormKey VoiceType,
    bool IsUnique,
    bool IsEssential,
    bool IsProtected,
    bool HasTraitsTemplate,
    bool InFollowerFaction,
    int PlacedRefCount,
    bool InLeveledList,
    bool UsedByQuest,
    bool CreatedByQuest,
    bool UsedAsTraitsTemplate)
{
    public bool Appears => PlacedRefCount > 0 || InLeveledList || UsedByQuest || CreatedByQuest;
}

/// <summary>The overrides from <c>NpcKinds*.txt</c>. A plugin entry applies only to NPCs defined by
/// that plugin that would otherwise be <see cref="NpcKind.NotInGame"/>.</summary>
public sealed class NpcKindGlossary
{
    public Dictionary<FormKey, NpcKind> ByNpc { get; } = new();
    public Dictionary<ModKey, NpcKind> ByPlugin { get; } = new();
}

/// <summary>The rules behind the NPC Kind filter, and the parser for its glossary files.</summary>
public static class NpcKindClassifier
{
    private const int GenericNameThreshold = 4;
    public const string DefaultGlossaryFileName = "NpcKinds.txt";

    private static readonly ModKey SkyrimEsm = ModKey.FromFileName("Skyrim.esm");
    public static readonly FormKey PotentialFollowerFaction = new(SkyrimEsm, 0x05C84D);
    public static readonly FormKey CurrentFollowerFaction = new(SkyrimEsm, 0x05C84E);
    public static readonly FormKey PotentialHirelingFaction = new(SkyrimEsm, 0x0BCC9A);

    public static bool IsFollowerFaction(FormKey faction) =>
        faction == PotentialFollowerFaction || faction == CurrentFollowerFaction || faction == PotentialHirelingFaction;

    public static Dictionary<FormKey, NpcKind> Classify(
        IReadOnlyDictionary<FormKey, NpcKindFacts> factsByNpc, NpcKindGlossary glossary)
    {
        var genericNames = FindGenericNames(factsByNpc.Values);
        return factsByNpc.ToDictionary(p => p.Key, p => ClassifyOne(p.Key, p.Value, genericNames, glossary));
    }

    private static NpcKind ClassifyOne(
        FormKey formKey, NpcKindFacts facts, HashSet<string> genericNames, NpcKindGlossary glossary)
    {
        if (glossary.ByNpc.TryGetValue(formKey, out var npcOverride)) return npcOverride;
        if (facts.HasTraitsTemplate) return NpcKind.Template;
        if (facts.InFollowerFaction && facts.Appears) return NpcKind.Follower;

        if (facts.PlacedRefCount > 0)
        {
            bool matters = facts.UsedByQuest || facts.IsEssential || facts.IsProtected;
            bool hasName = !string.IsNullOrWhiteSpace(facts.Name);
            bool isOnePerson = facts.IsUnique || (facts.PlacedRefCount == 1 && hasName);
            return matters && isOnePerson && !(hasName && genericNames.Contains(facts.Name!.Trim()))
                ? NpcKind.Important
                : NpcKind.Unimportant;
        }

        if (facts.InLeveledList || facts.UsedAsTraitsTemplate || facts.CreatedByQuest) return NpcKind.Random;

        // A quest alias that merely names the NPC (UsedByQuest) doesn't put it in the world.
        return glossary.ByPlugin.GetValueOrDefault(formKey.ModKey, NpcKind.NotInGame);
    }

    /// <summary>Names shared by several appearing NPCs, unless they look like several records of one
    /// person (all unique, with the same race, sex and voice).</summary>
    private static HashSet<string> FindGenericNames(IEnumerable<NpcKindFacts> allFacts) =>
        allFacts
            .Where(f => f.Appears && !string.IsNullOrWhiteSpace(f.Name))
            .GroupBy(f => f.Name!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= GenericNameThreshold &&
                        !(g.All(f => f.IsUnique) &&
                          g.Select(f => (f.Race, f.IsFemale, f.VoiceType)).Distinct().Count() == 1))
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads <c>NpcKinds.txt</c>, then every other <c>NpcKinds*.txt</c> in name order;
    /// later entries win.</summary>
    public static NpcKindGlossary LoadGlossary(string directory, Action<string> logWarning)
    {
        var glossary = new NpcKindGlossary();
        if (!Directory.Exists(directory)) return glossary;

        var files = Directory.GetFiles(directory, "NpcKinds*.txt")
            .OrderBy(f => !Path.GetFileName(f).Equals(DefaultGlossaryFileName, StringComparison.OrdinalIgnoreCase))
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            try { ParseGlossary(File.ReadLines(file), Path.GetFileName(file), glossary, logWarning); }
            catch (Exception ex) { logWarning($"Could not read '{file}': {ex.Message}"); }
        }
        return glossary;
    }

    /// <summary>Lines are <c>FormKey = Kind ; comment</c> or <c>Plugin.esm = Kind ; comment</c>.</summary>
    public static void ParseGlossary(
        IEnumerable<string> lines, string sourceName, NpcKindGlossary glossary, Action<string> logWarning)
    {
        int lineNumber = 0;
        foreach (var line in lines)
        {
            lineNumber++;
            var content = line.Split(';')[0].Trim();
            if (content.Length > 0 && !TryAddEntry(content, glossary))
                logWarning($"{sourceName}:{lineNumber}: expected 'FormKey = Kind' or 'Plugin.esm = Kind', skipping '{content}'.");
        }
    }

    private static bool TryAddEntry(string content, NpcKindGlossary glossary)
    {
        var parts = content.Split('=', 2, StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !Enum.GetNames<NpcKind>().Contains(parts[1], StringComparer.OrdinalIgnoreCase))
            return false;
        var kind = Enum.Parse<NpcKind>(parts[1], ignoreCase: true);

        if (FormKey.TryFactory(parts[0], out var npc) && npc.ID != 0) glossary.ByNpc[npc] = kind;
        else if (!parts[0].Contains(':') && ModKey.TryFromFileName(parts[0]) is { IsNull: false } plugin)
            glossary.ByPlugin[plugin] = kind;
        else return false;
        return true;
    }
}
