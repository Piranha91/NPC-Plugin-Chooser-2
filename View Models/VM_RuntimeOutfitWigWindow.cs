using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;
using NPC_Plugin_Chooser_2.Localization;
using NPC_Plugin_Chooser_2.Models;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace NPC_Plugin_Chooser_2.View_Models;

/// <summary>What the user answered in the runtime-outfit wig window.</summary>
/// <param name="Choice">What to do for every NPC listed, or null to cancel the run.</param>
/// <param name="Remember">Whether the choice is kept for these NPCs beyond this run.</param>
public sealed record RuntimeOutfitWigDecision(RuntimeOutfitWigChoice? Choice, bool Remember)
{
    public static readonly RuntimeOutfitWigDecision CancelRun = new(null, false);
    public bool ContinuesRun => Choice != null;
}

/// <summary>The NPCs that share one (distributor line, distributed outfit, wigs) case.</summary>
public sealed record RuntimeOutfitWigGroupRow(RuntimeOutfitWigRisk Risk, IReadOnlyList<WigHeadgearConflictNpcRow> Npcs)
{
    /// <summary>The case as a sentence, every name read from the records and configs.</summary>
    public string Description => RuntimeOutfitWigGrouping.Describe(Risk);

    /// <summary>"1 NPC" / "12 NPCs".</summary>
    public string CountText => WigHeadgearConflictGrouping.NpcCountText(Npcs.Count);
}

/// <summary>
/// The cases of the pre-run runtime-outfit wig scan (item N15 c) arranged for display: grouped by
/// the distributor line, the outfit it gives and the wigs at risk, largest group first, as one
/// flat list the window can virtualise. Pure; no WPF.
/// </summary>
public sealed class RuntimeOutfitWigGrouping
{
    private RuntimeOutfitWigGrouping(IReadOnlyList<RuntimeOutfitWigGroupRow> groups, IReadOnlyList<FormKey> npcs)
    {
        Groups = groups;
        NpcFormKeys = npcs;
        var rows = new List<object>(groups.Sum(g => g.Npcs.Count + 1));
        foreach (var group in groups)
        {
            rows.Add(group);
            rows.AddRange(group.Npcs);
        }
        Rows = rows;
    }

    public IReadOnlyList<RuntimeOutfitWigGroupRow> Groups { get; }
    public IReadOnlyList<FormKey> NpcFormKeys { get; }
    public IReadOnlyList<object> Rows { get; }

    /// <summary>"3 NPCs in 2 groups".</summary>
    public string TotalsText => WigHeadgearConflictGrouping.FormatTotals(NpcFormKeys.Count, Groups.Count);

    public static RuntimeOutfitWigGrouping From(IEnumerable<RuntimeOutfitWigCase>? cases)
    {
        var order = new List<string>();
        var members = new Dictionary<string, (RuntimeOutfitWigRisk Risk, List<WigHeadgearConflictNpcRow> Npcs)>();
        var npcs = new List<FormKey>();
        var seen = new HashSet<FormKey>();

        foreach (var c in cases ?? Enumerable.Empty<RuntimeOutfitWigCase>())
        {
            if (c?.Risk == null) continue;
            if (!seen.Add(c.TargetNpcFormKey)) continue;
            npcs.Add(c.TargetNpcFormKey);

            string key = string.Join("|", c.Risk.Distributor, c.Risk.DistributedOutfit, c.Risk.ForwardedByNpc2,
                c.Risk.LossPredicted, string.Join(",", c.Risk.WigPieces.Select(p => p.FormKey).OrderBy(k => k.ToString())));
            if (!members.TryGetValue(key, out var group))
            {
                group = (c.Risk, new List<WigHeadgearConflictNpcRow>());
                members[key] = group;
                order.Add(key);
            }
            group.Npcs.Add(new WigHeadgearConflictNpcRow(c.TargetNpcFormKey, c.TargetNpcDisplay, c.AppearanceModName));
        }

        var groups = order.Select(k => members[k])
            .OrderByDescending(g => g.Npcs.Count)
            .Select(g => new RuntimeOutfitWigGroupRow(g.Risk, g.Npcs))
            .ToList();
        return new RuntimeOutfitWigGrouping(groups, npcs);
    }

    /// <summary>The case as a sentence about what WOULD happen in game.</summary>
    public static string Describe(RuntimeOutfitWigRisk risk)
    {
        string wigs = string.Join(", ", risk.WigPieces.Select(p => L.F("Dialogs.RuntimeOutfitWig.WigName", p.Label)));
        string carried = risk.ForwardedByNpc2
            ? L.T("Dialogs.RuntimeOutfitWig.CarriedForwarded")
            : L.T("Dialogs.RuntimeOutfitWig.CarriedInMod");
        string outcome = risk.LossPredicted
            ? L.T("Dialogs.RuntimeOutfitWig.OutcomeLost")
            : L.T("Dialogs.RuntimeOutfitWig.OutcomeDormant");
        return L.F("Dialogs.RuntimeOutfitWig.GroupDescription",
            wigs, carried, risk.Distributor, risk.DistributedOutfitLabel, outcome);
    }
}

