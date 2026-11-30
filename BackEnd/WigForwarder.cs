using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Patch-time wig/antler forwarding (see <see cref="WigHandlingMode"/> and
/// <see cref="AntlerHandlingMode"/>). Runs per NPC BEFORE the appearance merge,
/// evaluating the two classes independently. It authors the +Wig/+Antler
/// duplicate records into the output mod and seeds the RecordHandler's
/// duplicate-in mapping so the subsequent merge walkers redirect to the WornArmor
/// duplicate instead of also merging the original (skin forwarding), and/or hands
/// back an outfit duplicate for the Patcher to assign after
/// <c>CopyAppearanceData</c> (outfit forwarding — no mapping seed, because other
/// NPCs legitimately share the original outfit). Antler Remove additionally strips
/// baked-in antler ArmorAddons from the WornArmor duplicate (source 2) and removes
/// keyword-detected antler head parts from the NPC record + FaceGen (source 3).
/// Active in Create-and-Patch record mode and in SkyPatcher mode (either
/// PatchingMode); the caller gates on
/// <see cref="Settings.WigOrAntlerHandlingActive"/>.
/// </summary>
public partial class WigForwarder
{
    private readonly EnvironmentStateProvider _environmentStateProvider;
    private readonly RecordHandler _recordHandler;
    private readonly Settings _settings;
    private readonly OutfitDisplayResolver _outfitDisplayResolver;

    // Per appearance-mod-batch reuse cache (reset alongside RecordHandler.ResetMapping):
    // NPCs sharing the same donor WNAM/outfit + same wig set get the same duplicate.
    private readonly Dictionary<(FormKey Source, string WigSet), FormKey> _skinDuplicates = new();
    private readonly Dictionary<(FormKey Source, string WigSet), FormKey> _outfitDuplicates = new();
    // Antler ExtraPart record-strip head-part duplicates. Key folds the parent
    // head part, the stripped ExtraPart set, and (SpecificNpc scope only) the NPC,
    // so shared scopes reuse ONE stripped head part while SpecificNpc gets a per-NPC copy.
    private readonly Dictionary<string, FormKey> _antlerHeadPartDuplicates = new();

    // Minted wearable wig ARMOs for skin-carried (WNAM) wig ARMAs relocated to
    // the outfit under ForwardToOutfit — one per ARMA, shared by every NPC whose
    // skin carries that ARMA.
    private readonly Dictionary<FormKey, FormKey> _mintedWigArmors = new();
    private readonly object _lock = new();

    public WigForwarder(EnvironmentStateProvider environmentStateProvider, RecordHandler recordHandler,
        Settings settings, OutfitDisplayResolver outfitDisplayResolver)
    {
        _environmentStateProvider = environmentStateProvider;
        _recordHandler = recordHandler;
        _settings = settings;
        _outfitDisplayResolver = outfitDisplayResolver;

        // The per-NPC wig mode the previews and the output validator ask of the resolver honours a
        // stored "convert" headgear answer only while the conflict exists; this is how it asks.
        outfitDisplayResolver.HeadgearConflictProbe = (target, source, mod) =>
            FindHeadgearConflictsForSelection(target, source, mod).Count > 0;
    }

    public sealed class Result
    {
        public FormKey? SkinDuplicateKey { get; set; }
        public FormKey? OutfitDuplicateKey { get; set; }
        public List<MajorRecord> MergedRecords { get; } = new();
        public bool OutfitForwarded => OutfitDuplicateKey != null;

        /// <summary>The runtime distributors (SkyPatcher / SPID) that also assign
        /// this NPC an outfit. When <see cref="OutfitDuplicateKey"/> is set and this
        /// is non-empty, pointing the NPC record at the duplicate is not enough —
        /// the duplicate has to be republished through the same channels or the
        /// distributor overwrites it in game (see
        /// <see cref="ForwardedOutfitDistributor"/>).</summary>
        public RuntimeOutfitContest OutfitContest { get; set; } = RuntimeOutfitContest.None;

        /// <summary>Donor-side FormKeys of the Hair-type head parts to remove
        /// from the patched NPC record and REPLACE with the modeless bald hair
        /// (ForwardToSkin with a hair-slot wig only — the skin-carried wig does
        /// not suppress the head part hair in game the way an equipped one does,
        /// so record + FaceGen NIF both clash without removal). Empty when
        /// nothing needs removing (e.g. antler-only forwarding keeps the real
        /// hair).</summary>
        public HashSet<FormKey> DonorHairHeadPartKeys { get; } = new();

        /// <summary>Set when the donor already carries a Hair-type head part that bears no
        /// baked geometry (a modeless bald placeholder — High Poly NPC Overhaul's
        /// <c>HighPoly_HairBald</c> is the canonical one). Such a part is LEFT ON the record:
        /// it renders nothing, so it cannot clash with the forwarded wig, and it already
        /// satisfies the engine's "must have a Hair part" requirement that
        /// <see cref="BaldHairEditorId"/> exists to satisfy. Adding ours on top would give the
        /// NPC two Hair parts and swap the mod's record for an identical copy of itself, which
        /// is the only thing the validator would then see.</summary>
        public bool RetainedModelessHair { get; set; }

        /// <summary>Donor-side FormKeys of the antler head parts (source 3) to
        /// remove from the patched NPC record with NO replacement (antler
        /// Remove — an antler isn't a required head-part type, so removing it
        /// doesn't back-fill anything the way removing hair does).</summary>
        public HashSet<FormKey> DonorAntlerHeadPartKeys { get; } = new();

        /// <summary>FaceGen NIF shape names to strip alongside the record
        /// removals: the removed hair / antler head parts' EditorIDs plus their
        /// ExtraParts' EditorIDs — baked FaceGen shapes are named after the head
        /// part EditorIDs.</summary>
        public HashSet<string> FaceGenShapeNamesToStrip { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Per-NPC head-part repoints (SpecificNpc antler scope): a donor
        /// parent head-part key → the isolated duplicate (minus the stripped antler
        /// ExtraPart) this NPC's HeadParts entry is repointed to in
        /// <see cref="FinalizeNpcRecord"/>. Removing the ExtraPart from the record —
        /// not just the baked NIF — is required (a record/NIF ExtraPart mismatch
        /// dark-faces the NPC, engine-verified). Shared scopes (AllNpcs / SameMod)
        /// instead redirect every reference via <c>SeedDuplicateMapping</c> during the
        /// merge walker and leave this empty.</summary>
        public Dictionary<FormKey, FormKey> AntlerHeadPartRepoints { get; } = new();

        /// <summary>Points the patched NPC at the +Wig duplicates. Called AFTER
        /// CopyAppearanceData (whose non-merge path resets WNAM to the donor
        /// original, and whose outfit branch may null/replace DefaultOutfit).</summary>
        public void ApplyLinksTo(Npc patchNpc)
        {
            if (SkinDuplicateKey is { } skin) patchNpc.WornArmor.SetTo(skin);
            if (OutfitDuplicateKey is { } outfit) patchNpc.DefaultOutfit.SetTo(outfit);
        }
    }

    /// <summary>EditorID of the generated modeless bald hair head part (one
    /// per output plugin). Mirrors High Poly NPC Overhaul's
    /// <c>HighPoly_HairBald</c>: an NPC whose hair comes from a skin-carried
    /// wig must still HAVE a Hair-type head part — with none assigned, the
    /// engine back-fills a random hair from the race's chargen head data
    /// (user-verified in game), which both clashes with the wig and
    /// dark-faces the NPC. A modeless hair satisfies the engine and renders
    /// nothing.</summary>
    public const string BaldHairEditorId = "NPC2_HairBald";

    /// <summary>Creates (once per output plugin) the modeless bald hair, and makes sure
    /// <paramref name="raceKey"/> is in the output-owned ValidRaces list it points at.
    ///
    /// <para>That list used to be vanilla's <c>HeadPartsAllRacesMinusBeast [FLST:0A803F]</c>,
    /// copied from the record this one mirrors. Despite the name it holds only the ten PLAYABLE
    /// races and their vampire variants, so a bald hair scoped to it is not valid for any
    /// non-playable race — DremoraRace being the specimen that surfaced it. The point of this
    /// record is to guarantee the NPC HAS a usable Hair part, so scoping it to a list that might
    /// exclude that NPC's race defeats it. See
    /// <see cref="Auxilliary.GetOrCreateMintedHeadPartValidRaces"/>.</para></summary>
    private FormKey GetOrCreateBaldHairHeadPart(FormKey? raceKey)
    {
        lock (_lock)
        {
            var outputMod = _environmentStateProvider.OutputMod;
            var validRacesKey = Auxilliary.GetOrCreateMintedHeadPartValidRaces(outputMod, raceKey);

            var existing = outputMod.HeadParts.FirstOrDefault(h =>
                string.Equals(h.EditorID, BaldHairEditorId, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing.FormKey;

            var bald = outputMod.HeadParts.AddNew();
            bald.EditorID = BaldHairEditorId;
            bald.Type = HeadPart.TypeEnum.Hair;
            bald.Flags = HeadPart.Flag.Male | HeadPart.Flag.Female;
            bald.ValidRaces.SetTo(validRacesKey);
            RecordProvenanceDiag.RecordGenerated(bald.FormKey, bald.EditorID, "HeadPart");
            return bald.FormKey;
        }
    }

    /// <summary>
    /// Applies a forwarding result to the patched NPC record: points WNAM /
    /// DefaultOutfit at the +Wig duplicates and REPLACES the superseded hair
    /// head parts (donor keys AND their merged-in output duplicates — the
    /// merge may have remapped them by the time this runs) with the shared
    /// modeless bald hair record. Call AFTER CopyAppearanceData in the record
    /// path, or right after surrogate creation (before the merge walker) in
    /// the SkyPatcher Create path. The matching FaceGen NIF shape removal
    /// happens later, after the asset copy completes (see Patcher's pending
    /// wig NIF edits).
    /// </summary>
    public void FinalizeNpcRecord(Result result, Npc patchNpc, string npcIdentifier,
        Action<string, bool, bool> appendLog)
    {
        result.ApplyLinksTo(patchNpc);

        // Antler head parts (source 3, antler Remove): remove with NO replacement
        // — an antler isn't a required head-part type, so nothing back-fills.
        if (result.DonorAntlerHeadPartKeys.Count > 0)
        {
            var antlerRemoveKeys = ExpandWithDuplicateMappings(result.DonorAntlerHeadPartKeys);
            int removedAntler = patchNpc.HeadParts.RemoveAll(l => l != null && antlerRemoveKeys.Contains(l.FormKey));
            if (removedAntler > 0)
            {
                appendLog($"      Antler handling (Remove): removed {removedAntler} antler head part(s) from " +
                          $"{npcIdentifier}; the baked FaceGen shape(s) are stripped after asset copy.",
                    false, false);
            }
        }

        // Hair head parts (wig ForwardToSkin): remove AND replace with the shared
        // modeless bald hair — an NPC with no Hair head part back-fills a random
        // race-chargen hair (and dark-faces), so removal alone is not enough.
        if (result.DonorHairHeadPartKeys.Count > 0)
        {
            var hairRemoveKeys = ExpandWithDuplicateMappings(result.DonorHairHeadPartKeys);
            int removed = patchNpc.HeadParts.RemoveAll(l => l != null && hairRemoveKeys.Contains(l.FormKey));
            if (removed > 0 && result.RetainedModelessHair)
            {
                // The donor already pairs its wig with its own modeless bald placeholder, which
                // survived the removal above. It discharges the same "must have a Hair part"
                // requirement, so minting ours would only leave the NPC with two Hair parts.
                appendLog($"      Wig handling: removed {removed} hair head part(s) from {npcIdentifier}; " +
                          "the donor's own modeless bald hair head part is kept (the forwarded wig supplies " +
                          "the hair). The baked FaceGen shape(s) are stripped after asset copy.",
                    false, false);
            }
            else if (removed > 0)
            {
                var baldKey = GetOrCreateBaldHairHeadPart(patchNpc.Race.IsNull ? null : patchNpc.Race.FormKey);
                if (patchNpc.HeadParts.All(l => l.FormKey != baldKey))
                {
                    patchNpc.HeadParts.Add(baldKey.ToLink<IHeadPartGetter>());
                }

                appendLog($"      Wig handling: replaced {removed} hair head part(s) on {npcIdentifier} " +
                          $"with the modeless '{BaldHairEditorId}' record (the forwarded wig supplies the hair; " +
                          "the baked FaceGen shape(s) are stripped after asset copy).",
                    false, false);
            }
        }

        // Per-NPC antler ExtraPart strip (SpecificNpc scope): repoint the parent head
        // part to the isolated duplicate that lacks the stripped antler ExtraPart, so
        // the record's ExtraParts match the stripped baked NIF for THIS NPC without
        // cross-contaminating other NPCs that keep their antlers. Shared scopes are
        // handled by the seeded merge remap instead (nothing to do here).
        foreach (var (donorParentKey, dupKey) in result.AntlerHeadPartRepoints)
        {
            var candidates = ExpandWithDuplicateMappings(new HashSet<FormKey> { donorParentKey });
            int repointed = patchNpc.HeadParts.RemoveAll(l => l != null && candidates.Contains(l.FormKey));
            if (repointed > 0 && patchNpc.HeadParts.All(l => l.FormKey != dupKey))
            {
                patchNpc.HeadParts.Add(dupKey.ToLink<IHeadPartGetter>());
                appendLog($"      Antler handling: repointed {npcIdentifier}'s head part to {dupKey} " +
                          "(antler ExtraPart removed from the record for this NPC).", false, false);
            }
        }
    }

    /// <summary>Donor head-part keys plus any output duplicates the merge remapped
    /// them to (the merge may have run before FinalizeNpcRecord, so the patched NPC
    /// may reference the mapped key rather than the donor key).</summary>
    private HashSet<FormKey> ExpandWithDuplicateMappings(HashSet<FormKey> donorKeys)
    {
        var set = new HashSet<FormKey>(donorKeys);
        foreach (var donorKey in donorKeys)
        {
            if (_recordHandler.TryGetDuplicateMapping(donorKey, out var mapped)) set.Add(mapped);
        }
        return set;
    }

    /// <summary>Clears the per-batch duplicate reuse caches. Call alongside
    /// <see cref="RecordHandler.ResetMapping"/> — the seeded mappings these
    /// duplicates rely on die with the batch.</summary>
    public void ResetCache()
    {
        lock (_lock)
        {
            _skinDuplicates.Clear();
            _outfitDuplicates.Clear();
            _antlerHeadPartDuplicates.Clear();
            _mintedWigArmors.Clear();
        }
    }

    /// <summary>Returns (minting on first use) the wearable wig ARMO that
    /// carries a skin-carried wig ARMA relocated into the outfit under
    /// ForwardToOutfit: Armature = [the ARMA], BOD2 slots copied from the ARMA
    /// (the engine only dresses slots the ARMO's own mask declares),
    /// non-playable clothing so it never shows in inventory UI. Cached per ARMA
    /// so all NPCs sharing the skin hair share one ARMO.</summary>
    private FormKey GetOrMintWigArmorForArma(IArmorAddonGetter arma, ModSetting appearanceModSetting,
        ModKey donorContextModKey, HashSet<string> modFolderPaths, bool mergeInDependencyRecords,
        Result result, string npcIdentifier, Action<string, bool, bool> appendLog)
    {
        lock (_lock)
        {
            if (_mintedWigArmors.TryGetValue(arma.FormKey, out var cached)) return cached;

            var armo = _environmentStateProvider.OutputMod.Armors.AddNew();
            armo.EditorID = "NPC2WigArmor_" +
                            (HeadPartWigConverter.SanitizeForEditorId(arma.EditorID) ??
                             arma.FormKey.ID.ToString("X8"));
            armo.Armature.Add(MergedArmatureLink(arma, appearanceModSetting, donorContextModKey,
                modFolderPaths, mergeInDependencyRecords, result, npcIdentifier, appendLog));
            armo.BodyTemplate = new BodyTemplate
            {
                FirstPersonFlags = arma.BodyTemplate?.FirstPersonFlags ?? WigDetector.HairSlots,
                ArmorType = ArmorType.Clothing,
                Flags = BodyTemplate.Flag.NonPlayable,
            };
            armo.Race.SetTo(arma.Race.IsNull ? DefaultRaceKey : arma.Race.FormKey);
            RecordProvenanceDiag.RecordGenerated(armo.FormKey, armo.EditorID, "Armor");
            result.MergedRecords.Add(armo);
            _mintedWigArmors[arma.FormKey] = armo.FormKey;

            appendLog($"      Wig handling (ForwardToOutfit): minted wearable wig armor '{armo.EditorID}' " +
                      $"({armo.FormKey}) for skin-carried ArmorAddon {arma.FormKey} ({npcIdentifier}).",
                false, false);
            return armo.FormKey;
        }
    }

    /// <summary>
    /// The Armature link for a minted wig ARMO, with the ArmorAddon merged into the output when it
    /// lives in an appearance plugin that is not in the load order.
    ///
    /// <para>The minted ARMO is an output record, and the merge walker never recurses INTO output
    /// records — it only follows links whose plugin is in the import set
    /// (<c>PatcherExtensions.DuplicateFromOnlyReferencedGetters</c>). So nothing downstream can
    /// reach this armature: it has to be merged here, at the point the link is created, or the
    /// reference dangles and Mutagen refuses to write the plugin at the very end of the run.</para>
    ///
    /// <para>It USED to survive by accident, via the donor's WornArmor being traversed by
    /// <c>CopyAppearanceData</c> — the same ArmorAddon reached through the skin. That traversal is
    /// skipped whenever the target record already carries the donor's WornArmor, which is exactly
    /// what a SkyPatcher surrogate does (it is a DeepCopyIn of the donor), so SkyPatcher mode got a
    /// dangling reference while record mode did not.</para>
    /// </summary>
    private IFormLinkGetter<IArmorAddonGetter> MergedArmatureLink(IArmorAddonGetter arma,
        ModSetting appearanceModSetting, ModKey donorContextModKey, HashSet<string> modFolderPaths,
        bool mergeInDependencyRecords, Result result, string npcIdentifier,
        Action<string, bool, bool> appendLog)
    {
        if (!mergeInDependencyRecords) return arma.FormKey.ToLink<IArmorAddonGetter>();

        var link = new FormLink<IArmorAddonGetter>();
        List<string> exceptions = new();
        var merged = _recordHandler.DuplicateInOrAddFormLink(link, arma.ToLink(),
            _environmentStateProvider.OutputMod, appearanceModSetting.CorrespondingModKeys,
            donorContextModKey, appearanceModSetting.HandleInjectedRecords, modFolderPaths,
            ref exceptions);
        result.MergedRecords.AddRange(merged);

        if (exceptions.Any())
        {
            appendLog($"      Wig handling ERROR for {npcIdentifier}: could not merge wig ArmorAddon " +
                      $"{arma.FormKey}:" + Environment.NewLine + string.Join(Environment.NewLine, exceptions),
                true, true);
        }

        return link.IsNull ? arma.FormKey.ToLink<IArmorAddonGetter>() : link;
    }

    /// <summary>DefaultRace [RACE:000019] — the RNAM vanilla clothing uses.</summary>
    private static readonly FormKey DefaultRaceKey = FormKey.Factory("000019:Skyrim.esm");

    /// <summary>
    /// Applies the effective wig AND antler handling modes for one NPC,
    /// evaluating the two classes independently. Returns null when nothing was
    /// forwarded, stripped, or removed. Must run BEFORE CopyAppearanceData /
    /// dependency merge-in so the seeded WNAM mapping takes effect; the caller
    /// then invokes <see cref="Result.ApplyLinksTo"/> (via
    /// <see cref="FinalizeNpcRecord"/>) on the patched NPC record afterwards.
    ///
    /// <para>Routing per class (wig / antler): ForwardToSkin transfers the
    /// pieces' ArmorAddons into one shared WNAM duplicate; ForwardToOutfit adds
    /// them to the worn outfit; antler Remove keeps them off entirely — stripped
    /// from a forwarded outfit (source 1), from the WornArmor duplicate (source 2:
    /// baked-in ARMAs), and from the NPC record + FaceGen (source 3: baked head
    /// parts). A single NPC may need both a skin duplicate and an outfit
    /// duplicate (e.g. wig→skin + antler→outfit). ConvertToHeadParts does no
    /// wig forwarding here at all — <see cref="HeadPartWigConverter"/> owns the
    /// records and the bake — but the wig items are still STRIPPED from any
    /// forwarded/duplicated outfit so the armor wig isn't equipped on top of
    /// the baked one; hair removal is the converter's (no bald back-fill).</para>
    ///
    /// <para><paramref name="wigModeOverride"/> replaces the settings-derived
    /// wig mode for this call: the Patcher passes ForwardToSkin when
    /// <see cref="HeadPartWigConverter.Apply"/> declined an NPC (bald donor,
    /// unresolvable wig NIF, …) so that NPC gets the proven forwarding flow
    /// instead.</para>
    ///
    /// <para><b>Skin-carried (WNAM) wigs:</b> under ConvertToHeadParts the
    /// converter owns them and hands its superseded ARMA keys back through
    /// <paramref name="wnamConvertedWigStrips"/> — they are stripped from the
    /// WNAM duplicate here (composing with antler Remove on the one shared
    /// duplicate). Under ForwardToOutfit an effective skin wig ARMA
    /// (<see cref="Settings.IsWigArmature"/>) is relocated into the worn
    /// outfit via a minted wearable wig ARMO and likewise stripped from the
    /// WNAM duplicate. Under ForwardToSkin a skin-carried wig keeps its ARMA
    /// where it is, but its clashing head-part hair is still removed — see the
    /// hair-removal block below.</para>
    ///
    /// <para><b>Which record each field is read from.</b> Two independent template axes meet in
    /// this method and they resolve differently:
    /// <list type="bullet">
    /// <item>WornArmor, head parts, race and sex are <b>Traits</b>-governed — under a flatten the
    /// output carries the TERMINUS's (see <see cref="Auxilliary.CopyInheritedAppearance"/>), so
    /// they are read off <c>appearanceNpc</c>.</item>
    /// <item>DefaultOutfit is <b>Inventory</b>-governed, which the flatten never touches, and the
    /// patcher copies the donor's — so it is read off <paramref name="donorNpc"/>.</item>
    /// </list>
    /// Reading the donor's WornArmor pointed the skin duplicate at the wrong skin and then
    /// overwrote the flattened WornArmor in <see cref="FinalizeNpcRecord"/>; reading the donor's
    /// head parts left the hair removal matching nothing.</para>
    /// </summary>
    public Result? Apply(
        FormKey targetNpcFormKey,
        INpcGetter donorNpc,
        ModSetting appearanceModSetting,
        ModKey donorContextModKey,
        HashSet<string> modFolderPaths,
        bool mergeInDependencyRecords,
        bool includeOutfit,
        string npcIdentifier,
        Action<string, bool, bool> appendLog,
        WigHandlingMode? wigModeOverride = null,
        IReadOnlyCollection<FormKey>? wnamConvertedWigStrips = null,
        INpcGetter? flattenTerminusNpc = null,
        AntlerHandlingMode? antlerModeOverride = null)
    {
        var wigMode = wigModeOverride ?? _settings.GetEffectiveWigMode(appearanceModSetting);
        // The patcher passes the mode of THIS NPC (a stored runtime-outfit answer, or a converter
        // decline downgraded to ForwardToSkin). ConvertToHeadParts reaches here only after the
        // converter took every armor-carried antler of the NPC; its superseded skin ArmorAddons
        // ride in wnamConvertedWigStrips with the wig's.
        var antlerMode = antlerModeOverride ?? _settings.GetEffectiveAntlerMode(appearanceModSetting);
        if (wigMode == WigHandlingMode.None && antlerMode == AntlerHandlingMode.None) return null;

        // Which pieces go where. Decided by DetermineRouting, which the pre-run headgear scan
        // also calls, so the scan and the run cannot disagree about what would be forwarded.
        var routing = DetermineRouting(donorNpc, appearanceModSetting, modFolderPaths, wigMode, antlerMode,
            flattenTerminusNpc);

        // The record whose Traits-governed appearance the OUTPUT will carry (see the doc above).
        var appearanceNpc = routing.AppearanceNpc;
        var donorOutfitGetter = routing.DonorOutfit;
        var wigItems = routing.WigItems;
        var antlerItems = routing.AntlerItems;
        var wnamKey = routing.WnamKey;
        var wnamGetter = routing.Wnam;
        bool hasWnam = routing.HasWnam;
        bool wigToSkin = routing.WigToSkin;
        bool wigToOutfit = routing.WigToOutfit;
        bool antlerToSkin = routing.AntlerToSkin;
        bool antlerToOutfit = routing.AntlerToOutfit;
        bool antlerRemove = routing.AntlerRemove;

        if (wigMode == WigHandlingMode.ForwardToSkin && !hasWnam && wigItems.Count > 0)
            appendLog($"      Wig handling: {npcIdentifier} has no WNAM in the appearance plugin — the wig falls back to ForwardToOutfit.",
                false, false);
        if (antlerMode == AntlerHandlingMode.ForwardToSkin && !hasWnam && antlerItems.Count > 0)
            appendLog($"      Antler handling: {npcIdentifier} has no WNAM in the appearance plugin — the antler falls back to ForwardToOutfit.",
                false, false);

        // Wig forwarded into an outfit that already holds headgear on the wig's biped slot (see
        // WigHeadgearChoice): the game shows only one of the two. Tested whenever a wig is headed
        // for the outfit: under ForwardToOutfit, and under ForwardToSkin for an NPC with no skin
        // record (the fallback to the outfit). Every other route resolves the worn outfit where it
        // always did (inside TryForwardToOutfit).
        ForwardTarget? forwardTarget = null;
        IReadOnlyList<WigHeadgearConflict> headgearConflicts = Array.Empty<WigHeadgearConflict>();
        bool omitWigFromOutfit = false;
        if (routing.HasWigForOutfit)
        {
            forwardTarget = ResolveForwardTarget(targetNpcFormKey, donorNpc, appearanceModSetting, modFolderPaths);
            try
            {
                headgearConflicts = FindHeadgearConflicts(routing, forwardTarget, appearanceModSetting, modFolderPaths);
            }
            catch (Exception ex)
            {
                // The test only informs; a record it cannot read must not stop the forwarding
                // that would have happened without it.
                appendLog($"      Wig handling: could not check {npcIdentifier}'s outfit for headgear on the wig's " +
                          $"body slot ({ex.Message}); forwarding the wig as usual.", true, false);
            }

            if (headgearConflicts.Count > 0 &&
                _settings.GetWigHeadgearChoice(targetNpcFormKey) == WigHeadgearChoice.Omit)
            {
                // The user's stored answer for this NPC: keep the headgear, drop the wig. The wig
                // still comes off the skin below (as ForwardToOutfit always does); it is just not
                // added to the outfit, and no wearable wig armor is generated for it.
                omitWigFromOutfit = true;
                appendLog($"      Wig handling ({wigMode}): {npcIdentifier}'s wig is not added to outfit " +
                          $"'{headgearConflicts[0].OutfitLabel}', which holds " +
                          string.Join(" and ", headgearConflicts.Select(c => $"'{c.Headgear.Label}'").Distinct()) +
                          " on the same body slot (stored choice: omit the wig). The NPC keeps the headgear " +
                          "and has no wig.", false, false);
            }
        }

        // Pieces routed to the skin (union), added to the worn outfit, and pieces
        // that must NOT remain in a forwarded worn outfit (moved to skin, or
        // antler-removed).
        var skinPieces = new List<(FormKey Key, bool IsAntler)>();
        if (wigToSkin) skinPieces.AddRange(wigItems);
        if (antlerToSkin) skinPieces.AddRange(antlerItems);

        var outfitAddPieces = new List<(FormKey Key, bool IsAntler)>();
        if (wigToOutfit && !omitWigFromOutfit) outfitAddPieces.AddRange(wigItems);
        if (antlerToOutfit) outfitAddPieces.AddRange(antlerItems);

        var outfitStripPieces = new List<(FormKey Key, bool IsAntler)>();
        if (wigToSkin) outfitStripPieces.AddRange(wigItems);
        // ConvertToHeadParts: the wig becomes head parts (HeadPartWigConverter),
        // so it must NOT also be worn — strip it from any forwarded outfit.
        if (wigMode == WigHandlingMode.ConvertToHeadParts) outfitStripPieces.AddRange(wigItems);
        if (antlerToSkin || antlerRemove) outfitStripPieces.AddRange(antlerItems);
        // Antler ConvertToHeadParts: the antlers are now head parts, so they must not also be worn.
        if (antlerMode == AntlerHandlingMode.ConvertToHeadParts) outfitStripPieces.AddRange(antlerItems);

        // Source 2: ArmorAddons baked directly into the WornArmor that must come
        // OFF the WNAM duplicate — antler Remove strips the detected antler
        // ARMAs, and converter-superseded skin wigs (ConvertToHeadParts handed
        // their keys in via wnamConvertedWigStrips) are stripped so they don't
        // double-render against the baked shapes. Both compose on the one
        // shared duplicate. Converted-wig keys are intersected against the
        // resolved WNAM's actual armature list so a stale key can't poison the
        // duplicate reuse key.
        var wnamRemovals = new HashSet<FormKey>();
        if (antlerRemove && wnamGetter?.Armature != null)
        {
            foreach (var armaLink in wnamGetter.Armature)
            {
                if (armaLink != null && !armaLink.IsNull &&
                    appearanceModSetting.DetectedAntlerArmatures.Contains(armaLink.FormKey))
                {
                    wnamRemovals.Add(armaLink.FormKey);
                }
            }
        }

        if (wnamConvertedWigStrips is { Count: > 0 } && wnamGetter?.Armature != null)
        {
            foreach (var armaLink in wnamGetter.Armature)
            {
                if (armaLink != null && !armaLink.IsNull && wnamConvertedWigStrips.Contains(armaLink.FormKey))
                {
                    wnamRemovals.Add(armaLink.FormKey);
                }
            }
        }

        var result = new Result();

        // Skin-carried (WNAM) wigs under ForwardToOutfit: relocate each effective
        // wig ARMA (IsWigArmature — scan minus vetoes plus manual designations)
        // into the worn outfit via a minted wearable wig ARMO, and strip it from
        // the WNAM duplicate. (The list is empty in every other mode — see
        // DetermineRouting.) When the user chose to omit the wig for this NPC the
        // ARMA still comes off the skin, but nothing is minted or added.
        foreach (var arma in routing.SkinWigArmasForOutfit)
        {
            if (!omitWigFromOutfit)
            {
                FormKey mintedArmoKey = GetOrMintWigArmorForArma(arma, appearanceModSetting,
                    donorContextModKey, modFolderPaths, mergeInDependencyRecords, result,
                    npcIdentifier, appendLog);
                outfitAddPieces.Add((mintedArmoKey, false));
            }
            wnamRemovals.Add(arma.FormKey);
        }

        // Skin-carried (WNAM) wigs under ForwardToSkin: the ARMA is already in its end state, so
        // nothing is transferred and BuildSkinDuplicate never runs — but the clash it guards
        // against is still there. A skin-carried hair-slot wig does NOT suppress head-part hair
        // the way an equipped one does (see the comment in BuildSkinDuplicate), so the hair has to
        // come off here too, keyed on the wig set the skin ALREADY carries rather than on what
        // this run transferred. Idempotent with BuildSkinDuplicate's own call — both union into
        // the same sets.
        if (wigMode == WigHandlingMode.ForwardToSkin && wnamGetter?.Armature != null &&
            CollectWnamWigArmas(wnamGetter, donorNpc, appearanceModSetting, modFolderPaths,
                hairSlotOnly: true).Count > 0)
        {
            CollectHairRemoval(appearanceNpc, appearanceModSetting, modFolderPaths, result);
        }

        // 1) Skin duplicate — built when there are pieces to ADD (skinPieces) or
        //    ARMAs to REMOVE from the WornArmor (source 2: antler Remove and/or
        //    converted/relocated skin wigs).
        if (skinPieces.Count > 0 || wnamRemovals.Count > 0)
        {
            BuildSkinDuplicate(appearanceNpc, wnamKey, wnamGetter!, appearanceModSetting, donorContextModKey,
                modFolderPaths, mergeInDependencyRecords, wigMode, antlerMode, skinPieces,
                wnamRemovals, result, npcIdentifier, appendLog);
        }

        // Source 3: antler head parts baked into the FaceGen — Remove collects
        // them for record removal (no bald replacement) + FaceGen shape strip.
        if (antlerRemove)
        {
            CollectAntlerHeadPartRemoval(appearanceNpc, donorNpc, appearanceModSetting, donorContextModKey,
                modFolderPaths, mergeInDependencyRecords, result, appendLog);
        }

        // 2) Outfit forward — add pieces routed to the worn outfit (and strip
        //    skin/Remove pieces from that same duplicate).
        if (outfitAddPieces.Count > 0)
        {
            TryForwardToOutfit(targetNpcFormKey, donorNpc, appearanceModSetting, donorContextModKey,
                modFolderPaths, mergeInDependencyRecords, wigMode, antlerMode, outfitAddPieces,
                outfitStripPieces, result, npcIdentifier, appendLog, forwardTarget);
        }

        // The wig went into an outfit that holds headgear on the same slot, and the user did not
        // choose otherwise for this NPC: tell them, in the batched end-of-run report. Recorded
        // only once the outfit really was produced, so a failed duplication does not claim a
        // wig that was never added.
        if (headgearConflicts.Count > 0 && !omitWigFromOutfit && result.OutfitDuplicateKey != null)
        {
            ReportWigForwardedOntoHeadgear(headgearConflicts, forwardTarget, appearanceModSetting, npcIdentifier);
        }

        // 3) Include-Outfit strip of the forwarded DONOR outfit (only when step 2
        //    did not already produce an outfit duplicate). Removes the pieces that
        //    moved to skin / must be removed, keeping the rest of the outfit.
        if (result.OutfitDuplicateKey == null && includeOutfit && outfitStripPieces.Count > 0 &&
            donorOutfitGetter != null)
        {
            StripWigsFromForwardedOutfit(result, donorOutfitGetter, outfitStripPieces, wigMode, antlerMode,
                appearanceModSetting, donorContextModKey, modFolderPaths, mergeInDependencyRecords,
                npcIdentifier, appendLog);
        }

        // 4) Antler Remove requested but no forwarded outfit to strip: the load
        //    order owns the worn outfit and Remove cannot reach it. (The antler is
        //    still not forwarded, so it only shows if the worn outfit already
        //    carries it.)
        if (antlerRemove && antlerItems.Count > 0 && result.OutfitDuplicateKey == null && !includeOutfit)
        {
            appendLog($"      Antler handling (Remove): {npcIdentifier}'s worn outfit is not being forwarded " +
                      "(Include Outfit off), so the outfit antler cannot be stripped here — the load order owns " +
                      "the worn outfit. The antler is not forwarded, so it will only appear if that outfit already carries it.",
                false, false);
        }

        if (result.SkinDuplicateKey == null && result.OutfitDuplicateKey == null &&
            result.DonorHairHeadPartKeys.Count == 0 && result.DonorAntlerHeadPartKeys.Count == 0 &&
            result.FaceGenShapeNamesToStrip.Count == 0)
        {
            // FaceGenShapeNamesToStrip can be the ONLY work: an ExtraPart-only
            // antler designation strips a baked shape without any record edit.
            return null;
        }
        return result;
    }

    /// <summary>
    /// Builds (or reuses) the one shared WornArmor duplicate that carries the
    /// skin-forwarded pieces of BOTH classes and, for antler Remove, has the
    /// baked-in antler ArmorAddons (source 2) stripped. Populates
    /// <paramref name="result"/> with the skin key, merged records, and hair
    /// removal. The WNAM is already resolved (<paramref name="wnamGetter"/>) off the same
    /// <paramref name="appearanceNpc"/> whose head parts the hair removal reads.
    /// </summary>
    private void BuildSkinDuplicate(
        INpcGetter appearanceNpc,
        FormKey wnamKey,
        IArmorGetter wnamGetter,
        ModSetting appearanceModSetting,
        ModKey donorContextModKey,
        HashSet<string> modFolderPaths,
        bool mergeInDependencyRecords,
        WigHandlingMode wigMode,
        AntlerHandlingMode antlerMode,
        List<(FormKey Key, bool IsAntler)> skinPieces,
        HashSet<FormKey> wnamRemovals,
        Result result,
        string npcIdentifier,
        Action<string, bool, bool> appendLog)
    {
        // Whether any WIG-class skin piece actually transfers a hair-slot ARMA —
        // keyed on the wig class so a slot-42 antler never triggers hair removal,
        // and computed from the set (not what got appended) so the reuse path
        // reaches the same decision.
        bool transfersHairSlot = skinPieces.Any(w => !w.IsAntler &&
            ResolveFromModsOrWinner<IArmorGetter>(w.Key.ToLink<IArmorGetter>(),
                appearanceModSetting.CorrespondingModKeys, modFolderPaths) is { } armo &&
            WigDetector.GetForwardableArmatures(armo, false,
                    fk => ResolveFromModsOrWinner<IArmorAddonGetter>(fk.ToLink<IArmorAddonGetter>(),
                        appearanceModSetting.CorrespondingModKeys, modFolderPaths))
                .Any(link => ResolveFromModsOrWinner<IArmorAddonGetter>(
                                 link.FormKey.ToLink<IArmorAddonGetter>(),
                                 appearanceModSetting.CorrespondingModKeys, modFolderPaths)
                             ?.BodyTemplate?.FirstPersonFlags is { } flags &&
                             (flags & BipedObjectFlag.Hair) != 0));

        // Reuse key folds both modes, the added set, and the removed set — two
        // NPCs sharing the same WNAM + config + sets share the duplicate.
        string skinKey = ModePairTag(wigMode, antlerMode) + "|add:" + BuildWigSetId(skinPieces) +
                         "|rm:" + BuildKeySetId(wnamRemovals);
        lock (_lock)
        {
            if (_skinDuplicates.TryGetValue((wnamKey, skinKey), out var existing))
            {
                // Re-seed (a different set may have overwritten the mapping) and
                // re-collect hair removal (per-NPC — each NPC's own head parts).
                _recordHandler.SeedDuplicateMapping(wnamKey, existing);
                result.SkinDuplicateKey = existing;
                if (transfersHairSlot)
                {
                    CollectHairRemoval(appearanceNpc, appearanceModSetting, modFolderPaths, result);
                }
                return;
            }
        }

        if (!Auxilliary.TryDuplicateGenericRecordAsNew(wnamGetter, _environmentStateProvider.OutputMod,
                out dynamic? dupDyn, out string exceptionString) || dupDyn is not Armor dup)
        {
            appendLog($"      Wig handling ERROR for {npcIdentifier}: could not duplicate WNAM {wnamKey}: {exceptionString}",
                true, true);
            return;
        }

        // Keep the donor's EditorID (the duplicate IS the merged representation of
        // that WNAM — OutputValidator compares skins by resolved EditorID).
        dup.EditorID = wnamGetter.EditorID;

        result.SkinDuplicateKey = dup.FormKey;
        result.MergedRecords.Add(dup);

        int appended = AppendForwardableArmatures(dup.Armature, skinPieces, appearanceModSetting,
            modFolderPaths, out var appendedSlots);

        // The engine only dresses the biped slots the ARMO's own BOD2 declares —
        // ArmorAddons on slots outside the parent armor's mask are ignored at
        // runtime (user-verified in game: the wig/antlers never appear without
        // this). Widen the duplicate's slot mask to cover the transferred ARMAs.
        if (appendedSlots != 0)
        {
            dup.BodyTemplate ??= new BodyTemplate();
            dup.BodyTemplate.FirstPersonFlags |= appendedSlots;
        }

        // Source 2 (antler Remove ARMAs + converter-superseded / outfit-relocated
        // skin wig ARMAs): drop them from the duplicate's Armature. The BOD2 mask
        // is left as-is — removing addons just gives the engine fewer to dress;
        // narrowing the mask is unnecessary.
        int removedArmas = 0;
        if (wnamRemovals.Count > 0)
        {
            removedArmas = dup.Armature.RemoveAll(a => a != null && wnamRemovals.Contains(a.FormKey));
        }

        // A skin-carried hair-slot wig does NOT suppress the NPC's head part hair
        // the way an equipped one does (user-verified in game: both meshes render
        // and clash), so when a hair-slot piece is transferred, collect the NPC's
        // Hair-type head parts for removal — from the record (FinalizeNpcRecord)
        // and from the baked FaceGen NIF (stripped post asset-copy). Antler-only
        // forwarding transfers no hair slot and keeps the real hair. The
        // already-skin-carried case is handled by Apply's own call (nothing transfers
        // there, so this branch never sees it).
        if (transfersHairSlot)
        {
            CollectHairRemoval(appearanceNpc, appearanceModSetting, modFolderPaths, result);
        }

        _recordHandler.RecordMergedRecordOrigin(wnamKey, dup.FormKey, wnamGetter.EditorID);
        RecordProvenanceDiag.RecordMergedAsNew(wnamKey, wnamGetter.EditorID, "Armor", dup.FormKey, null);

        // Seed BEFORE the merge walkers run: the original WNAM is never duplicated,
        // and every reference to it redirects to this duplicate.
        _recordHandler.SeedDuplicateMapping(wnamKey, dup.FormKey);
        lock (_lock) { _skinDuplicates[(wnamKey, skinKey)] = dup.FormKey; }

        if (mergeInDependencyRecords)
        {
            List<string> exceptions = new();
            var merged = _recordHandler.DuplicateFromOnlyReferencedGetters(
                _environmentStateProvider.OutputMod, dup, appearanceModSetting.CorrespondingModKeys,
                donorContextModKey, onlySubRecords: true, appearanceModSetting.HandleInjectedRecords,
                modFolderPaths, ref exceptions);
            result.MergedRecords.AddRange(merged);
            if (exceptions.Any())
            {
                appendLog("Exceptions during wig skin-forwarding merge for " + npcIdentifier + ":" +
                          Environment.NewLine + string.Join(Environment.NewLine, exceptions), true, false);
            }
        }

        string addPart = appended > 0 ? $"transferred {appended} wig/antler ArmorAddon(s)" : "no ArmorAddons transferred";
        string rmPart = removedArmas > 0 ? $", stripped {removedArmas} baked-in ArmorAddon(s)" : "";
        appendLog($"      Wig/antler handling (skin): duplicated WNAM {wnamKey} as {dup.FormKey} — {addPart}{rmPart}.",
            false, false);
    }

    /// <summary>
    /// Adds <paramref name="addPieces"/> (ForwardToOutfit pieces of either class)
    /// to a duplicate of the outfit the NPC actually wears in game, and removes
    /// <paramref name="stripPieces"/> (pieces moved to skin, or antler-removed)
    /// from that same duplicate. Populates <paramref name="result"/>.
    /// </summary>
    private void TryForwardToOutfit(
        FormKey targetNpcFormKey,
        INpcGetter donorNpc,
        ModSetting appearanceModSetting,
        ModKey donorContextModKey,
        HashSet<string> modFolderPaths,
        bool mergeInDependencyRecords,
        WigHandlingMode wigMode,
        AntlerHandlingMode antlerMode,
        List<(FormKey Key, bool IsAntler)> addPieces,
        List<(FormKey Key, bool IsAntler)> stripPieces,
        Result result,
        string npcIdentifier,
        Action<string, bool, bool> appendLog,
        ForwardTarget? resolvedTarget = null)
    {
        // The outfit the NPC will actually wear in game absent forwarding (see
        // ResolveForwardTarget). Apply hands it in when it already resolved it for the
        // headgear test, so one NPC is never resolved twice.
        var target = resolvedTarget ??
                     ResolveForwardTarget(targetNpcFormKey, donorNpc, appearanceModSetting, modFolderPaths);
        var display = target.Display;

        // Recorded before any early return so the Patcher sees it on the duplicate-
        // reuse path too (the contest is per-NPC; the duplicate is shared).
        result.OutfitContest = display.Contest;

        IOutfitGetter? effectiveOutfit = target.EffectiveOutfit;

        var stripKeys = stripPieces.Select(s => s.Key).ToHashSet();

        // Already correct (contains every add piece AND none of the strip pieces):
        // nothing to do.
        if (effectiveOutfit?.Items != null)
        {
            var itemKeys = effectiveOutfit.Items.Where(i => i != null && !i.IsNull)
                .Select(i => i.FormKey).ToHashSet();
            if (addPieces.All(w => itemKeys.Contains(w.Key)) && !itemKeys.Overlaps(stripKeys))
            {
                return;
            }
        }

        string setId = ModePairTag(wigMode, antlerMode) + "|add:" + BuildWigSetId(addPieces) +
                       "|strip:" + BuildKeySetId(stripKeys);
        FormKey sourceKey = display.OutfitFormKey ?? FormKey.Null;
        lock (_lock)
        {
            if (_outfitDuplicates.TryGetValue((sourceKey, setId), out var existing))
            {
                result.OutfitDuplicateKey = existing;
                return;
            }
        }

        Outfit dupOutfit;
        if (effectiveOutfit != null)
        {
            if (!Auxilliary.TryDuplicateGenericRecordAsNew(effectiveOutfit, _environmentStateProvider.OutputMod,
                    out dynamic? dupDyn, out string exceptionString) || dupDyn is not Outfit dup)
            {
                appendLog($"      Wig handling ERROR for {npcIdentifier}: could not duplicate outfit {display.OutfitFormKey}: {exceptionString}",
                    true, true);
                return;
            }

            dupOutfit = dup;
            dupOutfit.EditorID = effectiveOutfit.EditorID;
            _recordHandler.RecordMergedRecordOrigin(effectiveOutfit.FormKey, dupOutfit.FormKey, effectiveOutfit.EditorID);
            RecordProvenanceDiag.RecordMergedAsNew(effectiveOutfit.FormKey, effectiveOutfit.EditorID, "Outfit",
                dupOutfit.FormKey, null);
        }
        else
        {
            // No outfit anywhere in the stack: author a minimal wig/antler-only
            // outfit so the forwarded piece still shows in game.
            dupOutfit = _environmentStateProvider.OutputMod.Outfits.AddNew();
            dupOutfit.EditorID = "NPC2_WigOutfit_" + (donorNpc.EditorID ?? donorNpc.FormKey.ToString().Replace(":", "_"));
            RecordProvenanceDiag.RecordGenerated(dupOutfit.FormKey, dupOutfit.EditorID, "Outfit");
        }

        var items = dupOutfit.Items ??= new ExtendedList<IFormLinkGetter<IOutfitTargetGetter>>();
        var existingItems = items.Where(i => i != null && !i.IsNull).Select(i => i.FormKey).ToHashSet();
        foreach (var (addKey, _) in addPieces)
        {
            if (existingItems.Add(addKey))
            {
                items.Add(addKey.ToLink<IOutfitTargetGetter>());
            }
        }

        int stripped = stripKeys.Count > 0 ? items.RemoveAll(l => l != null && stripKeys.Contains(l.FormKey)) : 0;

        result.OutfitDuplicateKey = dupOutfit.FormKey;
        result.MergedRecords.Add(dupOutfit);
        lock (_lock) { _outfitDuplicates[(sourceKey, setId)] = dupOutfit.FormKey; }

        // Merge the donor-side chain (the forwarded ARMO + its armatures/textures —
        // and, for a mod-scoped source outfit, its other donor items). Items owned
        // by other load-order plugins are left as-is and become masters, matching
        // how the winning outfit's contents behave everywhere else. Deliberately NO
        // SeedDuplicateMapping for the source outfit: other NPCs sharing it must not
        // be redirected to this duplicate.
        if (mergeInDependencyRecords)
        {
            List<string> exceptions = new();
            var merged = _recordHandler.DuplicateFromOnlyReferencedGetters(
                _environmentStateProvider.OutputMod, dupOutfit, appearanceModSetting.CorrespondingModKeys,
                donorContextModKey, onlySubRecords: true, appearanceModSetting.HandleInjectedRecords,
                modFolderPaths, ref exceptions);
            result.MergedRecords.AddRange(merged);
            if (exceptions.Any())
            {
                appendLog("Exceptions during wig outfit-forwarding merge for " + npcIdentifier + ":" +
                          Environment.NewLine + string.Join(Environment.NewLine, exceptions), true, false);
            }
        }

        string stripNote = stripped > 0 ? $", stripped {stripped} skin/removed item(s)" : "";
        appendLog($"      Wig/antler handling (ForwardToOutfit): duplicated outfit " +
                  $"{(display.OutfitFormKey?.ToString() ?? "(none — authored new)")} as {dupOutfit.FormKey} " +
                  $"and added {addPieces.Count} wig/antler armor(s){stripNote} " +
                  $"(effective outfit source: {display.Source}{(display.SourceDetail != null ? ", " + display.SourceDetail : "")}).",
            false, false);

        // A record-level DefaultOutfit assignment does not survive a runtime
        // distributor. The duplicate is republished through the contesting
        // distributor(s) after the plugin is written (ForwardedOutfitDistributor);
        // this line just names them at the point of duplication.
        if (display.Contest.Any)
        {
            var who = new List<string>();
            if (display.Contest.SkyPatcher) who.Add($"SkyPatcher ({display.Contest.SkyPatcherDetail})");
            if (display.Contest.Spid) who.Add($"SPID ({display.Contest.SpidDetail})");
            appendLog($"      Note: {npcIdentifier}'s outfit is also distributed at runtime by " +
                      string.Join(" and ", who) + " — the forwarded outfit must be republished there to stick.",
                false, false);
        }
    }

    /// <summary>
    /// ForwardToSkin companion for Include Outfit: duplicates the donor's
    /// outfit (its mod-scoped WINNING content — including the case where the
    /// mod only OVERRIDES a foundation outfit record) with the forwarded
    /// wig/antler items removed, and hands the duplicate back on
    /// <paramref name="result"/> so <see cref="Result.ApplyLinksTo"/> assigns
    /// it. Duplicate-and-strip rather than an in-place override edit: other
    /// NPCs sharing the original outfit keep their wig. Also has the welcome
    /// side effect of carrying the mod's outfit content into the output, so
    /// the assignment no longer depends on the (soon-disabled) appearance
    /// plugin winning the outfit record in the load order.
    /// </summary>
    private void StripWigsFromForwardedOutfit(
        Result result,
        IOutfitGetter donorOutfit,
        List<(FormKey Key, bool IsAntler)> stripPieces,
        WigHandlingMode wigMode,
        AntlerHandlingMode antlerMode,
        ModSetting appearanceModSetting,
        ModKey donorContextModKey,
        HashSet<string> modFolderPaths,
        bool mergeInDependencyRecords,
        string npcIdentifier,
        Action<string, bool, bool> appendLog)
    {
        string wigSetId = "strip:" + ModePairTag(wigMode, antlerMode) + ":" + BuildWigSetId(stripPieces);
        lock (_lock)
        {
            if (_outfitDuplicates.TryGetValue((donorOutfit.FormKey, wigSetId), out var existing))
            {
                result.OutfitDuplicateKey = existing;
                return;
            }
        }

        if (!Auxilliary.TryDuplicateGenericRecordAsNew(donorOutfit, _environmentStateProvider.OutputMod,
                out dynamic? dupDyn, out string exceptionString) || dupDyn is not Outfit dup)
        {
            appendLog($"      Wig handling ERROR for {npcIdentifier}: could not duplicate forwarded outfit " +
                      $"{donorOutfit.FormKey} for wig removal: {exceptionString}", true, true);
            return;
        }

        dup.EditorID = donorOutfit.EditorID;
        var removeKeys = stripPieces.Select(w => w.Key).ToHashSet();
        int removed = dup.Items?.RemoveAll(l => l != null && removeKeys.Contains(l.FormKey)) ?? 0;

        _recordHandler.RecordMergedRecordOrigin(donorOutfit.FormKey, dup.FormKey, donorOutfit.EditorID);
        RecordProvenanceDiag.RecordMergedAsNew(donorOutfit.FormKey, donorOutfit.EditorID, "Outfit",
            dup.FormKey, null);

        result.OutfitDuplicateKey = dup.FormKey;
        result.MergedRecords.Add(dup);
        lock (_lock) { _outfitDuplicates[(donorOutfit.FormKey, wigSetId)] = dup.FormKey; }

        if (mergeInDependencyRecords)
        {
            List<string> exceptions = new();
            var merged = _recordHandler.DuplicateFromOnlyReferencedGetters(
                _environmentStateProvider.OutputMod, dup, appearanceModSetting.CorrespondingModKeys,
                donorContextModKey, onlySubRecords: true, appearanceModSetting.HandleInjectedRecords,
                modFolderPaths, ref exceptions);
            result.MergedRecords.AddRange(merged);
            if (exceptions.Any())
            {
                appendLog("Exceptions during wig outfit-strip merge for " + npcIdentifier + ":" +
                          Environment.NewLine + string.Join(Environment.NewLine, exceptions), true, false);
            }
        }

        appendLog($"      Wig/antler handling: duplicated forwarded outfit {donorOutfit.FormKey} " +
                  $"as {dup.FormKey} with {removed} wig/antler item(s) removed (moved to skin, or antler Remove).",
            false, false);
    }

    /// <summary>The effective wig ArmorAddons (<see cref="Settings.IsWigArmature"/>) carried
    /// directly in <paramref name="wnamGetter"/> — the skin the output record will wear.
    /// <paramref name="hairSlotOnly"/> narrows to pieces that actually occupy the hair slot,
    /// matching <see cref="BuildSkinDuplicate"/>'s <c>transfersHairSlot</c> test exactly, so the
    /// transfer path and the already-carried path cannot answer differently for one NPC; without
    /// it a circlet-slot piece would bald the NPC. <paramref name="donorNpc"/> supplies only the
    /// manual-designation scope key.</summary>
    private List<IArmorAddonGetter> CollectWnamWigArmas(IArmorGetter wnamGetter, INpcGetter donorNpc,
        ModSetting appearanceModSetting, HashSet<string> modFolderPaths, bool hairSlotOnly)
    {
        // The hair-slot narrowing tests BipedObjectFlag.Hair (31) alone, NOT WigDetector.HairSlots
        // (31|41). That is deliberate and load-bearing: it has to give the same answer as
        // BuildSkinDuplicate's transfersHairSlot, which is also Hair-only. Widening it here would
        // let a LongHair-only piece drive hair removal down one path and not the other.
        return WigDetector.EffectiveWnamWigArmatures(
            wnamGetter,
            link => ResolveFromModsOrWinner<IArmorAddonGetter>(
                link.FormKey.ToLink<IArmorAddonGetter>(),
                appearanceModSetting.CorrespondingModKeys, modFolderPaths),
            arma => _settings.IsWigArmature(appearanceModSetting, arma.FormKey, arma.EditorID,
                donorNpc.FormKey),
            !hairSlotOnly
                ? null
                : arma => arma.BodyTemplate?.FirstPersonFlags is { } flags &&
                          (flags & BipedObjectFlag.Hair) != 0)
            .ToList();
    }

    /// <summary>Collects the Hair-type head parts of <paramref name="appearanceNpc"/> — the record
    /// whose HeadParts the OUTPUT will carry, so the terminus's under a flatten — into
    /// <paramref name="result"/>: record keys for the NPC-record removal, and
    /// shape names (the head parts' EditorIDs plus their ExtraParts' EditorIDs,
    /// e.g. hairlines — baked FaceGen shapes are named after them) for the
    /// FaceGen NIF strip.
    ///
    /// <para>Hair that bears no baked geometry (see
    /// <see cref="FaceGenConsistencyAnalyzer.BearsBakedGeometry"/>) is skipped and flagged via
    /// <see cref="Result.RetainedModelessHair"/> instead. A mod that already parks its wig on the
    /// skin pairs it with a modeless bald placeholder, which is exactly what our removal would
    /// replace it with — the swap renders identically, strips nothing (one bogus
    /// "no shape named [...] found" warning per NPC), and reads as an appearance mismatch to the
    /// validator. Nothing to clash, nothing to strip, nothing to remove.</para></summary>
    private void CollectHairRemoval(INpcGetter appearanceNpc, ModSetting appearanceModSetting,
        HashSet<string> modFolderPaths, Result result)
    {
        foreach (var hpLink in appearanceNpc.HeadParts)
        {
            if (hpLink == null || hpLink.IsNull) continue;
            var hpRec = ResolveFromModsOrWinner<IHeadPartGetter>(hpLink,
                appearanceModSetting.CorrespondingModKeys, modFolderPaths);
            if (hpRec?.Type != HeadPart.TypeEnum.Hair) continue;

            // Geometry may live on the part itself OR on an ExtraPart (a modeless parent
            // owning a modeled hairline still renders), so ask for the shape names first and
            // let an empty answer stand for "renders nothing".
            var shapeNames = CollectBakedShapeNames(hpRec, appearanceModSetting, modFolderPaths);
            if (shapeNames.Count == 0)
            {
                result.RetainedModelessHair = true;
                continue;
            }

            result.DonorHairHeadPartKeys.Add(hpLink.FormKey);
            result.FaceGenShapeNamesToStrip.UnionWith(shapeNames);
        }
    }

    /// <summary>Collects the donor NPC's antler baked shapes (source 3) into
    /// <paramref name="result"/> for removal, at per-shape granularity. A baked
    /// shape qualifies when the whole head part was keyword-detected OR the user
    /// manually designated that specific shape's EditorID for this mod+NPC under
    /// the current scope. Two cases:
    /// <list type="bullet">
    /// <item>The head part's OWN shape (main) qualifies → strip the baked shape
    /// AND remove the head part from the NPC record (a top-level head part).</item>
    /// <item>An ExtraPart shape qualifies → strip the baked NIF geometry only; no
    /// record edit is needed (the ExtraPart still hangs off the head part but its
    /// shape is gone from the shipped FaceGen NIF).</item>
    /// </list>
    /// Called only when the effective antler mode is Remove.
    ///
    /// <para>Head parts are Traits-governed, so the walk is over the record whose HeadParts the
    /// output carries (<paramref name="appearanceNpc"/> — the terminus under a flatten). The
    /// manual-designation scope key stays keyed to <paramref name="donorNpc"/>, the NPC the user
    /// designated against in the UI.</para></summary>
    private void CollectAntlerHeadPartRemoval(INpcGetter appearanceNpc, INpcGetter donorNpc,
        ModSetting appearanceModSetting,
        ModKey donorContextModKey, HashSet<string> modFolderPaths, bool mergeInDependencyRecords,
        Result result, Action<string, bool, bool> appendLog)
    {
        foreach (var hpLink in appearanceNpc.HeadParts)
        {
            if (hpLink == null || hpLink.IsNull) continue;
            var hpRec = ResolveFromModsOrWinner<IHeadPartGetter>(hpLink,
                appearanceModSetting.CorrespondingModKeys, modFolderPaths);
            if (hpRec == null) continue;

            // Whole head part is an antler (keyword-detected, or the user designated
            // its own EditorID = "remove the whole head part"): drop it from the NPC
            // record and strip its own shape plus every ExtraPart shape from the NIF.
            // No per-ExtraPart record edit is needed — the head-part reference is gone.
            bool groupAuto = appearanceModSetting.DetectedAntlerHeadParts.Contains(hpLink.FormKey);
            bool mainRemoved = groupAuto ||
                _settings.IsManualAntlerHeadPart(hpRec.EditorID, appearanceModSetting.DisplayName, donorNpc.FormKey);
            IHeadPartGetter? ResolveHeadPart(IFormLinkGetter<IHeadPartGetter> link) =>
                ResolveFromModsOrWinner<IHeadPartGetter>(link, appearanceModSetting.CorrespondingModKeys, modFolderPaths);

            if (mainRemoved)
            {
                // The record removal is unconditional (the user/keyword scan designated this head
                // part, so it goes), but only the geometry-bearing parts name a shape in the NIF:
                // its own and those of every ExtraPart below it, however deep they nest.
                result.DonorAntlerHeadPartKeys.Add(hpLink.FormKey);
                result.FaceGenShapeNamesToStrip.UnionWith(AntlerHeadPartWalk.CollectShapeNamesDeep(
                    hpRec, ResolveHeadPart, FaceGenConsistencyAnalyzer.BearsBakedGeometry));
                continue;
            }

            // Head part kept. An antler ExtraPart below it (detected by the scan, or designated by
            // the user), at any depth, is stripped from the baked NIF AND removed from its parent
            // head-part RECORD — leaving the ExtraPart in the record while its baked shape is gone
            // dark-faces the NPC (engine validates the ExtraParts structure against the FaceGen).
            // The two stay coupled: an antler ExtraPart with no shape to strip is left alone, so
            // the record/NIF pair is never moved OUT of agreement. Owner's ruling 2026-11-27: the
            // detected extra parts are taken as well, and the walk follows nested extra parts.
            var plan = AntlerHeadPartWalk.PlanKeptHeadPart(hpRec, ResolveHeadPart,
                extra => appearanceModSetting.DetectedAntlerHeadParts.Contains(extra.FormKey) ||
                         _settings.IsManualAntlerHeadPart(extra.EditorID, appearanceModSetting.DisplayName,
                             donorNpc.FormKey),
                FaceGenConsistencyAnalyzer.BearsBakedGeometry,
                result.FaceGenShapeNamesToStrip);
            if (plan != null)
            {
                StripAntlerExtraPartsFromParentHeadPart(plan, donorNpc, appearanceModSetting,
                    donorContextModKey, modFolderPaths, mergeInDependencyRecords, result, appendLog);
            }
        }
    }

    /// <summary>Resolves a head part's ExtraPart links through the mod scope (skips
    /// null/unresolvable links). The baked FaceGen shapes are named after these
    /// records' EditorIDs.</summary>
    private IEnumerable<IHeadPartGetter> ResolveExtraParts(IHeadPartGetter hpRec,
        ModSetting appearanceModSetting, HashSet<string> modFolderPaths)
    {
        if (hpRec.ExtraParts == null) yield break;
        foreach (var extraLink in hpRec.ExtraParts)
        {
            if (extraLink == null || extraLink.IsNull) continue;
            var extraRec = ResolveFromModsOrWinner<IHeadPartGetter>(extraLink,
                appearanceModSetting.CorrespondingModKeys, modFolderPaths);
            if (extraRec != null) yield return extraRec;
        }
    }

    /// <summary>Removes the designated antler ExtraPart link(s) from the parent head
    /// part's RECORD (the baked NIF shapes are stripped separately) so the record's
    /// ExtraParts match the stripped FaceGen. Two mechanisms by
    /// <see cref="Settings.ManualAntlerBlockScope"/>:
    /// <list type="bullet">
    /// <item><b>AllNpcs / SameMod</b>: duplicate the parent head part once (minus the
    /// ExtraParts), keep its EditorID, and <c>SeedDuplicateMapping</c> so the merge
    /// walker redirects EVERY referencing NPC to the stripped copy — the "usual"
    /// merge algorithm, exactly like the +Wig WNAM.</item>
    /// <item><b>SpecificNpc</b>: make a per-NPC duplicate and record an
    /// <see cref="Result.AntlerHeadPartRepoints"/> entry so only THIS NPC is repointed
    /// (in <see cref="FinalizeNpcRecord"/>), leaving other NPCs' antlers intact.</item>
    /// </list></summary>
    private void StripAntlerExtraPartsFromParentHeadPart(AntlerHeadPartWalk.KeptHeadPartPlan plan,
        INpcGetter donorNpc, ModSetting appearanceModSetting, ModKey donorContextModKey,
        HashSet<string> modFolderPaths, bool mergeInDependencyRecords, Result result,
        Action<string, bool, bool> appendLog)
    {
        var parentHp = plan.Record;
        bool perNpc = _settings.ManualAntlerBlockScope == AntlerBlockScope.SpecificNpc;
        string cacheKey = BuildAntlerPlanId(plan) + (perNpc ? "|npc:" + donorNpc.FormKey : "|shared");

        FormKey dupKey = FormKey.Null;
        lock (_lock)
        {
            if (_antlerHeadPartDuplicates.TryGetValue(cacheKey, out var existing)) dupKey = existing;
        }

        if (dupKey.IsNull)
        {
            var dup = DuplicateHeadPartPerPlan(plan, cacheKey, perNpc ? "|npc:" + donorNpc.FormKey : "|shared",
                donorNpc, appearanceModSetting, donorContextModKey, modFolderPaths, mergeInDependencyRecords,
                result, appendLog, out int removed);
            if (dup == null) return;
            dupKey = dup.FormKey;

            appendLog($"      Antler handling: duplicated head part '{parentHp.EditorID}' {parentHp.FormKey} " +
                      $"as {dupKey} minus {removed} baked antler ExtraPart(s) — the head part stays, its antler " +
                      $"shape is stripped from the record and the NIF ({(perNpc ? "this NPC only" : "shared across NPCs")}).",
                false, false);
        }

        if (perNpc)
        {
            // Isolate to THIS NPC: FinalizeNpcRecord repoints its head-part reference
            // to the duplicate (no global seed — other NPCs keep their antlers).
            result.AntlerHeadPartRepoints[parentHp.FormKey] = dupKey;
        }
        else
        {
            // AllNpcs / SameMod: redirect every reference to the parent head part to
            // the stripped duplicate via the merge walker (re-seed on cache reuse — a
            // later batch record may have overwritten the mapping).
            _recordHandler.SeedDuplicateMapping(parentHp.FormKey, dupKey);
        }
    }

    /// <summary>A stable id of what <paramref name="plan"/> changes: the head part, the antler
    /// extra parts dropped from it, and, recursively, what changes under each extra part that
    /// stays. Two NPCs with the same plan share one duplicate (per scope).</summary>
    private static string BuildAntlerPlanId(AntlerHeadPartWalk.KeptHeadPartPlan plan)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(plan.Record.FormKey).Append('|').Append(BuildKeySetId(plan.RemovedExtraParts));
        foreach (var (key, child) in plan.ChangedExtraParts.OrderBy(kv => kv.Key.ToString(), StringComparer.Ordinal))
        {
            sb.Append("|>").Append(key).Append('(').Append(BuildAntlerPlanId(child)).Append(')');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Writes the copy of <paramref name="plan"/>'s head part that the plan asks for: its EditorID
    /// kept (the baked shape is named after it, and OutputValidator compares head parts by resolved
    /// EditorID), the antler extra parts dropped, and each extra part with an antler below it
    /// replaced by a copy made the same way. Only the top copy is seeded or repointed (by the
    /// caller); a nested copy is reached through its parent's copy alone. Null when a record
    /// cannot be duplicated (logged).
    /// </summary>
    private HeadPart? DuplicateHeadPartPerPlan(AntlerHeadPartWalk.KeptHeadPartPlan plan, string cacheKey,
        string scopeSuffix, INpcGetter donorNpc, ModSetting appearanceModSetting, ModKey donorContextModKey,
        HashSet<string> modFolderPaths, bool mergeInDependencyRecords, Result result,
        Action<string, bool, bool> appendLog, out int removed)
    {
        removed = 0;
        var source = plan.Record;

        // The copies of the extra parts that change, made first so this copy can link them.
        var replacements = new Dictionary<FormKey, FormKey>();
        foreach (var (childKey, childPlan) in plan.ChangedExtraParts)
        {
            string childCacheKey = BuildAntlerPlanId(childPlan) + scopeSuffix;
            FormKey childDupKey = FormKey.Null;
            lock (_lock)
            {
                if (_antlerHeadPartDuplicates.TryGetValue(childCacheKey, out var existing)) childDupKey = existing;
            }
            if (childDupKey.IsNull)
            {
                var childDup = DuplicateHeadPartPerPlan(childPlan, childCacheKey, scopeSuffix, donorNpc,
                    appearanceModSetting, donorContextModKey, modFolderPaths, mergeInDependencyRecords, result,
                    appendLog, out _);
                if (childDup == null) return null;
                childDupKey = childDup.FormKey;
            }
            replacements[childKey] = childDupKey;
        }

        if (!Auxilliary.TryDuplicateGenericRecordAsNew(source, _environmentStateProvider.OutputMod,
                out dynamic? dupDyn, out string err) || dupDyn is not HeadPart dup)
        {
            appendLog($"      Antler handling ERROR: could not duplicate head part '{source.EditorID}' " +
                      $"{source.FormKey} to strip its antler ExtraPart(s): {err}", true, true);
            return null;
        }

        dup.EditorID = source.EditorID;
        removed = dup.ExtraParts.RemoveAll(l => l != null && plan.RemovedExtraParts.Contains(l.FormKey));
        for (int i = 0; i < dup.ExtraParts.Count; i++)
        {
            var link = dup.ExtraParts[i];
            if (link != null && replacements.TryGetValue(link.FormKey, out var replacement))
            {
                dup.ExtraParts[i] = replacement.ToLink<IHeadPartGetter>();
            }
        }

        _recordHandler.RecordMergedRecordOrigin(source.FormKey, dup.FormKey, source.EditorID);
        RecordProvenanceDiag.RecordMergedAsNew(source.FormKey, source.EditorID, "HeadPart", dup.FormKey, null);
        result.MergedRecords.Add(dup);
        lock (_lock) { _antlerHeadPartDuplicates[cacheKey] = dup.FormKey; }

        if (mergeInDependencyRecords)
        {
            List<string> exceptions = new();
            var merged = _recordHandler.DuplicateFromOnlyReferencedGetters(
                _environmentStateProvider.OutputMod, dup, appearanceModSetting.CorrespondingModKeys,
                donorContextModKey, onlySubRecords: true, appearanceModSetting.HandleInjectedRecords,
                modFolderPaths, ref exceptions);
            result.MergedRecords.AddRange(merged);
            if (exceptions.Any())
            {
                appendLog("Exceptions during antler ExtraPart head-part strip merge for " +
                          Auxilliary.GetLogString(donorNpc, _settings.LocalizationLanguage) + ":" +
                          Environment.NewLine + string.Join(Environment.NewLine, exceptions), true, false);
            }
        }

        return dup;
    }

    /// <summary>The FaceGen shape names a head part actually contributes: its own EditorID plus
    /// its ExtraParts' (baked shapes are named after the head part EditorIDs), restricted to the
    /// parts that bear geometry. A modeless part has no shape in the mesh, so naming it in a
    /// strip list can only produce a "not found" warning about a shape that was never there —
    /// and an EMPTY result is the signal that the head part renders nothing at all.
    /// Parent and ExtraParts are tested independently: either can be the modeless one.</summary>
    private List<string> CollectBakedShapeNames(IHeadPartGetter hpRec, ModSetting appearanceModSetting,
        HashSet<string> modFolderPaths)
    {
        var names = new List<string>();
        if (!string.IsNullOrEmpty(hpRec.EditorID) && FaceGenConsistencyAnalyzer.BearsBakedGeometry(hpRec))
        {
            names.Add(hpRec.EditorID);
        }

        foreach (var extraRec in ResolveExtraParts(hpRec, appearanceModSetting, modFolderPaths))
        {
            if (!string.IsNullOrEmpty(extraRec.EditorID) &&
                FaceGenConsistencyAnalyzer.BearsBakedGeometry(extraRec))
            {
                names.Add(extraRec.EditorID);
            }
        }

        return names;
    }

    /// <summary>Appends the forwardable ArmorAddons of each applicable wig
    /// (hair-slot ARMAs; ALL ARMAs for antlers) to <paramref name="armature"/>,
    /// skipping ones already present. Returns the number appended;
    /// <paramref name="appendedSlots"/> is the union of the appended ARMAs'
    /// biped slots, which the caller must fold into the parent armor's BOD2
    /// mask (the engine ignores addons on slots the armor doesn't declare).</summary>
    private int AppendForwardableArmatures(
        ExtendedList<IFormLinkGetter<IArmorAddonGetter>> armature,
        List<(FormKey Key, bool IsAntler)> applicableWigs,
        ModSetting appearanceModSetting,
        HashSet<string> modFolderPaths,
        out BipedObjectFlag appendedSlots)
    {
        var present = armature.Where(a => a != null && !a.IsNull).Select(a => a.FormKey).ToHashSet();
        int appended = 0;
        appendedSlots = 0;
        foreach (var (wigKey, isAntler) in applicableWigs)
        {
            var armo = ResolveFromModsOrWinner<IArmorGetter>(wigKey.ToLink<IArmorGetter>(),
                appearanceModSetting.CorrespondingModKeys, modFolderPaths);
            if (armo == null) continue;

            IArmorAddonGetter? ResolveArma(FormKey fk) =>
                ResolveFromModsOrWinner<IArmorAddonGetter>(fk.ToLink<IArmorAddonGetter>(),
                    appearanceModSetting.CorrespondingModKeys, modFolderPaths);

            foreach (var armaLink in WigDetector.GetForwardableArmatures(armo, isAntler, ResolveArma))
            {
                if (present.Add(armaLink.FormKey))
                {
                    armature.Add(armaLink.FormKey.ToLink<IArmorAddonGetter>());
                    appended++;
                    var arma = ResolveArma(armaLink.FormKey);
                    if (arma?.BodyTemplate != null)
                    {
                        appendedSlots |= arma.BodyTemplate.FirstPersonFlags;
                    }
                }
            }
        }

        return appended;
    }

    private static string BuildWigSetId(List<(FormKey Key, bool IsAntler)> applicableWigs)
        => string.Join("|", applicableWigs.Select(w => w.Key.ToString()).OrderBy(s => s, StringComparer.Ordinal));

    private static string BuildKeySetId(IEnumerable<FormKey> keys)
        => string.Join("|", keys.Select(k => k.ToString()).OrderBy(s => s, StringComparer.Ordinal));

    /// <summary>Per-batch cache disambiguator: folds both class modes into the
    /// reuse key so duplicates never collide across different mode configs (the
    /// modes are per-mod and constant within a batch, but this keeps the keys
    /// self-describing and collision-proof).</summary>
    private static string ModePairTag(WigHandlingMode wig, AntlerHandlingMode antler)
        => (int)wig + "." + (int)antler;

    /// <summary>Resolves a record from the appearance mod's own plugins first
    /// (mod-scoped, matching where donor data actually comes from), falling
    /// back to the load-order winner for records the mod inherits from masters
    /// (e.g. a vanilla WNAM).</summary>
    private TGetter? ResolveFromModsOrWinner<TGetter>(IFormLinkGetter link, IEnumerable<ModKey> modKeys,
        HashSet<string> modFolderPaths)
        where TGetter : class, IMajorRecordGetter
    {
        if (link.IsNull) return null;
        if (_recordHandler.TryGetRecordFromMods(link, modKeys, modFolderPaths,
                RecordHandler.RecordLookupFallBack.None, out var record) && record is TGetter typed)
        {
            return typed;
        }

        return ResolveWinner<TGetter>(link.FormKey);
    }

    private TGetter? ResolveWinner<TGetter>(FormKey formKey)
        where TGetter : class, IMajorRecordGetter
    {
        var linkCache = _environmentStateProvider.LinkCache;
        if (linkCache == null || formKey.IsNull) return null;
        return linkCache.TryResolve<TGetter>(formKey, out var winner) ? winner : null;
    }
}
