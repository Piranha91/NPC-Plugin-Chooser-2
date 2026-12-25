using System;
using System.Collections.Generic;
using System.IO;
using Mutagen.Bethesda.Plugins;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Classification of an NPC's role in the game world, ordered by precedence
/// (Follower → Template → Important → Unimportant → Random → NotInGame),
/// except that a per-NPC glossary entry wins over every rule, Template is checked
/// before the follower-faction rule, and a whole-plugin glossary entry applies
/// only to NPCs defined by that plugin whose rules end in <see cref="NotInGame"/>.
/// </summary>
public enum NpcKind
{
    Follower,
    Template,
    Important,
    Unimportant,
    Random,
    NotInGame
}

/// <summary>
/// Compact per-NPC facts extracted from the load order for <see cref="NpcKindClassifier"/>.
/// Holds no Mutagen record getters so the index stays small and unit-testable without a game.
/// </summary>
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
    /// <summary>Whether the NPC appears in the game (placed, in a leveled list, or used/created by a quest).</summary>
    public bool Appears => PlacedRefCount > 0 || InLeveledList || UsedByQuest || CreatedByQuest;
}

/// <summary>
/// Parsed glossary overrides: per-NPC FormKey entries win over every rule;
/// whole-plugin ModKey entries apply only to NPCs defined by that plugin that
/// would otherwise be classified as <see cref="NpcKind.NotInGame"/>.
/// </summary>
public sealed class NpcKindGlossary
{
    public Dictionary<FormKey, NpcKind> ByNpc { get; } = new();
    public Dictionary<ModKey, NpcKind> ByPlugin { get; } = new();
}

/// <summary>
/// Pure classifier and glossary parser for the NPC Kind filter.
/// </summary>
public static class NpcKindClassifier
{
    public const int GenericNameThreshold = 4;
    public const string DefaultGlossaryFileName = "NpcKinds.txt";

    private static readonly ModKey SkyrimEsm = ModKey.FromFileName("Skyrim.esm");

    public static readonly FormKey PotentialFollowerFaction = new(SkyrimEsm, 0x05C84D);
    public static readonly FormKey CurrentFollowerFaction = new(SkyrimEsm, 0x05C84E);
    public static readonly FormKey PotentialHirelingFaction = new(SkyrimEsm, 0x0BCC9A);

    public static bool IsFollowerFaction(FormKey factionFormKey) =>
        factionFormKey == PotentialFollowerFaction ||
        factionFormKey == CurrentFollowerFaction ||
        factionFormKey == PotentialHirelingFaction;

    /// <summary>
    /// Classifies every NPC in <paramref name="factsByNpc"/> into one <see cref="NpcKind"/>.
    /// Glossary entries for NPCs absent from <paramref name="factsByNpc"/> are ignored.
    /// </summary>
    public static Dictionary<FormKey, NpcKind> Classify(
        IReadOnlyDictionary<FormKey, NpcKindFacts> factsByNpc,
        NpcKindGlossary? glossary = null)
    {
        var genericNames = FindGenericNames(factsByNpc);
        var result = new Dictionary<FormKey, NpcKind>(factsByNpc.Count);

        foreach (var (formKey, facts) in factsByNpc)
            result[formKey] = ClassifyOne(formKey, facts, genericNames, glossary);

        return result;
    }

