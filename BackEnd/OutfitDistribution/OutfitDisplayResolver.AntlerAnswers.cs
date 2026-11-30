using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;

// Per-NPC antler mode with the user's stored runtime-outfit answer (RuntimeOutfitAntlerChoice):
// the antler counterpart of OutfitDisplayResolver.WigAnswers.cs.
public partial class OutfitDisplayResolver
{
    /// <summary>
    /// The antler mode that applies to ONE NPC: the mod's effective mode
    /// (<see cref="Settings.GetEffectiveAntlerMode"/>), replaced by a stored
    /// <see cref="RuntimeOutfitAntlerChoice.ForwardToSkin"/> or
    /// <see cref="RuntimeOutfitAntlerChoice.ConvertToHeadParts"/> while the mod's mode is Leave
    /// As Is, the output mode can handle antlers, and <see cref="FindRuntimeOutfitAntlerLoss"/>
    /// still finds the loss. An answer whose loss is gone is ignored (the pre-run scan removes
    /// it). The patcher, the previews, the mugshot stamps and the output validator all ask this,
    /// so they cannot disagree about one NPC. Costs one dictionary lookup for an NPC with no
    /// stored answer.
    /// </summary>
    public AntlerHandlingMode GetEffectiveAntlerModeForNpc(FormKey targetNpcFormKey, FormKey sourceNpcFormKey,
        ModSetting? modSetting)
    {
        if (modSetting == null) return AntlerHandlingMode.None;
        var mode = _settings.GetEffectiveAntlerMode(modSetting);
        return ApplyStoredAntlerAnswer(mode, targetNpcFormKey, sourceNpcFormKey, modSetting);
    }

    /// <summary><see cref="GetEffectiveAntlerModeForNpc"/> for the RENDERER: the dev/harness
    /// override <see cref="InternalMugshotSettings.AntlerModeOverride"/> still wins, as in
    /// <see cref="Settings.GetEffectiveRenderAntlerMode"/>.</summary>
    public AntlerHandlingMode GetEffectiveRenderAntlerModeForNpc(FormKey targetNpcFormKey,
        FormKey sourceNpcFormKey, ModSetting? modSetting)
    {
        if (modSetting == null || !_settings.ModHasAntlers(modSetting)) return AntlerHandlingMode.None;
        if (_settings.InternalMugshot.AntlerModeOverride is { } forced) return forced;
        return GetEffectiveAntlerModeForNpc(targetNpcFormKey, sourceNpcFormKey, modSetting);
    }

    /// <summary>The stored answer that is in force for this NPC now, or null when none is (no
    /// answer, Keep In Outfit, or its loss is gone). What the preview's banner shows as applied.
    /// </summary>
    public RuntimeOutfitAntlerChoice? GetAppliedRuntimeOutfitAntlerChoice(FormKey targetNpcFormKey,
        FormKey sourceNpcFormKey, ModSetting? modSetting)
    {
        if (modSetting == null) return null;
        var answer = _settings.GetRuntimeOutfitAntlerChoice(targetNpcFormKey);
        if (answer is not (RuntimeOutfitAntlerChoice.ForwardToSkin or RuntimeOutfitAntlerChoice.ConvertToHeadParts))
            return null;
        if (_settings.GetEffectiveAntlerMode(modSetting) != AntlerHandlingMode.None) return null;
        if (!_settings.WigHandlingActiveForOutputMode) return null;
        return FindRuntimeOutfitAntlerLoss(targetNpcFormKey, sourceNpcFormKey, modSetting).AnyDropped
            ? answer
            : null;
    }

    private AntlerHandlingMode ApplyStoredAntlerAnswer(AntlerHandlingMode mode, FormKey targetNpcFormKey,
        FormKey sourceNpcFormKey, ModSetting modSetting)
    {
        if (mode != AntlerHandlingMode.None) return mode;
        return GetAppliedRuntimeOutfitAntlerChoice(targetNpcFormKey, sourceNpcFormKey, modSetting) switch
        {
            RuntimeOutfitAntlerChoice.ForwardToSkin => AntlerHandlingMode.ForwardToSkin,
            RuntimeOutfitAntlerChoice.ConvertToHeadParts => AntlerHandlingMode.ConvertToHeadParts,
            _ => mode,
        };
    }

