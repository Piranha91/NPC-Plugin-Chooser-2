using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using NPC_Plugin_Chooser_2.Localization;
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
            .Select(c => new ChoiceOption(c,
                c == Recommended ? L.F("Dialogs.OverrideNeed.Recommended", ChoiceName(c)) : ChoiceName(c))).ToList();
        SelectedOption = Choices.First(o => o.Value == Recommended);

        int npcCount = findings.Select(f => f.NpcFormKey).Distinct().Count();
        Header = npcCount == 1
            ? L.F("Dialogs.OverrideNeed.HeaderOneNpc", modDisplayName)
            : L.F("Dialogs.OverrideNeed.HeaderManyNpcs", modDisplayName, npcCount);
        Reasons = findings
            .GroupBy(f => (f.Kind, f.RecordLabel))
            .OrderBy(g => g.Key.Kind)
            .Select(g =>
            {
                var npcs = g.Select(f => f.NpcLabel).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                string who = string.Join(", ", npcs.Take(4));
                if (npcs.Count > 4) who = L.F("Dialogs.OverrideNeed.WhoAndMore", who, npcs.Count - 4);
                return L.F("Dialogs.OverrideNeed.Reason", Symptom(g.Key.Kind), Cause(g.Key.Kind, g.Key.RecordLabel), who);
            })
            .ToList();
        Detail = string.Join("\n", findings.Select(f => L.F("Dialogs.OverrideNeed.DetailLine", f.NpcLabel, f.Detail)));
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
        OverrideNeedChoice.IncludeAsNew => L.T("Dialogs.OverrideNeed.Choice.IncludeAsNew"),
        OverrideNeedChoice.Include => L.T("Dialogs.OverrideNeed.Choice.Include"),
        _ => L.T("Dialogs.OverrideNeed.Choice.LeaveAsIs"),
    };

    private static string Symptom(OverrideNeedKind kind) => kind switch
    {
        // "missing": the game rebuilds the head from each part's own mesh, and a mod whose parts ship no mesh
        // (only the baked face) loses them (Sa'chil - Chooey's Choice; missing-mesh probe, 2026-11-29).
        OverrideNeedKind.RaceHeadDefaults => L.T("Dialogs.OverrideNeed.Symptom.DarkFace"),
        OverrideNeedKind.RaceFaceGenHeadFlag => L.T("Dialogs.OverrideNeed.Symptom.NoHead"),
        _ => L.T("Dialogs.OverrideNeed.Symptom.MissingPiece"),
    };

    private static string Cause(OverrideNeedKind kind, string record) => kind switch
    {
        OverrideNeedKind.RaceHeadDefaults => L.F("Dialogs.OverrideNeed.Cause.RaceHeadDefaults", record),
        OverrideNeedKind.RaceFaceGenHeadFlag => L.F("Dialogs.OverrideNeed.Cause.RaceFaceGenHeadFlag", record),
        _ => L.F("Dialogs.OverrideNeed.Cause.Armature", record),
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
        SummaryText = Rows.Count == 1
            ? L.T("Dialogs.OverrideNeed.SummaryOne")
            : L.F("Dialogs.OverrideNeed.SummaryMany", Rows.Count);
    }

    public ObservableCollection<VM_OverrideNeedRow> Rows { get; }
    public string SummaryText { get; }
}
