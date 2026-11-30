namespace NPC_Plugin_Chooser_2.Models;

/// <summary>
/// The antler counterpart of <see cref="RuntimeOutfitWigChoice"/>: what the user chose for ONE NPC
/// whose antlers ride an outfit that an installed SPID or SkyPatcher outfit line replaces, so the
/// game shows none (the 3D preview's "Antlers lost in game" banner). Given from that banner's
/// Remedy row with the "This NPC" scope. Stored per TARGET NPC in
/// <see cref="Settings.RuntimeOutfitAntlerChoices"/>, and acted on only while that loss still
/// exists for the NPC and the mod's own Antler Handling Mode is Leave As Is.
/// <para>Serialized by name (StringEnumConverter), so members may be added but not renamed.</para>
/// </summary>
public enum RuntimeOutfitAntlerChoice
{
    /// <summary>Leave the antlers in the outfit, as the mod's settings ask.</summary>
    KeepInOutfit,

    /// <summary>Handle this NPC's antlers as <see cref="AntlerHandlingMode.ForwardToSkin"/>.</summary>
    ForwardToSkin,

    /// <summary>Handle this NPC's antlers as <see cref="AntlerHandlingMode.ConvertToHeadParts"/>.</summary>
    ConvertToHeadParts,
}
