using Mutagen.Bethesda.Plugins;

namespace NPC_Plugin_Chooser_2.Models;

/// <summary>What kind of override an appearance mod's NPCs depend on.</summary>
public enum OverrideNeedKind
{
    /// <summary>The live race supplies a default head part the NPC depends on that the mod's race
    /// version does not: the FaceGen mesh lacks it, so the face renders dark.</summary>
    RaceHeadDefaults,

    /// <summary>The mod's race version has the FaceGen Head flag and the live version does not: the
    /// head is not drawn at all.</summary>
    RaceFaceGenHeadFlag,

    /// <summary>A skin or outfit piece renders on the NPC's race only through the mod's ArmorAddon,
    /// Armor or race override; the live records give it no armature for that race.</summary>
    ArmatureRace,
}

/// <summary>One NPC of a mod that will look wrong unless the mod's overrides reach the output.
/// Persisted on <see cref="ModSetting.OverrideNeedFindings"/>.</summary>
public class OverrideNeedFinding
{
    public OverrideNeedKind Kind { get; set; }
    public FormKey NpcFormKey { get; set; }
    public string NpcLabel { get; set; } = string.Empty;
    /// <summary>The overridden record the NPC depends on (race or armor).</summary>
    public FormKey RecordFormKey { get; set; }
    public string RecordLabel { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}