    /// <summary>
    /// Names shared by at least <see cref="GenericNameThreshold"/> appearing NPCs, excluding
    /// groups that look like multiple records for one person (all Unique, same race, same sex,
    /// same voice type).
    /// </summary>
    public static HashSet<string> FindGenericNames(IReadOnlyDictionary<FormKey, NpcKindFacts> factsByNpc)
    {
        var byName = new Dictionary<string, List<NpcKindFacts>>(StringComparer.OrdinalIgnoreCase);
        foreach (var facts in factsByNpc.Values)
        {
            if (!facts.Appears || string.IsNullOrWhiteSpace(facts.Name)) continue;

            var trimmed = facts.Name.Trim();
            if (!byName.TryGetValue(trimmed, out var group))
            {
                group = new List<NpcKindFacts>();
                byName[trimmed] = group;
            }
            group.Add(facts);
        }

        var genericNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, group) in byName)
        {
            if (group.Count >= GenericNameThreshold && !LooksLikeOnePerson(group))
                genericNames.Add(name);
        }

        return genericNames;
    }

    private static bool LooksLikeOnePerson(List<NpcKindFacts> group)
    {
        var first = group[0];
        if (!first.IsUnique) return false;

        for (int i = 1; i < group.Count; i++)
        {
            var other = group[i];
            if (!other.IsUnique ||
                other.Race != first.Race ||
                other.IsFemale != first.IsFemale ||
                other.VoiceType != first.VoiceType)
            {
                return false;
            }
        }

        return true;
    }

    private static NpcKind ClassifyOne(
        FormKey formKey,
        in NpcKindFacts facts,
        HashSet<string> genericNames,
        NpcKindGlossary? glossary)
    {
        // 1a. Per-NPC glossary entry overrides every rule, including Template.
        if (glossary != null && glossary.ByNpc.TryGetValue(formKey, out var npcOverride))
            return npcOverride;

        // 2. Template: checked after per-NPC glossary and before the follower faction rule.
        if (facts.HasTraitsTemplate)
            return NpcKind.Template;

        // 1b. Follower via faction (only if the NPC actually appears).
        if (facts.InFollowerFaction && facts.Appears)
            return NpcKind.Follower;

        // 3 & 4. Placed NPCs: Important vs Unimportant.
        if (facts.PlacedRefCount > 0)
        {
            bool hasStoryOrProtection = facts.UsedByQuest || facts.IsEssential || facts.IsProtected;
            bool hasName = !string.IsNullOrWhiteSpace(facts.Name);
            bool isDistinctPerson = facts.IsUnique || (facts.PlacedRefCount == 1 && hasName);
            bool isGenericName = hasName && genericNames.Contains(facts.Name!.Trim());

            return hasStoryOrProtection && isDistinctPerson && !isGenericName
                ? NpcKind.Important
                : NpcKind.Unimportant;
        }

        // 5. Random Spawn: not placed, but in a leveled list, used as a traits template, or quest-created.
        if (facts.InLeveledList || facts.UsedAsTraitsTemplate || facts.CreatedByQuest)
            return NpcKind.Random;

        // 6. Whole-plugin glossary fallback (only for NPCs defined by that plugin ending in NotInGame).
        if (glossary != null && glossary.ByPlugin.TryGetValue(formKey.ModKey, out var pluginFallback))
            return pluginFallback;

        // 7. Not Found in World: everything else (including UniqueActor-only quest aliases).
        return NpcKind.NotInGame;
    }

    /// <summary>
    /// Reads every <c>NpcKinds*.txt</c> file in <paramref name="directoryPath"/>.
    /// <c>NpcKinds.txt</c> is read first, followed by any additional files in case-insensitive
    /// filename order; later files overwrite earlier entries for the same FormKey or ModKey.
    /// </summary>
    public static NpcKindGlossary LoadGlossaryFromDirectory(
        string directoryPath,
        Action<string>? logWarning = null)
    {
        var result = new NpcKindGlossary();
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return result;

        string[] files;
        try
        {
            files = Directory.GetFiles(directoryPath, "NpcKinds*.txt");
        }
        catch (Exception ex)
        {
            logWarning?.Invoke($"Could not list glossary files in '{directoryPath}': {ex.Message}");
            return result;
        }

        Array.Sort(files, CompareGlossaryFilePaths);

        foreach (var filePath in files)
        {
            var fileName = Path.GetFileName(filePath);
            try
            {
                ParseGlossaryLinesInto(File.ReadLines(filePath), fileName, result, logWarning);
            }
            catch (Exception ex)
            {
                logWarning?.Invoke($"Could not read glossary file '{fileName}': {ex.Message}");
            }
        }

        return result;
    }

    /// <summary>
    /// Parses glossary lines (<c>FormKey = Kind ; comment</c> or <c>Plugin.esm = Kind ; comment</c>).
    /// Blank and comment-only lines are ignored; malformed lines are logged and skipped.
    /// </summary>
    public static NpcKindGlossary ParseGlossaryLines(
        IEnumerable<string> lines,
        string sourceName,
        Action<string>? logWarning = null)
    {
        var result = new NpcKindGlossary();
        ParseGlossaryLinesInto(lines, sourceName, result, logWarning);
        return result;
    }

    public static void ParseGlossaryLinesInto(
        IEnumerable<string> lines,
        string sourceName,
        NpcKindGlossary target,
        Action<string>? logWarning = null)
    {
        int lineNumber = 0;
        foreach (var rawLine in lines)
        {
            lineNumber++;
            if (string.IsNullOrEmpty(rawLine)) continue;

            int commentIndex = rawLine.IndexOf(';');
            var content = (commentIndex >= 0 ? rawLine[..commentIndex] : rawLine).Trim();
            if (content.Length == 0) continue;

            int equalsIndex = content.IndexOf('=');
            if (equalsIndex <= 0)
            {
                logWarning?.Invoke($"{sourceName}:{lineNumber}: expected 'FormKey = Kind' or 'Plugin.esm = Kind', skipping '{content}'.");
                continue;
            }

            var keyPart = content[..equalsIndex].Trim();
            var kindPart = content[(equalsIndex + 1)..].Trim();

            if (string.IsNullOrEmpty(kindPart) ||
                int.TryParse(kindPart, out _) ||
                !Enum.TryParse<NpcKind>(kindPart, ignoreCase: true, out var kind) ||
                !Enum.IsDefined(kind))
            {
                logWarning?.Invoke($"{sourceName}:{lineNumber}: invalid NpcKind '{kindPart}', skipping.");
                continue;
            }

            if (keyPart.Contains(':'))
            {
                if (!FormKey.TryFactory(keyPart, out var formKey) || formKey.ID == 0)
                {
                    logWarning?.Invoke($"{sourceName}:{lineNumber}: invalid FormKey '{keyPart}', skipping.");
                    continue;
                }
                target.ByNpc[formKey] = kind;
            }
            else
            {
                var modKey = ModKey.TryFromFileName(keyPart);
                if (modKey == null || modKey.Value.IsNull)
                {
                    logWarning?.Invoke($"{sourceName}:{lineNumber}: invalid FormKey or plugin name '{keyPart}', skipping.");
                    continue;
                }
                target.ByPlugin[modKey.Value] = kind;
            }
        }
    }

    private static int CompareGlossaryFilePaths(string a, string b)
    {
        var nameA = Path.GetFileName(a);
        var nameB = Path.GetFileName(b);
        bool aDefault = string.Equals(nameA, DefaultGlossaryFileName, StringComparison.OrdinalIgnoreCase);
        bool bDefault = string.Equals(nameB, DefaultGlossaryFileName, StringComparison.OrdinalIgnoreCase);
        if (aDefault != bDefault) return aDefault ? -1 : 1;
        return StringComparer.OrdinalIgnoreCase.Compare(nameA, nameB);
    }
}
