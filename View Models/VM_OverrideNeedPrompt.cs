using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using NPC_Plugin_Chooser_2.Models;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace NPC_Plugin_Chooser_2.View_Models;

/// <summary>What the user picked for one mod in the override-need prompt.</summary>
public enum OverrideNeedChoice
{
    IncludeAsNew,
    Include,
    LeaveAsIs,
}

/// <summary>One mod's row: what was found, the recommendation, and the user's choice.</summary>
public sealed class VM_OverrideNeedRow : ReactiveObject
{
    public VM_OverrideNeedRow(VM_ModSetting mod) : this(mod.DisplayName, mod.OverrideNeedFindings, mod) { }

    public VM_OverrideNeedRow(string modDisplayName, IReadOnlyList<OverrideNeedFinding> findings, VM_ModSetting? mod = null)
    {
        Mod = mod;
        // A race head-default edit or FaceGen Head flag applies to EVERY NPC of that race: carrying it
        // over with plain Include changes the faces of NPCs from other mods and the base game too
        // (in game 2026-11-28, renaming NordRace's default head dark-faced the Nord using it). Include As
        // New gives only this mod's NPCs a private copy. Armature edits are additive in practice, so
        // plain Include, which matches the mod author's intent, is recommended for them.
        Recommended = findings.Any(f => f.Kind != OverrideNeedKind.ArmatureRace)
            ? OverrideNeedChoice.IncludeAsNew
            : OverrideNeedChoice.Include;
        Choices = new[] { OverrideNeedChoice.IncludeAsNew, OverrideNeedChoice.Include, OverrideNeedChoice.LeaveAsIs }
            .Select(c => new ChoiceOption(c, ChoiceName(c) + (c == Recommended ? " (recommended)" : ""))).ToList();
        SelectedOption = Choices.First(o => o.Value == Recommended);

        int npcCount = findings.Select(f => f.NpcFormKey).Distinct().Count();
        Header = $"{modDisplayName}  ({npcCount} NPC{(npcCount == 1 ? "" : "s")})";
        Reasons = findings
            .GroupBy(f => (f.Kind, f.RecordLabel))
            .OrderBy(g => g.Key.Kind)
            .Select(g =>
            {
                var npcs = g.Select(f => f.NpcLabel).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                string who = string.Join(", ", npcs.Take(4)) + (npcs.Count > 4 ? $" and {npcs.Count - 4} more" : "");
                return $"{Symptom(g.Key.Kind)} {Cause(g.Key.Kind, g.Key.RecordLabel)}: {who}";
            })
            .ToList();
        Detail = string.Join("\n", findings.Select(f => $"{f.NpcLabel}: {f.Detail}"));
    }

    /// <summary>The mod the choice applies to; null only in previews and tests.</summary>
    public VM_ModSetting? Mod { get; }
    public string Header { get; }
    public IReadOnlyList<string> Reasons { get; }
    public string Detail { get; }
    public OverrideNeedChoice Recommended { get; }
    public sealed record ChoiceOption(OverrideNeedChoice Value, string Name);
    public IReadOnlyList<ChoiceOption> Choices { get; }
    [Reactive] public ChoiceOption SelectedOption { get; set; }
    public OverrideNeedChoice SelectedChoice => SelectedOption.Value;

    public static string ChoiceName(OverrideNeedChoice c) => c switch
    {
        OverrideNeedChoice.IncludeAsNew => "Include As New",
        OverrideNeedChoice.Include => "Include",
        _ => "Leave as Ignore (don't ask again)",
    };

    private static string Symptom(OverrideNeedKind kind) => kind switch
    {
        // "missing": the game rebuilds the head from each part's own mesh, and a mod whose parts ship no mesh
        // (only the baked face) loses them (Sa'chil - Chooey's Choice; missing-mesh probe, 2026-11-29).
        OverrideNeedKind.RaceHeadDefaults => "Dark or missing face —",
        OverrideNeedKind.RaceFaceGenHeadFlag => "Head not drawn —",
        _ => "Missing body or clothing piece —",
    };

    private static string Cause(OverrideNeedKind kind, string record) => kind switch
    {
        OverrideNeedKind.RaceHeadDefaults => $"the mod edits the default head parts of race {record}",
        OverrideNeedKind.RaceFaceGenHeadFlag => $"the mod sets the FaceGen Head flag on race {record}",
        _ => $"the mod edits {record} or its armatures so they fit these NPCs' race",
    };
}

/// <summary>
/// Backs the one-per-startup/refresh prompt listing appearance mods whose NPCs need the mod's
/// overrides carried into the output (<see cref="BackEnd.OverrideNeedDetector"/>). Pure presentation:
/// <see cref="VM_Mods.OfferOverrideHandlingForNewFindings"/> applies the choices when the window
/// returns true.
/// </summary>
public sealed class VM_OverrideNeedPrompt
{
    public VM_OverrideNeedPrompt(IEnumerable<VM_ModSetting> mods)
        : this(mods.Select(m => new VM_OverrideNeedRow(m))) { }

    public VM_OverrideNeedPrompt(IEnumerable<VM_OverrideNeedRow> rows)
    {
        Rows = new ObservableCollection<VM_OverrideNeedRow>(rows
            .OrderBy(r => r.Header, StringComparer.OrdinalIgnoreCase));
        SummaryText =
            $"{Rows.Count} appearance mod{(Rows.Count == 1 ? " edits" : "s edit")} records besides the NPCs " +
            "themselves (a race, a skin or an outfit piece), and some of their NPCs only look right in game " +
            "with those edits. Their Record Override Handling is set to Ignore, which leaves those edits out " +
            "of N.P.C.2's output, so the NPCs below can get the dark face bug, lose their head or lose a piece " +
            "of clothing.\n\n" +
            "Include carries the mod's edits into the output for everyone. Include As New gives only this " +
            "mod's NPCs their own copy of each edited record, so NPCs from other mods are not affected. " +
            "You can change either later in the mod's settings in the Mods menu.";
    }

    public ObservableCollection<VM_OverrideNeedRow> Rows { get; }
    public string SummaryText { get; }
}
