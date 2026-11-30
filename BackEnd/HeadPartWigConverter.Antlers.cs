using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Antler→HeadPart conversion (<see cref="AntlerHandlingMode.ConvertToHeadParts"/>): the antler
/// twin of the wig conversion, reusing its NIF resolution, record minting, asset scheduling and
/// FaceGen bake. Differences from a wig:
/// <list type="bullet">
/// <item>The minted parent is not the NPC's Hair part: it is ADDED beside the NPC's own head
/// parts (<see cref="AntlerParentHeadPartType"/>), and nothing is removed or stripped.</item>
/// <item>No hair tint.</item>
/// <item>Several antler meshes may convert for one NPC; each becomes its own parent and its own
/// bake (the patcher runs bakes of one FaceGen file in sequence).</item>
/// <item>There is no donor shape to harvest a dismember partition from, so every bake synthesizes
/// one, with the id <see cref="AntlerPartitionRule"/> picks.</item>
/// <item>All or nothing per NPC: if any armor-carried antler of the NPC cannot be converted, none
/// is, and the patcher routes the NPC to Forward To Skin instead (the antlers then still show,
/// which is the point of the mode).</item>
/// </list>
/// Antlers that are already head parts (source 3) are left as they are.
/// </summary>
public partial class HeadPartWigConverter
{
    /// <summary>Prefix of every minted antler HeadPart EditorID (and baked FaceGen shape
    /// name): NPC2Antler_&lt;sanitized antler EDID&gt;_&lt;F|M&gt;_&lt;sanitized shape&gt;.</summary>
    public const string MintedAntlerEditorIdPrefix = "NPC2Antler_";

    /// <summary>Head part type of a minted antler parent: Scars, the convention of every mod in the
    /// corpus that ships antlers as head parts (Sons of Nirn, Song of the Green, Amazing Auri,
    /// Whiterun Hold Refine). Whiterun Hold Refine's Anoriath carries a Scars gash AND a Scars antler
    /// and renders normally, so an NPC's own scar does not displace it. Not Hair, which helmets
    /// hide; extra shapes are Misc ExtraParts, as for a wig.</summary>
    internal const HeadPart.TypeEnum AntlerParentHeadPartType = HeadPart.TypeEnum.Scars;

    /// <summary>The antler conversions of one NPC, in the order they are baked.</summary>
    public sealed class AntlerResult
    {
        public List<Result> Conversions { get; } = new();

        /// <summary>Outfit antler Armors whose meshes were converted: the forwarder strips them
        /// from any forwarded outfit.</summary>
        public HashSet<FormKey> ConvertedOutfitArmorKeys { get; } = new();

        /// <summary>Skin-carried antler ArmorAddons that were converted: the forwarder strips
        /// them from the skin duplicate.</summary>
        public HashSet<FormKey> WnamArmatureKeysToStrip { get; } = new();

        public IEnumerable<MajorRecord> MintedRecords => Conversions.SelectMany(c => c.MintedRecords);
    }

