using System.Collections.Generic;
using NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;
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
    public const string Title = "Include Outfit: outfit distributed at runtime";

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
        if (contest.Spid) who.Add($"SPID ({contest.SpidDetail})");
        if (contest.SkyPatcher) who.Add($"SkyPatcher ({contest.SkyPatcherDetail})");

        return $"{npcDisplay} gets its outfit at runtime from {string.Join(" and ", who)}. " +
               "Such a file replaces the whole outfit in game, so the outfit 'Include Outfit' carries over, " +
               "together with any wig or antlers in it, may never be worn.\n\n" +
               "Before each run NPC2 lists the NPCs whose wig would be lost this way and offers to move it to " +
               "the skin or convert it to head parts.\n\n" +
               "Include the outfit for this NPC anyway?";
    }
}
