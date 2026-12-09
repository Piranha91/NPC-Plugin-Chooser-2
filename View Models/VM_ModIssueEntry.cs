using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Models;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace NPC_Plugin_Chooser_2.View_Models;

/// <summary>
/// One row in the Mod Issues tab's left panel: a mod with at least one
/// scan-detected issue, with per-type counts and the per-NPC issue grouping the
/// mugshot panel displays. Plain ReactiveObject constructed directly by
/// <see cref="VM_ModIssues"/> — no DI registration needed.
///
/// <para>Counts and groupings are computed over <see cref="VisibleIssues"/> —
/// the subset that survives the owner's severity-tier (Issues / Warnings /
/// Notes) and ignore-list filters — while <see cref="Result"/> keeps the raw
/// scan output for CSV export. The owner rebuilds entries whenever those
/// filters change.</para>
/// </summary>
public class VM_ModIssueEntry : ReactiveObject
{
    public string DisplayName { get; }
    public VM_ModSetting SourceVm { get; }
    public ModIssueScanResult Result { get; }

    /// <summary>Issues that pass the owner's severity/ignore filters — the set
    /// every count, tile and table row on this entry is built from.</summary>
    public IReadOnlyList<ModIssue> VisibleIssues { get; }

    public int TotalIssueCount { get; }
    public int AffectedNpcCount { get; }
    public IReadOnlyDictionary<ModIssueType, int> CountsByType { get; }

    /// <summary>One per-type count chip on the entry's left-panel row. Label is the
    /// rendered "Display name: N" text; Type is what makes the chip clickable — it
    /// feeds VM_ModIssues.ToggleIssueTypeFilterCommand and the chip's active-filter
    /// highlight.</summary>
    public sealed record IssueTypeCount(ModIssueType Type, string Label);

    public IReadOnlyList<IssueTypeCount> CountsByTypeDisplay { get; }
    public string SummaryText { get; }
    public string ScanTimeText { get; }

    /// <summary>Issues grouped per NPC (mod-level issues excluded).</summary>
    public IReadOnlyDictionary<FormKey, List<ModIssue>> IssuesByNpc { get; }

    /// <summary>Mod-level issues (e.g. ModNotInstalled).</summary>
    public IReadOnlyList<ModIssue> ModLevelIssues { get; }

    /// <summary>True when the cached scan no longer matches the mod's on-disk
    /// state — the numbers shown may be outdated until the next Scan.</summary>
    [Reactive] public bool IsStale { get; set; }

    public ReactiveCommand<Unit, Unit> OpenInModsTabCommand { get; }

    public VM_ModIssueEntry(string displayName, VM_ModSetting sourceVm, ModIssueScanResult result,
        IReadOnlyList<ModIssue> visibleIssues, VM_Mods modsViewModel)
    {
        DisplayName = displayName;
        SourceVm = sourceVm;
        Result = result;
        VisibleIssues = visibleIssues;

        IssuesByNpc = visibleIssues
            .Where(i => !i.NpcFormKey.IsNull)
            .GroupBy(i => i.NpcFormKey)
            .ToDictionary(g => g.Key, g => g.ToList());
        ModLevelIssues = visibleIssues.Where(i => i.NpcFormKey.IsNull).ToList();

        TotalIssueCount = visibleIssues.Count;
        AffectedNpcCount = IssuesByNpc.Count;
        CountsByType = visibleIssues
            .GroupBy(i => i.Type)
            .ToDictionary(g => g.Key, g => g.Count());
        CountsByTypeDisplay = CountsByType
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new IssueTypeCount(kv.Key, $"{GetIssueTypeDisplayName(kv.Key)}: {kv.Value}"))
            .ToList();

        SummaryText = ModLevelIssues.Any(i => i.Type == ModIssueType.ModNotInstalled)
            ? L.T("Issues.Type.ModNotInstalled")
            : L.F(TotalIssueCount == 1 ? "Issues.Entry.IssueCount.One" : "Issues.Entry.IssueCount.Many", TotalIssueCount)
              + " · " + NpcCountText(AffectedNpcCount);
        if (result.FailedNpcCount > 0)
        {
            SummaryText += " · ⚠ " + L.F("Issues.Entry.NotScanned", NpcCountText(result.FailedNpcCount));
        }
        ScanTimeText = L.F("Issues.Entry.ScanTime", result.ScanTimeUtc.ToLocalTime());