    /// <summary>
    /// Converts this NPC's armor-carried antlers to head parts: every detected antler Armor in
    /// the donor's outfit (each race-applicable ArmorAddon of it) and every detected antler
    /// ArmorAddon in the skin. Returns null when there is nothing to convert
    /// (<paramref name="fallBackToForwardToSkin"/> false), or when any piece cannot be converted
    /// safely (<paramref name="fallBackToForwardToSkin"/> true: the caller routes the NPC to
    /// Forward To Skin). Must run BEFORE CopyAppearanceData; the caller calls
    /// <see cref="FinalizeNpcRecord"/> for each conversion afterwards and queues the bakes after the
    /// FaceGen copy. Parameters as for <see cref="Apply"/>.
    /// </summary>
    public AntlerResult? ApplyAntlers(
        INpcGetter donorNpc,
        ModSetting appearanceModSetting,
        HashSet<string> modFolderPaths,
        string npcIdentifier,
        Action<string, bool, bool> appendLog,
        out bool fallBackToForwardToSkin,
        FormKey? faceGenSubjectFormKey = null,
        INpcGetter? flattenTerminusNpc = null,
        uint wornOutfitSlotMask = 0)
    {
        fallBackToForwardToSkin = false;
        var faceGenKey = faceGenSubjectFormKey ?? donorNpc.FormKey;
        var appearanceNpc = flattenTerminusNpc ?? donorNpc;
        var modKeys = appearanceModSetting.CorrespondingModKeys;

        IArmorAddonGetter? ResolveArma(FormKey fk) =>
            ResolveFromModsOrWinner<IArmorAddonGetter>(fk.ToLink<IArmorAddonGetter>(), modKeys, modFolderPaths);

        // Source 1: antler Armors among the donor outfit's direct items (DefaultOutfit is
        // Inventory-governed, so the donor's, as everywhere else).
        var outfitAntlers = new List<IArmorGetter>();
        var donorOutfit = ResolveFromModsOrWinner<IOutfitGetter>(donorNpc.DefaultOutfit, modKeys, modFolderPaths);
        if (donorOutfit?.Items != null)
        {
            foreach (var item in donorOutfit.Items)
            {
                if (item == null || item.IsNull ||
                    !appearanceModSetting.DetectedAntlerArmors.Contains(item.FormKey)) continue;
                var armor = ResolveFromModsOrWinner<IArmorGetter>(item.FormKey.ToLink<IArmorGetter>(), modKeys,
                    modFolderPaths);
                if (armor == null)
                {
                    appendLog($"      Antler conversion: could not resolve antler ARMO {item.FormKey} for " +
                              $"{npcIdentifier}. Falling back to ForwardToSkin.", false, true);
                    fallBackToForwardToSkin = true;
                    return null;
                }
                outfitAntlers.Add(armor);
            }
        }

        // Source 2: antler ArmorAddons in the skin of the record whose appearance the output carries.
        var skinArmor = appearanceNpc.WornArmor.IsNull
            ? null
            : ResolveFromModsOrWinner<IArmorGetter>(appearanceNpc.WornArmor, modKeys, modFolderPaths);
        var skinAntlerArmas = new List<IArmorAddonGetter>();
        if (skinArmor?.Armature != null)
        {
            foreach (var link in skinArmor.Armature)
            {
                if (link == null || link.IsNull ||
                    !appearanceModSetting.DetectedAntlerArmatures.Contains(link.FormKey)) continue;
                var arma = ResolveArma(link.FormKey);
                if (arma != null) skinAntlerArmas.Add(arma);
            }
        }

        if (outfitAntlers.Count == 0 && skinAntlerArmas.Count == 0) return null; // nothing to convert

        // Slots the OTHER outfit pieces claim (a hat on Circlet would hide a baked circlet antler):
        // the donor outfit's non-antler items, plus whatever the caller knows the NPC actually
        // wears (a SPID/SkyPatcher outfit replacing it). Leveled lists are not followed.
        uint otherOutfitSlots = wornOutfitSlotMask;
        if (donorOutfit?.Items != null)
        {
            foreach (var item in donorOutfit.Items)
            {
                if (item == null || item.IsNull || appearanceModSetting.DetectedAntlerArmors.Contains(item.FormKey))
                    continue;
                var piece = ResolveFromModsOrWinner<IArmorGetter>(item.FormKey.ToLink<IArmorGetter>(), modKeys,
                    modFolderPaths);
                otherOutfitSlots |= (uint)(piece?.BodyTemplate?.FirstPersonFlags ?? 0);
            }
        }

        var raceKey = appearanceNpc.Race.IsNull ? (FormKey?)null : appearanceNpc.Race.FormKey;
        var armorRaceKey = ResolveArmorRaceKey(appearanceNpc, modKeys, modFolderPaths);
        if (raceKey != null && !HeadPartRaceAllowedProbe(raceKey.Value))
        {
            appendLog($"      Antler conversion: {npcIdentifier}'s race does not build a FaceGen head, so there " +
                      "is nothing to bake a head part into. Falling back to ForwardToSkin.", false, true);
            fallBackToForwardToSkin = true;
            return null;
        }

        // The bake target: the FaceGen this NPC's own will be copied from.
        var (donorFaceGenRelPath, _) = Auxilliary.GetFaceGenSubPathStrings(faceGenKey, regularized: true);
        string? donorFaceGenPath = MaterializeDataRelFile(donorFaceGenRelPath, appearanceModSetting);
        if (donorFaceGenPath == null)
        {
            LogMissingDonorFaceGen(donorNpc, npcIdentifier, "Antlers: falling back to ForwardToSkin.", appendLog,
                flattening: flattenTerminusNpc != null);
            fallBackToForwardToSkin = true;
            return null;
        }

        // Several ArmorAddons are usually per-race variants: keep the ones for the race the output
        // record carries, or all of them when none names it (the wig converter's rule).
        List<IArmorAddonGetter> NarrowToRace(List<IArmorAddonGetter> armas)
        {
            if (armas.Count <= 1) return armas;
            var matched = armas.Where(a => IsArmatureForRace(a, raceKey, armorRaceKey)).ToList();
            return matched.Count > 0 ? matched : armas;
        }

        // Every (carrier, ArmorAddon) pair to convert.
        var pieces = new List<(IArmorGetter? Carrier, IArmorAddonGetter Arma)>();
        foreach (var armor in outfitAntlers)
        {
            var armas = NarrowToRace(WigDetector.GetForwardableArmatures(armor, isAntler: true, ResolveArma)
                .Select(l => ResolveArma(l.FormKey))
                .Where(a => a != null)
                .Select(a => a!)
                .ToList());
            if (armas.Count == 0)
            {
                appendLog($"      Antler conversion: antler '{armor.EditorID ?? armor.FormKey.ToString()}' has no " +
                          $"resolvable ArmorAddon for {npcIdentifier}. Falling back to ForwardToSkin.", false, true);
                fallBackToForwardToSkin = true;
                return null;
            }
            foreach (var arma in armas) pieces.Add((armor, arma));
        }
        foreach (var arma in NarrowToRace(skinAntlerArmas))
        {
            pieces.Add((skinArmor, arma));
        }
        if (pieces.Count == 0) return null;

        bool female = appearanceNpc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Female);
        var result = new AntlerResult();
        foreach (var (carrier, arma) in pieces)
        {
            string armaLabel = $"antler ArmorAddon '{arma.EditorID ?? arma.FormKey.ToString()}'";
            string? nifRecordPath = ResolveArmaNifRecordPath(arma, appearanceNpc, appearanceModSetting,
                npcIdentifier, armaLabel, appendLog);
            if (nifRecordPath == null ||
                !Auxilliary.TryRegularizePath(nifRecordPath, out var nifDataRelPath))
            {
                appendLog($"      Antler conversion: no usable mesh for {armaLabel} ({npcIdentifier}). " +
                          "Falling back to ForwardToSkin.", false, true);
                fallBackToForwardToSkin = true;
                return null;
            }

            string? nifSourcePath = MaterializeDataRelFile(nifDataRelPath, appearanceModSetting);
            if (nifSourcePath == null)
            {
                appendLog($"      Antler conversion: antler NIF '{nifDataRelPath}' was not found in " +
                          $"'{appearanceModSetting.DisplayName}' (loose or BSA) for {npcIdentifier}. " +
                          "Falling back to ForwardToSkin.", false, true);
                fallBackToForwardToSkin = true;
                return null;
            }

            if (!BakeableProbe(nifSourcePath))
            {
                appendLog($"      Antler conversion: antler NIF '{nifDataRelPath}' holds a shape the FaceGen bake cannot " +
                          $"convert. Falling back to ForwardToSkin for {npcIdentifier}.", false, true);
                fallBackToForwardToSkin = true;
                return null;
            }

            // The baked FaceGen carries one physics reference, which a converted wig may need.
            if (PhysicsXmlProvider(nifSourcePath).Count > 0)
            {
                appendLog($"      Antler conversion: antler NIF '{nifDataRelPath}' uses SMP physics, which a " +
                          $"baked antler cannot keep beside a wig's. Falling back to ForwardToSkin for {npcIdentifier}.",
                    false, true);
                fallBackToForwardToSkin = true;
                return null;
            }

            uint armaSlots = (uint)(arma.BodyTemplate?.FirstPersonFlags ?? 0);
            var meshPartitions = MeshPartitionIdsProvider(nifSourcePath);
            ushort partitionId = AntlerPartitionRule.Choose(meshPartitions, armaSlots, otherOutfitSlots);

            MintedWigSet? set = GetOrMintWigSet(arma.EditorID, arma.FormKey, nifSourcePath, nifDataRelPath,
                nifRecordPath, female, raceKey, appearanceModSetting, npcIdentifier, appendLog, antler: true);
            if (set == null)
            {
                fallBackToForwardToSkin = true;
                return null;
            }

            result.Conversions.Add(new Result
            {
                IsAntler = true,
                ParentHeadPartKey = set.ParentKey,
                ParentEditorId = set.ParentEditorId,
                MintedRecords = set.MintedRecords,
                ShapeRenames = set.ShapeRenames,
                WigNifSourcePath = set.WigNifSourcePath,
                WigNifDataRelPath = set.WigNifDataRelPath,
                SynthesizeHairPartitionTemplate = true,
                SyntheticPartitionId = partitionId,
                CarrierArmorSlotMask = (uint)(carrier?.BodyTemplate?.FirstPersonFlags ?? 0),
                CarrierAddonSlotMask = armaSlots,
            });

            appendLog($"      Antler conversion: {npcIdentifier} → {armaLabel} as head part '{set.ParentEditorId}' " +
                      $"(+{set.ShapeRenames.Count - 1} extra(s)), baked with partition {partitionId} " +
                      $"(mesh partitions [{string.Join(", ", meshPartitions)}], ArmorAddon slots " +
                      $"{RaceMenuHairTintState.DescribeSlots(armaSlots)}, other outfit slots " +
                      $"{RaceMenuHairTintState.DescribeSlots(otherOutfitSlots)}).", false, false);
        }

