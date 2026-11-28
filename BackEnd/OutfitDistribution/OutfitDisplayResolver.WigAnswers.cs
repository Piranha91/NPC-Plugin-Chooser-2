using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;

/// <summary>
/// One NPC whose wig is carried in its outfit while an installed runtime outfit distributor names
/// the NPC (item N15). Built by <see cref="OutfitDisplayResolver.FindRuntimeOutfitWigRisk"/>.
/// </summary>
/// <param name="TargetNpcFormKey">The NPC being patched.</param>
/// <param name="WigPieces">The wig records that would be lost with the outfit: wig Armors of the
/// outfit, or (forwarded from the skin) wig ArmorAddons, with their EditorIDs.</param>
/// <param name="ForwardedByNpc2">True when NPC2 itself puts the wig into the outfit (Forward To
/// Outfit, or Forward To Skin falling back to the outfit); false when the wig is the mod's own
/// outfit item, carried over by Include Outfit.</param>
/// <param name="Distributor">Which distributor names the NPC, as "SPID: file (line n)" or
/// "SkyPatcher: file (line n)".</param>
/// <param name="DistributedOutfit">The outfit that distributor gives the NPC.</param>
/// <param name="DistributedOutfitLabel">Its EditorID, or its FormKey.</param>
/// <param name="LossPredicted">Whether the outfit simulation says the distributor's outfit is the
/// one worn in the current setup. False for a SPID line that SPID 7.3.3 suspends because NPC2's
/// SkyPatcher line changes the default outfit after SPID recorded it: a rule NPC2 cannot rely on
/// (it changes with the outfit NPC2 assigns, a script can hand the NPC back to SPID, and SPID's
/// author marks it as likely to change).</param>
public sealed record RuntimeOutfitWigRisk(
    FormKey TargetNpcFormKey,
    IReadOnlyList<(FormKey FormKey, string Label)> WigPieces,
    bool ForwardedByNpc2,
    string Distributor,
    FormKey DistributedOutfit,
    string DistributedOutfitLabel,
    bool LossPredicted)
{
    /// <summary>One sentence for the run log, a list row and a tooltip.</summary>
    public string Describe()
    {
        string wigs = string.Join(", ", WigPieces.Select(p => $"'{p.Label}'"));
        string carried = ForwardedByNpc2 ? "forwarded by NPC2 into the outfit" : "carried in the mod's outfit";
        string outcome = LossPredicted
            ? "which replaces the whole outfit, so the wig is lost"
            : "which SPID currently leaves aside because NPC2's SkyPatcher line changes the outfit; " +
              "NPC2 cannot rely on that";
        return $"wig {wigs} ({carried}): {Distributor} gives outfit '{DistributedOutfitLabel}', {outcome}";
    }
}

// Per-NPC wig mode with the user's stored answers, and the runtime-outfit wig risk (N15).
public partial class OutfitDisplayResolver
{
    /// <summary>
    /// Whether the selection (target NPC, appearance NPC, mod) has a wig-and-headgear conflict in
    /// the records now: <c>WigForwarder.FindHeadgearConflictsForSelection</c>. Set by
    /// <see cref="WigForwarder"/>'s constructor (the forwarder depends on this class, so this
    /// class cannot take it in its own constructor). Null until then: a stored headgear answer is
    /// then not acted on, because nothing can show that its conflict exists.
    /// </summary>
    public Func<FormKey, FormKey, ModSetting, bool>? HeadgearConflictProbe { get; set; }