    /// <summary>
    /// Biped slots claimed by the non-antler Armors of the outfit this NPC wears in game (the
    /// outfit display: record, SPID or SkyPatcher). The antler converter keeps a baked antler off
    /// a slot another piece claims. Direct items only; 0 when nothing resolves.
    /// </summary>
    public uint GetWornOutfitOtherSlotMask(FormKey targetNpcFormKey, FormKey sourceNpcFormKey,
        ModSetting? modSetting)
    {
        var linkCache = _env?.LinkCache;
        if (linkCache == null || modSetting == null) return 0;
        try
        {
            var display = ResolveForDisplay(targetNpcFormKey, sourceNpcFormKey, modSetting, true);
            if (display.OutfitFormKey == null ||
                !linkCache.TryResolve<IOutfitGetter>(display.OutfitFormKey.Value, out var outfit) ||
                outfit.Items == null) return 0;
            uint mask = 0;
            foreach (var item in outfit.Items)
            {
                if (item == null || item.IsNull || modSetting.DetectedAntlerArmors.Contains(item.FormKey)) continue;
                if (linkCache.TryResolve<IArmorGetter>(item.FormKey, out var armor))
                    mask |= (uint)(armor.BodyTemplate?.FirstPersonFlags ?? 0);
            }
            return mask;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"OutfitDisplayResolver.GetWornOutfitOtherSlotMask: {targetNpcFormKey}: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// Are this mod's Default-Outfit antlers lost in game for this NPC: the antler Armors among
    /// the donor's outfit items that an external SPID or SkyPatcher outfit replacement leaves
    /// behind (<see cref="FindRuntimeDroppedOutfitPieces"/>). Asked under the mod's own mode,
    /// never the stored answer, so the answer to this question does not depend on the answer to
    /// it; the caller gates on the mode (only Leave As Is leaves antlers riding the outfit).
    /// Only outfit antlers can be lost this way: WornArmor and head-part antlers don't ride the
    /// outfit. <see cref="RuntimeOutfitLoss.None"/> when the mod has no antlers or nothing can
    /// be resolved.
    /// </summary>
    public RuntimeOutfitLoss FindRuntimeOutfitAntlerLoss(FormKey targetNpcFormKey, FormKey sourceNpcFormKey,
        ModSetting? modSetting)
    {
        if (modSetting == null || !_settings.ModHasAntlers(modSetting) ||
            modSetting.DetectedAntlerArmors.Count == 0)
            return RuntimeOutfitLoss.None;
        var linkCache = _env?.LinkCache;
        if (linkCache == null) return RuntimeOutfitLoss.None;

        try
        {
            var donor = ResolveDonorNpc(sourceNpcFormKey, modSetting, linkCache);
            if (donor?.DefaultOutfit == null || donor.DefaultOutfit.IsNull) return RuntimeOutfitLoss.None;

            IOutfitGetter? outfit = null;
            if (modSetting.CorrespondingModKeys.Count > 0 && _recordHandler != null &&
                _recordHandler.TryGetRecordFromMods(donor.DefaultOutfit, modSetting.CorrespondingModKeys,
                    modSetting.CorrespondingFolderPaths.ToHashSet(), RecordHandler.RecordLookupFallBack.Winner,
                    out var rec) && rec is IOutfitGetter scoped)
            {
                outfit = scoped;
            }
            else
            {
                linkCache.TryResolve<IOutfitGetter>(donor.DefaultOutfit.FormKey, out outfit);
            }
            if (outfit?.Items == null) return RuntimeOutfitLoss.None;

            var antlers = outfit.Items
                .Where(i => i != null && !i.IsNull && modSetting.DetectedAntlerArmors.Contains(i.FormKey))
                .Select(i => i.FormKey)
                .ToList();
            return FindRuntimeDroppedOutfitPieces(sourceNpcFormKey, targetNpcFormKey, modSetting, antlers);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"OutfitDisplayResolver.FindRuntimeOutfitAntlerLoss: {targetNpcFormKey} could not be checked: {ex.Message}");
            return RuntimeOutfitLoss.None;
        }
    }
}
