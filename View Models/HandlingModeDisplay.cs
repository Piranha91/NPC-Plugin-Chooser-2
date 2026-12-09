using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.View_Models;

/// <summary>
/// Display metadata for the wig/antler handling dropdowns, shared by the global
/// Settings dropdowns (<see cref="VM_Settings"/>) and the per-mod dropdowns
/// (<see cref="VM_ModSetting"/>) so both show the same friendly names in the
/// same order. Display order is deliberately decoupled from the enum's declared
/// order: persisted integers must never shift (ConvertToHeadParts is appended
/// after None in the enum), but in the UI the active handling modes come first
/// and "None" always sits last.
/// </summary>
public static class HandlingModeDisplay
{
    public static string ToDisplayString(WigHandlingMode mode) => mode switch
    {
        WigHandlingMode.ForwardToSkin => L.T("Settings.HandlingMode.ForwardToSkin"),
        WigHandlingMode.ForwardToOutfit => L.T("Settings.HandlingMode.ForwardToOutfit"),
        WigHandlingMode.ConvertToHeadParts => L.T("Settings.HandlingMode.ConvertToHeadparts"),
        WigHandlingMode.None => L.T("Settings.HandlingMode.LeaveAsIs"),
        _ => mode.ToString(),
    };

    public static string ToDisplayString(AntlerHandlingMode mode) => mode switch
    {
        AntlerHandlingMode.ForwardToSkin => L.T("Settings.HandlingMode.ForwardToSkin"),
        AntlerHandlingMode.ForwardToOutfit => L.T("Settings.HandlingMode.ForwardToOutfit"),
        AntlerHandlingMode.Remove => L.T("Settings.HandlingMode.Remove"),
        AntlerHandlingMode.ConvertToHeadParts => L.T("Settings.HandlingMode.ConvertToHeadparts"),
        AntlerHandlingMode.None => L.T("Settings.HandlingMode.LeaveAsIs"),
        _ => mode.ToString(),
    };

    public static string ToDisplayString(WigHairTintMode mode) => mode switch
    {
        WigHairTintMode.Auto => L.T("Settings.WigHairTintMode.Auto"),
        WigHairTintMode.Always => L.T("Settings.WigHairTintMode.On"),
        WigHairTintMode.Never => L.T("Settings.WigHairTintMode.Off"),
        _ => mode.ToString(),
    };

    public static string ToDisplayString(TemplateHandlingMode mode) => mode switch
    {
        TemplateHandlingMode.InheritFromTemplate => L.T("Settings.TemplateHandlingMode.InheritFromTemplate"),
        TemplateHandlingMode.GiveEachNpcOwnCopy => L.T("Settings.TemplateHandlingMode.GiveEachNpcOwnCopy"),
        _ => mode.ToString(),
    };

    public static string ToDisplayString(OutputBackend backend) => backend switch
    {
        OutputBackend.ESP => L.T("Settings.OutputBackend.Esp"),
        OutputBackend.SkyPatcher => "SkyPatcher",
        OutputBackend.Recast => "Recast",
        _ => backend.ToString(),
    };

    public static string ToDisplayString(PatchingMode mode) => mode switch
    {
        PatchingMode.Create => L.T("Settings.PatchingMode.Create"),
        PatchingMode.CreateAndPatch => L.T("Settings.PatchingMode.CreateAndPatch"),
        _ => mode.ToString(),
    };

    public static readonly IReadOnlyList<PatchingMode> PatchingModesInDisplayOrder = new[]
    {
        PatchingMode.Create,
        PatchingMode.CreateAndPatch,
    };

    public static string ToDisplayString(RecordOverrideHandlingMode mode) => mode switch
    {
        RecordOverrideHandlingMode.Ignore => L.T("Settings.RecordOverrideHandlingMode.Ignore"),
        RecordOverrideHandlingMode.Include => L.T("Settings.RecordOverrideHandlingMode.Include"),
        RecordOverrideHandlingMode.IncludeAsNew => L.T("Settings.RecordOverrideHandlingMode.IncludeAsNew"),
        _ => mode.ToString(),
    };

