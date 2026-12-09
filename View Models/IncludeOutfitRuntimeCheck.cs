using System.Collections.Generic;
using NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;
using NPC_Plugin_Chooser_2.Localization;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.View_Models;

/// <summary>
/// Item N15 (a), owner's ruling 2026-11-27: "When toggling the 'Include outfit' setting on for a
/// given NPC: check if they have a runtime-distributed outfit. If yes, warn and give an 'are you
/// sure' dialog." The per-NPC toggle is the NPC list's right-click "Include Outfit" override
/// (<see cref="Settings.NpcOutfitOverrides"/>); the per-mod checkbox already asks its own
/// question and is not changed. The decisions are here, free of WPF, so they can be tested.
/// </summary>
public static class IncludeOutfitRuntimeCheck
{
    public static string Title => L.T("Dialogs.IncludeOutfitRuntime.Title");

    /// <summary>Whether the change is one that turns Include Outfit ON for the NPC: it is in
    /// effect after the change and was not before.</summary>
    public static bool TurnsOn(bool modIncludesOutfits, OutfitOverride? before, OutfitOverride after) =>
        !NpcSelectionIndicatorRules.IncludeOutfitInEffect(modIncludesOutfits, before) &&
        NpcSelectionIndicatorRules.IncludeOutfitInEffect(modIncludesOutfits,
            after == OutfitOverride.UseModSetting ? null : after);

    /// <summary>
    /// The question to ask, or null when no installed distributor gives the NPC an outfit at
    /// runtime. Names each distributor line as the outfit simulation found it.
    /// </summary>
    /// <param name="contest">The NPC's runtime outfit contest, worked out BEFORE the change (so
    /// NPC2's own SkyPatcher line, which the change would add, does not hide an external one).</param>
    public static string? BuildQuestion(string npcDisplay, RuntimeOutfitContest contest)
    {
        if (!contest.Any) return null;

        var who = new List<string>();
        if (contest.Spid) who.Add(L.F("Dialogs.IncludeOutfitRuntime.Spid", contest.SpidDetail));
        if (contest.SkyPatcher) who.Add(L.F("Dialogs.IncludeOutfitRuntime.SkyPatcher", contest.SkyPatcherDetail));
        string distributors = who.Count == 2
            ? L.F("Dialogs.IncludeOutfitRuntime.BothDistributors", who[0], who[1])
            : string.Join(string.Empty, who);

        return L.F("Dialogs.IncludeOutfitRuntime.Question", npcDisplay, distributors);
    }
}