/// <summary>
/// Backs the third pre-run window (item N15 c): valid selections whose wig is carried in an
/// outfit that an installed SPID or SkyPatcher outfit line replaces. The selections stay valid;
/// the user picks what to do with the wig for every NPC listed, or cancels the run.
/// </summary>
public sealed class VM_RuntimeOutfitWigWindow : ReactiveObject, IDisposable
{
    // Display names the help guard (HelpTopicCatalog/HelpTopicWatch) checks against the English help text.
    public static string WindowTitle => L.T("Dialogs.RuntimeOutfitWig.Title");

    public static string ExplanationText => L.T("Dialogs.RuntimeOutfitWig.Explanation");

    public static string CannotConvertText => L.T("Dialogs.RuntimeOutfitWig.CannotConvert");

    public static string ContinueButtonText => L.T("Dialogs.RuntimeOutfitWig.ContinueButton");
    public static string SkinButtonText => L.T("Dialogs.RuntimeOutfitWig.SkinButton");
    public static string ConvertButtonText => L.T("Dialogs.WigHeadgearConflict.ConvertButton");
    public static string CancelButtonText => L.T("Dialogs.WigHeadgearConflict.CancelButton");
    public static string RememberText => L.T("Dialogs.WigHeadgearConflict.Remember");

    public static string ContinueToolTipText => L.T("Dialogs.RuntimeOutfitWig.ContinueToolTip");
    public static string SkinToolTipText => L.T("Dialogs.RuntimeOutfitWig.SkinToolTip");
    public static string ConvertToolTipText => L.T("Dialogs.RuntimeOutfitWig.ConvertToolTip");
    public static string CancelToolTipText => L.T("Dialogs.WigHeadgearConflict.CancelToolTip");
    public static string RememberToolTipText => L.T("Dialogs.RuntimeOutfitWig.RememberToolTip");

    private readonly CompositeDisposable _disposables = new();
    private readonly RuntimeOutfitWigGrouping _grouping;

    /// <param name="canConvert">Whether the output mode runs wig handling at all
    /// (<see cref="Settings.WigHandlingActiveForOutputMode"/>). Without it only Continue and Cancel
    /// are offered.</param>
    public VM_RuntimeOutfitWigWindow(IReadOnlyList<RuntimeOutfitWigCase> cases, bool canConvert)
    {
        _grouping = RuntimeOutfitWigGrouping.From(cases);
        CanConvert = canConvert;

        var convertible = this.WhenAnyValue(x => x.CanConvert);
        ContinueCommand = ReactiveCommand.Create(() => Decide(RuntimeOutfitWigChoice.KeepInOutfit)).DisposeWith(_disposables);
        SkinCommand = ReactiveCommand.Create(() => Decide(RuntimeOutfitWigChoice.ForwardToSkin), convertible)
            .DisposeWith(_disposables);
        ConvertCommand = ReactiveCommand.Create(() => Decide(RuntimeOutfitWigChoice.ConvertToHeadParts), convertible)
            .DisposeWith(_disposables);
        CancelCommand = ReactiveCommand.Create(() => Decide(null)).DisposeWith(_disposables);
    }

    public string Title => WindowTitle;
    public string Explanation => ExplanationText;
    public string CannotConvert => CannotConvertText;
    public string ContinueToolTip => ContinueToolTipText;
    public string SkinToolTip => SkinToolTipText;
    public string ConvertToolTip => ConvertToolTipText;
    public string CancelToolTip => CancelToolTipText;
    public string RememberToolTip => RememberToolTipText;

    /// <summary>False in plain Create output: the two conversions are then disabled and
    /// <see cref="CannotConvert"/> is shown.</summary>
    public bool CanConvert { get; }

    /// <summary>The inverse of <see cref="CanConvert"/>, for the note's visibility.</summary>
    public bool ShowCannotConvert => !CanConvert;

    public string TotalsText => _grouping.TotalsText;
    public IReadOnlyList<RuntimeOutfitWigGroupRow> Groups => _grouping.Groups;
    public IReadOnlyList<object> Rows => _grouping.Rows;
    public IReadOnlyList<FormKey> NpcFormKeys => _grouping.NpcFormKeys;

    [Reactive] public bool RememberChoice { get; set; }

    public ReactiveCommand<Unit, Unit> ContinueCommand { get; }
    public ReactiveCommand<Unit, Unit> SkinCommand { get; }
    public ReactiveCommand<Unit, Unit> ConvertCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelCommand { get; }

    /// <summary>Stays "cancel the run" until a button is pressed, so Esc or the title bar cancels.</summary>
    public RuntimeOutfitWigDecision Decision { get; private set; } = RuntimeOutfitWigDecision.CancelRun;

    public event Action? CloseRequested;

    private void Decide(RuntimeOutfitWigChoice? choice)
    {
        Decision = choice == null ? RuntimeOutfitWigDecision.CancelRun : new RuntimeOutfitWigDecision(choice, RememberChoice);
        CloseRequested?.Invoke();
    }

    public void Dispose() => _disposables.Dispose();
}
