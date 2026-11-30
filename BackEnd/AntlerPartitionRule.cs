namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Which dismember partition (BSDismemberSkinInstance body part) a converted antler's shapes get
/// when they are baked into a FaceGen (<see cref="HeadPartWigConverter.ApplyAntlers"/>).
///
/// <para><b>Evidence</b> (corpus probe of 2026-11-29 over the lab instance, every plugin under
/// mods\; nothing launched):
/// <list type="bullet">
/// <item>Mods that ship antlers baked into FaceGen mostly use 42 (SBP_42_CIRCLET): Sons of Nirn
/// (Anoriath, Elrindir), Song of the Green and Amazing Auri, NVICO, Familiar Faces. The baked shape
/// always keeps the partition of its head part's model NIF.</item>
/// <item>The Cuyima "Scar" antler copies (Whiterun/Markarth Hold Refine) use 31 (hair).</item>
/// <item>Children of the Green uses 30 (head), and its Dervenin wears a hat whose Armor claims Hair
/// and Circlet, so 42 or 31 would collide with it.</item>
/// <item>Every antler or horn ArmorAddon found gives its shapes the partition of its own slot (42,
/// or the cut variant 142, for Circlet; 31 for Hair).</item>
/// </list>
/// The wig converter's 131 is NOT used: no antler head part in the corpus has it (only vanilla
/// Dremora and Argonian horn hair do).</para>
///
/// <para><b>Rule.</b> Take the partition the antler mesh itself uses when it is one of its
/// ArmorAddon's slots (or that slot's cut variant, slot + 100); else 42 if the ArmorAddon claims
/// Circlet, 31 if it claims Hair, else 42. Then, if another piece of the outfit the NPC wears
/// claims that slot, move to the first of 42, 31, 30 that no piece claims (the Children of the
/// Green answer to a hat), keeping the first choice when all three are taken. Not verified in
/// game: whether the engine hides a FaceGen partition for an equipped slot at all.</para>
/// </summary>
internal static class AntlerPartitionRule
{
    internal const ushort HeadPartitionId = 30;
    internal const ushort HairPartitionId = 31;
    internal const ushort CircletPartitionId = 42;

    private static readonly ushort[] CollisionFallbacks = { CircletPartitionId, HairPartitionId, HeadPartitionId };

    /// <summary>The biped slot a partition id stands for: ids of 100 and up are the cut / FaceGen
    /// variants of slot id % 100 (130 head, 131 hair, 142 circlet, 230 head).</summary>
    internal static int SlotOf(ushort partitionId) => partitionId >= 100 ? partitionId % 100 : partitionId;

    /// <summary>Whether a biped slot mask (BodyTemplate flags, bit 0 = slot 30) claims a slot.</summary>
    internal static bool Claims(uint slotMask, int slot) =>
        slot is >= 30 and <= 61 && (slotMask & (1u << (slot - 30))) != 0;

    /// <param name="meshPartitions">Partition ids of the antler mesh's shapes.</param>
    /// <param name="armaSlotMask">Biped slots of the antler's ArmorAddon.</param>
    /// <param name="otherOutfitSlotMask">Biped slots claimed by the OTHER pieces of the outfit the
    /// NPC wears (the antler itself excluded); 0 when unknown.</param>
    internal static ushort Choose(IReadOnlyCollection<ushort> meshPartitions, uint armaSlotMask,
        uint otherOutfitSlotMask = 0)
    {
        ushort chosen = meshPartitions
            .Where(p => Claims(armaSlotMask, SlotOf(p)))
            .Select(p => (ushort)SlotOf(p))
            .DefaultIfEmpty((ushort)0)
            .First();
        if (chosen == 0)
        {
            chosen = Claims(armaSlotMask, CircletPartitionId) ? CircletPartitionId
                : Claims(armaSlotMask, HairPartitionId) ? HairPartitionId
                : CircletPartitionId;
        }

        if (!Claims(otherOutfitSlotMask, chosen)) return chosen;
        foreach (var alternative in CollisionFallbacks)
        {
            if (!Claims(otherOutfitSlotMask, alternative)) return alternative;
        }
        return chosen;
    }
}
