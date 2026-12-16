using SkyRender;
using SkyRender.Character;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Mutagen.Bethesda.Strings;
using Newtonsoft.Json;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.View_Models; // Required for HashSet

namespace NPC_Plugin_Chooser_2.Models;

public class Settings
{
    public string ProgramVersion { get; set; } = string.Empty;
    public bool HasBeenLaunched { get; set; } = false;

    /// <summary>Bumped whenever a pixel-affecting render toggle is added that
    /// would otherwise invalidate every existing autogen mugshot. The C#
    /// initializer is -1 (sentinel) so deserializing from a pre-upgrade
    /// JSON (which has no SchemaVersion field) leaves it at -1; LoadSettings
    /// detects that and runs a one-shot migration that flips newly-added
    /// toggles to "legacy" defaults so the user's existing tiles aren't
    /// invalidated. Fresh installs (no Settings.json) bypass deserialize
    /// and are stamped with the current value directly.
    /// <para>Migration history:
    /// <list type="bullet">
    /// <item>0 → 1: 2.5.9 added <c>InternalMugshot.EnableToneMapping</c>.
    /// Migration sets it to <c>false</c> so pre-2.5.9 tiles keep matching
    /// the regenerated output.</item>
    /// <item>1 → 2: 2.5.10 added <c>InternalMugshot.EnableShadows</c>.
    /// Migration sets it to <c>false</c> for the same reason.</item>
    /// <item>2 → 3: 2.5.11 added <c>InternalMugshot.EnableAmbientOcclusion</c>.
    /// Migration sets it to <c>false</c> for the same reason.</item>
    /// <item>3 → 4: 2.5.12 added <c>InternalMugshot.SsaoRadius/Bias/Intensity</c>.
    /// No migration needed - the C# defaults match the hardcoded values
    /// 2.5.11 used, so v3-stamped tiles validate against v3 hash (which
    /// doesn't include these fields) regardless of what the user picks
    /// from the new UI sliders.</item>
    /// <item>4 → 5: 2.5.13 added <c>InternalMugshot.EnableEyeCatchlight</c>.
    /// Migration sets it to <c>false</c> on upgrade so existing autogen
    /// tiles aren't invalidated.</item>
    /// <item>5 → 6: 2.5.14 corrected the SSS math (proper wrap parameter,
    /// extracted baseColor multiplier, added back-scatter / translucency)
    /// AND added <c>InternalMugshot.SubsurfaceStrength</c>. Migration
    /// sets the strength to 0 on upgrade so the corrected pipeline
    /// produces zero SSS contribution - existing v5 tiles stay
    /// matching their stamped hash. Fresh installs originally defaulted
    /// to 2.0 (a noticeable boost matching pronounced SSS in professional
    /// portrait reference), but 2.0 desaturates high-chroma races; the
    /// 2.1.7 program-version migration in <c>UpdateHandler</c> revised
    /// the default to 0.1 (faint warmth). The schema-side upgrade target
    /// stays 0 — it's a hash-stability anchor, not a user-facing default.</item>
    /// <item>6 → 7: 2.5.15 made the tone-mapping vignette tunable via
    /// <c>InternalMugshot.VignetteRadius</c> + <c>VignetteIntensity</c>.
    /// Migration forces VignetteIntensity to 0 on upgrade so the
    /// vignette has no visible effect on existing v6 tiles when they
    /// re-render. Fresh installs default to Radius 0.7 / Intensity 0.3
    /// (approximates the pre-2.5.15 hardcoded vignette visual).</item>
    /// </list>
    /// </para></summary>
    public const int CurrentSchemaVersion = 7;
    public int SchemaVersion { get; set; } = -1;
    // Mod Environment
    public string ModsFolder { get; set; } = string.Empty;
    public string MugshotsFolder { get; set; } = string.Empty;

    /// <summary>
    /// Dedicated folder for FaceFinder downloads/cache. When empty, falls back
    /// to <see cref="GetDefaultFaceFinderMugshotsFolder"/> (<c>&lt;BaseDir&gt;/FaceFinder Cache</c>).
    /// Decoupled from <see cref="MugshotsFolder"/> as of 2026 so the user-curated
    /// mugshot library and the FaceFinder cache can live in separate roots.
    /// </summary>
    public string FaceFinderMugshotsFolder { get; set; } = string.Empty;

    /// <summary>
    /// Dedicated folder for auto-generated mugshots (Internal renderer + Legacy
    /// Portrait Creator output). When empty, falls back to
    /// <see cref="GetDefaultAutogenMugshotsFolder"/> (<c>&lt;BaseDir&gt;/AutoGen Mugshots</c>).
    /// </summary>
    public string AutogenMugshotsFolder { get; set; } = string.Empty;

    /// <summary>Default fallback path for the FaceFinder cache folder.</summary>
    public static string GetDefaultFaceFinderMugshotsFolder() =>
        System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FaceFinder Cache");

    /// <summary>Default fallback path for the auto-generated mugshots folder.</summary>
    public static string GetDefaultAutogenMugshotsFolder() =>
        System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AutoGen Mugshots");

    /// <summary>Returns the configured FaceFinder folder, or the default if unset.</summary>
    public static string GetEffectiveFaceFinderMugshotsFolder(Settings s) =>
        string.IsNullOrWhiteSpace(s.FaceFinderMugshotsFolder)
            ? GetDefaultFaceFinderMugshotsFolder()
            : s.FaceFinderMugshotsFolder;

    /// <summary>Returns the configured Autogen folder, or the default if unset.</summary>
    public static string GetEffectiveAutogenMugshotsFolder(Settings s) =>
        string.IsNullOrWhiteSpace(s.AutogenMugshotsFolder)
            ? GetDefaultAutogenMugshotsFolder()
            : s.AutogenMugshotsFolder;

    public bool FilterByActiveModsMO2 { get; set; } = false;
    public string MO2ModlistPath { get; set; } = string.Empty;
    public Dictionary<string, string> CachedNonAppearanceMods { get; set; } = new(); // These have been examined and determined to not have NPC mods. Used to speed up startup
    // Path -> list of master plugin filenames that were not found in any mod folder
    // at scan time. Subset of CachedNonAppearanceMods (every key here is also a key
    // there). Drives the red-highlight + warning UX for actionable scan failures
    // (user can install the master and click refresh to retry).
    public Dictionary<string, List<string>> CachedMissingMasterMods { get; set; } = new();
    public HashSet<string> IgnoredMods { get; set; } = new(); // Manually specified mod folders to skip during import

    // Game Environment
    public SkyrimRelease SkyrimRelease { get; set; } = SkyrimRelease.SkyrimSE;
    public string SkyrimGamePath { get; set; } = string.Empty;

    // Output Settings
    public string OutputDirectory { get; set; } = "NPC Output"; 
    public bool AppendTimestampToOutputDirectory { get; set; } = false; 
    public string OutputPluginName { get; set; } = string.Empty;
    public PatchingMode PatchingMode { get; set; } = PatchingMode.CreateAndPatch;
    public OutputBackend OutputBackend { get; set; } = OutputBackend.ESP;
    // Only read when OutputBackend is Recast.
    public RecastMode RecastMode { get; set; } = RecastMode.Hybrid;
    // [manifest] priority of the generated Recast TOML. Recast resolves two patches on one NPC by
    // priority (higher wins); replacer packs typically ship 100, and the user's NPC2 choice should
    // normally beat them.
    public int RecastPatchPriority { get; set; } = 1000;

    // Settings files written before OutputBackend existed carry "UseSkyPatcherMode": true/false.
    // Write-only, so it is read from old files and never written back.
    [JsonProperty("UseSkyPatcherMode")]
    private bool LegacyUseSkyPatcherMode
    {
        set { if (value) OutputBackend = OutputBackend.SkyPatcher; }
    }

    /// <summary>Output delivers appearances through a surrogate NPC applied at runtime
    /// (SkyPatcher or Recast) rather than through NPC record overrides.</summary>
    [JsonIgnore] public bool UsesSurrogates => OutputBackend != OutputBackend.ESP;

    /// <summary>SkyPatcher carries the appearance itself (copyVisualStyle, skin, height, weight,
    /// gender, Traits clear). Never true for a Recast target, even in Hybrid.</summary>
    [JsonIgnore] public bool UsesSkyPatcherAppearance => OutputBackend == OutputBackend.SkyPatcher;

    /// <summary>A SkyPatcher INI may carry race, outfit and keyword directives.</summary>
    [JsonIgnore] public bool SkyPatcherDirectivesAvailable =>
        OutputBackend == OutputBackend.SkyPatcher ||
        (OutputBackend == OutputBackend.Recast && RecastMode == RecastMode.Hybrid);

    [JsonIgnore] public bool UsesRecast => OutputBackend == OutputBackend.Recast;
    // How Traits-templated NPCs are patched (see Models.TemplateHandlingMode). Applies to
    // record and SkyPatcher output alike. Default keeps the inheritance, so selections on
    // templated NPCs stay inert as they always have; an absent field in an old
    // Settings.json deserializes to this default (no migration).
    public TemplateHandlingMode TemplateHandlingMode { get; set; } = TemplateHandlingMode.InheritFromTemplate;
    public bool AutoEslIfy { get; set; } = true;
    // Automatically split the output plugin into multiple files (<name>.esp, <name>_2.esp, ...)
    // if it would otherwise exceed Skyrim's 255-master limit. Only triggers on overflow.
    public bool AutoSplitOutput { get; set; } = true;
    // --- NEW: Split Output Settings ---
    public bool SplitOutput { get; set; } = false;
    public bool SplitOutputByGender { get; set; } = false;
    public bool SplitOutputByRace { get; set; } = false;
    public int? SplitOutputMaxNpcs { get; set; } = null; 

    
    // Default Overrideable Settings

    public RecordOverrideHandlingMode DefaultRecordOverrideHandlingMode { get; set; } = RecordOverrideHandlingMode.Ignore;

    /// <summary>
    /// The NPC fields override discovery starts from for any mod that has not overridden it
    /// (<see cref="ModSetting.OverrideTraversalRoots"/>). Null — including a settings file written
    /// before this option existed — means <c>NpcRootFieldCatalog.Defaults</c>, the appearance set.
    /// That is deliberately how existing installs pick up the narrowed roots without a migration:
    /// the old behaviour (rooting at every link the NPC record carries) is the bug being fixed, so
    /// upgrading into the fix is the intent. An EMPTY set is honoured literally as "root at
    /// nothing" and is distinct from null.
    /// </summary>
    public HashSet<NpcRootField>? DefaultOverrideTraversalRoots { get; set; } = null;

    /// <summary>The old global "Max Nested Search Layers". Still read from settings files so they
    /// load, and ignored: the override search has no depth since 2.2.7.</summary>
    public int DefaultMaxNestedIntervalDepth { get; set; } = 2;
    public bool DefaultIncludeAllOverrides { get; set; } = false;
    // Default None ("Leave As Is") — wig handling is opt-in per mod; the patcher
    // does not restructure outfits/skins unless the user asks it to.
    public WigHandlingMode DefaultWigHandlingMode { get; set; } = WigHandlingMode.None;

    // Whether ConvertToHeadParts re-tints a converted wig with the NPC's hair
    // color (see WigHairTintMode). Auto reproduces what the game shows without
    // this app: tinted where RaceMenu would tint the worn wig, untouched
    // otherwise. An absent field in an old Settings.json deserializes to Auto
    // (no migration). Precedence: NpcWigHairTintModes, then
    // ModSetting.ModWigHairTintMode, then this.
    public WigHairTintMode DefaultWigHairTintMode { get; set; } = WigHairTintMode.Auto;

