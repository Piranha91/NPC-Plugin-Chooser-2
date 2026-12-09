using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using NPC_Plugin_Chooser_2.Localization;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace NPC_Plugin_Chooser_2.View_Models;

/// <summary>One checkable NPC row of the post-scan switch-suggestion dialog.</summary>
public sealed class VM_PluginSwitchProposalItem : ReactiveObject
{
    public VM_PluginSwitchProposalItem(VM_ModIssues.PluginSwitchProposal proposal)
    {
        Proposal = proposal;
        SwitchText = L.F("Dialogs.PluginSwitch.Switch", proposal.CurrentPluginFileName, proposal.TargetPluginFileName);
    }

    public VM_ModIssues.PluginSwitchProposal Proposal { get; }
    [Reactive] public bool IsChecked { get; set; } = true;
    public string NpcDisplayName => Proposal.NpcDisplayName;
    public string NpcFormKeyText => Proposal.NpcFormKey.ToString();
    public string SwitchText { get; }
}

/// <summary>One mod's collapsible group in the dialog.</summary>
public sealed class VM_PluginSwitchModGroup
{
    public VM_PluginSwitchModGroup(string modDisplayName, IEnumerable<VM_PluginSwitchProposalItem> items)
    {
        ModDisplayName = modDisplayName;
        Items = new ObservableCollection<VM_PluginSwitchProposalItem>(items);
        HeaderText = Items.Count == 1
            ? L.F("Dialogs.PluginSwitch.HeaderOneNpc", ModDisplayName)
            : L.F("Dialogs.PluginSwitch.HeaderManyNpcs", ModDisplayName, Items.Count);
    }

    public string ModDisplayName { get; }
    public ObservableCollection<VM_PluginSwitchProposalItem> Items { get; }
    public string HeaderText { get; }
}

/// <summary>
/// Backs the post-scan "switchable dark faces" dialog: per-mod collapsible groups of
/// NPCs whose CURRENT source plugin grades dark-face while a sibling plugin of the
/// same mod grades clean. Pure presentation — the window returns true from ShowDialog
/// and the caller (<see cref="VM_ModIssues"/>) applies <see cref="CheckedProposals"/>.
/// </summary>
public sealed class VM_PluginSwitchSuggestions
{
    public VM_PluginSwitchSuggestions(IReadOnlyList<VM_ModIssues.PluginSwitchProposal> proposals)
    {
        Groups = new ObservableCollection<VM_PluginSwitchModGroup>(proposals
            .GroupBy(p => p.ModDisplayName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new VM_PluginSwitchModGroup(g.Key,
                g.OrderBy(p => p.NpcDisplayName, StringComparer.OrdinalIgnoreCase)
                    .Select(p => new VM_PluginSwitchProposalItem(p)))));

        string npcs = proposals.Count == 1
            ? L.T("Dialogs.PluginSwitch.NpcCountOne")
            : L.F("Dialogs.PluginSwitch.NpcCountMany", proposals.Count);
        string mods = Groups.Count == 1
            ? L.T("Dialogs.PluginSwitch.ModCountOne")
            : L.F("Dialogs.PluginSwitch.ModCountMany", Groups.Count);
        SummaryText = L.F(proposals.Count == 1 ? "Dialogs.PluginSwitch.SummaryOneNpc" : "Dialogs.PluginSwitch.SummaryManyNpcs",
            npcs, mods);
    }

    public ObservableCollection<VM_PluginSwitchModGroup> Groups { get; }
    public string SummaryText { get; }

    public IEnumerable<VM_ModIssues.PluginSwitchProposal> CheckedProposals() =>
        Groups.SelectMany(g => g.Items).Where(i => i.IsChecked).Select(i => i.Proposal);

    public void SetAll(bool isChecked)
    {
        foreach (var item in Groups.SelectMany(g => g.Items)) item.IsChecked = isChecked;
    }
}