        foreach (var armor in outfitAntlers) result.ConvertedOutfitArmorKeys.Add(armor.FormKey);
        foreach (var arma in skinAntlerArmas) result.WnamArmatureKeysToStrip.Add(arma.FormKey);
        return result;
    }

    /// <summary>Adds a converted antler's minted parent to the patched NPC record, beside the
    /// NPC's own head parts. Nothing is removed.</summary>
    private static void FinalizeAntlerNpcRecord(Result result, Npc patchNpc, string npcIdentifier,
        Action<string, bool, bool> appendLog)
    {
        if (patchNpc.HeadParts.All(l => l.FormKey != result.ParentHeadPartKey))
        {
            patchNpc.HeadParts.Add(result.ParentHeadPartKey.ToLink<IHeadPartGetter>());
        }
        appendLog($"      Antler conversion: added head part '{result.ParentEditorId}' ({result.ParentHeadPartKey}) " +
                  $"to {npcIdentifier}; the antler is baked into the FaceGen NIF after asset copy.", false, false);
    }

    /// <summary>Partition ids of the skinned shapes in a NIF (an antler mesh, or a FaceGen).
    /// Seam for tests.</summary>
    internal Func<string, IReadOnlyCollection<ushort>> MeshPartitionIdsProvider { get; set; }
        = NifHandler.GetPartitionIds;

    /// <summary>Whether the bake can convert the mesh's render shapes. Seam for tests.</summary>
    internal Func<string, bool> BakeableProbe { get; set; } = NifHandler.CanBakeRenderShapes;
}