    /// <summary>
    /// The wig mode that applies to ONE NPC, with the user's stored answers: the mod's effective
    /// mode refined by <see cref="Settings.GetEffectiveWigModeForNpc(ModSetting, INpcGetter)"/>
    /// (an inert outfit field converts), then
    /// <list type="bullet">
    /// <item>a stored <see cref="RuntimeOutfitWigChoice.ForwardToSkin"/> or
    /// <see cref="RuntimeOutfitWigChoice.ConvertToHeadParts"/> while
    /// <see cref="FindRuntimeOutfitWigRisk"/> still finds the risk;</item>
    /// <item>a stored <see cref="WigHeadgearChoice.ConvertToHeadParts"/> while the
    /// wig-and-headgear conflict still exists (<see cref="HeadgearConflictProbe"/>), under
    /// ForwardToOutfit or ForwardToSkin.</item>
    /// </list>
    /// An answer whose conflict is gone is ignored here (the pre-run scan removes it). The patcher
    /// makes the same decisions from the records it holds; the previews and the output validator
    /// ask this. Costs two dictionary lookups for an NPC with no stored answer.
    /// </summary>
    /// <param name="targetNpcFormKey">The NPC being patched (the key of the selection).</param>
    /// <param name="sourceNpcFormKey">The appearance NPC the selection names (same key except for a
    /// guest appearance).</param>
    /// <param name="writtenRecord">The record whose outfit field the run writes, when the caller
    /// holds it; null resolves the target's winning record (equivalent wherever the field can be
    /// inert: see <see cref="Settings.OutfitFieldIsInert"/>).</param>
    public WigHandlingMode GetEffectiveWigModeForNpc(FormKey targetNpcFormKey, FormKey sourceNpcFormKey,
        ModSetting? modSetting, INpcGetter? writtenRecord = null)
    {
        if (modSetting == null) return WigHandlingMode.None;
        if (writtenRecord == null && _env?.LinkCache is { } linkCache)
        {
            linkCache.TryResolve<INpcGetter>(targetNpcFormKey, out writtenRecord);
        }

        var mode = _settings.GetEffectiveWigModeForNpc(modSetting, writtenRecord);
        return ApplyStoredWigAnswers(mode, targetNpcFormKey, sourceNpcFormKey, modSetting);
    }

    /// <summary>
    /// <see cref="GetEffectiveWigModeForNpc"/> for the RENDERER: the dev/harness override
    /// <see cref="InternalMugshotSettings.WigModeOverride"/> still wins, as in
    /// <see cref="Settings.GetEffectiveRenderWigMode"/>. The previews depict the NPC as the patch
    /// will make it, so they need the mode of that NPC, not of its mod.
    /// </summary>
    public WigHandlingMode GetEffectiveRenderWigModeForNpc(FormKey targetNpcFormKey, FormKey sourceNpcFormKey,
        ModSetting? modSetting)
    {
        if (modSetting == null || !_settings.ModHasWigs(modSetting)) return WigHandlingMode.None;
        if (_settings.InternalMugshot.WigModeOverride is { } forced) return forced;
        return GetEffectiveWigModeForNpc(targetNpcFormKey, sourceNpcFormKey, modSetting);
    }

    private WigHandlingMode ApplyStoredWigAnswers(WigHandlingMode mode, FormKey targetNpcFormKey,
        FormKey sourceNpcFormKey, ModSetting modSetting)
    {
        var runtimeAnswer = _settings.GetRuntimeOutfitWigChoice(targetNpcFormKey);
        if (runtimeAnswer is RuntimeOutfitWigChoice.ForwardToSkin or RuntimeOutfitWigChoice.ConvertToHeadParts &&
            _settings.WigHandlingActiveForOutputMode &&
            mode != WigHandlingMode.ConvertToHeadParts &&
            FindRuntimeOutfitWigRisk(targetNpcFormKey, sourceNpcFormKey, modSetting) != null)
        {
            mode = runtimeAnswer == RuntimeOutfitWigChoice.ForwardToSkin
                ? WigHandlingMode.ForwardToSkin
                : WigHandlingMode.ConvertToHeadParts;
        }

        if (mode is WigHandlingMode.ForwardToOutfit or WigHandlingMode.ForwardToSkin &&
            _settings.GetWigHeadgearChoice(targetNpcFormKey) == WigHeadgearChoice.ConvertToHeadParts &&
            HeadgearConflictProbe?.Invoke(targetNpcFormKey, sourceNpcFormKey, modSetting) == true)
        {
            mode = WigHandlingMode.ConvertToHeadParts;
        }

        return mode;
    }

