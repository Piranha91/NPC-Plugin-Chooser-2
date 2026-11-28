namespace NPC_Plugin_Chooser_2.Models;

/// <summary>
/// What the user chose for ONE NPC whose wig is carried in its outfit while an installed runtime
/// outfit distributor (a SPID <c>Outfit</c> line, or another mod's SkyPatcher <c>outfitDefault</c>
/// line) names that NPC. Such a distributor replaces the whole outfit, so an outfit-carried wig
/// can be lost with it (in-game bench, 2026-11-27: Auri with the SPID add-on "DX Druid Auri"
/// wore the six Druid pieces and neither her wig nor her antlers). Owner's ruling of 2026-11-27
/// (item N15): warn before the run and offer to continue, to move the wig to the skin, or to
/// convert it to head parts. Stored per TARGET NPC in
/// <see cref="Settings.RuntimeOutfitWigChoices"/>, and acted on only while that risk still
/// exists for the NPC.
/// <para>Serialized by name (StringEnumConverter), so members may be added but not renamed.</para>
/// </summary>
public enum RuntimeOutfitWigChoice
{
    /// <summary>Leave the wig in the outfit, as the mod's settings ask. The wig may be missing in
    /// game.</summary>
    KeepInOutfit,

    /// <summary>Handle this NPC's wig as <see cref="WigHandlingMode.ForwardToSkin"/>: it rides
    /// the skin, which no outfit distributor replaces.</summary>
    ForwardToSkin,

    /// <summary>Handle this NPC's wig as <see cref="WigHandlingMode.ConvertToHeadParts"/>.</summary>
    ConvertToHeadParts,
}