    public static readonly IReadOnlyList<RecordOverrideHandlingMode> RecordOverrideModesInDisplayOrder = new[]
    {
        RecordOverrideHandlingMode.Ignore,
        RecordOverrideHandlingMode.Include,
        RecordOverrideHandlingMode.IncludeAsNew,
    };

    /// <summary>Names of the Manual Wig Designation Scope and Manual Antler Block Scope
    /// dropdowns (one enum serves both).</summary>
    public static string ToDisplayString(AntlerBlockScope scope) => scope switch
    {
        AntlerBlockScope.AllNpcs => L.T("Settings.BlockScope.AllNpcs"),
        AntlerBlockScope.SameMod => L.T("Settings.BlockScope.SameMod"),
        AntlerBlockScope.SpecificNpc => L.T("Settings.BlockScope.SpecificNpc"),
        _ => scope.ToString(),
    };

    public static readonly IReadOnlyList<AntlerBlockScope> BlockScopesInDisplayOrder = new[]
    {
        AntlerBlockScope.AllNpcs,
        AntlerBlockScope.SameMod,
        AntlerBlockScope.SpecificNpc,
    };

    public static readonly IReadOnlyList<OutputBackend> OutputBackendsInDisplayOrder = new[]
    {
        OutputBackend.ESP,
        OutputBackend.SkyPatcher,
        OutputBackend.Recast,
    };

    public static string ToDisplayString(RecastMode mode) => mode switch
    {
        RecastMode.Hybrid => L.T("Settings.RecastMode.Hybrid"),
        RecastMode.RecastOnly => L.T("Settings.RecastMode.RecastOnly"),
        _ => mode.ToString(),
    };

    public static readonly IReadOnlyList<RecastMode> RecastModesInDisplayOrder = new[]
    {
        RecastMode.Hybrid,
        RecastMode.RecastOnly,
    };

    public static readonly IReadOnlyList<TemplateHandlingMode> TemplateModesInDisplayOrder = new[]
    {
        TemplateHandlingMode.InheritFromTemplate,
        TemplateHandlingMode.GiveEachNpcOwnCopy,
    };

    public static readonly IReadOnlyList<WigHairTintMode> WigHairTintModesInDisplayOrder = new[]
    {
        WigHairTintMode.Auto,
        WigHairTintMode.Always,
        WigHairTintMode.Never,
    };

    public static readonly IReadOnlyList<WigHandlingMode> WigModesInDisplayOrder = new[]
    {
        WigHandlingMode.ForwardToSkin,
        WigHandlingMode.ForwardToOutfit,
        WigHandlingMode.ConvertToHeadParts,
        WigHandlingMode.None,
    };

    public static readonly IReadOnlyList<AntlerHandlingMode> AntlerModesInDisplayOrder = new[]
    {
        AntlerHandlingMode.ForwardToSkin,
        AntlerHandlingMode.ForwardToOutfit,
        AntlerHandlingMode.ConvertToHeadParts,
        AntlerHandlingMode.Remove,
        AntlerHandlingMode.None,
    };

    /// <summary>
    /// Warning shown wherever Forward To Outfit and SkyPatcher mode are both in
    /// play: either dropdown/checkbox in Settings, and again before patching.
    ///
    /// SkyPatcher's outfitDefault directive is a bare pointer assignment on the
    /// base TESNPC record — it never drives the engine's equip pass. Diagnosed
    /// 2026-07-30 against a real load order: SkyPatcher applied every directive
    /// (2931/2931 outfits, 3025/3025 visuals) and then touched nothing at
    /// runtime, yet a shifting subset of NPCs spawned naked with the forwarded
    /// outfit sitting in their inventory tagged "(Outfit)". Console
    /// <c>resetinventory</c> dresses the affected NPC, confirming an init-time
    /// equip failure. The minted records are item-for-item identical to the ones
    /// record mode writes successfully, so nothing in the output distinguishes a
    /// working NPC from a broken one and there is nothing here to fix or detect.
    /// Skin- and HeadPart-carried wigs ride on record fields instead and were
    /// verified unaffected in the same session.
    /// </summary>
    public static string SkyPatcherForwardToOutfitWarning => L.T("Settings.SkyPatcherForwardToOutfit.Warning");

    public static string SkyPatcherForwardToOutfitWarningTitle => L.T("Settings.SkyPatcherForwardToOutfit.Title");
}