    /// <summary>
    /// Item N15: is this NPC's wig carried in its outfit while an installed runtime outfit
    /// distributor names the NPC, so that the distributor's outfit can replace the one carrying
    /// the wig? Null when not. Stored answers are NOT consulted here (the caller decides what an
    /// answer means), and the mode used is the mod's (with the inert-outfit conversion), so the
    /// answer to this question does not depend on the answer to it.
    ///
    /// <para><b>Which wigs ride the outfit.</b> Leave As Is: the mod's own outfit wig items, when
    /// the mod's outfit reaches the NPC (Include Outfit in effect, or plain Create, which forwards
    /// the record whole). Forward To Outfit: every effective wig of the NPC (outfit items and
    /// skin-carried wigs NPC2 moves into the outfit). Forward To Skin: the outfit wig items, only
    /// for an NPC whose appearance record has no skin to carry them (the fallback to the outfit).
    /// Convert To Head Parts: none.</para>
    ///
    /// <para><b>Which distributor lines count</b> (SPID 7.3.3 source; SkyPatcher
    /// <c>npc.cpp</c>, where <c>outfitDefault</c> sets the NPC record's default outfit at data
    /// load):
    /// <list type="bullet">
    /// <item>another mod's SkyPatcher <c>outfitDefault</c> line: with plugin (ESP) output it
    /// replaces the outfit NPC2 wrote to the record. With SkyPatcher output NPC2's own line is
    /// read after it and wins, unless that config is read later
    /// (<see cref="RuntimeOutfitContest.SkyPatcherOutranksNpc2Ini"/>). A wig NPC2 forwarded is
    /// republished through NPC2's own SkyPatcher line when "Publish forwarded outfits" is on, so it
    /// only counts with that setting off.</item>
    /// <item>a SPID <c>Outfit</c> line: with plugin output it replaces the record's outfit, unless
    /// NPC2 republishes a forwarded wig through its own SPID file (sorted first) with "Publish"
    /// on. With SkyPatcher output SPID 7.3.3 stands aside while NPC2's line has changed the
    /// default outfit; that is not reliable, so the line counts, with
    /// <see cref="RuntimeOutfitWigRisk.LossPredicted"/> false.</item>
    /// </list>
    /// A wig the distributor's own outfit also holds is not at risk. Not modelled: a contesting
    /// SPID file whose name sorts before NPC2's own (the run log warns about it when it writes the
    /// file), wigs nested in leveled lists, and the flatten terminus's skin under template
    /// flattening.</para>
    /// </summary>
    public RuntimeOutfitWigRisk? FindRuntimeOutfitWigRisk(FormKey targetNpcFormKey, FormKey sourceNpcFormKey,
        ModSetting? modSetting)
    {
        if (modSetting == null || !_settings.ModHasWigs(modSetting)) return null;
        var linkCache = _env?.LinkCache;
        if (linkCache == null) return null;

        try
        {
            linkCache.TryResolve<INpcGetter>(targetNpcFormKey, out var winningRecord);
            var mode = _settings.GetEffectiveWigModeForNpc(modSetting, winningRecord);

            var sources = _settings.GetEffectiveNpcWigSources(modSetting, sourceNpcFormKey);
            List<NpcWigSource> carried;
            bool forwardedByNpc2;
            switch (mode)
            {
                case WigHandlingMode.None:
                    bool modOutfitReaches = ComputeIncludeOutfitIntent(targetNpcFormKey, modSetting) ||
                                            (!_settings.WigHandlingActiveForOutputMode &&
                                             _settings.PatchingMode == PatchingMode.Create);
                    if (!modOutfitReaches) return null;
                    carried = sources.Where(s => s.Kind == NpcWigSourceKind.Outfit).ToList();
                    forwardedByNpc2 = false;
                    break;
                case WigHandlingMode.ForwardToOutfit:
                    carried = sources;
                    forwardedByNpc2 = true;
                    break;
                case WigHandlingMode.ForwardToSkin:
                    carried = sources.Where(s => s.Kind == NpcWigSourceKind.Outfit).ToList();
                    if (carried.Count == 0 || DonorHasResolvableSkin(sourceNpcFormKey, modSetting, linkCache)) return null;
                    forwardedByNpc2 = true;
                    break;
                default:
                    return null;
            }
            if (carried.Count == 0) return null;

            var display = ResolveForDisplay(targetNpcFormKey, sourceNpcFormKey, modSetting, true);
            var contest = display.Contest;
            if (!contest.Any) return null;

            bool republished = forwardedByNpc2 && _settings.PublishForwardedOutfitsToDistributors;
            bool skyPatcherOutput = _settings.SkyPatcherDirectivesAvailable;

            // The distributor that takes the outfit, in the order the game applies them: an
            // external SkyPatcher line that NPC2 cannot outrank, else a SPID line.
            FormKey? outfitKey = null;
            string? who = null;
            bool predicted = false;
            if (contest.SkyPatcher && contest.SkyPatcherOutfit is { } skyOutfit &&
                (contest.SkyPatcherOutranksNpc2Ini || (!skyPatcherOutput && !republished)))
            {
                outfitKey = skyOutfit;
                who = "SkyPatcher: " + contest.SkyPatcherDetail;
                predicted = true;
            }
            else if (contest.Spid && contest.SpidOutfit is { } spidOutfit &&
                     (skyPatcherOutput || !republished))
            {
                outfitKey = spidOutfit;
                who = "SPID: " + contest.SpidDetail;
                predicted = display.Source == OutfitDisplaySource.Spid;
            }
            if (outfitKey == null) return null;

            var distributed = new HashSet<FormKey>();
            if (linkCache.TryResolve<IOutfitGetter>(outfitKey.Value, out var outfit) && outfit.Items != null)
            {
                foreach (var item in outfit.Items)
                    if (item != null && !item.IsNull) distributed.Add(item.FormKey);
            }

            var lost = carried.Where(s => !distributed.Contains(s.RecordFormKey))
                .Select(s => (s.RecordFormKey, string.IsNullOrWhiteSpace(s.EditorId) ? s.RecordFormKey.ToString() : s.EditorId))
                .ToList();
            if (lost.Count == 0) return null;

            return new RuntimeOutfitWigRisk(targetNpcFormKey, lost, forwardedByNpc2, who!, outfitKey.Value,
                DescribeOutfitLabel(outfitKey.Value, linkCache), predicted);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"OutfitDisplayResolver.FindRuntimeOutfitWigRisk: {targetNpcFormKey} could not be checked: {ex.Message}");
            return null;
        }
    }

    /// <summary>Whether the appearance record names a skin (WornArmor) that resolves, through the
    /// mod's plugins first: the condition under which Forward To Skin keeps the wig off the
    /// outfit.</summary>
    private bool DonorHasResolvableSkin(FormKey sourceNpcFormKey, ModSetting modSetting, ILinkCache linkCache)
    {
        var donor = ResolveDonorNpc(sourceNpcFormKey, modSetting, linkCache);
        if (donor?.WornArmor == null || donor.WornArmor.IsNull) return false;
        if (modSetting.CorrespondingModKeys.Count > 0 && _recordHandler != null &&
            _recordHandler.TryGetRecordFromMods(donor.WornArmor, modSetting.CorrespondingModKeys,
                modSetting.CorrespondingFolderPaths.ToHashSet(), RecordHandler.RecordLookupFallBack.Winner,
                out var rec) && rec is IArmorGetter)
        {
            return true;
        }
        return linkCache.TryResolve<IArmorGetter>(donor.WornArmor.FormKey, out _);
    }

    private static string DescribeOutfitLabel(FormKey outfitKey, ILinkCache linkCache) =>
        linkCache.TryResolve<IOutfitGetter>(outfitKey, out var outfit) && !string.IsNullOrWhiteSpace(outfit.EditorID)
            ? outfit.EditorID!
            : outfitKey.ToString();
}