        OpenInModsTabCommand = ReactiveCommand.Create(() => modsViewModel.NavigateToMod(SourceVm));
    }

    private static string NpcCountText(int count) =>
        L.F(count == 1 ? "Issues.Entry.NpcCount.One" : "Issues.Entry.NpcCount.Many", count);

    public static string GetIssueTypeDisplayName(ModIssueType type) => type switch
    {
        ModIssueType.MissingFaceGenMesh => L.T("Issues.Type.MissingFaceGenMesh"),
        ModIssueType.MissingFaceGenTint => L.T("Issues.Type.MissingFaceGenTint"),
        ModIssueType.DarkFaceMismatch => L.T("Issues.Type.DarkFaceMismatch"),
        ModIssueType.MissingArmaMesh => L.T("Issues.Type.MissingArmaMesh"),
        ModIssueType.MissingWeightSibling => L.T("Issues.Type.MissingWeightSibling"),
        ModIssueType.MissingAltTexture => L.T("Issues.Type.MissingAltTexture"),
        ModIssueType.MissingNifTexture => L.T("Issues.Type.MissingNifTexture"),
        ModIssueType.ModNotInstalled => L.T("Issues.Type.ModNotInstalled"),
        ModIssueType.MissingHeadPartPlugin => L.T("Issues.Type.MissingHeadPartPlugin"),
        ModIssueType.OutOfScopeAsset => L.T("Issues.Type.OutOfScopeAsset"),
        _ => type.ToString(),
    };

    /// <summary>The issue type as written to the CSV export: always the English display name,
    /// so spreadsheets and pivots built on the export keep working in every interface language.
    /// Keep in step with the English of the Issues.Type.* keys.</summary>
    public static string GetIssueTypeCsvName(ModIssueType type) => type switch
    {
        ModIssueType.MissingFaceGenMesh => "Missing FaceGen mesh",
        ModIssueType.MissingFaceGenTint => "Missing FaceGen tint",
        ModIssueType.DarkFaceMismatch => "Dark-face mismatch",
        ModIssueType.MissingArmaMesh => "Missing mesh",
        ModIssueType.MissingWeightSibling => "Missing weight sibling",
        ModIssueType.MissingAltTexture => "Missing alt texture",
        ModIssueType.MissingNifTexture => "Missing texture",
        ModIssueType.ModNotInstalled => "Mod not installed",
        ModIssueType.MissingHeadPartPlugin => "Missing required mod",
        ModIssueType.OutOfScopeAsset => "Out-of-scope asset",
        _ => type.ToString(),
    };

    /// <summary>Builds the tile tooltip body for one NPC's issues, grouped by type.</summary>
    /// <summary>The repin-remedy sentence for a dark-face row whose sibling plugin(s)
    /// grade clean. Composed in exactly ONE place so the green table line, the tile
    /// tooltip, and the post-scan switch dialog agree. Empty when there is nothing to
    /// recommend.</summary>
    public static string BuildRepinRemedyText(IReadOnlyList<string>? cleanSiblingPlugins)
        => cleanSiblingPlugins is not { Count: > 0 }
            ? string.Empty
            : L.F("Issues.Remedy.Repin", string.Join("', '", cleanSiblingPlugins));

    /// <summary>The plugin an NPC currently draws from within one mod entry: its
    /// disambiguation pin when one exists, otherwise — for an UNAMBIGUOUS NPC — the
    /// single entry of AvailablePluginsForNpcs. Pins are only materialized for
    /// multi-source NPCs, so a missing pin with exactly one available source is not
    /// "unknown", it IS the source (the Auri resource-only case, 2026-08-18: the sole
    /// source was the clean sibling, but the pin-blind remedy still advised the
    /// switch). Null when the NPC is unknown to the mod or genuinely ambiguous
    /// without a pin.</summary>
    public static string? GetEffectiveSourcePluginFileName(
        IReadOnlyDictionary<FormKey, ModKey> npcPluginDisambiguation,
        IReadOnlyDictionary<FormKey, List<ModKey>> availablePluginsForNpcs,
        FormKey npcKey)
    {
        if (npcPluginDisambiguation.TryGetValue(npcKey, out var pin))
            return pin.FileName.String;
        return availablePluginsForNpcs.TryGetValue(npcKey, out var sources) && sources.Count == 1
            ? sources[0].FileName.String
            : null;
    }

    /// <summary>Pin-aware variant for the results table: the row's advice depends on
    /// where the NPC's CURRENT source-plugin selection points. Pin among the row's
    /// broken carriers → the actionable switch sentence (with a count tail on grouped
    /// rows). Every known pin already a clean sibling → a reassurance instead — the
    /// row describes a plugin the user's selection does not use (the Hert confusion,
    /// 2026-08-18: her row kept advising a switch she had already made). Pins
    /// unknown or pointing elsewhere → the pin-blind base sentence.</summary>
    public static string BuildPinAwareRepinRemedyText(IReadOnlyList<string> cleanSiblingPlugins,
        IReadOnlyList<string>? recordPlugins, IReadOnlyList<string> currentPinFileNames)
    {
        string baseText = BuildRepinRemedyText(cleanSiblingPlugins);
        if (baseText.Length == 0) return baseText;
        if (currentPinFileNames.Count == 0 || recordPlugins is not { Count: > 0 }) return baseText;

        int brokenPinned = currentPinFileNames.Count(p =>
            recordPlugins.Contains(p, StringComparer.OrdinalIgnoreCase));
        if (brokenPinned > 0)
        {
            return currentPinFileNames.Count > 1
                ? baseText + " " + L.F("Issues.Remedy.RepinRowTail", brokenPinned, currentPinFileNames.Count)
                : baseText;
        }

        int alreadyClean = currentPinFileNames.Count(p =>
            cleanSiblingPlugins.Contains(p, StringComparer.OrdinalIgnoreCase));
        if (alreadyClean == currentPinFileNames.Count)
        {
            return currentPinFileNames.Count > 1
                ? L.T("Issues.Remedy.AlreadyClean.Row")
                : L.F("Issues.Remedy.AlreadyClean.Npc", currentPinFileNames[0]);
        }

        return baseText;
    }

    /// <summary>The subset of an NPC's scan findings the TILE BADGES list. Out-of-
    /// scope assets are excluded: the blue data-folder badge already reports
    /// exactly that class per render (stamped mugshot metadata), so repeating
    /// them in the scan overlay double-flagged every affected tile
    /// (user-reported 2026-08-21). The results table keeps the rows — that's
    /// where the Mods-folder supplier attribution lives. The single source of
    /// this rule: <see cref="BuildNpcIssueText"/> composes from it, and
    /// VM_ModIssues derives the overlay's metadata-dedupe path set from the SAME
    /// subset so the paths claimed as "covered by scan text" are exactly the
    /// paths that text lists.</summary>
    public static IReadOnlyList<ModIssue> BadgeListedIssues(IReadOnlyList<ModIssue> issues)
        => issues.Where(i => i.Type != ModIssueType.OutOfScopeAsset).ToList();

    public static string BuildNpcIssueText(IReadOnlyList<ModIssue> issues)
    {
        // Empty return = the overlay setters treat it as "no scan text" and
        // leave the badge alone, so an NPC whose only findings are out-of-scope
        // shows just the blue badge.
        var listed = BadgeListedIssues(issues);
        if (listed.Count == 0) return string.Empty;

        var sb = new System.Text.StringBuilder();
        sb.Append(L.T("Issues.NpcText.Header"));
        foreach (var group in listed.GroupBy(i => i.Type).OrderBy(g => g.Key))
        {
            sb.Append('\n').Append(GetIssueTypeDisplayName(group.Key)).Append(':');
            foreach (var issue in group)
            {
                sb.Append("\n - ").Append(issue.AffectedPath);
                if (issue.Severity == ModIssueSeverity.Warning) sb.Append(' ').Append(L.T("Issues.NpcText.WarningTag"));
                else if (issue.Severity == ModIssueSeverity.Note) sb.Append(' ').Append(L.T("Issues.NpcText.NoteTag"));
                if (!string.IsNullOrEmpty(issue.ShapeName))
                {
                    sb.Append(' ').Append(!string.IsNullOrEmpty(issue.NifPath)
                        ? L.F("Issues.NpcText.ShapeInNif", issue.ShapeName, System.IO.Path.GetFileName(issue.NifPath))
                        : L.F("Issues.NpcText.Shape", issue.ShapeName));
                }
                else if (!string.IsNullOrEmpty(issue.ReferencingRecord))
                {
                    sb.Append(' ').Append(L.F("Issues.NpcText.Via", issue.ReferencingRecord));
                }
                if (!string.IsNullOrEmpty(issue.SourceModName))
                {
                    sb.Append(' ').Append(L.F("Issues.NpcText.FromMod", issue.SourceModName));
                }
                if (!string.IsNullOrEmpty(issue.RecordPluginName))
                {
                    sb.Append(' ').Append(L.F("Issues.NpcText.RecordPlugin", issue.RecordPluginName));
                }
                if (issue.Type == ModIssueType.DarkFaceMismatch && !string.IsNullOrEmpty(issue.Detail))
                {
                    sb.Append("\n   ").Append(issue.Detail.Replace("\n", "\n   "));
                }
                var remedy = BuildRepinRemedyText(issue.CleanSiblingPlugins);
                if (remedy.Length > 0)
                {
                    sb.Append("\n   ").Append(remedy);
                }
            }
        }
        return sb.ToString();
    }
}