    // Per-NPC override of the converted-wig hair tint mode, keyed by the TARGET NPC (the one
    // being patched, not the appearance donor), like WigHeadgearConflictChoices. An NPC with no
    // entry follows its mod's mode. Stored here rather than on ModSetting so it survives
    // VM_Mods.SaveModSettingsToModel; an absent field in an old Settings.json deserializes to
    // empty. Entries are not pruned when a selection changes: an entry for an NPC whose wig is
    // not converted is simply never read.
    public Dictionary<FormKey, WigHairTintMode> NpcWigHairTintModes { get; set; } = new();

    /// <summary>The stored converted-wig hair tint override for
    /// <paramref name="targetNpcFormKey"/>, or null when that NPC follows its mod's mode.</summary>
    public WigHairTintMode? GetNpcWigHairTintMode(FormKey targetNpcFormKey) =>
        NpcWigHairTintModes != null &&
        NpcWigHairTintModes.TryGetValue(targetNpcFormKey, out var mode)
            ? mode
            : null;

    /// <summary>Stores one converted-wig hair tint override for every NPC in
    /// <paramref name="targetNpcFormKeys"/>, replacing any earlier one. A null
    /// <paramref name="mode"/> removes the override instead, so the NPC follows its mod again.</summary>
    public void SetNpcWigHairTintMode(IEnumerable<FormKey> targetNpcFormKeys, WigHairTintMode? mode)
    {
        if (mode == null)
        {
            RemoveNpcWigHairTintModes(targetNpcFormKeys);
            return;
        }

        NpcWigHairTintModes ??= new();
        foreach (var npcFormKey in targetNpcFormKeys)
        {
            NpcWigHairTintModes[npcFormKey] = mode.Value;
        }
    }

    /// <summary>Forgets the converted-wig hair tint override of each NPC in
    /// <paramref name="targetNpcFormKeys"/>. Returns how many overrides were removed.</summary>
    public int RemoveNpcWigHairTintModes(IEnumerable<FormKey> targetNpcFormKeys)
    {
        if (NpcWigHairTintModes == null) return 0;
        int removed = 0;
        foreach (var npcFormKey in targetNpcFormKeys)
        {
            if (NpcWigHairTintModes.Remove(npcFormKey)) removed++;
        }
        return removed;
    }

    /// <summary>Forgets every per-NPC converted-wig hair tint override.</summary>
    public void ClearNpcWigHairTintModes() => NpcWigHairTintModes?.Clear();


    // Antlers are handled independently of hair-slot wigs (see AntlerHandlingMode).
    // Default None ("Leave As Is") — like wigs, antler handling is opt-in per mod;
    // an absent field in an old Settings.json deserializes to this default (no
    // migration).
    public AntlerHandlingMode DefaultAntlerHandlingMode { get; set; } = AntlerHandlingMode.None;

    // User-designated antler head parts from the 3D preview's "Set Antler Head
    // Parts" selector — for antler head parts whose names lack the "antler"
    // keyword (e.g. non-intelligible names the scan can't detect). Keyed by
    // EditorID with (mod, NPC) provenance so ManualAntlerBlockScope can restrict
    // blocking. Stored on the root Settings (not ModSetting) so it survives
    // VM_Mods.SaveModSettingsToModel, which rebuilds ModSettings from the VM list.
    // Eligibility only — actual removal still requires the mod's Antler Handling
    // Mode to be Remove (see IsAntlerHeadPart consumers).
    public AntlerBlockScope ManualAntlerBlockScope { get; set; } = AntlerBlockScope.AllNpcs;
    public List<ManualAntlerHeadPart> ManualAntlerHeadParts { get; set; } = new();

    // User wig designations from the 3D preview's "Set Wig Meshes" selector —
    // per-ArmorAddon, both directions: ManualWigArmatures promotes a hair-slot
    // ARMA the scan missed (or a false negative) to wig status; ManualNonWig-
    // Armatures vetoes a scan detection (false positive). Keyed by EditorID
    // with (mod, NPC) provenance, scope-filtered by ManualWigBlockScope
    // (reuses the AntlerBlockScope enum TYPE — the semantics are identical).
    // Stored on the root Settings (not ModSetting) so they survive
    // VM_Mods.SaveModSettingsToModel. Eligibility only — what actually happens
    // to an effective wig ARMA is gated by the mod's effective wig mode.
    public AntlerBlockScope ManualWigBlockScope { get; set; } = AntlerBlockScope.AllNpcs;
    public List<ManualWigArmature> ManualWigArmatures { get; set; } = new();
    public List<ManualWigArmature> ManualNonWigArmatures { get; set; } = new();

    // When a wig/antler is forwarded to an NPC's outfit but that outfit is assigned
    // at runtime by SkyPatcher or SPID, the record-level DefaultOutfit is overwritten
    // in game and the forwarded piece disappears. With this on, the patcher republishes
    // the outfit duplicate through whichever distributor contests it (see
    // ForwardedOutfitDistributor); with it off the NPC is only warned about.
    public bool PublishForwardedOutfitsToDistributors { get; set; } = true;

    // The user's answer, per NPC, to "Forward to Outfit would add this NPC's wig to an outfit
    // that already holds headgear on the same body slot" (see WigHeadgearChoice). Keyed by the
    // TARGET NPC (the one being patched, not the appearance donor), because the outfit the wig
    // would join is the target's. An NPC with no entry is forwarded as the wig mode asks and
    // listed in the end-of-run warnings. Only consulted while the conflict exists: under
    // ForwardToOutfit, or ForwardToSkin falling back to the outfit for an NPC with no skin record.
    // An absent field in an old Settings.json deserializes to empty.
    public Dictionary<FormKey, WigHeadgearChoice> WigHeadgearConflictChoices { get; set; } = new();

    /// <summary>The stored wig-and-headgear answer for <paramref name="targetNpcFormKey"/>, or
    /// null when the user has not answered for that NPC.</summary>
    public WigHeadgearChoice? GetWigHeadgearChoice(FormKey targetNpcFormKey) =>
        WigHeadgearConflictChoices != null &&
        WigHeadgearConflictChoices.TryGetValue(targetNpcFormKey, out var choice)
            ? choice
            : null;

    /// <summary>Stores one wig-and-headgear answer for every NPC in
    /// <paramref name="targetNpcFormKeys"/>, replacing any earlier answer.</summary>
    public void SetWigHeadgearChoice(IEnumerable<FormKey> targetNpcFormKeys, WigHeadgearChoice choice)
    {
        WigHeadgearConflictChoices ??= new();
        foreach (var npcFormKey in targetNpcFormKeys)
        {
            WigHeadgearConflictChoices[npcFormKey] = choice;
        }
    }

    /// <summary>Forgets the stored wig-and-headgear answer of each NPC in
    /// <paramref name="targetNpcFormKeys"/>. Returns how many answers were removed.</summary>
    public int RemoveWigHeadgearChoices(IEnumerable<FormKey> targetNpcFormKeys)
    {
        if (WigHeadgearConflictChoices == null) return 0;
        int removed = 0;
        foreach (var npcFormKey in targetNpcFormKeys)
        {
            if (WigHeadgearConflictChoices.Remove(npcFormKey)) removed++;
        }
        return removed;
    }

    /// <summary>Forgets every stored wig-and-headgear answer.</summary>
    public void ClearWigHeadgearChoices() => WigHeadgearConflictChoices?.Clear();

    // The user's answer, per NPC, to "this NPC's wig is carried in its outfit, and an installed
    // SPID or SkyPatcher outfit line names the NPC" (see RuntimeOutfitWigChoice). Keyed by the
    // TARGET NPC. Acted on only while that risk still exists for the NPC; an absent field in an
    // old Settings.json deserializes to empty.
    public Dictionary<FormKey, RuntimeOutfitWigChoice> RuntimeOutfitWigChoices { get; set; } = new();

    /// <summary>The stored runtime-outfit wig answer for <paramref name="targetNpcFormKey"/>, or
    /// null when the user has not answered for that NPC.</summary>
    public RuntimeOutfitWigChoice? GetRuntimeOutfitWigChoice(FormKey targetNpcFormKey) =>
        RuntimeOutfitWigChoices != null &&
        RuntimeOutfitWigChoices.TryGetValue(targetNpcFormKey, out var choice)
            ? choice
            : null;

    /// <summary>Stores one runtime-outfit wig answer for every NPC in
    /// <paramref name="targetNpcFormKeys"/>, replacing any earlier answer.</summary>
    public void SetRuntimeOutfitWigChoice(IEnumerable<FormKey> targetNpcFormKeys, RuntimeOutfitWigChoice choice)
    {
        RuntimeOutfitWigChoices ??= new();
        foreach (var npcFormKey in targetNpcFormKeys)
        {
            RuntimeOutfitWigChoices[npcFormKey] = choice;
        }
    }

    /// <summary>Forgets the stored runtime-outfit wig answer of each NPC in
    /// <paramref name="targetNpcFormKeys"/>. Returns how many answers were removed.</summary>
    public int RemoveRuntimeOutfitWigChoices(IEnumerable<FormKey> targetNpcFormKeys)
    {
        if (RuntimeOutfitWigChoices == null) return 0;
        int removed = 0;
        foreach (var npcFormKey in targetNpcFormKeys)
        {
            if (RuntimeOutfitWigChoices.Remove(npcFormKey)) removed++;
        }
        return removed;
    }

    /// <summary>Forgets every stored runtime-outfit wig answer.</summary>
    public void ClearRuntimeOutfitWigChoices() => RuntimeOutfitWigChoices?.Clear();

    // The antler counterpart (see RuntimeOutfitAntlerChoice): the user's per-NPC remedy for
    // "this NPC's antlers ride an outfit that an installed SPID or SkyPatcher line replaces".
    // Keyed by the TARGET NPC; acted on only while that loss exists and the mod's own antler
    // mode is Leave As Is. An absent field in an old Settings.json deserializes to empty.
    public Dictionary<FormKey, RuntimeOutfitAntlerChoice> RuntimeOutfitAntlerChoices { get; set; } = new();

    /// <summary>The stored runtime-outfit antler answer for <paramref name="targetNpcFormKey"/>,
    /// or null when the user has not answered for that NPC.</summary>
    public RuntimeOutfitAntlerChoice? GetRuntimeOutfitAntlerChoice(FormKey targetNpcFormKey) =>
        RuntimeOutfitAntlerChoices != null &&
        RuntimeOutfitAntlerChoices.TryGetValue(targetNpcFormKey, out var choice)
            ? choice
            : null;

    /// <summary>Stores one runtime-outfit antler answer for <paramref name="targetNpcFormKey"/>,
    /// replacing any earlier answer.</summary>
    public void SetRuntimeOutfitAntlerChoice(FormKey targetNpcFormKey, RuntimeOutfitAntlerChoice choice)
    {
        RuntimeOutfitAntlerChoices ??= new();
        RuntimeOutfitAntlerChoices[targetNpcFormKey] = choice;
    }

    /// <summary>Forgets the stored runtime-outfit antler answer of each NPC in
    /// <paramref name="targetNpcFormKeys"/>. Returns how many answers were removed.</summary>
    public int RemoveRuntimeOutfitAntlerChoices(IEnumerable<FormKey> targetNpcFormKeys)
    {
        if (RuntimeOutfitAntlerChoices == null) return 0;
        int removed = 0;
        foreach (var npcFormKey in targetNpcFormKeys)
        {
            if (RuntimeOutfitAntlerChoices.Remove(npcFormKey)) removed++;
        }
        return removed;
    }

    /// <summary>Forgets every stored runtime-outfit antler answer.</summary>
    public void ClearRuntimeOutfitAntlerChoices() => RuntimeOutfitAntlerChoices?.Clear();

    /// <summary>True when wig/antler handling is active for the current output
    /// mode: Create-and-Patch record mode, or SkyPatcher output in either
    /// PatchingMode. Inert in plain Create record mode.</summary>
    /// <summary>Whether the current output mode can act on wigs/antlers at all.
    /// Plain Create record mode cannot, so every handling mode reads as inert there
    /// whatever the dropdown says — which is a distinct thing to tell the user from
    /// "your mode is Leave As Is", hence public rather than folded into the
    /// resolvers (see <c>OutfitDisplayResolver.ComputeWigPersistence</c>).</summary>
    public bool WigHandlingActiveForOutputMode =>
        UsesSurrogates || PatchingMode == PatchingMode.CreateAndPatch;

    /// <summary>
    /// The wig handling mode that will actually apply to
    /// <paramref name="modSetting"/> on the next patch run: the per-mod override
    /// when set, else the global default — and None whenever wig handling is inert
    /// (no wigs detected from any source nor manually designated, or plain Create
    /// record mode; Create-and-Patch and SkyPatcher output both activate it).
    /// Wig-class only (antlers are gated
    /// separately by <see cref="GetEffectiveAntlerMode"/>). Centralized so the
    /// patcher, renderer, metadata stamp, and staleness checker all agree.
    /// </summary>
    public WigHandlingMode GetEffectiveWigMode(ModSetting? modSetting)
    {
        if (modSetting == null || !ModHasWigs(modSetting)) return WigHandlingMode.None;
        if (!WigHandlingActiveForOutputMode) return WigHandlingMode.None;
        return modSetting.ModWigHandlingMode ?? DefaultWigHandlingMode;
    }

    /// <summary>
    /// <see cref="GetEffectiveWigMode"/> refined for ONE NPC. ForwardToOutfit becomes
    /// <see cref="WigHandlingMode.ConvertToHeadParts"/> whenever the outfit field the patcher
    /// would write is inert (see <see cref="OutfitFieldIsInert"/>): forwarding a wig into a field
    /// the engine never reads would silently do nothing, so the patcher converts instead. Head
    /// parts have no equivalent flag — they ride the Traits data this app already owns.
    ///
    /// <para>Whole vanilla NPC classes are inventory-templated (generic Enc*/Treas*/Lvl* actors),
    /// so on a full load order this is the majority path for ForwardToOutfit, not an edge case:
    /// 1,621 of 3,550 NPCs on the measuring run. Centralized because the patcher decided this
    /// per NPC and the output validator did not, which reported every one of those conversions
    /// as an appearance mismatch.</para>
    /// </summary>
    /// <param name="writtenRecord">The record whose outfit field the run writes — the winning
    /// override in Create-and-Patch, the appearance record in plain Create.</param>
    public WigHandlingMode GetEffectiveWigModeForNpc(ModSetting? modSetting, INpcGetter? writtenRecord)
    {
        var mode = GetEffectiveWigMode(modSetting);
        if (mode != WigHandlingMode.ForwardToOutfit) return mode;
        return OutfitFieldIsInert(writtenRecord) ? WigHandlingMode.ConvertToHeadParts : mode;
    }

    // The per-NPC mode WITH the user's stored answers (WigHeadgearConflictChoices,
    // RuntimeOutfitWigChoices) is not here: an answer applies only while its conflict exists, and
    // only the records can say that. It is OutfitDisplayResolver.GetEffectiveWigModeForNpc, which
    // the patcher, the previews and the output validator all use. (Until 2.2.7 an overload here
    // honoured a stored "convert" without the records, so a stale answer outlived its conflict.)

    /// <summary>
    /// True when a DefaultOutfit written to <paramref name="writtenRecord"/> would never be worn:
    /// the engine takes the whole inventory, outfit included, from the Inventory template.
    /// Always false when a SkyPatcher INI is written (SkyPatcher output, or Recast Hybrid), where the
    /// outfit is delivered by directive rather than by the record field; always true for Recast
    /// alone, which has no way to deliver an outfit at all.
    /// </summary>
    public bool OutfitFieldIsInert(INpcGetter? writtenRecord) =>
        !SkyPatcherDirectivesAvailable
        && (UsesRecast || OutfitFieldIsInertByTemplate(writtenRecord));

    /// <summary>
    /// True when an outfit delivered for this NPC REPLACES what its Inventory template gives it:
    /// the NPC is dressed by a template, and the outfit arrives by SkyPatcher directive, which sets
    /// it on the actor regardless of the template flag. The mirror image of
    /// <see cref="OutfitFieldIsInert"/>, where the same NPC's outfit is written to a record field
    /// the engine never reads. Deliberate when Include Outfit is on (it is opt-in); callers use
    /// this to tell the user what the option did, not to block it.
    /// </summary>
    /// <param name="liveRecord">The NPC as the game has it: the winning override in the load
    /// order, whatever the patching mode, because a directive acts on the live actor.</param>
    public bool OutfitDirectiveReplacesTemplatedInventory(INpcGetter? liveRecord) =>
        SkyPatcherDirectivesAvailable && OutfitFieldIsInertByTemplate(liveRecord);

    /// <summary>
    /// True when the engine dresses <paramref name="record"/> from a template: it names a Template
    /// and carries the Inventory template flag. The record test alone, whatever the output mode;
    /// <see cref="OutfitFieldIsInert"/> and <see cref="OutfitDirectiveReplacesTemplatedInventory"/>
    /// say what that means for an outfit this app delivers. Read by the NPC list, which marks a
    /// template-dressed NPC whose selection includes an outfit.
    /// </summary>
    public static bool NpcIsDressedByTemplate(INpcGetter? record) => OutfitFieldIsInertByTemplate(record);

    private static bool OutfitFieldIsInertByTemplate(INpcGetter? writtenRecord) =>
        writtenRecord != null
        && writtenRecord.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Inventory)
        && writtenRecord.Template is { IsNull: false };

    /// <summary>
    /// The wig hair-tint mode <paramref name="modSetting"/> gives its NPCs: the per-mod
    /// override when set, else the global default. Gated on wig detection like
    /// <see cref="GetEffectiveWigMode"/>, but NOT on the output mode — the mode is only ever
    /// acted on by the wig→HeadPart converter, which runs behind the wig mode already.
    ///
    /// <para>This is the mod level only. An NPC can carry its own override; the patcher asks
    /// <see cref="GetEffectiveWigHairTintMode(ModSetting, FormKey)"/>. Use this overload to show
    /// what an NPC with no override of its own would get. The mode is a request, not the
    /// outcome: under <see cref="WigHairTintMode.Auto"/> whether a wig is tinted is decided per
    /// NPC by <c>WigHairTintDecision.ShouldTint</c>.</para>
    /// </summary>
    public WigHairTintMode GetEffectiveWigHairTintMode(ModSetting? modSetting)
    {
        if (modSetting == null || !ModHasWigs(modSetting)) return DefaultWigHairTintMode;
        return modSetting.ModWigHairTintMode ?? DefaultWigHairTintMode;
    }

    /// <summary>
    /// The wig hair-tint mode that applies to ONE NPC: its own override
    /// (<see cref="NpcWigHairTintModes"/>) when it has one, else what
    /// <see cref="GetEffectiveWigHairTintMode(ModSetting)"/> gives its mod. The NPC override is
    /// not gated on wig detection: it was set for that NPC on purpose.
    /// </summary>
    /// <param name="targetNpcFormKey">The NPC being patched (the key of the selection), not the
    /// appearance donor.</param>
    public WigHairTintMode GetEffectiveWigHairTintMode(ModSetting? modSetting, FormKey targetNpcFormKey)
    {
        return GetNpcWigHairTintMode(targetNpcFormKey) ?? GetEffectiveWigHairTintMode(modSetting);
    }

    /// <summary>
    /// The template handling mode that will actually apply to
    /// <paramref name="modSetting"/> on the next patch run: the per-mod override when set,
    /// else the global <see cref="TemplateHandlingMode"/>. Unlike the wig/antler resolvers
    /// there is no output-mode gate (the mode applies to record and SkyPatcher output alike)
    /// and no detection gate — for a mod with no templated NPCs every chain classifies as
    /// NotTemplated and the mode is inert, so a stale override cannot mispatch anything.
    /// </summary>
    public TemplateHandlingMode GetEffectiveTemplateHandlingMode(ModSetting? modSetting) =>
        ResolveTemplateHandlingMode(modSetting?.ModTemplateHandlingMode);

    /// <summary>
    /// <see cref="GetEffectiveTemplateHandlingMode"/> for callers that hold the per-mod override
    /// without the model — the view models keep it on <c>VM_ModSetting</c>. Separate name rather
    /// than an overload: <c>GetEffectiveTemplateHandlingMode(null)</c> is an existing call and
    /// would become ambiguous.
    /// </summary>
    public TemplateHandlingMode ResolveTemplateHandlingMode(TemplateHandlingMode? perModOverride) =>
        perModOverride ?? TemplateHandlingMode;

    /// <summary>
    /// The antler handling mode that will actually apply to
    /// <paramref name="modSetting"/> on the next patch run. Mirrors
    /// <see cref="GetEffectiveWigMode"/> but gates on the antler detection sets
    /// (any of ARMO / ArmorAddon / HeadPart) and resolves against
    /// <see cref="DefaultAntlerHandlingMode"/>.
    /// </summary>
    public AntlerHandlingMode GetEffectiveAntlerMode(ModSetting? modSetting)
    {
        if (modSetting == null || !ModHasAntlers(modSetting)) return AntlerHandlingMode.None;
        if (!WigHandlingActiveForOutputMode) return AntlerHandlingMode.None;
        return modSetting.ModAntlerHandlingMode ?? DefaultAntlerHandlingMode;
    }

    /// <summary>Whether a head part with EditorID <paramref name="editorId"/> is a
    /// USER-designated antler for (<paramref name="modName"/>,
    /// <paramref name="npcFormKey"/>) under the current
    /// <see cref="ManualAntlerBlockScope"/>. Eligibility only — removal still
    /// requires the mod's Antler Handling Mode to be Remove.</summary>
    public bool IsManualAntlerHeadPart(string? editorId, string? modName, FormKey npcFormKey)
    {
        if (string.IsNullOrEmpty(editorId)) return false;
        var entry = ManualAntlerHeadParts.FirstOrDefault(
            d => string.Equals(d.EditorId, editorId, StringComparison.OrdinalIgnoreCase));
        if (entry == null || entry.Sources.Count == 0) return false;
        return ManualAntlerBlockScope switch
        {
            AntlerBlockScope.SameMod => !string.IsNullOrEmpty(modName) &&
                entry.Sources.Any(s => string.Equals(s.ModName, modName, StringComparison.OrdinalIgnoreCase)),
            AntlerBlockScope.SpecificNpc => entry.Sources.Any(s => s.NpcFormKey == npcFormKey),
            _ => true, // AllNpcs
        };
    }

    /// <summary>Whether a head part is an antler for
    /// <paramref name="modSetting"/> — scan-detected (by FormKey) OR
    /// user-designated (by EditorID, scope-filtered). This is ELIGIBILITY, mode
    /// independent; the callers gate removal on the effective antler mode being
    /// Remove. The single per-head-part antler test for patcher/renderer/validator.</summary>
    public bool IsAntlerHeadPart(ModSetting modSetting, FormKey headPartFormKey, string? headPartEditorId,
        FormKey npcFormKey)
        => modSetting.DetectedAntlerHeadParts.Contains(headPartFormKey) ||
           IsManualAntlerHeadPart(headPartEditorId, modSetting.DisplayName, npcFormKey);

    /// <summary>Whether the user made any manual antler designation IN
    /// <paramref name="modName"/> (its DisplayName appears in some designation's
    /// Sources). Gates that mod's antler handling + dropdown so a manual-only mod
    /// can still be set to Remove.</summary>
    public bool ModHasManualAntlerDesignation(string? modName)
        => !string.IsNullOrEmpty(modName) && ManualAntlerHeadParts.Any(
            d => d.Sources.Any(s => string.Equals(s.ModName, modName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Adds a manual antler designation for a head part EditorID, tagged
    /// with the mod + NPC it was made on (idempotent per source).</summary>
    public void AddManualAntlerHeadPart(string editorId, string modName, FormKey npcFormKey)
    {
        if (string.IsNullOrEmpty(editorId)) return;
        var entry = ManualAntlerHeadParts.FirstOrDefault(
            d => string.Equals(d.EditorId, editorId, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            entry = new ManualAntlerHeadPart { EditorId = editorId };
            ManualAntlerHeadParts.Add(entry);
        }
        if (!entry.Sources.Any(s => s.NpcFormKey == npcFormKey &&
                string.Equals(s.ModName, modName, StringComparison.OrdinalIgnoreCase)))
        {
            entry.Sources.Add(new AntlerHeadPartSource { ModName = modName, NpcFormKey = npcFormKey });
        }
    }

    /// <summary>Removes the (mod, NPC) source of a manual antler designation;
    /// drops the whole entry when its last source is gone.</summary>
    public void RemoveManualAntlerHeadPart(string editorId, string modName, FormKey npcFormKey)
    {
        if (string.IsNullOrEmpty(editorId)) return;
        var entry = ManualAntlerHeadParts.FirstOrDefault(
            d => string.Equals(d.EditorId, editorId, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return;
        entry.Sources.RemoveAll(s => s.NpcFormKey == npcFormKey &&
            string.Equals(s.ModName, modName, StringComparison.OrdinalIgnoreCase));
        if (entry.Sources.Count == 0) ManualAntlerHeadParts.Remove(entry);
    }

    /// <summary>Whether a mod has any antlers at all — scan-detected OR
    /// manually designated in it. Gates antler handling and the per-mod dropdown
    /// (a manual-only mod still needs the mode dropdown so it can be set to
    /// Remove).</summary>
    public bool ModHasAntlers(ModSetting? modSetting)
    {
        if (modSetting == null) return false;
        return modSetting.HasDetectedAntlers || ModHasManualAntlerDesignation(modSetting.DisplayName);
    }

    /// <summary>Scope-filtered lookup in one of the manual wig lists.</summary>
    private bool IsInManualWigList(List<ManualWigArmature> list, string? editorId, string? modName,
        FormKey npcFormKey)
    {
        if (string.IsNullOrEmpty(editorId)) return false;
        var entry = list.FirstOrDefault(
            d => string.Equals(d.EditorId, editorId, StringComparison.OrdinalIgnoreCase));
        if (entry == null || entry.Sources.Count == 0) return false;
        return ManualWigBlockScope switch
        {
            AntlerBlockScope.SameMod => !string.IsNullOrEmpty(modName) &&
                entry.Sources.Any(s => string.Equals(s.ModName, modName, StringComparison.OrdinalIgnoreCase)),
            AntlerBlockScope.SpecificNpc => entry.Sources.Any(s => s.NpcFormKey == npcFormKey),
            _ => true, // AllNpcs
        };
    }

    /// <summary>Whether an ArmorAddon EditorID is USER-designated as a wig for
    /// (<paramref name="modName"/>, <paramref name="npcFormKey"/>) under the
    /// current <see cref="ManualWigBlockScope"/>.</summary>
    public bool IsManualWigArmature(string? editorId, string? modName, FormKey npcFormKey)
        => IsInManualWigList(ManualWigArmatures, editorId, modName, npcFormKey);

    /// <summary>Whether an ArmorAddon EditorID is USER-designated as NOT a wig
    /// (a vetoed scan false positive) for (<paramref name="modName"/>,
    /// <paramref name="npcFormKey"/>) under the current
    /// <see cref="ManualWigBlockScope"/>.</summary>
    public bool IsManualNonWigArmature(string? editorId, string? modName, FormKey npcFormKey)
        => IsInManualWigList(ManualNonWigArmatures, editorId, modName, npcFormKey);

    /// <summary>Whether a WNAM-carried ArmorAddon is an EFFECTIVE wig for
    /// <paramref name="modSetting"/>: scan-detected (by FormKey) and not
    /// manually vetoed, OR manually designated (by EditorID, scope-filtered).
    /// This is ELIGIBILITY, mode independent; callers gate what happens on the
    /// effective wig mode. The single per-ARMA wig test for
    /// patcher/renderer/validator.</summary>
    public bool IsWigArmature(ModSetting modSetting, FormKey armaFormKey, string? armaEditorId,
        FormKey npcFormKey)
    {
        if (IsManualWigArmature(armaEditorId, modSetting.DisplayName, npcFormKey)) return true;
        return modSetting.DetectedWigArmatures.Contains(armaFormKey) &&
               !IsManualNonWigArmature(armaEditorId, modSetting.DisplayName, npcFormKey);
    }

    /// <summary>Whether the user made any positive wig designation IN
    /// <paramref name="modName"/>. Gates that mod's wig handling + dropdown so
    /// a manual-only mod can still pick a wig mode.</summary>
    public bool ModHasManualWigDesignation(string? modName)
        => !string.IsNullOrEmpty(modName) && ManualWigArmatures.Any(
            d => d.Sources.Any(s => string.Equals(s.ModName, modName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Adds a manual wig designation (<paramref name="isWig"/> true =
    /// the positive list, false = the not-a-wig veto list) for an ArmorAddon
    /// EditorID, tagged with the mod + NPC it was made on (idempotent per
    /// source). Adding to one list removes the same (EditorID, source) from the
    /// other — a designation is a single checkbox, never both directions.</summary>
    public void AddManualWigArmature(string editorId, string modName, FormKey npcFormKey, bool isWig)
    {
        if (string.IsNullOrEmpty(editorId)) return;
        RemoveManualWigArmature(editorId, modName, npcFormKey, !isWig);
        var list = isWig ? ManualWigArmatures : ManualNonWigArmatures;
        var entry = list.FirstOrDefault(
            d => string.Equals(d.EditorId, editorId, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            entry = new ManualWigArmature { EditorId = editorId };
            list.Add(entry);
        }
        if (!entry.Sources.Any(s => s.NpcFormKey == npcFormKey &&
                string.Equals(s.ModName, modName, StringComparison.OrdinalIgnoreCase)))
        {
            entry.Sources.Add(new WigArmatureSource { ModName = modName, NpcFormKey = npcFormKey });
        }
    }

    /// <summary>Removes the (mod, NPC) source of a manual wig designation from
    /// the requested list; drops the whole entry when its last source is gone.</summary>
    public void RemoveManualWigArmature(string editorId, string modName, FormKey npcFormKey, bool isWig)
    {
        if (string.IsNullOrEmpty(editorId)) return;
        var list = isWig ? ManualWigArmatures : ManualNonWigArmatures;
        var entry = list.FirstOrDefault(
            d => string.Equals(d.EditorId, editorId, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return;
        entry.Sources.RemoveAll(s => s.NpcFormKey == npcFormKey &&
            string.Equals(s.ModName, modName, StringComparison.OrdinalIgnoreCase));
        if (entry.Sources.Count == 0) list.Remove(entry);
    }

    /// <summary>Whether a mod has any wigs at all — scan-detected (either
    /// source) OR manually designated in it. Gates wig handling and the per-mod
    /// dropdown (a manual-only mod still needs the mode dropdown).</summary>
    public bool ModHasWigs(ModSetting? modSetting)
    {
        if (modSetting == null) return false;
        return modSetting.HasWigSources || ModHasManualWigDesignation(modSetting.DisplayName);
    }

    /// <summary>The scan-recorded wig sources <paramref name="npcFormKey"/>
    /// actually carries in <paramref name="modSetting"/>, filtered to the ones
    /// that are EFFECTIVE wigs right now: WornArmor candidates pass through
    /// <see cref="IsWigArmature"/> (scan detection + manual promotions and
    /// vetoes), Outfit entries through
    /// <see cref="ModSetting.DetectedWigArmors"/> membership. A pure lookup
    /// over the per-NPC association map persisted at analysis time
    /// (<see cref="ModSetting.NpcWigSources"/>) — no record resolution and no
    /// environment dependency, so it is safe anywhere including VM
    /// constructors. Drives the mugshot tile's "has wig" badge; entry order is
    /// preserved from the scan (WornArmor entries before Outfit ones).</summary>
    public List<NpcWigSource> GetEffectiveNpcWigSources(ModSetting? modSetting, FormKey npcFormKey)
    {
        var result = new List<NpcWigSource>();
        if (modSetting == null) return result;
        if (!modSetting.NpcWigSources.TryGetValue(npcFormKey, out var entries) || entries == null)
        {
            return result;
        }
        foreach (var entry in entries)
        {
            if (entry == null) continue;
            bool effective = entry.Kind == NpcWigSourceKind.WornArmor
                ? IsWigArmature(modSetting, entry.RecordFormKey, entry.EditorId, npcFormKey)
                : modSetting.DetectedWigArmors.Contains(entry.RecordFormKey);
            if (effective) result.Add(entry);
        }
        return result;
    }

    /// <summary>True when either wig or antler handling will act on
    /// <paramref name="modSetting"/> this run — the patcher's outer gate.</summary>
    public bool WigOrAntlerHandlingActive(ModSetting? modSetting) =>
        GetEffectiveWigMode(modSetting) != WigHandlingMode.None ||
        GetEffectiveAntlerMode(modSetting) != AntlerHandlingMode.None;

    /// <summary>
    /// The wig handling mode the RENDERER depicts for <paramref name="modSetting"/>.
    /// Identical to <see cref="GetEffectiveWigMode"/> except that the dev/harness
    /// override <see cref="InternalMugshotSettings.WigModeOverride"/> (when set and
    /// the mod has wig detections) wins regardless of output mode, so RenderHarness
    /// variants can A/B the modes without touching the patching settings.
    /// </summary>
    public WigHandlingMode GetEffectiveRenderWigMode(ModSetting? modSetting)
    {
        if (modSetting == null || !ModHasWigs(modSetting)) return WigHandlingMode.None;
        if (InternalMugshot.WigModeOverride is { } forced) return forced;
        return GetEffectiveWigMode(modSetting);
    }

    /// <summary>The antler handling mode the RENDERER depicts. Mirrors
    /// <see cref="GetEffectiveRenderWigMode"/> with the antler harness override
    /// <see cref="InternalMugshotSettings.AntlerModeOverride"/>.</summary>
    public AntlerHandlingMode GetEffectiveRenderAntlerMode(ModSetting? modSetting)
    {
        if (modSetting == null || !ModHasAntlers(modSetting)) return AntlerHandlingMode.None;
        if (InternalMugshot.AntlerModeOverride is { } forced) return forced;
        return GetEffectiveAntlerMode(modSetting);
    }

    // UI / Other
    public bool ShowNpcDescriptions { get; set; } = true;
    public bool ShowSingleOptionNpcs { get; set; } = true;
    public bool ShowUnloadedNpcs { get; set; } = true;
    public bool ShowSkyPatcherTemplates { get; set; } = false;
    public bool ShowUninstalledMods { get; set; } = true;
    public bool AutoAdvanceAfterSelection { get; set; } = true;
    public List<ModSetting> ModSettings { get; set; } = new();
    // The string is the ModName, the FormKey is the NPC within that mod providing the appearance.
    public Dictionary<FormKey, (string ModName, FormKey NpcFormKey)> SelectedAppearanceMods { get; set; } = new();
    // Key: FormKey of NPC receiving the appearance.
    // Value: A set of tuples, where each tuple represents a "guest" mugshot.
    // Tuple: (string ModName of the guest appearance, FormKey of the guest NPC, string DisplayName of the guest NPC).
    public Dictionary<FormKey, HashSet<(string ModName, FormKey NpcFormKey, string NpcDisplayName)>> GuestAppearances { get; set; } = new();
    // Subset of GuestAppearances created by the Randomize feature (NOT manual shares).
    // Tracked so a re-randomize can remove its own previous shares without disturbing the
    // user's curated/manual shares. Same tuple shape as GuestAppearances.
    public Dictionary<FormKey, HashSet<(string ModName, FormKey NpcFormKey, string NpcDisplayName)>> RandomizedGuestAppearances { get; set; } = new();
    // NPCs whose CURRENT selection was assigned by the Randomize feature (own face OR shared),
    // mapped to the (mod, sourceNpc) it assigned. Lets "Clear Randomized NPCs" deselect only the
    // NPCs still carrying a randomized choice (manual overrides are left alone). Same shape as
    // SelectedAppearanceMods.
    public Dictionary<FormKey, (string ModName, FormKey NpcFormKey)> RandomizedSelections { get; set; } = new();
    public HashSet<string> HiddenModNames { get; set; } = new();
    public Dictionary<FormKey, HashSet<string>> HiddenModsPerNpc { get; set; } = new();
    public HashSet<FormKey> CachedSkyPatcherTemplates { get; set; } = new();
    // Sorted, distinct race Names + EditorIDs across the NPCs in the menu (their
    // winning-override races), used to populate the Race filter's editable combo.
    // Cached so the combo populates instantly at startup without re-scanning;
    // recomputed at the end of NPC-list initialization (i.e. on load and Refresh).
    public List<string> CachedFilterRaces { get; set; } = new();
    public Dictionary<FormKey, HashSet<string>> NpcGroupAssignments { get; set; } = new();

    /// <summary>
    /// Rebuilds every <see cref="NpcGroupAssignments"/> set as trimmed, case-insensitive names.
    /// The UI creates these sets with OrdinalIgnoreCase and trims what it adds, but JSON
    /// deserialization builds plain (case-sensitive) HashSets, so after a restart adding "riften"
    /// to an NPC already in "Riften" — or "Riften" to one stored as "Riften " by an older version —
    /// gave that NPC the group twice. Empty sets and blank names are dropped.
    /// </summary>
    public void NormalizeNpcGroupAssignments()
    {
        NpcGroupAssignments = (NpcGroupAssignments ?? new())
            .Select(kv => (kv.Key, Groups: new HashSet<string>(
                (kv.Value ?? new()).Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()),
                StringComparer.OrdinalIgnoreCase)))
            .Where(x => x.Groups.Count > 0)
            .ToDictionary(x => x.Key, x => x.Groups);
    }
    public Dictionary<FormKey, OutfitOverride> NpcOutfitOverrides { get; set; } = new();

    // Per-NPC override of the character-preview / mugshot attire toggles
    // (Include Default Outfit / Include Headgear). Keyed by the NPC record that
    // is actually rendered (the appearance source NPC) — for the common case of
    // a mod overriding the same NPC, that equals the NPC selected in the list.
    // When an entry exists with OverrideGlobalAttire == true, the renderer,
    // mugshot generator, metadata stamp, and staleness checker all use the
    // per-NPC IncludeDefaultOutfit / IncludeHeadgear instead of the global
    // InternalMugshot values. See GetEffectiveAttireFlags.
    public Dictionary<FormKey, NpcRenderOverride> NpcRenderOverrides { get; set; } = new();

    /// <summary>
    /// Returns the effective Include Default Outfit / Include Headgear flags for
    /// rendering <paramref name="npcFormKey"/>: the per-NPC override when one is
    /// present and enabled, otherwise the global <see cref="InternalMugshot"/>
    /// values. Centralized so the renderer, metadata stamp, and staleness checker
    /// all agree on what a given NPC's mugshot should depict.
    /// </summary>
    public (bool IncludeDefaultOutfit, bool IncludeHeadgear) GetEffectiveAttireFlags(FormKey npcFormKey)
    {
        bool outfit, headgear;
        if (NpcRenderOverrides.TryGetValue(npcFormKey, out var ovr) && ovr != null && ovr.OverrideGlobalAttire)
        {
            (outfit, headgear) = (ovr.IncludeDefaultOutfit, ovr.IncludeHeadgear);
        }
        else
        {
            (outfit, headgear) = (InternalMugshot.IncludeDefaultOutfit, InternalMugshot.IncludeHeadgear);
        }
        // Outfit is the dominant toggle: headgear is part of the outfit, so it
        // never renders on its own (Outfit Off / Headgear On == Outfit Off /
        // Headgear Off). Normalizing here keeps the renderer, metadata stamp and
        // staleness checker agreed, and avoids a spurious re-render when the
        // (inert) headgear flag changes while the outfit is off.
        return (outfit, headgear && outfit);
    }
    public HashSet<ModKey> ImportFromLoadOrderExclusions { get; set; } = new();
    public HashSet<(FormKey NpcFormKey, string ModName)> FavoriteFaces { get; set; } = new();
    public bool HideUsedFavoriteFaces { get; set; }
    // Named groups the user assigns to favorite faces, entirely separate from
    // NpcGroupAssignments (which groups NPCs in the main menu). Keyed per favorite
    // face — the (source NpcFormKey, ModName) pair that identifies a FavoriteFaces
    // entry — so the same source NPC favorited from two different mods can be
    // grouped independently. Stored as a list of records rather than a
    // Dictionary<(FormKey, string), ...> because a ValueTuple dictionary key does
    // not round-trip through Newtonsoft (it would be ToString()'d on write). Absent
    // from pre-feature Settings.json, so it simply deserializes to an empty list.
    public List<FavoriteFaceGroupAssignment> FavoriteFacesGroupAssignments { get; set; } = new();
    public bool NormalizeImageDimensions { get; set; } = false;
    public int MaxMugshotsToFit { get; set; } = 50;
    public int MaxNpcsPerPageSummaryView { get; set; } = 100;
    public bool SuppressPopupWarnings { get; set; } = false;
    public Language? LocalizationLanguage { get; set; } = null;
    // Language of N.P.C.2's own interface (Languages/<code>.json), separate from
    // LocalizationLanguage above, which picks the game string files NPC names are read from.
    // Stored as the file's culture code ("de", "uk"), since some interface languages are not game
    // languages. Null = follow the Windows display language. Takes effect at the next start.
    public string? InterfaceLanguage { get; set; } = null;
    public bool IsDarkMode { get; set; } = true;
    public string? ThemeName { get; set; }
    public string TabStyle { get; set; } = "Underline";
    public string NpcSelectionIndicator { get; set; } = "Text Color";
    public string CotRKeyword { get; set; } = "CotR";
    
    // --- NPC Display ---
    public bool ShowNpcNameInList { get; set; } = true;
    public bool ShowNpcEditorIdInList { get; set; }
    public bool ShowNpcFormKeyInList { get; set; }
    public bool ShowNpcFormIdInList { get; set; }
    public string NpcListSeparator { get; set; } = " | ";
    public bool ShowTemplateStatusInList { get; set; } = true;
    public TemplateIconPosition TemplateIconPosition { get; set; } = TemplateIconPosition.Right;
    // NPC list as a template tree: each templated NPC under the NPC it takes its face from
    // (winning override, or the selected appearance mod's record in Create mode).
    public bool GroupTemplatedNpcsInList { get; set; }
    // NPC list: non-templated NPCs sharing an in-game name grouped under the first in sort order.
    public bool GroupSameNameNpcsInList { get; set; }
    // Hide templated NPCs that will inherit their face from a template NPC that already has a selection.
    public bool HideInheritingTemplatedNpcs { get; set; }

    // EasyNPC Interchangeability / Settings
    public Dictionary<FormKey, ModKey> EasyNpcDefaultPlugins { get; set; } = new(); 
    public HashSet<ModKey> EasyNpcDefaultPluginExclusions { get; set; } = new() { ModKey.FromFileName("Synthesis.esp")};
    public bool AddMissingNpcsOnUpdate { get; set; } = false;
    
    // Bat File Settings
    public string BatFilePreCommands { get; set; } = string.Empty;
    public string BatFilePostCommands { get; set; } = string.Empty;

    // Zoom Control Settings
    public double NpcsViewZoomLevel { get; set; } = 100.0; 
    public bool NpcsViewIsZoomLocked { get; set; } = false;
    public double ModsViewZoomLevel { get; set; } = 100.0; 
    public bool ModsViewIsZoomLocked { get; set; } = false;
    public double SummaryViewZoomLevel { get; set; } = 100.0;
    public bool SummaryViewIsZoomLocked { get; set; } = false;

    // Splitter Positions — pixel width of each view's left panel, remembered across
    // sessions. 0 means "the user has never dragged it", in which case the view keeps
    // its own default (NPCs: the XAML's 250px; Mods: 25% of the available width).
    // Restored positions are re-clamped on load, so a width saved on a wider monitor
    // can't squeeze the right pane below its MinWidth.
    public double NpcsViewLeftPanelWidth { get; set; } = 0;
    public double ModsViewLeftPanelWidth { get; set; } = 0;

    // Collapsed header group boxes in the NPCs view's settings bar, keyed by the group's
    // caption. Only collapsed groups are stored, so an absent key means expanded and any
    // group added later defaults to open without a migration.
    public HashSet<string> NpcsViewCollapsedGroups { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Expander state for the Settings view's sections, keyed by the section's caption.
    // Unlike NpcsViewCollapsedGroups the sections don't share one default (most start
    // closed, a few start open), so state is stored explicitly rather than as a
    // collapsed-only set — but only for sections the user has actually toggled. An absent
    // key therefore still means "use that section's built-in default" (VM_Settings), so a
    // section added later needs no migration.
    public Dictionary<string, bool> SettingsViewExpandedSections { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    // Last Selected NPC ***
    public FormKey LastSelectedNpcFormKey { get; set; } // Will be FormKey.Null if none or invalid
    
    // --- Mugshot Fallback Settings ---
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(false)]
    public bool UseFaceFinderFallback { get; set; } = false;
    
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(false)]
    public bool LogFaceFinderRequests { get; set; } = false;
    
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(true)]
    public bool CacheFaceFinderImages { get; set; } = true;
    public HashSet<string> CachedFaceFinderPaths { get; set; } = new();
    public MugshotSearchMode SelectedMugshotSearchModeFF { get; set; } = MugshotSearchMode.Fast;
    public Dictionary<string, List<string>> FaceFinderModNameMappings { get; set; } = new();

    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(false)]
    public bool UsePortraitCreatorFallback { get; set; } = false;

    // Gates the LiveTile entry in MugshotSourcePriority: when true, selecting an
    // NPC may resolve a tile's display to an embedded live 3D viewport (rendered
    // on demand) instead of a static image. Does NOT gate the per-tile
    // "Make Live Tile" context-menu toggle, which is always available.
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(false)]
    public bool EnableLiveTilesOnSelection { get; set; } = false;

    // Order in which the mugshot sources are tried at resolution time.
    // The list is user-rearrangeable via a drag-and-drop widget in the settings
    // menu. Disabled sources (UseFaceFinderFallback off / UsePortraitCreatorFallback
    // off / no curated MugshotsFolder) are skipped in-place rather than reordered,
    // so re-enabling restores the user's previous priority choice. LoadSettings
    // back-fills missing entries so old JSONs lacking the field load cleanly.
    public List<MugshotSourceType> MugshotSourcePriority { get; set; } = new()
    {
        MugshotSourceType.DownloadedMugshots,
        MugshotSourceType.FaceFinder,
        MugshotSourceType.AutoGeneration,
    };

    // Which mugshot renderer to use when UsePortraitCreatorFallback fires.
    // Internal = in-process .NET CharacterViewer; Legacy = NPC Portrait Creator subprocess.
    public MugshotRenderer SelectedRenderer { get; set; } = MugshotRenderer.Internal;

    // Configuration block for the Internal renderer. Persisted as a nested object
    // so the legacy fields below aren't shadowed when the user toggles back.
    public InternalMugshotSettings InternalMugshot { get; set; } = new();

    // -- Portrait Creator Parameters --
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
    [DefaultValue(4)]
    public int MaxParallelPortraitRenders { get; set; } = 4;    
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
    [DefaultValue(true)]
    public bool AutoUpdateOldMugshots { get; set; } = true;
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
    [DefaultValue(true)]
    public bool AutoUpdateStaleMugshots { get; set; } = true;

    /// <summary>When on, an Internal-renderer mugshot whose stamped metadata
    /// records any missing BASE NPC assets (the NPC's own head/body/hair meshes
    /// or textures, or a FaceGen mismatch) is treated as stale, prompting the
    /// next session to re-render it (and pick up newly-installed assets). Off
    /// keeps the wireframe/placeholder PNG in place across sessions. Missing
    /// OUTFIT/headgear assets have their own toggle
    /// (<see cref="AutoUpdateMugshotsWithMissingOutfitAssets"/>). Independent of
    /// <see cref="AutoUpdateStaleMugshots"/>, which gates the settings-hash
    /// drift check.</summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
    [DefaultValue(true)]
    public bool AutoUpdateMugshotsWithMissingAssets { get; set; } = true;

    /// <summary>The outfit-side counterpart of
    /// <see cref="AutoUpdateMugshotsWithMissingAssets"/>: when on, a mugshot whose
    /// stamped metadata records missing outfit/headgear meshes or textures is
    /// re-rendered on the next session so newly-installed attire assets fill in.
    /// (Broken outfit physics links are excluded — nothing you install can fix a
    /// stale link inside the mod, so they never re-render.) Off keeps the PNG in
    /// place across sessions.</summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
    [DefaultValue(true)]
    public bool AutoUpdateMugshotsWithMissingOutfitAssets { get; set; } = true;

    /// <summary>Controls the "Generate All Mugshots" batch: when on, NPCs whose
    /// Internal-renderer render reports any missing meshes or textures are
    /// skipped (no PNG is written) so the gallery only persists complete
    /// renders. Off lets the wireframe-placeholder PNG be saved as before.
    /// Per-tile renders (clicking an NPC) ignore this — the user there wants
    /// to see the wireframe and the overlay rather than a silent skip.</summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
    [DefaultValue(true)]
    public bool AssetValidatedMugshotsOnly { get; set; } = true;

    [JsonConverter(typeof(PortraitCameraModeConverter))]
    public PortraitCameraMode SelectedCameraMode { get; set; } = PortraitCameraMode.Portrait;
    // These should match the defaults or CLI options in your C++ app
    public string DefaultLightingJsonString { get; set; } = @"
{
    ""lights"": [
        {
            ""color"": [
                1.0,
                0.8799999952316284,
                0.699999988079071
            ],
            ""intensity"": 0.6499999761581421,
            ""type"": ""ambient""
        },
        {
            ""color"": [
                1.0,
                0.8500000238418579,
                0.6499999761581421
            ],
            ""direction"": [
                -0.0798034518957138,
                -0.99638432264328,
                -0.029152285307645798
            ],
            ""intensity"": 1.600000023841858,
            ""type"": ""directional""
        },
        {
            ""color"": [
                1.0,
                0.8700000047683716,
                0.6800000071525574
            ],
            ""direction"": [
                0.12252168357372284,
                -0.6893905401229858,
                0.7139532566070557
            ],
            ""intensity"": 0.800000011920929,
            ""type"": ""directional""
        }
    ]
}";
    [JsonConverter(typeof(ColorJsonConverter))] // Apply the converter
    public Color MugshotBackgroundColor { get; set; } = Color.FromRgb(58, 61, 64);
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(true)]
    public bool EnableNormalMapHack { get; set; } = true;
    
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(true)]
    public bool UseModdedFallbackTextures { get; set; } = true;

    
    public float VerticalFOV { get; set; } = 25;
    
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(0.20f)]
    public float HeadTopOffset { get; set; } = 0.0f;

    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(-0.05f)]
    public float HeadBottomOffset { get; set; } = -0.05f;
    
    // Fixed camera position properties
    public float CamX { get; set; } = 0.0f;
    public float CamY { get; set; } = 0.0f;
    public float CamZ { get; set; } = 0.0f;
    public float CamPitch { get; set; } = 2.0f;
    public float CamYaw { get; set; } = 90.0f;
    public float CamRoll { get; set; } = 0.0f;
    
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(750)]
    public int ImageXRes { get; set; } = 750;
    
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate), DefaultValue(750)]
    public int ImageYRes { get; set; } = 750;
    public HashSet<string> GeneratedMugshotPaths { get; set; } = new();
    public MugshotSearchMode SelectedMugshotSearchModePC { get; set; } = MugshotSearchMode.Fast;

    // ── FaceGen Analysis (per-mugshot polycount / size overlay) ───────────────
    // Opt-in. When on, each tile parses its FaceGen NIF (or just stats its file
    // size) to surface authoring metrics — chiefly for spotting absurdly heavy
    // hair / head meshes. Persisted stats live in FaceGenAnalysisCache below,
    // SHA-keyed so a mod re-install / author update auto-invalidates the entry.
    public bool EnableFaceGenAnalysis { get; set; } = false;
    public bool ReportFaceGenSize { get; set; } = true;
    public bool ReportFaceGenPolys { get; set; } = true;
    public bool ReportFaceGenVerts { get; set; } = false;
    public FaceGenAnalysisDisplayMode FaceGenDisplayMode { get; set; } = FaceGenAnalysisDisplayMode.TextOverlay;
    public double FaceGenTextHeightPercent { get; set; } = 8.0;
    public FaceGenTooltipPosition FaceGenTooltipPosition { get; set; } = FaceGenTooltipPosition.CenterLeft;
    public FaceGenHighlightCriterion FaceGenHighlightCriterion { get; set; } = FaceGenHighlightCriterion.Spectrum;
    public double FaceGenHighlightThreshold { get; set; } = 25.0;
    [JsonConverter(typeof(ColorJsonConverter))]
    public Color FaceGenHighlightColor { get; set; } = Colors.Red;
    [JsonConverter(typeof(ColorJsonConverter))]
    public Color FaceGenNoHighlightColor { get; set; } = Colors.White;
    [JsonConverter(typeof(ColorJsonConverter))]
    public Color FaceGenSpectrumLowColor { get; set; } = Colors.Blue;
    [JsonConverter(typeof(ColorJsonConverter))]
    public Color FaceGenSpectrumMidColor { get; set; } = Colors.White;
    [JsonConverter(typeof(ColorJsonConverter))]
    public Color FaceGenSpectrumHighColor { get; set; } = Colors.Red;
    /// <summary>Persisted FaceGen stats keyed by "{ModKey}|{NpcFormKey}". Each
    /// entry carries the source NIF's SHA256 so a mod author bumping their
    /// FaceGen geometry auto-invalidates the cached numbers on next view.</summary>
    public Dictionary<string, CachedFaceGenStats> FaceGenAnalysisCache { get; set; } = new();
    
    // --- Window State Properties ---
    public double MainWindowTop { get; set; } = 100; // Default a reasonable position
    public double MainWindowLeft { get; set; } = 100;
    public double MainWindowHeight { get; set; } = 700; // Default to your design height
    public double MainWindowWidth { get; set; } = 1000; // Default to your design width
    public WindowState MainWindowState { get; set; } = WindowState.Normal;
    
    // --- Update migration bookkeeping ---
    // The former one-shot flags/counters here — HasUpdatedTo2_0_7, HasUpdatedTo2_0_7_templates,
    // HasUpdatedTo2_2_2, RecordlessFaceGenRescanVersion, WigScanRescanVersion — were removed in
    // favor of gating every migration on the settings ProgramVersion (< X.Y.Z) in UpdateHandler,
    // matching the other version-gated migrations. Any leftover property of those names in an
    // existing Settings.json is harmlessly ignored on load (Newtonsoft defaults to
    // MissingMemberHandling.Ignore), so removing them neither throws nor wipes settings.

    // --- Mod Issues tab ---
    // User-suppressed scan findings ("Ignore this…" on a results row). Lives here rather than in
    // ModIssuesCache.json so ignores survive rescans and cache-version bumps.
    public List<ModIssueIgnoreEntry> ModIssuesIgnored { get; set; } = new();

    // --- Troubleshooting / Logging ---
    public bool LogActivity { get; set; } = false;
    public bool LogStartup { get; set; } = false;
    // When on, a patch run writes RecordProvenance.csv (every non-NPC record merged into the
    // output plugin + the reference chain that pulled it in). Applied at runtime via
    // RecordProvenanceDiag.SetEnabled.
    public bool LogRecordProvenance { get; set; } = false;
    // When on, a patch run writes AssetProvenance.log (why each output asset was copied + which
    // NPCs/mods pulled it in). Applied at runtime via AssetProvenanceDiag.SetEnabled.
    public bool LogAssetProvenance { get; set; } = false;
    // When on, each patching batch emits its ContextualPerformanceTracer report ("PERFORMANCE
    // REPORT for Group: [...]") to the Run tab log, and the Validate Output report includes its
    // phase timings + detailed tracer report. Toggled by the Run tab's "Performance Logging"
    // checkbox and read directly by the Patcher/OutputValidator, which skip generating the
    // reports entirely when off.
    public bool LogPerformance { get; set; } = true;
    // When on, the Run tab logs routine per-NPC narration, not just errors and forced messages.
    // Toggled by the Run tab's "Verbose Logging" checkbox; the gate itself lives in
    // VM_Run.AppendLog, which reads the mirrored VM property rather than this field.
    public bool LogVerbose { get; set; } = false;
    public bool FixGarbledText { get; set; } = true;

    // NPCs (by FormKey) for which the Validator and Patcher emit a full per-NPC
    // activity trace to "{exe}\NPC Logs\{display}.html". Membership in this list is
    // the on/off switch; an empty list means no per-NPC logging. See NpcDiagnosticLogger.
    public List<FormKey> NpcsToLog { get; set; } = new();
}

/// <summary>
/// Persisted group membership for a single favorite face. A favorite face is
/// identified by the (<see cref="NpcFormKey"/> = source NPC, <see cref="ModName"/>)
/// pair that keys <see cref="Settings.FavoriteFaces"/>. <see cref="Groups"/> holds
/// the user-defined group names this favorite belongs to. See
/// <see cref="Settings.FavoriteFacesGroupAssignments"/> for why this is stored as a
/// list of records rather than a tuple-keyed dictionary.
/// </summary>
public class FavoriteFaceGroupAssignment
{
    public FormKey NpcFormKey { get; set; }
    public string ModName { get; set; } = string.Empty;
    public HashSet<string> Groups { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public enum TemplateIconPosition
{
    Left,
    Right
}

public enum MugshotRenderer
{
    Internal,            // default — in-process CharacterViewer.Rendering
    LegacyPortraitCreator,
}

public enum InternalMugshotCameraMode
{
    Auto,    // CameraFraming.MeshAware — head + hair-above-head's-bottom
    Manual,  // user's saved Distance/Azimuth/Elevation/Target
}

public enum FaceGenAnalysisDisplayMode
{
    TextOverlay,  // numeric stats drawn on the tile itself
    Tooltip,      // small indicator dot, full stats on hover
}

public enum FaceGenTooltipPosition
{
    // CenterLeft / CenterRight are the default-ish picks because they sit on
    // the side-border space of typical mugshot portraits — less intrusive
    // than TopCenter (often on hair) or BottomCenter (sometimes on the chin).
    CenterLeft,
    CenterRight,
    BottomCenter,
    TopCenter,
}

public enum FaceGenHighlightCriterion
{
    TopPercent,    // mark the heaviest N% of visible tiles per metric
    StdDevAbove,   // mark tiles whose value exceeds mean + N*stddev
    Spectrum,      // continuous gradient: each tile mapped along Low→Mid→High by its position between min and max of visible tiles
}

/// <summary>Persisted FaceGen stats for a single (mod, NPC) pair. SHA is the
/// NIF's SHA256 at capture time — checked against the live NIF on the next
/// load to detect mod-author updates and force a recompute.</summary>
public sealed class CachedFaceGenStats
{
    public string Sha { get; set; } = string.Empty;
    public int Vertices { get; set; }
    public int Triangles { get; set; }
    public int Shapes { get; set; }
    public long FileSizeBytes { get; set; }
    public bool MeasuredGeometry { get; set; }
}

/// <summary>
/// Per-NPC override of the character-preview / mugshot attire toggles. Persisted
/// in <see cref="Settings.NpcRenderOverrides"/>. Only takes effect when
/// <see cref="OverrideGlobalAttire"/> is true; otherwise the global
/// <see cref="InternalMugshotSettings.IncludeDefaultOutfit"/> /
/// <see cref="InternalMugshotSettings.IncludeHeadgear"/> apply.
/// </summary>
public sealed class NpcRenderOverride
{
    public bool OverrideGlobalAttire { get; set; } = false;
    public bool IncludeDefaultOutfit { get; set; } = false;
    public bool IncludeHeadgear { get; set; } = false;
}

public sealed class InternalMugshotSettings
{
    public InternalMugshotCameraMode CameraMode { get; set; } = InternalMugshotCameraMode.Auto;

    // Auto-mode tunables (mirror Portrait Creator's existing knobs).
    public float HeadTopFraction { get; set; } = 1.0f;
    public float HeadBottomFraction { get; set; } = 0.0f;
    public float Yaw { get; set; } = 180f;
    public float Pitch { get; set; } = 4.5f;
    public float HairAbovePadding { get; set; } = 0f;
    public bool IncludeAccessories { get; set; } = true;

    // Manual-mode camera state — saved on every drag-end in the live preview.
    public float ManualDistance { get; set; } = 200f;
    public float ManualAzimuth { get; set; } = 180f;
    public float ManualElevation { get; set; } = 0f;
    public float ManualTargetX { get; set; } = 0f;
    public float ManualTargetY { get; set; } = 120f;
    public float ManualTargetZ { get; set; } = 0f;

    // Lighting: named preset selected in the preview's lighting dropdown.
    public string LightingLayoutName { get; set; } = "";
    public string LightingColorSchemeName { get; set; } = "";

    // FBO clear color.
    public byte BackgroundR { get; set; } = 105;
    public byte BackgroundG { get; set; } = 105;
    public byte BackgroundB { get; set; } = 105;

    // Saved PNG dimensions.
    public int OutputWidth { get; set; } = 750;
    public int OutputHeight { get; set; } = 750;

    // Verbose log toggle bound through the settings adapter.
    public bool VerboseLog { get; set; } = false;

    // --- Decode-cache budget ---
    // Controls how the renderer's in-RAM decode caches (decoded DDS textures + parsed NIF geometry) size
    // themselves. Default reproduces the historical "grow into a share of free RAM" behaviour. FixedRam caps
    // the total at CacheFixedBudgetGB; Disabled turns caching off (renders decode fresh each time).
    public RenderCacheMode CacheMode { get; set; } = RenderCacheMode.PercentFreeRam;
    public double CacheFixedBudgetGB { get; set; } = 4.0;
    // Collective share of free RAM (0-100) the decode caches may use together when CacheMode is
    // PercentFreeRam. Default 85 reproduces the historical behaviour (each cache gets its calibrated
    // fraction); one knob scales all three caches together while holding their 75:9:1 ratio.
    public double CacheFreeRamPercent { get; set; } = 85.0;

    // When true, the next live-preview load in the Settings panel captures the
    // full asset-resolution + renderer trace into a per-render text file under
    // <ExeDir>\RenderLogs\<ModName>_<FormKey>.txt. Diagnostic-only — used when
    // a mugshot tile fails to render but the live preview shows the same NPC
    // fine, so the two traces can be diffed. Off by default; the toggle lives
    // next to "Reset Settings" in the Internal-renderer panel header.
    public bool LogRenderLogic { get; set; } = false;

    // Advanced asset-resolution toggles. Pushed onto every OffscreenRenderRequest
    // and per-load on VM_CharacterViewer (CharacterViewer.Rendering 2.3.0+).
    // VanillaLooseOverridesBsa: default true, mirrors Skyrim's actual rule that
    // a loose Data file overrides any BSA copy. Off = strict-BSA (preview the
    // original mod content without the user's installed loose-file overrides).
    // VanillaLooseOverridesModLoose: default false. On, vanilla LOOSE files
    // (never vanilla BSA) preempt mod-folder loose files for non-FaceGen paths,
    // letting the user's installed body/skin/texture replacers leak into
    // mod-specific previews. The FaceGenData tree is excluded regardless so the
    // mod's actual face overrides aren't defeated by vanilla copies.
    public bool VanillaLooseOverridesBsa { get; set; } = true;
    public bool VanillaLooseOverridesModLoose { get; set; } = false;

    // When true (default), shapes whose diffuse texture failed to load are
    // rendered as a green wireframe placeholder so the missing-texture state
    // is visible alongside the missing-asset overlay. Off: those shapes are
    // silently culled (cleaner preview at the cost of hiding the failure).
    public bool RenderMissingTextureAsWireframe { get; set; } = true;

    // When true (default), DDS textures upload in their compressed GPU formats
    // with the mod's own mip chain instead of being decoded on the CPU first —
    // about 2x faster on high-poly mods and far less memory, with sub-visible
    // differences at alpha-tested hair edges. Off forces the decoded route.
    // Read once at startup (restart to apply); the effective policy is folded
    // into the schema-v20 settings hash. See TextureUploadPolicy.
    public bool UseCompressedTextures { get; set; } = true;

    // When true (default), the renderer reads files out of BSA archives into memory instead
    // of extracting them to SkyRenderCache next to the exe: nothing is written to disk, at
    // the cost of re-reading files once more than ArchiveMemoryBudgetMB of them were read
    // (measured 2026-10: render time on par with extraction). Same bytes either way, so the
    // images don't change and it isn't part of the settings hash. Off restores extraction.
    // Read once at startup (restart to apply); see BsaAssetMode, whose environment
    // variable and file trigger override both values.
    public bool ServeArchiveAssetsFromMemory { get; set; } = true;
    public int ArchiveMemoryBudgetMB { get; set; } = 256;

    // Background warm-ups (performance only; never change pixels). Both are
    // memory-gated: skipped while free RAM is below NpcMugshotPrewarmer's headroom.
    // PrewarmNextNpcMugshots: once the current NPC's tiles are done, warm the CPU
    // caches for the next NPC in the list. WarmUpRendererAtStartup: open the BSA
    // index in the background after start-up instead of on the first render.
    public bool PrewarmNextNpcMugshots { get; set; } = true;
    public bool WarmUpRendererAtStartup { get; set; } = true;

    // Warning-icon visibility. Each gates one mugshot-tile warning icon AND
    // whether its backing state is stamped into the PNG metadata at render
    // time, so a mugshot generated while a toggle is off carries no trace of
    // that warning class. Deliberately NOT part of the settings hash — instead
    // MugshotStalenessChecker treats "stamp present while its toggle is off"
    // as stale, so unchecking re-renders exactly the mugshots that were
    // displaying that icon (once; the regen stamps clean and the check goes
    // quiet). Re-checking cannot resurrect icons for PNGs rendered while off —
    // the information was never recorded; those refresh only when something
    // else re-stales them.
    //
    // ShowMissingNpcAssetsIcon: the base NPC's missing meshes/textures/FaceGen-
    // mismatch overlay (head/body/hair). NOTE: while off, newly-rendered PNGs
    // record no missing assets, so the "Re-render When: Missing Assets" auto-
    // update has no signal for them. ShowMissingOutfitAssetsIcon: the outfit-
    // asset icon — missing outfit/headgear meshes+textures (re-render-eligible,
    // stamped under "missing_outfit_assets") AND stale-physics-config links
    // (informational, staleness-neutral "physics_config_notices"). Same
    // while-off caveat applies to the re-render-eligible outfit assets.
    public bool ShowMissingNpcAssetsIcon { get; set; } = true;
    public bool ShowMissingOutfitAssetsIcon { get; set; } = true;
    // ShowDataFolderAssetsIcon: the data-folder-asset icon — non-vanilla assets
    // the render pulled from the data folder because they weren't in the mod's
    // Corresponding Mod Folders (runtime dependencies; informational,
    // staleness-neutral "data_folder_assets" stamp). Same gating pattern as
    // the two icons above: gates the stamp, not the diagnostics.
    public bool ShowDataFolderAssetsIcon { get; set; } = true;

    // Character-preview attire toggles (mesh-override channel; CharacterViewer.Rendering
    // neutral MeshOverride pipeline). Both resolve Mutagen Armor/Outfit/NPC records
    // host-side (NpcMeshResolver.ResolveAttireMeshOverrides) and feed the renderer's
    // ApplyMeshOverrides; slot occupancy makes clothing hide the nude body and a
    // helmet hide hair automatically.
    //
    // IncludeDefaultOutfit: ON (default) renders the NPC's DefaultOutfit attire
    //   (Kind=Armor); body-covering armor hides the skin it covers. OFF is the
    //   plain skin preview.
    // IncludeHeadgear: ON renders worn/outfit head-slot armor (Kind=Headgear) with
    //   hair hidden, as in game. OFF (default) shows hair/face — the sensible
    //   default for a face-picking tool. Only applies with the outfit on (outfit
    //   is the dominant toggle; see GetEffectiveAttireFlags). The defaults depict
    //   an NPC clothed but bareheaded.
    public bool IncludeDefaultOutfit { get; set; } = true;
    public bool IncludeHeadgear { get; set; } = false;

    // Dev/harness overrides for the renderer's wig / antler handling modes (see
    // Settings.GetEffectiveRenderWigMode / GetEffectiveRenderAntlerMode): when set
    // and the tile's mod has detections of that class, the renderer depicts this
    // mode regardless of the patching-mode gate. Not exposed in the UI;
    // RenderHarness variants set them by property name via reflection for per-mode
    // A/B renders.
    public WigHandlingMode? WigModeOverride { get; set; } = null;
    public AntlerHandlingMode? AntlerModeOverride { get; set; } = null;

    // Portrait-quality rendering toggles (CharacterViewer.Rendering 2.5.9+).
    // Each gates a feature in the in-process renderer that improves the
    // "looks-like-a-portrait vs. looks-like-a-render" perception. Defaults
    // to true for NEW installs; on upgrade we detect the absence of these
    // fields via Settings.SchemaVersion and run a one-shot migration that
    // flips them to false to preserve the pre-upgrade look on existing
    // autogen tiles.
    public bool EnableToneMapping { get; set; } = true;

    // Shadow-map toggle (CharacterViewer.Rendering 2.5.10+). Enables a
    // depth-only render pass from the key light's POV, sampled with PCF
    // in the main fragment shader to cast real shadows from brow / nose /
    // hair onto the face. Single-largest portrait-quality jump after
    // tone-mapping.
    public bool EnableShadows { get; set; } = true;

    // Hair-shadow "brow ridge" mitigations (CharacterViewer.Rendering 2.6.x).
    // Bangs cast a hard shadow onto the forehead whose edge the slope-scaled
    // shadow bias warps into an embossed ridge; the same bias over-darkens
    // the neck under the jaw. Three independent, combinable approaches (see
    // the Shader Troubleshooting UI):
    //   A (ExcludeHairShadowCaster): drop hair from the shadow caster set.
    //   B (SoftenShadowEdges): constant bias + wider PCF kernel; the shipped
    //     default — de-warps the edge and relieves the neck darkening.
    //   C (TightShadowFrustum): shrink the light frustum so the bias resolves
    //     to fewer world units.
    // Pixel-affecting -> included in the mugshot staleness hash (schema v15).
    public bool ExcludeHairShadowCaster { get; set; } = false;
    public bool SoftenShadowEdges { get; set; } = true;
    public float ShadowPcfRadius { get; set; } = 1.5f;
    public bool TightShadowFrustum { get; set; } = false;
    public float ShadowFrustumRadius { get; set; } = 100f;

    // Screen-space ambient occlusion toggle (2.5.11+). Adds soft shadowing
    // in concave crevices (eye sockets, nostrils, lip line, ear creases)
    // by sampling depth in a hemisphere around each fragment. Smaller
    // visual impact than shadow maps but fills in micro-detail darkening
    // that real photography has plenty of and a flat render lacks.
    public bool EnableAmbientOcclusion { get; set; } = true;

    // SSAO tunables (2.5.12+). All three only matter when
    // EnableAmbientOcclusion is on. Defaults match the hardcoded
    // values that shipped in 2.5.11; existing v3-stamped tiles
    // (which baked these defaults implicitly) stay valid because the
    // schema-versioned hash for v3 doesn't include these fields.
    //
    // - Radius: how far away (world units) an occluder can be and
    //   still contribute to the sample. Larger = softer, broader
    //   AO; smaller = tight crevice-only AO. Skyrim NPC heads are
    //   ~22 units tall, so values ~2-8 are typical.
    // - Bias: minimum depth difference (world units) before a sample
    //   counts as occluded. Higher values reduce self-shadowing
    //   artifacts on flat surfaces; too high erases real AO.
    // - Intensity: power-curve exponent on the final occlusion
    //   factor. Higher = harder darkening in deep crevices, more
    //   subtle elsewhere; lower = uniformly darker AO. Typical
    //   range 0.5-4.0.
    public float SsaoRadius { get; set; } = 4.0f;
    public float SsaoBias { get; set; } = 0.05f;
    public float SsaoIntensity { get; set; } = 1.5f;

    // SSAO occluder-thickness rejection distance in view-space units
    // (2.5.20+). An occluder only darkens a fragment when its depth is
    // within roughly this distance; geometry farther behind (e.g. a shirt
    // collar a few units behind beard strands) is treated as a separate
    // surface seen through a gap, not a crevice wall. Also drives the
    // bilateral SSAO blur's depth threshold. Default matches the renderer's
    // previously hardcoded value.
    public float SsaoThickness { get; set; } = 1.5f;

    // Max view-space gap between a hair/beard fragment and the opaque surface
    // behind it for screen AO to still shade the hair (2.5.20+). Hair is
    // excluded from the SSAO depth prepass, so its AO texel belongs to the
    // surface behind the strands: within the gap (scalp, chin) that AO is a
    // fair stand-in; beyond it (a collar behind the beard) it is background
    // structure that would ghost through the beard and is faded out.
    public float SsaoHairGap { get; set; } = 0.8f;

    // Eye catch-light toggle (2.5.13+). When on, eye shapes get a tight,
    // bright specular highlight from the key light layered on top of
    // their normal Blinn-Phong specular. Real portrait photography
    // always has a visible catch-light in the iris - it's the single
    // biggest "alive vs. dead" cue for eyes.
    public bool EnableEyeCatchlight { get; set; } = true;

    // Subsurface scattering strength multiplier (2.5.14+). The renderer's
    // SSS math uses subsurfaceRolloff as the proper wrap parameter (per
    // Bethesda BSLighting spec) and adds a back-scatter / translucency
    // term for thin-area light transmission (ear edges, nostril rims,
    // backlit cheeks). This multiplier lets users dial the visible
    // strength up or down without needing to override per-NIF rolloff
    // values. 1.0 is "honest" SSS at the source values.
    //
    // Default is 1.0 — "honest" SSS at the source NIF rolloff values, pairing
    // with the game-faithful soft-lighting path (SkinFaithfulSoftLight) so the
    // warm terminator band reads at material strength instead of the near-
    // invisible contribution the old 0.1 default produced. Caveats: very high
    // values can desaturate high-chroma races (Orc olive, dark skin) — keep
    // at/near 1.0; and many skin sets ship a black/placeholder _sk subsurface
    // map, in which case SSS is zero regardless of this value (matches the
    // engine / NifSkope, which also honor the mask).
    public float SubsurfaceStrength { get; set; } = 1.0f;

    // Vignette params (2.5.15+) for the tone-mapping path's subtle
    // radial darkening. Folded under EnableToneMapping (no separate
    // toggle), so toggling tone-mapping off bypasses the vignette
    // regardless of these values. Intensity = 0 turns the vignette off
    // even when tone-mapping is on.
    //   Radius (NDC, ~0..1.4): pixels within this distance of screen
    //     center are unaffected; falloff smoothsteps from here out to
    //     the corner. Lower = vignette closes in toward the center.
    //   Intensity (0..1): how dark the corner pixels go. 0 = off,
    //     1 = corners to black. Pre-2.5.15 hardcoded behavior is
    //     approximately Radius 0.7 / Intensity 0.3.
    public float VignetteRadius { get; set; } = 0.7f;
    public float VignetteIntensity { get; set; } = 0.3f;

    // Skin-only saturation multiplier applied post-tint, pre-lighting on
    // shapes flagged as skin (BSLSP_FACE / BSLSP_SKINTINT). 1.0 is no-op.
    // >1 boosts chroma, restoring race-distinguishing skin character that
    // the downstream pipeline (SSS + tonemap) tends to compress toward
    // neutral. Hair / eyes / brows are excluded from the boost.
    public float SkinSaturationBoost { get; set; } = 1.0f;

    // Tone-map exposure multiplier (2.5.19+). Scales the tone-mapper's
    // baseline exposure: 1.0 = neutral (bit-identical to the pre-2.5.19
    // hardcoded look), >1 brightens toward the blown-out in-game look,
    // <1 darkens. Folded under EnableToneMapping, so it only takes effect
    // when tone-mapping is on. Default 1.0 keeps existing tiles unchanged,
    // so no settings-schema migration is needed.
    public float Exposure { get; set; } = 1.0f;

    // Hair finishing relief (default ON). Hair pixels skip the fresnel contour
    // darkening and use a gentler exposure pull-down into the ACES curve, so
    // blonde hair is not crushed toward brown by the skin-tuned tone-map chain.
    // Only takes effect when tone-mapping is on. Pixel-affecting -> included in
    // the mugshot staleness hash (pipeline_schema v11).
    public bool TonemapHairRelief { get; set; } = true;

    // Neutral-white-tint hair albedo compensation (default ON at full 1.0). The
    // renderer lights on raw sRGB texels, so a hair whose baked tint is a neutral
    // white keeps its albedo ~3x too bright and clips (a red wig reads pink); this
    // applies the sRGB->linear the pipeline skips, keyed on tint neutrality so
    // dark-tint and warm-blonde hair are exempt. Pixel-affecting -> included in
    // the mugshot staleness hash (pipeline_schema v14).
    public float HairAlbedoCompensate { get; set; } = 1.0f;

    // RaceMenu's skee64 automatically tints WORN hair-slot items that use the
    // HairTint shader (bEnableTintHairSlot); the vanilla engine does not. Wig
    // meshes are routinely authored with a near-black placeholder tint on that
    // assumption, so without emulating it every render of such a mod (High Poly
    // NPC Overhaul most visibly) is black-haired while the game shows the right
    // color. On by default — turn it off for a load order with no RaceMenu,
    // where the black hair IS what the game renders. Applies to worn hair-slot
    // items only; FaceGen-baked hair keeps the engine's baked-tint-wins rule.
    // Pixel-affecting -> included in the mugshot staleness hash (v16).
    public bool EmulateRaceMenuHairSlotTint { get; set; } = true;

    // Daylight boost (default ON at a gentle 1.1 gain). Scales the directional
    // lights by DaylightBoostIntensity + slight warmth (ambient untouched),
    // lifting blonde hair toward its in-game daylight look without hand-tuning
    // the key light. Intensity is the gain: 1.0 = warmth only, higher brightens.
    public bool DaylightBoost { get; set; } = true;
    public float DaylightBoostIntensity { get; set; } = 1.1f;

    // Bloom (default ON). Bright-pass + blur glow composited over the scene so
    // hair highlights bleed into the soft halo the engine produces. Intensity
    // is the composite gain (0 = no glow). Only takes effect when tone-mapping
    // is on. Pixel-affecting -> included in the staleness hash (schema v11).
    public bool EnableBloom { get; set; } = true;
    public float BloomIntensity { get; set; } = 0.7f;

    // User-defined lighting presets persisted across sessions. The settings
    // adapter wraps these in ObservableCollections at runtime.
    public List<LightingLayout> UserLightingLayouts { get; set; } = new();
    public List<LightingColorScheme> UserLightingColorSchemes { get; set; } = new();
}