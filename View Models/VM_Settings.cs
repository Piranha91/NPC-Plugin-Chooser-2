using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.IO;
using System.Reactive;
using SkyRender;
using SkyRender.Character;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using Microsoft.Win32;
using Microsoft.WindowsAPICodePack.Dialogs;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache.Internals.Implementations;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Strings;
using Newtonsoft.Json;
using Noggog; // For IsNullOrWhitespace
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.BackEnd.SetupValidation;
using NPC_Plugin_Chooser_2.View_Models.SetupWizard;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Views;
using NPC_Plugin_Chooser_2.Themes;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Splat;

namespace NPC_Plugin_Chooser_2.View_Models;

public enum MugshotSearchMode
{
    Fast,
    Comprehensive
}

/// <summary>
/// Row VM for the "Non-Appearance Mods" list in the Settings view. Wraps the
/// path/reason pair from <see cref="Settings.CachedNonAppearanceMods"/> with
/// the optional missing-master annotation from
/// <see cref="Settings.CachedMissingMasterMods"/> so the row can render red and
/// surface a tooltip telling the user which masters to install.
/// </summary>
public class CachedNonAppearanceModEntry
{
    public string Path { get; }
    public string Reason { get; }
    public bool IsMissingMasters { get; }
    public IReadOnlyList<string> MissingMasterNames { get; }
    public string TooltipText { get; }

    public CachedNonAppearanceModEntry(string path, string reason, IReadOnlyList<string>? missingMasters)
    {
        Path = path;
        Reason = reason;
        MissingMasterNames = missingMasters ?? System.Array.Empty<string>();
        IsMissingMasters = MissingMasterNames.Count > 0;

        if (IsMissingMasters)
        {
            TooltipText =
                L.F("Settings.ModImport.MissingMasters.ToolTip", "  • " + string.Join("\n  • ", MissingMasterNames));
        }
        else
        {
            TooltipText = reason;
        }
    }
}

public class VM_Settings : ReactiveObject, IDisposable, IActivatableViewModel
{
    private readonly EnvironmentStateProvider _environmentStateProvider;
    private readonly Auxilliary _aux;
    private readonly Settings _model; // Renamed from settings to _model for clarity
    private readonly Lazy<VM_NpcSelectionBar> _lazyNpcSelectionBar;
    private readonly Lazy<VM_Mods> _lazyModListVM;
    private readonly NpcConsistencyProvider _consistencyProvider;
    private readonly Lazy<VM_MainWindow> _lazyMainWindowVm;
    private readonly EasyNpcTranslator _easyNpcTranslator;
    private readonly PortraitCreator _portraitCreator;
    private readonly BatchMugshotGenerator _batchMugshotGenerator;
    private readonly FaceFinderClient _faceFinderClient;
    private readonly EventLogger _eventLogger;

    public ViewModelActivator Activator { get; } = new ViewModelActivator();

    public int NumPluginsInEnvironment => _environmentStateProvider.NumPlugins;
    public int NumActivePluginsInEnvironment => _environmentStateProvider.NumActivePlugins;

    // Environment Status diagnostics. Surfaced under the existing status line in
    // SettingsView so users on non-standard installs (renamed folders, moved
    // drives) can see whether Mutagen's plugins.txt / Skyrim.ccc lookup succeeded
    // and how many CC plugins were detected vs how many actually reached the
    // resolved load order. All raised together from the OnEnvironmentUpdated
    // subscription that already fires for NumPluginsInEnvironment.
    public string EnvironmentDataFolderPath => _environmentStateProvider.DataFolderPath;
    public string EnvironmentLoadOrderFilePath => _environmentStateProvider.LoadOrderFilePath;
    public bool EnvironmentLoadOrderFileExists => _environmentStateProvider.LoadOrderFileExists;
    public string EnvironmentCreationClubListingsFilePath => _environmentStateProvider.CreationClubListingsFilePath;
    public bool EnvironmentCreationClubListingsFileExists => _environmentStateProvider.CreationClubListingsFileExists;
    public string EnvironmentCreationClubListingsSource => _environmentStateProvider.CreationClubListingsSource.ToString();
    public int EnvironmentCreationClubPluginsCount => _environmentStateProvider.CreationClubPluginsCount;
    public int EnvironmentCreationClubPluginsInLoadOrderCount => _environmentStateProvider.CreationClubPluginsInLoadOrderCount;
    public bool EnvironmentLoadOrderIsVanillaOnly => _environmentStateProvider.LoadOrderIsVanillaOnly;

    // --- Existing & Modified Properties ---
    [Reactive] public string ModsFolder { get; set; }
    [Reactive] public string MugshotsFolder { get; set; }
    [Reactive] public string FaceFinderMugshotsFolder { get; set; }
    [Reactive] public string AutogenMugshotsFolder { get; set; }
    [Reactive] public bool FilterByActiveModsMO2 { get; set; }
    [Reactive] public string MO2ModlistPath { get; set; }
    [Reactive] public SkyrimRelease SkyrimRelease { get; set; }
    
    // --- NEW: Mugshot Fallback Properties ---
    [Reactive] public bool UseFaceFinderFallback { get; set; }
    [Reactive] public bool CacheFaceFinderImages { get; set; } 
    [Reactive] public bool LogFaceFinderRequests { get; set; }
    [Reactive] public bool UsePortraitCreatorFallback { get; set; }
    [Reactive] public bool EnableLiveTilesOnSelection { get; set; }
    [Reactive] public int MaxParallelPortraitRenders { get; set; }

    /// <summary>Ordered, user-rearrangeable list of mugshot sources tried at
    /// resolution time. Backed by <see cref="Settings.MugshotSourcePriority"/>;
    /// reordering this collection (via gong-wpf-dragdrop on the settings
    /// ListBox) immediately writes the new order back to the model. Each item
    /// carries an <see cref="VM_MugshotSourcePriorityItem.IsEnabled"/> flag
    /// driven by the matching feature toggle / folder check, so disabled
    /// sources render greyed-out but stay draggable.</summary>
    public ObservableCollection<VM_MugshotSourcePriorityItem> MugshotSourcePriority { get; } = new();

    // --- Renderer Selection ---
    [Reactive] public MugshotRenderer SelectedRenderer { get; set; }
    public IEnumerable<MugshotRenderer> RendererChoices { get; } = Enum.GetValues(typeof(MugshotRenderer)).Cast<MugshotRenderer>();
    [ObservableAsProperty] public bool IsInternalRenderer { get; }
    [ObservableAsProperty] public bool IsLegacyRenderer { get; }

    // --- Internal Mugshot (CharacterViewer) settings ---
    [Reactive] public InternalMugshotCameraMode InternalCameraMode { get; set; }
    public IEnumerable<InternalMugshotCameraMode> InternalCameraModeChoices { get; } = Enum.GetValues(typeof(InternalMugshotCameraMode)).Cast<InternalMugshotCameraMode>();

    // Decode-cache budget for the renderer's in-RAM texture/geometry caches.
    [Reactive] public RenderCacheMode MugshotCacheMode { get; set; }
    public IEnumerable<RenderCacheMode> MugshotCacheModeChoices { get; } = Enum.GetValues(typeof(RenderCacheMode)).Cast<RenderCacheMode>();
    [Reactive] public double MugshotCacheFixedGB { get; set; }
    [Reactive] public double MugshotCacheFreeRamPercent { get; set; }
    // DDS upload route; read once at startup (TextureUploadPolicy), so changes need a restart.
    [Reactive] public bool MugshotUseCompressedTextures { get; set; }
    // BSA serving mode; read once at startup (BsaAssetMode), so changes need a restart.
    [Reactive] public bool MugshotServeArchiveAssetsFromMemory { get; set; }
    [Reactive] public int MugshotArchiveMemoryBudgetMB { get; set; }
    // Background warm-ups (NpcMugshotPrewarmer); read when each warm-up starts, so live.
    [Reactive] public bool MugshotPrewarmNextNpc { get; set; }
    [Reactive] public bool MugshotWarmUpAtStartup { get; set; }

    [Reactive] public float InternalHeadTopFraction { get; set; }
    [Reactive] public float InternalHeadBottomFraction { get; set; }
    [Reactive] public float InternalYaw { get; set; }
    [Reactive] public float InternalPitch { get; set; }
    [Reactive] public float InternalHairAbovePadding { get; set; }
    [Reactive] public bool InternalIncludeAccessories { get; set; }

    /// <summary>Persisted attire defaults: applied to both the mugshot renderer
    /// and the 3D preview. The full-screen 3D popup exposes the same two toggles
    /// as non-persistent per-view overrides seeded from these.</summary>
    [Reactive] public bool InternalIncludeDefaultOutfit { get; set; }
    [Reactive] public bool InternalIncludeHeadgear { get; set; }
    /// <summary>Warning-icon visibility (mugshot tiles). Each also gates the
    /// stamping of its warning class into PNG metadata; unchecking re-stales
    /// exactly the mugshots that were displaying that icon (see
    /// MugshotStalenessChecker's icon-visibility drift check).</summary>
    [Reactive] public bool InternalShowMissingNpcAssetsIcon { get; set; }
    [Reactive] public bool InternalShowMissingOutfitAssetsIcon { get; set; }
    [Reactive] public bool InternalShowDataFolderAssetsIcon { get; set; }
    /// <summary>SolidColorBrush wrapping InternalMugshot.BackgroundR/G/B.
    /// Surfaced as a single property so the SettingsView color-picker swatch
    /// + "Change..." button can mirror the legacy Portrait Creator's UI shape
    /// instead of three separate byte textboxes. The WhenAnyValue subscription
    /// in the constructor decomposes it back into the model's R/G/B fields.</summary>
    [Reactive] public SolidColorBrush InternalBackgroundColor { get; set; } = new SolidColorBrush(Colors.DimGray);
    [Reactive] public int InternalOutputWidth { get; set; }
    [Reactive] public int InternalOutputHeight { get; set; }
    [Reactive] public bool InternalVanillaLooseOverridesBsa { get; set; }
    [Reactive] public bool InternalVanillaLooseOverridesModLoose { get; set; }

    /// <summary>Per-render diagnostic capture toggle. When on, the next
    /// live-preview load writes the full [AssetResolution] + renderer trace
    /// to <c>&lt;ExeDir&gt;\RenderLogs\&lt;ModName&gt;_&lt;FormKey&gt;.txt</c>.
    /// See <see cref="InternalMugshotSettings.LogRenderLogic"/>.</summary>
    [Reactive] public bool InternalLogRenderLogic { get; set; }

    /// <summary>Session-only toggle for the live-preview UC's visibility in
    /// the Settings panel. Starts false on each app open so the panel loads
    /// in its compact form (preview is heavyweight - GLWpfControl + scene
    /// upload - and most users edit non-preview settings far more often).
    /// The Show Preview button flips it on when the user wants to render.</summary>
    [Reactive] public bool InternalShowPreview { get; set; } = false;

    /// <summary>Toggles <see cref="InternalShowPreview"/>. Bound to the
    /// Show/Hide Preview button in the Internal renderer panel.</summary>
    public ReactiveCommand<Unit, Unit> ToggleInternalShowPreviewCommand { get; }

    // Render-pipeline params (RenderMissingTextureAsWireframe, EnableToneMapping,
    // EnableShadows, EnableAmbientOcclusion + SSAO tunables, EnableEyeCatchlight,
    // SubsurfaceStrength, VignetteRadius, VignetteIntensity) used to be flat
    // [Reactive] props on this VM. They're now bound directly to VM_CharacterViewer
    // via the lib's UC_CharacterViewerRenderPanel embedded in the live-preview
    // toolbar - VM_InternalMugshotPreview owns the persistence bridge. The model
    // fields on InternalMugshotSettings stay (consumed by the staleness hash and
    // the offscreen render request) but the host-side VM mirrors are gone.

    /// <summary>Live preview view-model for the Internal renderer's mugshot
    /// preview UC. Lazily resolved from the Splat container — the GLWpfControl
    /// requires WPF UI thread + a real surface, so creating it before the
    /// Settings panel is shown is wasted work.</summary>
    [Reactive] public VM_InternalMugshotPreview? InternalMugshotPreviewVM { get; private set; }
    [Reactive] public SolidColorBrush MugshotBackgroundColor { get; set; }
    [Reactive] public string DefaultLightingJsonString { get; set; }
    [ObservableAsProperty] public bool IsLightingJsonValid { get; }

    // --- NEW: Portrait Creator Camera Properties ---
    [Reactive] public bool AutoUpdateOldMugshots { get; set; }
    [Reactive] public bool AutoUpdateStaleMugshots { get; set; }
    [Reactive] public bool AutoUpdateMugshotsWithMissingAssets { get; set; }
    [Reactive] public bool AutoUpdateMugshotsWithMissingOutfitAssets { get; set; }
    [Reactive] public bool AssetValidatedMugshotsOnly { get; set; }
    [Reactive] public PortraitCameraMode SelectedCameraMode { get; set; }
    public IEnumerable<PortraitCameraMode> CameraModes { get; } = Enum.GetValues(typeof(PortraitCameraMode)).Cast<PortraitCameraMode>();
    [Reactive] public float VerticalFOV { get; set; }
    [Reactive] public float CamX { get; set; }
    [Reactive] public float CamY { get; set; }
    [Reactive] public float CamZ { get; set; }
    [Reactive] public float CamPitch { get; set; }
    [Reactive] public float CamYaw { get; set; }
    [Reactive] public float CamRoll { get; set; }
    [Reactive] public float HeadTopOffset { get; set; }
    [Reactive] public float HeadBottomOffset { get; set; }
    [Reactive] public int ImageXRes { get; set; }
    [Reactive] public int ImageYRes { get; set; }
    [Reactive] public bool EnableNormalMapHack { get; set; }
    [Reactive] public bool UseModdedFallbackTextures { get; set; }
    [Reactive] public string SkyrimGamePath { get; set; }
    [Reactive] public MugshotSearchMode SelectedMugshotSearchModePC { get; set; }
    [Reactive] public MugshotSearchMode SelectedMugshotSearchModeFF { get; set; }
    public IEnumerable<MugshotSearchMode> MugshotSearchModes { get; } = Enum.GetValues(typeof(MugshotSearchMode)).Cast<MugshotSearchMode>();

    // --- "Batch Generate Mugshots" scope selector ---
    // Dropdown to the left of the button: "All" plus the display name of each
    // data-containing (non-mugshot-only) mod that has NPCs to render. Selecting a
    // specific mod limits the batch to that mod; "All" processes every mod.
    public const string AllMugshotModsOption = "All";
    public ObservableCollection<string> MugshotGenerationModOptions { get; } = new() { AllMugshotModsOption };
    [Reactive] public string SelectedMugshotGenerationMod { get; set; } = AllMugshotModsOption;

    /// <summary>
    /// Rebuilds <see cref="MugshotGenerationModOptions"/> from the current mod list
    /// ("All" + each data-containing, non-mugshot-only mod that has NPCs). Called
    /// when the dropdown opens so it always reflects the live Mods tab. Preserves
    /// the current selection if it still exists, otherwise falls back to "All".
    /// </summary>
    public void RefreshMugshotGenerationModOptions()
    {
        var previousSelection = SelectedMugshotGenerationMod;

        var dataModNames = _lazyModListVM.IsValueCreated
            ? _lazyModListVM.Value.AllModSettings
                .Where(m => !m.IsMugshotOnlyEntry
                            && m.NpcFormKeysToDisplayName != null
                            && m.NpcFormKeysToDisplayName.Count > 0
                            && !string.IsNullOrWhiteSpace(m.DisplayName))
                .Select(m => m.DisplayName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : new List<string>();

        MugshotGenerationModOptions.Clear();
        MugshotGenerationModOptions.Add(AllMugshotModsOption);
        foreach (var name in dataModNames)
        {
            MugshotGenerationModOptions.Add(name);
        }

        SelectedMugshotGenerationMod = MugshotGenerationModOptions.Contains(previousSelection)
            ? previousSelection
            : AllMugshotModsOption;
    }


    // --- FaceGen Analysis (per-mugshot polycount / size overlay) ---
    [Reactive] public bool EnableFaceGenAnalysis { get; set; }
    [Reactive] public bool ReportFaceGenSize { get; set; }
    [Reactive] public bool ReportFaceGenPolys { get; set; }
    [Reactive] public bool ReportFaceGenVerts { get; set; }
    [Reactive] public FaceGenAnalysisDisplayMode FaceGenDisplayMode { get; set; }
    public IEnumerable<FaceGenAnalysisDisplayMode> FaceGenDisplayModes { get; } =
        Enum.GetValues(typeof(FaceGenAnalysisDisplayMode)).Cast<FaceGenAnalysisDisplayMode>();
    [Reactive] public double FaceGenTextHeightPercent { get; set; }
    [Reactive] public FaceGenTooltipPosition FaceGenTooltipPosition { get; set; }
    public IEnumerable<FaceGenTooltipPosition> FaceGenTooltipPositions { get; } =
        Enum.GetValues(typeof(FaceGenTooltipPosition)).Cast<FaceGenTooltipPosition>();
    [Reactive] public FaceGenHighlightCriterion FaceGenHighlightCriterion { get; set; }
    public IEnumerable<FaceGenHighlightCriterion> FaceGenHighlightCriteria { get; } =
        Enum.GetValues(typeof(FaceGenHighlightCriterion)).Cast<FaceGenHighlightCriterion>();
    [Reactive] public double FaceGenHighlightThreshold { get; set; }
    /// <summary>SolidColorBrush wrappers around the model's Color fields.
    /// Mirrors the InternalBackgroundColor pattern — the WhenAnyValue
    /// subscription in the constructor decomposes the brush back to a Color
    /// so persistence stays the same shape as MugshotBackgroundColor.</summary>
    [Reactive] public SolidColorBrush FaceGenHighlightColor { get; set; } = new SolidColorBrush(Colors.Red);
    [Reactive] public SolidColorBrush FaceGenNoHighlightColor { get; set; } = new SolidColorBrush(Colors.White);
    [Reactive] public SolidColorBrush FaceGenSpectrumLowColor { get; set; } = new SolidColorBrush(Colors.Blue);
    [Reactive] public SolidColorBrush FaceGenSpectrumMidColor { get; set; } = new SolidColorBrush(Colors.White);
    [Reactive] public SolidColorBrush FaceGenSpectrumHighColor { get; set; } = new SolidColorBrush(Colors.Red);
    [Reactive] public bool IsSpectrumMode { get; private set; }
    public ReactiveCommand<Unit, Unit> SelectFaceGenHighlightColorCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectFaceGenNoHighlightColorCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectFaceGenSpectrumLowColorCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectFaceGenSpectrumMidColorCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectFaceGenSpectrumHighColorCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearFaceGenAnalysisCacheCommand { get; }

    // TargetPluginName now maps to the conceptual name in the model
    [Reactive] public string TargetPluginName { get; set; }

    // --- New Output Settings Properties ---
    [Reactive] public string OutputDirectory { get; set; }
    [Reactive] public bool AppendTimestampToOutputDirectory { get; set; }
    // Output backend (Settings.OutputBackend) and, under Recast, how the fields Recast cannot carry
    // are delivered (Settings.RecastMode). Dropdowns bind SelectedValue/Key like the other mode
    // dropdowns so the persisted enums stay the source of truth.
    [Reactive] public OutputBackend SelectedOutputBackend { get; set; }
    // True while a declined SkyPatcher/Recast confirmation puts the previous backend back.
    private bool _revertingOutputBackend;
    public IEnumerable<KeyValuePair<OutputBackend, string>> OutputBackends { get; } =
        HandlingModeDisplay.OutputBackendsInDisplayOrder
            .Select(b => new KeyValuePair<OutputBackend, string>(b, HandlingModeDisplay.ToDisplayString(b)))
            .ToList();
    [Reactive] public RecastMode SelectedRecastMode { get; set; }
    public IEnumerable<KeyValuePair<RecastMode, string>> RecastModes { get; } =
        HandlingModeDisplay.RecastModesInDisplayOrder
            .Select(m => new KeyValuePair<RecastMode, string>(m, HandlingModeDisplay.ToDisplayString(m)))
            .ToList();
    [Reactive] public int RecastPatchPriority { get; set; }
    [ObservableAsProperty] public bool IsRecastOptionsVisible { get; }
    [Reactive] public bool AutoEslIfy { get; set; } = true;
    [Reactive] public bool AutoSplitOutput { get; set; } = true;
    [Reactive] public bool SplitOutput { get; set; }
    [Reactive] public bool SplitOutputByGender { get; set; }
    [Reactive] public bool SplitOutputByRace { get; set; }
    [Reactive] public int? SplitOutputMaxNpcs { get; set; }

    [Reactive] public PatchingMode SelectedPatchingMode { get; set; }
    public IEnumerable<KeyValuePair<PatchingMode, string>> PatchingModes { get; } =
        HandlingModeDisplay.PatchingModesInDisplayOrder
            .Select(m => new KeyValuePair<PatchingMode, string>(m, HandlingModeDisplay.ToDisplayString(m)))
            .ToList();
    [Reactive] public RecordOverrideHandlingMode SelectedRecordOverrideHandlingMode { get; set; }
    [Reactive] public bool DefaultIncludeAllOverrides { get; set; }
    [Reactive] public bool IsDefaultOverrideHandlingControlsVisible { get; set; }
    // The default Override Roots button: shown while the search runs from the NPC (not under "Include All").
    [Reactive] public bool IsDefaultOverrideSearchRootsVisible { get; set; }

    /// <summary>
    /// The global Override Roots default, which every mod entry follows unless it sets its own
    /// (per-mod ?? this ?? catalog appearance set). Null means the catalog default and is the
    /// value for anyone who has not deliberately changed it — including settings files written
    /// before the option existed, which is how existing installs adopt the narrowed roots.
    /// </summary>
    [Reactive] public HashSet<NpcRootField>? DefaultOverrideTraversalRoots { get; set; }

    [ObservableAsProperty] public string DefaultOverrideTraversalRootsSummary { get; }
    public ReactiveCommand<Unit, Unit> SetDefaultOverrideTraversalRootsCommand { get; }

    public IEnumerable<KeyValuePair<RecordOverrideHandlingMode, string>> RecordOverrideHandlingModes { get; } =
        HandlingModeDisplay.RecordOverrideModesInDisplayOrder
            .Select(m => new KeyValuePair<RecordOverrideHandlingMode, string>(m, HandlingModeDisplay.ToDisplayString(m)))
            .ToList();

    // Global Templated-NPC handling (Settings.TemplateHandlingMode): whether a
    // Traits-templated NPC keeps showing its template's face (selections on it
    // stay inert — the historical behaviour) or gets the template's appearance
    // copied onto its own record so its selection applies individually. Applies
    // to record and SkyPatcher output alike. The dropdown binds SelectedValue/Key
    // like the wig/antler mode dropdowns, so the persisted enum stays the source
    // of truth while the UI shows friendly names.
    [Reactive] public TemplateHandlingMode SelectedTemplateHandlingMode { get; set; }

    public IEnumerable<KeyValuePair<TemplateHandlingMode, string>> TemplateHandlingModes { get; } =
        HandlingModeDisplay.TemplateModesInDisplayOrder
            .Select(m => new KeyValuePair<TemplateHandlingMode, string>(m, HandlingModeDisplay.ToDisplayString(m)))
            .ToList();

    // Global default Wig / Antler Handling Modes (per-mod entries with "Default"
    // resolve to these; see Models.WigHandlingMode / Models.AntlerHandlingMode /
    // Settings.GetEffectiveWigMode / GetEffectiveAntlerMode). The dropdown lists
    // carry friendly display names in display order (None last — see
    // HandlingModeDisplay); the XAML binds SelectedValue/Key like the antler
    // block scope dropdown, so the persisted enum stays the source of truth.
    [Reactive] public WigHandlingMode SelectedDefaultWigHandlingMode { get; set; }
    [Reactive] public AntlerHandlingMode SelectedDefaultAntlerHandlingMode { get; set; }

    public IEnumerable<KeyValuePair<WigHandlingMode, string>> WigHandlingModes { get; } =
        HandlingModeDisplay.WigModesInDisplayOrder
            .Select(m => new KeyValuePair<WigHandlingMode, string>(m, HandlingModeDisplay.ToDisplayString(m)))
            .ToList();

    public IEnumerable<KeyValuePair<AntlerHandlingMode, string>> AntlerHandlingModes { get; } =
        HandlingModeDisplay.AntlerModesInDisplayOrder
            .Select(m => new KeyValuePair<AntlerHandlingMode, string>(m, HandlingModeDisplay.ToDisplayString(m)))
            .ToList();

    // Global default for whether a Convert To Headparts wig is re-tinted with the
    // NPC's hair color (Settings.DefaultWigHairTintMode; per-mod entries with
    // "Default" resolve to this via Settings.GetEffectiveWigHairTintMode).
    [Reactive] public WigHairTintMode SelectedDefaultWigHairTintMode { get; set; }

    // The global Converted Wig Hair Color row shows only where it can matter: the default wig
    // mode is Convert To Headparts, or some mod's own wig mode is (that mod's "Default" hair color
    // resolves to this value). Mods report themselves through ReportModConvertsWigs.
    [Reactive] public bool IsDefaultWigHairTintVisible { get; private set; }
    private readonly HashSet<object> _modsConvertingWigs = new();

    /// <summary>Called by each mod entry when whether its OWN wig mode is Convert To Headparts
    /// changes (false when the entry goes away).</summary>
    public void ReportModConvertsWigs(object mod, bool converts)
    {
        lock (_modsConvertingWigs)
        {
            bool changed = converts ? _modsConvertingWigs.Add(mod) : _modsConvertingWigs.Remove(mod);
            if (!changed) return;
        }
        RxApp.MainThreadScheduler.Schedule(UpdateDefaultWigHairTintVisibility);
    }

    private void UpdateDefaultWigHairTintVisibility()
    {
        bool anyMod;
        lock (_modsConvertingWigs) anyMod = _modsConvertingWigs.Count > 0;
        IsDefaultWigHairTintVisible =
            SelectedDefaultWigHandlingMode == WigHandlingMode.ConvertToHeadParts || anyMod;
    }

    // Settings.EmulateRaceMenuHairSlotTint: render-only RaceMenu hair-slot tint
    // emulation for worn wigs (mugshots + 3D preview; never the patch output).
    [Reactive] public bool EmulateRaceMenuHairSlotTint { get; set; }

    public IEnumerable<KeyValuePair<WigHairTintMode, string>> WigHairTintModes { get; } =
        HandlingModeDisplay.WigHairTintModesInDisplayOrder
            .Select(m => new KeyValuePair<WigHairTintMode, string>(m, HandlingModeDisplay.ToDisplayString(m)))
            .ToList();

    // Scope of manually-designated antler head-part blocking (Settings.ManualAntlerBlockScope):
    // how broadly a designated EditorID is treated as an antler across the load order.
    [Reactive] public AntlerBlockScope SelectedAntlerBlockScope { get; set; }

    public IEnumerable<KeyValuePair<AntlerBlockScope, string>> AntlerBlockScopes { get; } =
        HandlingModeDisplay.BlockScopesInDisplayOrder
            .Select(s => new KeyValuePair<AntlerBlockScope, string>(s, HandlingModeDisplay.ToDisplayString(s)))
            .ToList();

    // Scope of manual is/is-not-a-wig ArmorAddon designations
    // (Settings.ManualWigBlockScope) — same semantics as the antler scope,
    // applied to the "Set Wig Meshes" selector's entries.
    [Reactive] public AntlerBlockScope SelectedWigBlockScope { get; set; }

    public IEnumerable<KeyValuePair<AntlerBlockScope, string>> WigBlockScopes => AntlerBlockScopes;

    // Settings.PublishForwardedOutfitsToDistributors: whether a wig/antler outfit
    // forwarded onto an NPC whose outfit is assigned by SkyPatcher/SPID gets
    // republished through that distributor (otherwise it is overwritten in game).
    [Reactive] public bool PublishForwardedOutfitsToDistributors { get; set; }

    // The "Clear remembered wig and headgear choices (N)" button of the Head Editing section
    // (Settings.WigHeadgearConflictChoices): shown only while N > 0.
    public VM_WigHeadgearChoiceReset WigHeadgearChoiceReset { get; }


    // --- New EasyNPC Transfer Properties ---
    // Assuming ModKeyMultiPicker binds directly to an ObservableCollection-like source
    // We will wrap the HashSet from the model. Consider a more robust solution if direct binding causes issues.
    [Reactive] public VM_ModSelector ExclusionSelectorViewModel { get; private set; }
    [ObservableAsProperty] public IEnumerable<ModKey> AvailablePluginsForExclusion { get; }

    // --- Bat File Properties
    [Reactive] public string BatFilePreCommands { get; set; }
    [Reactive] public string BatFilePostCommands { get; set; }

    // --- Read-only properties reflecting environment state ---
    [ObservableAsProperty] public EnvironmentStateProvider.EnvironmentStatus EnvironmentStatus { get; }
    [ObservableAsProperty] public string EnvironmentErrorText { get; }

    // --- Properties for modifying EasyNPC Import/Export ---
    [Reactive] public bool AddMissingNpcsOnUpdate { get; set; } = true; // Default to true

    // --- Properties for Auto-Selection of NPC Appearances
    [Reactive] public VM_ModSelector ImportFromLoadOrderExclusionSelectorViewModel { get; private set; }

    // --- NEW: Properties for Non-Appearance Mod Filtering ---
    [Reactive] public string NonAppearanceModFilterText { get; set; } = string.Empty;
    public ObservableCollection<CachedNonAppearanceModEntry> FilteredNonAppearanceMods { get; } = new();

    // MODIFIED: Type changed to handle dictionary from model
    public ObservableCollection<CachedNonAppearanceModEntry> CachedNonAppearanceMods { get; private set; }

    // True when at least one entry in CachedNonAppearanceMods has missing masters.
    // Drives the red banner above the list in the Settings view. Updated explicitly
    // by the few code paths that mutate the collection (constructor, refresh, rescan,
    // remove); a reactive composition over the non-reactive collection property is
    // brittle and was failing to fire on initial population.
    [Reactive] public bool HasMissingMasterMods { get; private set; }

    // --- Properties for Ignored Mods ---
    [Reactive] public string IgnoredModFilterText { get; set; } = string.Empty;
    public ObservableCollection<string> IgnoredMods { get; } = new();
    public ObservableCollection<string> FilteredIgnoredMods { get; } = new();

    // --- New: Properties for display settings
    [Reactive] public bool NormalizeImageDimensions { get; set; }
    [Reactive] public int MaxMugshotsToFit { get; set; }
    [Reactive] public bool IsDarkMode { get; set; }
    [Reactive] public string SelectedThemeName { get; set; } = "Dark";
    public ObservableCollection<string> AvailableThemes { get; } = new();
    [Reactive] public string SelectedTabStyle { get; set; } = "Box";
    public List<string> AvailableTabStyles { get; } = new() { "Box", "Underline" };
    [Reactive] public string SelectedNpcSelectionIndicator { get; set; } = "Bar";
    public List<string> AvailableNpcSelectionIndicators { get; } = new() { "None", "Bar", "Text Color" };

    [Reactive] public bool SuppressPopupWarnings { get; set; }
    [Reactive] public bool AutoAdvanceAfterSelection { get; set; }

    // --- NEW: Localization Settings ---
    [Reactive] public bool IsLocalizationEnabled { get; set; }
    [Reactive] public Language? SelectedLocalizationLanguage { get; set; }

    public IEnumerable<Language> AvailableLanguages { get; } = Enum.GetValues(typeof(Language)).Cast<Language>();
    [Reactive] public bool FixGarbledText { get; set; } = true;

    // --- Interface language (N.P.C.2's own text; separate from the plugin localization above) ---
    public sealed record InterfaceLanguageOption(string? Value, string Display)
    {
        public override string ToString() => Display;
    }
    public List<InterfaceLanguageOption> InterfaceLanguageOptions { get; } = BuildInterfaceLanguageOptions();
    [Reactive] public InterfaceLanguageOption? SelectedInterfaceLanguage { get; set; }
    /// <summary>Shown under the dropdown: a broken translation file, or the restart reminder.</summary>
    [Reactive] public string? InterfaceLanguageNote { get; set; }

    private static List<InterfaceLanguageOption> BuildInterfaceLanguageOptions()
    {
        var windows = Localization.InterfaceLanguages.FromWindows();
        var list = new List<InterfaceLanguageOption>
        {
            // "Automatic" is written in the current language with the Windows language's own
            // name after it, so it reads correctly whichever language is showing.
            new(null, L.F("Settings.Display.InterfaceLanguage.Automatic", windows.NativeName)),
        };
        list.AddRange(Localization.InterfaceLanguages.All.Select(i => new InterfaceLanguageOption(i.Code, i.NativeName)));
        return list;
    }

    // --- NPC Display ---
    [Reactive] public bool ShowNpcNameInList { get; set; } = true;
    [Reactive] public bool ShowNpcEditorIdInList { get; set; }
    [Reactive] public bool ShowNpcFormKeyInList { get; set; }
    [Reactive] public bool ShowNpcFormIdInList { get; set; }
    [Reactive] public string NpcListSeparator { get; set; } = " | ";
    [Reactive] public bool ShowTemplateStatusInList { get; set; } = true;
    [Reactive] public TemplateIconPosition TemplateIconPosition { get; set; } = TemplateIconPosition.Left;
    [Reactive] public bool GroupTemplatedNpcsInList { get; set; }
    [Reactive] public bool GroupSameNameNpcsInList { get; set; }
    [Reactive] public bool HideInheritingTemplatedNpcs { get; set; }
    public IEnumerable<TemplateIconPosition> TemplateIconPositions { get; } = Enum.GetValues(typeof(TemplateIconPosition)).Cast<TemplateIconPosition>();
    
    [Reactive] public bool LogActivity { get; set; }
    [Reactive] public bool LogStartup { get; set; }
    [Reactive] public bool LogRecordProvenance { get; set; }
    [Reactive] public bool LogAssetProvenance { get; set; }

    // --- Per-NPC logging (Settings > Logging) ---
    // Editable list of NPCs the Validator/Patcher write a full trace for. The
    // search box filters the user's *selected* NPCs by name/EditorID/FormKey;
    // clicking a match adds it to the list. Backed by Settings.NpcsToLog.
    [Reactive] public string NpcLogSearchText { get; set; } = string.Empty;
    [Reactive] public bool HasNpcLogSearchResults { get; set; }
    public ObservableCollection<VM_LoggedNpc> LoggedNpcs { get; } = new();
    public ObservableCollection<VM_LoggedNpc> NpcLogSearchResults { get; } = new();

    // --- Collapsible sections ---
    // One per Expander in SettingsView. The caption passed to MakeSection doubles as the
    // persistence key, so it must match the Expander's Header; changing one resets that
    // section to the default below on the next launch. Only the three sections a user
    // needs on a first run start open — the rest of the page is a wall of advanced
    // options that is easier to navigate collapsed.
    public VM_SettingsSection SectionGameEnvironment { get; }
    public VM_SettingsSection SectionModEnvironment { get; }
    public VM_SettingsSection SectionOutputSettings { get; }
    public VM_SettingsSection SectionHeadEditing { get; }
    public VM_SettingsSection SectionMugshotSettings { get; }
    public VM_SettingsSection SectionFaceGenAnalysis { get; }
    public VM_SettingsSection SectionDisplaySettings { get; }
    public VM_SettingsSection SectionEasyNpcTransfer { get; }
    public VM_SettingsSection SectionLoadOrderImport { get; }
    public VM_SettingsSection SectionModImport { get; }
    public VM_SettingsSection SectionRejectedNpcs { get; }
    public VM_SettingsSection SectionSpawnBatFile { get; }
    public VM_SettingsSection SectionLogging { get; }
    public VM_SettingsSection SectionSettingsBackup { get; }

    // --- Rejected NPCs viewer (nested at the end of Mod Import Settings) ---
    public VM_RejectedNpcs RejectedNpcs { get; } = new();

    private VM_SettingsSection MakeSection(string caption, bool defaultExpanded) =>
        new(caption, defaultExpanded, _model.SettingsViewExpandedSections);

    // For throttled saving
    private readonly Subject<Unit> _saveRequestSubject = new Subject<Unit>();
    private readonly CompositeDisposable _disposables = new CompositeDisposable(); // To manage subscriptions
    private readonly TimeSpan _saveThrottleTime = TimeSpan.FromMilliseconds(1500);

    // --- Commands ---
    public ReactiveCommand<Unit, Unit> SelectGameFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> BackUpSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> RestoreSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectModsFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> LaunchSetupWizardCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectMugshotsFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectFaceFinderMugshotsFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectAutogenMugshotsFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetFaceFinderMugshotsFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetAutogenMugshotsFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectOutputDirectoryCommand { get; } // New
    public ReactiveCommand<Unit, Unit> ImportEasyNpcCommand { get; } // New
    public ReactiveCommand<Unit, Unit> ImportEasyNpcAutosaveCommand { get; }
    public ReactiveCommand<Unit, Unit> ExportEasyNpcCommand { get; } // New
    public ReactiveCommand<bool, Unit> UpdateEasyNpcProfileCommand { get; } // Takes bool parameter
    public ReactiveCommand<string, Unit> RemoveCachedModCommand { get; }
    public ReactiveCommand<string, Unit> RescanCachedModCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenModLinkerCommand { get; }
    public ReactiveCommand<Unit, Unit> DeleteCachedFaceFinderImagesCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectMO2ModlistCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectBackgroundColorCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectInternalBackgroundColorCommand { get; }
    public ReactiveCommand<Unit, Unit> DeleteAutoGeneratedMugshotsCommand { get; }
    public ReactiveCommand<Unit, Unit> GenerateAllMugshotsCommand { get; }
    public ReactiveCommand<Unit, Unit> BatchDownloadFaceFinderMugshotsCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowFullEnvironmentErrorCommand { get; }
    public ReactiveCommand<Unit, Unit> AddIgnoredModCommand { get; }
    public ReactiveCommand<string, Unit> RemoveIgnoredModCommand { get; }
    public ReactiveCommand<VM_LoggedNpc, Unit> AddNpcToLogCommand { get; }
    public ReactiveCommand<VM_LoggedNpc, Unit> RemoveNpcFromLogCommand { get; }

    private readonly FaceGenAnalysisCache _faceGenAnalysisCache;

    public VM_Settings(
        EnvironmentStateProvider environmentStateProvider,
        Auxilliary aux,
        Settings settingsModel,
        Lazy<VM_NpcSelectionBar> lazyNpcSelectionBar,
        Lazy<VM_Mods> lazyModListVm,
        NpcConsistencyProvider consistencyProvider,
        Lazy<VM_MainWindow> lazyMainWindowVm,
        EasyNpcTranslator easyNpcTranslator,
        PortraitCreator portraitCreator,
        BatchMugshotGenerator batchMugshotGenerator,
        FaceFinderClient faceFinderClient,
        EventLogger eventLogger,
        FaceGenAnalysisCache faceGenAnalysisCache,
        WigHeadgearChoiceCoordinator wigHeadgearChoices)
    {
        _model = settingsModel;
        _faceGenAnalysisCache = faceGenAnalysisCache;
        WigHeadgearChoiceReset = new VM_WigHeadgearChoiceReset(wigHeadgearChoices).DisposeWith(_disposables);

        // Rebuilt rather than just null-coalesced: Newtonsoft deserializes the dictionary
        // with the default (ordinal) comparer, dropping the case-insensitivity the model's
        // initializer declares. The sections write straight into this instance, so it has
        // to be the one SaveSettings serializes — assign it back to the model.
        _model.SettingsViewExpandedSections = new Dictionary<string, bool>(
            _model.SettingsViewExpandedSections ?? new Dictionary<string, bool>(),
            StringComparer.OrdinalIgnoreCase);

        SectionGameEnvironment = MakeSection("Game Environment", defaultExpanded: true);
        SectionModEnvironment = MakeSection("Mod Environment", defaultExpanded: true);
        SectionOutputSettings = MakeSection("Output Settings", defaultExpanded: true);
        SectionHeadEditing = MakeSection("Head Editing", defaultExpanded: false);
        SectionMugshotSettings = MakeSection("Mugshot Settings", defaultExpanded: false);
        SectionFaceGenAnalysis = MakeSection("FaceGen Analysis", defaultExpanded: false);
        SectionDisplaySettings = MakeSection("Display Settings", defaultExpanded: false);
        SectionEasyNpcTransfer = MakeSection("EasyNPC Transfer", defaultExpanded: false);
        SectionLoadOrderImport = MakeSection("Load Order Import Settings", defaultExpanded: false);
        SectionModImport = MakeSection("Mod Import Settings", defaultExpanded: false);
        SectionRejectedNpcs = MakeSection("Rejected NPCs", defaultExpanded: false);
        SectionSpawnBatFile = MakeSection("Spawn Bat File Options", defaultExpanded: false);
        SectionLogging = MakeSection("Logging", defaultExpanded: false);
        SectionSettingsBackup = MakeSection("Settings Backup", defaultExpanded: false);

        // The rejection logs are read only once the user opens the panel — the folder holds one
        // file per mod and can run to tens of thousands of lines, which is not worth paying for
        // at startup when nobody has asked to see it.
        SectionRejectedNpcs.WhenAnyValue(x => x.IsExpanded)
            .Where(isExpanded => isExpanded)
            .Take(1)
            .SelectMany(_ => Observable.FromAsync(() => RejectedNpcs.EnsureLoadedAsync()))
            .Subscribe(
                _ => { },
                ex => Debug.WriteLine($"Rejected NPCs load failed: {ExceptionLogger.GetExceptionStack(ex)}"))
            .DisposeWith(_disposables);


        _environmentStateProvider = environmentStateProvider;
        _environmentStateProvider.OnEnvironmentUpdated
            .ObserveOn(RxApp.MainThreadScheduler) // Ensure UI updates happen on the UI thread
            .Subscribe(_ =>
            {
                this.RaisePropertyChanged(nameof(NumPluginsInEnvironment));
                this.RaisePropertyChanged(nameof(NumActivePluginsInEnvironment));
                this.RaisePropertyChanged(nameof(EnvironmentDataFolderPath));
                this.RaisePropertyChanged(nameof(EnvironmentLoadOrderFilePath));
                this.RaisePropertyChanged(nameof(EnvironmentLoadOrderFileExists));
                this.RaisePropertyChanged(nameof(EnvironmentCreationClubListingsFilePath));
                this.RaisePropertyChanged(nameof(EnvironmentCreationClubListingsFileExists));
                this.RaisePropertyChanged(nameof(EnvironmentCreationClubListingsSource));
                this.RaisePropertyChanged(nameof(EnvironmentCreationClubPluginsCount));
                this.RaisePropertyChanged(nameof(EnvironmentCreationClubPluginsInLoadOrderCount));
                this.RaisePropertyChanged(nameof(EnvironmentLoadOrderIsVanillaOnly));
            })
            .DisposeWith(_disposables);

        // At the time ths constructor is called, the model has already been read in via App.xaml.cs
        // This should be refactored later, but for now treat the _model values as the ground truth
        SkyrimRelease = _model?.SkyrimRelease ?? SkyrimRelease.SkyrimSE;
        SkyrimGamePath = _model?.SkyrimGamePath ?? string.Empty;
        TargetPluginName =
            _model?.OutputPluginName ??
            EnvironmentStateProvider.DefaultPluginName; // Model's OutputPluginName is the source of truth
        if (TargetPluginName.IsNullOrEmpty())
        {
            TargetPluginName = EnvironmentStateProvider.DefaultPluginName;
        }

        // Now that the environment parameters have been set, initialize the environment
        StartupLogger.Log($"Setting environment target: {SkyrimRelease}, path: {SkyrimGamePath}");
        _environmentStateProvider.SetEnvironmentTarget(SkyrimRelease, SkyrimGamePath, TargetPluginName, ResolveOutputModFolderForEnv());
        _appliedEnvironmentTarget = (SkyrimRelease, SkyrimGamePath, TargetPluginName);
        StartupLogger.Log("Updating environment (load order, link cache)");
        _environmentStateProvider.UpdateEnvironment();
        StartupLogger.Log($"Environment initialized, status: {_environmentStateProvider.Status}");
        // Finished environment initialization

        _aux = aux;
        _lazyNpcSelectionBar = lazyNpcSelectionBar;
        _lazyModListVM = lazyModListVm;
        _consistencyProvider = consistencyProvider;
        _lazyMainWindowVm = lazyMainWindowVm;
        _easyNpcTranslator = easyNpcTranslator;
        _portraitCreator = portraitCreator;
        _batchMugshotGenerator = batchMugshotGenerator;
        _faceFinderClient = faceFinderClient;
        _eventLogger = eventLogger;

        // Initialize other VM properties from the model
        ModsFolder = _model.ModsFolder;
        MugshotsFolder = _model.MugshotsFolder;
        // Show the effective path so the user sees the actual folder being used.
        // The user-set value lives on the model; the VM displays the resolved
        // path (model value if non-empty, default fallback otherwise).
        FaceFinderMugshotsFolder = Settings.GetEffectiveFaceFinderMugshotsFolder(_model);
        AutogenMugshotsFolder = Settings.GetEffectiveAutogenMugshotsFolder(_model);
        FilterByActiveModsMO2 = _model.FilterByActiveModsMO2;
        MO2ModlistPath = _model.MO2ModlistPath;

        // --- NEW: Mugshot Fallback Initialization ---
        
        UseFaceFinderFallback = _model.UseFaceFinderFallback;
        CacheFaceFinderImages = _model.CacheFaceFinderImages;
        LogFaceFinderRequests = _model.LogFaceFinderRequests;
        SelectedMugshotSearchModeFF = MugshotSearchMode.Fast;
        UsePortraitCreatorFallback = _model.UsePortraitCreatorFallback;
        EnableLiveTilesOnSelection = _model.EnableLiveTilesOnSelection;
        MaxParallelPortraitRenders = _model.MaxParallelPortraitRenders;

        // Seed the priority-list VMs from the persisted order. LoadSettings
        // back-fills missing entries, so the model list is guaranteed to
        // contain all three sources at this point.
        foreach (var src in _model.MugshotSourcePriority)
        {
            MugshotSourcePriority.Add(new VM_MugshotSourcePriorityItem(src));
        }
        RefreshMugshotSourceEnabledStates();

        // --- Internal Renderer Initialization ---
        SelectedRenderer = _model.SelectedRenderer;
        InternalCameraMode = _model.InternalMugshot.CameraMode;
        MugshotCacheMode = _model.InternalMugshot.CacheMode;
        MugshotCacheFixedGB = _model.InternalMugshot.CacheFixedBudgetGB;
        MugshotCacheFreeRamPercent = _model.InternalMugshot.CacheFreeRamPercent;
        MugshotUseCompressedTextures = _model.InternalMugshot.UseCompressedTextures;
        MugshotServeArchiveAssetsFromMemory = _model.InternalMugshot.ServeArchiveAssetsFromMemory;
        MugshotArchiveMemoryBudgetMB = _model.InternalMugshot.ArchiveMemoryBudgetMB;
        MugshotPrewarmNextNpc = _model.InternalMugshot.PrewarmNextNpcMugshots;
        MugshotWarmUpAtStartup = _model.InternalMugshot.WarmUpRendererAtStartup;
        InternalHeadTopFraction = _model.InternalMugshot.HeadTopFraction;
        InternalHeadBottomFraction = _model.InternalMugshot.HeadBottomFraction;
        InternalYaw = _model.InternalMugshot.Yaw;
        InternalPitch = _model.InternalMugshot.Pitch;
        InternalHairAbovePadding = _model.InternalMugshot.HairAbovePadding;
        InternalIncludeAccessories = _model.InternalMugshot.IncludeAccessories;
        InternalIncludeDefaultOutfit = _model.InternalMugshot.IncludeDefaultOutfit;
        InternalIncludeHeadgear = _model.InternalMugshot.IncludeHeadgear;
        InternalShowMissingNpcAssetsIcon = _model.InternalMugshot.ShowMissingNpcAssetsIcon;
        InternalShowMissingOutfitAssetsIcon = _model.InternalMugshot.ShowMissingOutfitAssetsIcon;
        InternalShowDataFolderAssetsIcon = _model.InternalMugshot.ShowDataFolderAssetsIcon;
        InternalBackgroundColor = new SolidColorBrush(Color.FromRgb(
            _model.InternalMugshot.BackgroundR,
            _model.InternalMugshot.BackgroundG,
            _model.InternalMugshot.BackgroundB));
        InternalOutputWidth = _model.InternalMugshot.OutputWidth;
        InternalOutputHeight = _model.InternalMugshot.OutputHeight;
        InternalVanillaLooseOverridesBsa = _model.InternalMugshot.VanillaLooseOverridesBsa;
        InternalVanillaLooseOverridesModLoose = _model.InternalMugshot.VanillaLooseOverridesModLoose;
        InternalLogRenderLogic = _model.InternalMugshot.LogRenderLogic;
        // Render-pipeline params are owned by VM_InternalMugshotPreview now -
        // it pushes saved values into VM_CharacterViewer at construction and
        // mirrors edits back to _model.InternalMugshot.* with throttled save.

        this.WhenAnyValue(x => x.SelectedRenderer)
            .Select(r => r == MugshotRenderer.Internal)
            .ToPropertyEx(this, x => x.IsInternalRenderer);
        this.WhenAnyValue(x => x.SelectedRenderer)
            .Select(r => r == MugshotRenderer.LegacyPortraitCreator)
            .ToPropertyEx(this, x => x.IsLegacyRenderer);

        // Lazily instantiate the preview VM the first time the Internal panel
        // becomes visible, so we don't pay the GL setup cost during startup.
        this.WhenAnyValue(x => x.IsInternalRenderer, x => x.UsePortraitCreatorFallback,
                (internalSel, fallbackOn) => internalSel && fallbackOn)
            .DistinctUntilChanged()
            .Where(visible => visible && InternalMugshotPreviewVM == null)
            .Subscribe(_ =>
            {
                try
                {
                    InternalMugshotPreviewVM = Locator.Current.GetService<VM_InternalMugshotPreview>();
                    if (InternalMugshotPreviewVM != null)
                    {
                        InternalMugshotPreviewVM.ResetRequested += RefreshInternalFromModel;
                        // Drag-to-rotate in Auto mode: live-update the Yaw/Pitch
                        // textboxes. Writing the bound VM properties triggers
                        // INPC for the textbox and the existing WhenAnyValue
                        // subscriptions write back to InternalMugshot.Yaw/Pitch.
                        InternalMugshotPreviewVM.AutoFramingYawPitchDragged += OnAutoFramingYawPitchDragged;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Failed to resolve VM_InternalMugshotPreview: " + ex.Message);
                }
            }).DisposeWith(_disposables);

        // --- NEW: Portrait Creator Initialization ---
        AutoUpdateOldMugshots = _model.AutoUpdateOldMugshots;
        AutoUpdateStaleMugshots = _model.AutoUpdateStaleMugshots;
        AutoUpdateMugshotsWithMissingAssets = _model.AutoUpdateMugshotsWithMissingAssets;
        AutoUpdateMugshotsWithMissingOutfitAssets = _model.AutoUpdateMugshotsWithMissingOutfitAssets;
        AssetValidatedMugshotsOnly = _model.AssetValidatedMugshotsOnly;
        MugshotBackgroundColor = new SolidColorBrush(_model.MugshotBackgroundColor);
        if (MugshotBackgroundColor.CanFreeze) MugshotBackgroundColor.Freeze(); // Good practice
        DefaultLightingJsonString = _model.DefaultLightingJsonString;
        EnableNormalMapHack = _model.EnableNormalMapHack;
        UseModdedFallbackTextures = _model.UseModdedFallbackTextures;
        SelectedCameraMode = _model.SelectedCameraMode;
        VerticalFOV = _model.VerticalFOV;
        CamX = _model.CamX;
        CamY = _model.CamY;
        CamZ = _model.CamZ;
        CamPitch = _model.CamPitch;
        CamYaw = _model.CamYaw;
        CamRoll = _model.CamRoll;
        HeadTopOffset = _model.HeadTopOffset;
        HeadBottomOffset = _model.HeadBottomOffset;
        ImageXRes = _model.ImageXRes;
        ImageYRes = _model.ImageYRes;
        SelectedMugshotSearchModePC = MugshotSearchMode.Fast;
        
        OutputDirectory = _model.OutputDirectory;
        SelectedOutputBackend = _model.OutputBackend;
        SelectedRecastMode = _model.RecastMode;
        RecastPatchPriority = _model.RecastPatchPriority;
        AutoEslIfy = _model.AutoEslIfy;
        AutoSplitOutput = _model.AutoSplitOutput;
        SplitOutput = _model.SplitOutput;
        SplitOutputByGender = _model.SplitOutputByGender;
        SplitOutputByRace = _model.SplitOutputByRace;
        SplitOutputMaxNpcs = _model.SplitOutputMaxNpcs;
        AppendTimestampToOutputDirectory = _model.AppendTimestampToOutputDirectory;
        SelectedPatchingMode = _model.PatchingMode;
        SelectedTemplateHandlingMode = _model.TemplateHandlingMode;
        SelectedRecordOverrideHandlingMode = _model.DefaultRecordOverrideHandlingMode;
        SelectedDefaultWigHandlingMode = _model.DefaultWigHandlingMode;
        SelectedDefaultAntlerHandlingMode = _model.DefaultAntlerHandlingMode;
        SelectedDefaultWigHairTintMode = _model.DefaultWigHairTintMode;
        EmulateRaceMenuHairSlotTint = _model.InternalMugshot.EmulateRaceMenuHairSlotTint;
        SelectedAntlerBlockScope = _model.ManualAntlerBlockScope;
        SelectedWigBlockScope = _model.ManualWigBlockScope;
        PublishForwardedOutfitsToDistributors = _model.PublishForwardedOutfitsToDistributors;
        DefaultOverrideTraversalRoots = _model.DefaultOverrideTraversalRoots == null
            ? null
            : new HashSet<NpcRootField>(_model.DefaultOverrideTraversalRoots);
        DefaultIncludeAllOverrides = _model.DefaultIncludeAllOverrides;
        UpdateDefaultOverrideVisibility(); // Initialize visibility state
        AddMissingNpcsOnUpdate = _model.AddMissingNpcsOnUpdate;
        BatFilePreCommands = _model.BatFilePreCommands;
        BatFilePostCommands = _model.BatFilePostCommands;
        NormalizeImageDimensions = _model.NormalizeImageDimensions;
        MaxMugshotsToFit = _model.MaxMugshotsToFit;
        SuppressPopupWarnings = _model.SuppressPopupWarnings;
        IsLocalizationEnabled = _model.LocalizationLanguage.HasValue;
        SelectedLocalizationLanguage = _model.LocalizationLanguage;
        FixGarbledText = _model.FixGarbledText;
        IsDarkMode = _model.IsDarkMode;

        // --- FaceGen Analysis ---
        EnableFaceGenAnalysis = _model.EnableFaceGenAnalysis;
        ReportFaceGenSize = _model.ReportFaceGenSize;
        ReportFaceGenPolys = _model.ReportFaceGenPolys;
        ReportFaceGenVerts = _model.ReportFaceGenVerts;
        FaceGenDisplayMode = _model.FaceGenDisplayMode;
        FaceGenTextHeightPercent = _model.FaceGenTextHeightPercent;
        FaceGenTooltipPosition = _model.FaceGenTooltipPosition;
        FaceGenHighlightCriterion = _model.FaceGenHighlightCriterion;
        FaceGenHighlightThreshold = _model.FaceGenHighlightThreshold;
        FaceGenHighlightColor = new SolidColorBrush(_model.FaceGenHighlightColor);
        if (FaceGenHighlightColor.CanFreeze) FaceGenHighlightColor.Freeze();
        FaceGenNoHighlightColor = new SolidColorBrush(_model.FaceGenNoHighlightColor);
        if (FaceGenNoHighlightColor.CanFreeze) FaceGenNoHighlightColor.Freeze();
        FaceGenSpectrumLowColor = new SolidColorBrush(_model.FaceGenSpectrumLowColor);
        if (FaceGenSpectrumLowColor.CanFreeze) FaceGenSpectrumLowColor.Freeze();
        FaceGenSpectrumMidColor = new SolidColorBrush(_model.FaceGenSpectrumMidColor);
        if (FaceGenSpectrumMidColor.CanFreeze) FaceGenSpectrumMidColor.Freeze();
        FaceGenSpectrumHighColor = new SolidColorBrush(_model.FaceGenSpectrumHighColor);
        if (FaceGenSpectrumHighColor.CanFreeze) FaceGenSpectrumHighColor.Freeze();
        IsSpectrumMode = _model.FaceGenHighlightCriterion == FaceGenHighlightCriterion.Spectrum;

        // Populate available themes from the Themes folder
        foreach (var theme in ThemeManager.GetAvailableThemes())
            AvailableThemes.Add(theme);

        // Resolve saved theme: prefer ThemeName, fall back to IsDarkMode for backward compatibility
        if (!string.IsNullOrEmpty(_model.ThemeName) && AvailableThemes.Contains(_model.ThemeName))
            SelectedThemeName = _model.ThemeName;
        else if (AvailableThemes.Count > 0)
            SelectedThemeName = _model.IsDarkMode ? "Dark" : "Light";
        // CodeFor also reads a choice saved as a game-language name by early builds.
        var savedCode = _model.InterfaceLanguage == null ? null : Localization.InterfaceLanguages.CodeFor(_model.InterfaceLanguage);
        SelectedInterfaceLanguage = InterfaceLanguageOptions.FirstOrDefault(o => o.Value == savedCode)
                                    ?? InterfaceLanguageOptions[0];
        InterfaceLanguageNote = L.LoadError != null ? L.F("Settings.Display.InterfaceLanguage.LoadError", L.LoadError) : null;
        SelectedTabStyle = _model.TabStyle;
        SelectedNpcSelectionIndicator = _model.NpcSelectionIndicator;
        AutoAdvanceAfterSelection = _model.AutoAdvanceAfterSelection;
        ShowNpcNameInList = _model.ShowNpcNameInList;
        ShowNpcEditorIdInList = _model.ShowNpcEditorIdInList;
        ShowNpcFormKeyInList = _model.ShowNpcFormKeyInList;
        ShowNpcFormIdInList = _model.ShowNpcFormIdInList;
        NpcListSeparator = _model.NpcListSeparator;
        ShowTemplateStatusInList = _model.ShowTemplateStatusInList;
        TemplateIconPosition = _model.TemplateIconPosition;
        GroupTemplatedNpcsInList = _model.GroupTemplatedNpcsInList;
        GroupSameNameNpcsInList = _model.GroupSameNameNpcsInList;
        HideInheritingTemplatedNpcs = _model.HideInheritingTemplatedNpcs;
        
        LogActivity = _model.LogActivity;
        LogStartup = _model.LogStartup;
        LogRecordProvenance = _model.LogRecordProvenance;
        LogAssetProvenance = _model.LogAssetProvenance;

        ExclusionSelectorViewModel = new VM_ModSelector(); // Initialize early
        ImportFromLoadOrderExclusionSelectorViewModel = new VM_ModSelector();

        // Initialize the collection from the model, ordered by folder name for consistent display.
        CachedNonAppearanceMods = new ObservableCollection<CachedNonAppearanceModEntry>(
            _model.CachedNonAppearanceMods
                .OrderBy(kvp => Path.GetFileName(kvp.Key) ?? kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => new CachedNonAppearanceModEntry(
                    kvp.Key,
                    kvp.Value,
                    _model.CachedMissingMasterMods.TryGetValue(kvp.Key, out var missing) ? missing : null)));

        // Initialize the ignored mods collection from the model.
        foreach (var path in _model.IgnoredMods.OrderBy(p => Path.GetFileName(p) ?? p, StringComparer.OrdinalIgnoreCase))
        {
            IgnoredMods.Add(path);
        }

        // Commands (as before)
        SelectGameFolderCommand = ReactiveCommand.CreateFromTask(SelectGameFolderAsync).DisposeWith(_disposables);
        BackUpSettingsCommand = ReactiveCommand.Create(BackUpSettings).DisposeWith(_disposables);
        RestoreSettingsCommand = ReactiveCommand.Create(RestoreSettings).DisposeWith(_disposables);
        SelectModsFolderCommand = ReactiveCommand.CreateFromTask(SelectModsFolderAsync).DisposeWith(_disposables);
        LaunchSetupWizardCommand = ReactiveCommand.CreateFromTask(ShowSetupWizardAsync).DisposeWith(_disposables);
        SelectMugshotsFolderCommand =
            ReactiveCommand.CreateFromTask(SelectMugshotsFolderAsync).DisposeWith(_disposables);
        SelectFaceFinderMugshotsFolderCommand =
            ReactiveCommand.CreateFromTask(SelectFaceFinderMugshotsFolderAsync).DisposeWith(_disposables);
        SelectAutogenMugshotsFolderCommand =
            ReactiveCommand.CreateFromTask(SelectAutogenMugshotsFolderAsync).DisposeWith(_disposables);
        ResetFaceFinderMugshotsFolderCommand = ReactiveCommand.Create(() =>
        {
            FaceFinderMugshotsFolder = Settings.GetDefaultFaceFinderMugshotsFolder();
        }).DisposeWith(_disposables);
        ResetAutogenMugshotsFolderCommand = ReactiveCommand.Create(() =>
        {
            AutogenMugshotsFolder = Settings.GetDefaultAutogenMugshotsFolder();
        }).DisposeWith(_disposables);
        SelectMO2ModlistCommand = ReactiveCommand.Create(SelectMO2Modlist).DisposeWith(_disposables);
        SetDefaultOverrideTraversalRootsCommand =
            ReactiveCommand.Create(SetDefaultOverrideTraversalRoots).DisposeWith(_disposables);
        ToggleInternalShowPreviewCommand = ReactiveCommand.Create(
            () => { InternalShowPreview = !InternalShowPreview; }).DisposeWith(_disposables);
        SelectInternalBackgroundColorCommand = ReactiveCommand.Create(SelectInternalBackgroundColor).DisposeWith(_disposables);
        SelectFaceGenHighlightColorCommand = ReactiveCommand.Create(
            () => PickFaceGenColor(c => FaceGenHighlightColor = c, () => FaceGenHighlightColor.Color))
            .DisposeWith(_disposables);
        SelectFaceGenNoHighlightColorCommand = ReactiveCommand.Create(
            () => PickFaceGenColor(c => FaceGenNoHighlightColor = c, () => FaceGenNoHighlightColor.Color))
            .DisposeWith(_disposables);
        SelectFaceGenSpectrumLowColorCommand = ReactiveCommand.Create(
            () => PickFaceGenColor(c => FaceGenSpectrumLowColor = c, () => FaceGenSpectrumLowColor.Color))
            .DisposeWith(_disposables);
        SelectFaceGenSpectrumMidColorCommand = ReactiveCommand.Create(
            () => PickFaceGenColor(c => FaceGenSpectrumMidColor = c, () => FaceGenSpectrumMidColor.Color))
            .DisposeWith(_disposables);
        SelectFaceGenSpectrumHighColorCommand = ReactiveCommand.Create(
            () => PickFaceGenColor(c => FaceGenSpectrumHighColor = c, () => FaceGenSpectrumHighColor.Color))
            .DisposeWith(_disposables);
        ClearFaceGenAnalysisCacheCommand = ReactiveCommand.Create(
            () => _faceGenAnalysisCache.Clear()).DisposeWith(_disposables);
        SelectOutputDirectoryCommand =
            ReactiveCommand.CreateFromTask(SelectOutputDirectoryAsync).DisposeWith(_disposables);
        ImportEasyNpcCommand = ReactiveCommand.Create(_easyNpcTranslator.ImportEasyNpc).DisposeWith(_disposables);
        ImportEasyNpcAutosaveCommand = ReactiveCommand.Create(_easyNpcTranslator.ImportEasyNpcAutosave).DisposeWith(_disposables);
        ExportEasyNpcCommand = ReactiveCommand.Create(_easyNpcTranslator.ExportEasyNpc).DisposeWith(_disposables);
        UpdateEasyNpcProfileCommand = ReactiveCommand.CreateFromTask<bool>(_easyNpcTranslator.UpdateEasyNpcProfile)
            .DisposeWith(_disposables);
        RemoveCachedModCommand = ReactiveCommand.Create<string>(path =>
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            // Remove from both underlying dictionaries
            _model.CachedNonAppearanceMods.Remove(path);
            _model.CachedMissingMasterMods.Remove(path);

            var itemToRemove = CachedNonAppearanceMods.FirstOrDefault(e => e.Path == path);
            if (itemToRemove != null)
            {
                CachedNonAppearanceMods.Remove(itemToRemove);
                FilteredNonAppearanceMods.Remove(itemToRemove);
            }

            UpdateHasMissingMasterMods();
        }).DisposeWith(_disposables);
        RescanCachedModCommand =
            ReactiveCommand.CreateFromTask<string>(RescanCachedModAsync).DisposeWith(_disposables);
        RescanCachedModCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Settings.ModImport.RescanFailed.Message", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
        AddIgnoredModCommand = ReactiveCommand.Create(AddIgnoredMod).DisposeWith(_disposables);
        RemoveIgnoredModCommand = ReactiveCommand.Create<string>(path =>
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            _model.IgnoredMods.Remove(path);
            IgnoredMods.Remove(path);
            FilteredIgnoredMods.Remove(path);
        }).DisposeWith(_disposables);
        AddNpcToLogCommand = ReactiveCommand.Create<VM_LoggedNpc>(AddNpcToLog).DisposeWith(_disposables);
        RemoveNpcFromLogCommand = ReactiveCommand.Create<VM_LoggedNpc>(RemoveNpcFromLog).DisposeWith(_disposables);
        // Re-filter the selected NPCs as the user types (debounced).
        this.WhenAnyValue(x => x.NpcLogSearchText)
            .Throttle(TimeSpan.FromMilliseconds(200), RxApp.TaskpoolScheduler)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => UpdateNpcLogSearchResults())
            .DisposeWith(_disposables);
        OpenModLinkerCommand = ReactiveCommand.Create(OpenModLinkerWindow);
        DeleteCachedFaceFinderImagesCommand = ReactiveCommand.CreateFromTask(DeleteCachedFaceFinderImagesAsync).DisposeWith(_disposables);
        DeleteCachedFaceFinderImagesCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Settings.Mugshots.DeleteFaceFinderError.Message", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
        SelectBackgroundColorCommand = ReactiveCommand.Create(SelectBackgroundColor).DisposeWith(_disposables);
        DeleteAutoGeneratedMugshotsCommand = ReactiveCommand.CreateFromTask(DeleteAutoGeneratedMugshotsAsync).DisposeWith(_disposables);
        DeleteAutoGeneratedMugshotsCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Settings.Mugshots.DeleteAutogenError.Message", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
        GenerateAllMugshotsCommand = ReactiveCommand.CreateFromTask(GenerateAllMugshotsAsync).DisposeWith(_disposables);
        GenerateAllMugshotsCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Settings.Mugshots.GenerateError.Message", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
        BatchDownloadFaceFinderMugshotsCommand = ReactiveCommand.CreateFromTask(BatchDownloadFaceFinderMugshotsAsync).DisposeWith(_disposables);
        BatchDownloadFaceFinderMugshotsCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Settings.Mugshots.DownloadError.Message", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
        
        ShowFullEnvironmentErrorCommand = ReactiveCommand.Create(() => 
            ScrollableMessageBox.ShowError(EnvironmentErrorText, L.T("Settings.GameEnvironment.EnvironmentError.Title"))).DisposeWith(_disposables);

        // Property subscriptions (as before, ensure .Skip(1) where appropriate if values are set above)
        // These update the model or _environmentStateProvider's direct properties
        this.WhenAnyValue(x => x.ModsFolder).Skip(1).Subscribe(s => _model.ModsFolder = s)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.MugshotsFolder).Skip(1).Subscribe(s => _model.MugshotsFolder = s)
            .DisposeWith(_disposables);
        // FaceFinder/Autogen folder write-through: persist to the model only
        // when the displayed value differs from the computed default. This way
        // the user's "use default" intent stays empty in Settings.json instead
        // of being stamped with an absolute path that would go stale if the
        // install relocates.
        this.WhenAnyValue(x => x.FaceFinderMugshotsFolder).Skip(1).Subscribe(s =>
        {
            _model.FaceFinderMugshotsFolder =
                string.Equals(s ?? string.Empty,
                    Settings.GetDefaultFaceFinderMugshotsFolder(),
                    StringComparison.OrdinalIgnoreCase)
                    ? string.Empty
                    : (s ?? string.Empty);
        }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.AutogenMugshotsFolder).Skip(1).Subscribe(s =>
        {
            _model.AutogenMugshotsFolder =
                string.Equals(s ?? string.Empty,
                    Settings.GetDefaultAutogenMugshotsFolder(),
                    StringComparison.OrdinalIgnoreCase)
                    ? string.Empty
                    : (s ?? string.Empty);
        }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FilterByActiveModsMO2).Skip(1)
            .Subscribe(b => _model.FilterByActiveModsMO2 = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.MO2ModlistPath).Skip(1)
            .Subscribe(s => _model.MO2ModlistPath = s).DisposeWith(_disposables);
        // Changing the filter used to affect only future scans; offer to apply it to the current
        // mod list right away. Throttled so picking a file and ticking the box prompts once.
        this.WhenAnyValue(x => x.FilterByActiveModsMO2, x => x.MO2ModlistPath).Skip(1)
            .Throttle(TimeSpan.FromMilliseconds(400), RxApp.TaskpoolScheduler)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => OfferToReapplyActiveModsFilter()).DisposeWith(_disposables);
        // --- NEW: Subscriptions for Mugshot Settings ---
        this.WhenAnyValue(x => x.UseFaceFinderFallback).Skip(1)
            .Subscribe(b => _model.UseFaceFinderFallback = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.CacheFaceFinderImages).Skip(1) 
            .Subscribe(b => _model.CacheFaceFinderImages = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.LogFaceFinderRequests).Skip(1)
            .Subscribe(b => _model.LogFaceFinderRequests = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedMugshotSearchModeFF)
            .Skip(1)
            .Subscribe(mode => _model.SelectedMugshotSearchModeFF = mode)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.UsePortraitCreatorFallback).Skip(1)
            .Subscribe(b => _model.UsePortraitCreatorFallback = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.EnableLiveTilesOnSelection).Skip(1)
            .Subscribe(b =>
            {
                _model.EnableLiveTilesOnSelection = b;
                // A LiveTile entry in the source priority may now resolve
                // differently for the currently displayed NPC — rebuild its tiles.
                if (_lazyNpcSelectionBar.IsValueCreated)
                {
                    _lazyNpcSelectionBar.Value.RefreshCurrentNpcAppearanceSources();
                }
            }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.MaxParallelPortraitRenders).Skip(1)
            .Subscribe(value =>
            {
                _model.MaxParallelPortraitRenders = value;
                // Live: resizes both renderers' limits; in-flight renders finish normally.
                _batchMugshotGenerator.SetMaxParallelRenders(value);
            }).DisposeWith(_disposables);

        // Re-evaluate each priority item's IsEnabled whenever an upstream
        // toggle/folder changes. Keeping this logic in a single helper means
        // the UI's greyed-out state and the runtime "is this source eligible?"
        // check derive from the same predicate.
        this.WhenAnyValue(
                x => x.MugshotsFolder,
                x => x.UseFaceFinderFallback,
                x => x.UsePortraitCreatorFallback,
                x => x.EnableLiveTilesOnSelection)
            .Subscribe(_ => RefreshMugshotSourceEnabledStates())
            .DisposeWith(_disposables);

        // Persist any reorder (gong-wpf-dragdrop mutates the ObservableCollection
        // in place; CollectionChanged fires on Move). Cheap enough to do on
        // every change rather than throttling.
        MugshotSourcePriority.CollectionChanged += (_, _) =>
        {
            _model.MugshotSourcePriority =
                MugshotSourcePriority.Select(i => i.Source).ToList();
        };

        this.WhenAnyValue(x => x.SelectedRenderer).Skip(1)
            .Subscribe(r => _model.SelectedRenderer = r).DisposeWith(_disposables);
        // Internal-renderer settings: write through to the model AND schedule
        // a throttled save so each edit persists within ~1.5s, independent of
        // the app-exit save path. Without RequestThrottledSave the value lives
        // in the in-memory model only, and any path that bypasses
        // OnApplicationExit (crash, OS shutdown, env going invalid mid-session)
        // would lose the edit even though the live preview reflected it.
        this.WhenAnyValue(x => x.MugshotCacheMode).Skip(1)
            .Subscribe(m => { _model.InternalMugshot.CacheMode = m; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.MugshotCacheFixedGB).Skip(1)
            .Subscribe(g => { _model.InternalMugshot.CacheFixedBudgetGB = g; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.MugshotCacheFreeRamPercent).Skip(1)
            .Subscribe(p => { _model.InternalMugshot.CacheFreeRamPercent = p; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.MugshotUseCompressedTextures).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.UseCompressedTextures = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.MugshotServeArchiveAssetsFromMemory).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.ServeArchiveAssetsFromMemory = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.MugshotArchiveMemoryBudgetMB).Skip(1)
            .Subscribe(mb => { _model.InternalMugshot.ArchiveMemoryBudgetMB = mb; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.MugshotPrewarmNextNpc).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.PrewarmNextNpcMugshots = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.MugshotWarmUpAtStartup).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.WarmUpRendererAtStartup = b; RequestThrottledSave(); }).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.InternalCameraMode).Skip(1)
            .Subscribe(m => { _model.InternalMugshot.CameraMode = m; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalHeadTopFraction).Skip(1)
            .Subscribe(f => { _model.InternalMugshot.HeadTopFraction = f; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalHeadBottomFraction).Skip(1)
            .Subscribe(f => { _model.InternalMugshot.HeadBottomFraction = f; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalYaw).Skip(1)
            .Subscribe(f => { _model.InternalMugshot.Yaw = f; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalPitch).Skip(1)
            .Subscribe(f => { _model.InternalMugshot.Pitch = f; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalHairAbovePadding).Skip(1)
            .Subscribe(f => { _model.InternalMugshot.HairAbovePadding = f; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalIncludeAccessories).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.IncludeAccessories = b; RequestThrottledSave(); }).DisposeWith(_disposables);

        // Attire defaults: write through, save, and re-apply to the embedded
        // live preview (its floating overlay toggles are hidden — these panel
        // checkboxes are the control there). The popup uses its own
        // non-persistent overrides and isn't affected.
        this.WhenAnyValue(x => x.InternalIncludeDefaultOutfit).Skip(1)
            .Subscribe(b =>
            {
                _model.InternalMugshot.IncludeDefaultOutfit = b;
                RequestThrottledSave();
                InternalMugshotPreviewVM?.ReapplyAttireFromSettings();
            }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalIncludeHeadgear).Skip(1)
            .Subscribe(b =>
            {
                _model.InternalMugshot.IncludeHeadgear = b;
                RequestThrottledSave();
                InternalMugshotPreviewVM?.ReapplyAttireFromSettings();
            }).DisposeWith(_disposables);

        // Warning-icon visibility: write-through + save. Tiles pick the new
        // value up on their next apply/reload; unchecking additionally
        // re-stales stamped mugshots via MugshotStalenessChecker.
        this.WhenAnyValue(x => x.InternalShowMissingNpcAssetsIcon).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.ShowMissingNpcAssetsIcon = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalShowMissingOutfitAssetsIcon).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.ShowMissingOutfitAssetsIcon = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalShowDataFolderAssetsIcon).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.ShowDataFolderAssetsIcon = b; RequestThrottledSave(); }).DisposeWith(_disposables);

        // --- FaceGen Analysis persistence ---
        this.WhenAnyValue(x => x.EnableFaceGenAnalysis).Skip(1)
            .Subscribe(b => { _model.EnableFaceGenAnalysis = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ReportFaceGenSize).Skip(1)
            .Subscribe(b => { _model.ReportFaceGenSize = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ReportFaceGenPolys).Skip(1)
            .Subscribe(b => { _model.ReportFaceGenPolys = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ReportFaceGenVerts).Skip(1)
            .Subscribe(b => { _model.ReportFaceGenVerts = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenDisplayMode).Skip(1)
            .Subscribe(m => { _model.FaceGenDisplayMode = m; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenTextHeightPercent).Skip(1)
            .Subscribe(v => { _model.FaceGenTextHeightPercent = v; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenTooltipPosition).Skip(1)
            .Subscribe(p => { _model.FaceGenTooltipPosition = p; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenHighlightCriterion).Skip(1)
            .Subscribe(c => { _model.FaceGenHighlightCriterion = c; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenHighlightThreshold).Skip(1)
            .Subscribe(v => { _model.FaceGenHighlightThreshold = v; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenHighlightColor).Skip(1)
            .Subscribe(b => { if (b != null) { _model.FaceGenHighlightColor = b.Color; RequestThrottledSave(); } }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenNoHighlightColor).Skip(1)
            .Subscribe(b => { if (b != null) { _model.FaceGenNoHighlightColor = b.Color; RequestThrottledSave(); } }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenSpectrumLowColor).Skip(1)
            .Subscribe(b => { if (b != null) { _model.FaceGenSpectrumLowColor = b.Color; RequestThrottledSave(); } }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenSpectrumMidColor).Skip(1)
            .Subscribe(b => { if (b != null) { _model.FaceGenSpectrumMidColor = b.Color; RequestThrottledSave(); } }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenSpectrumHighColor).Skip(1)
            .Subscribe(b => { if (b != null) { _model.FaceGenSpectrumHighColor = b.Color; RequestThrottledSave(); } }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.FaceGenHighlightCriterion)
            .Subscribe(c => IsSpectrumMode = (c == FaceGenHighlightCriterion.Spectrum)).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalBackgroundColor).Skip(1)
            .Subscribe(brush =>
            {
                if (brush == null) return;
                _model.InternalMugshot.BackgroundR = brush.Color.R;
                _model.InternalMugshot.BackgroundG = brush.Color.G;
                _model.InternalMugshot.BackgroundB = brush.Color.B;
                // Forward to the live viewer so the preview reflects the new
                // color on the next frame; lib WhenAnyValue on Viewer's
                // BackgroundColor pushes it through to Renderer.ClearColor.
                if (InternalMugshotPreviewVM != null)
                {
                    InternalMugshotPreviewVM.Viewer.BackgroundColor = brush.Color;
                }
                RequestThrottledSave();
            }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalOutputWidth).Skip(1)
            .Subscribe(i => { _model.InternalMugshot.OutputWidth = i; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalOutputHeight).Skip(1)
            .Subscribe(i => { _model.InternalMugshot.OutputHeight = i; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalVanillaLooseOverridesBsa).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.VanillaLooseOverridesBsa = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalVanillaLooseOverridesModLoose).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.VanillaLooseOverridesModLoose = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.InternalLogRenderLogic).Skip(1)
            .Subscribe(b => { _model.InternalMugshot.LogRenderLogic = b; RequestThrottledSave(); }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.AutoUpdateOldMugshots).Skip(1)
            .Subscribe(b => _model.AutoUpdateOldMugshots = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.AutoUpdateStaleMugshots).Skip(1)
            .Subscribe(b => _model.AutoUpdateStaleMugshots = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.AutoUpdateMugshotsWithMissingAssets).Skip(1)
            .Subscribe(b => _model.AutoUpdateMugshotsWithMissingAssets = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.AutoUpdateMugshotsWithMissingOutfitAssets).Skip(1)
            .Subscribe(b => _model.AutoUpdateMugshotsWithMissingOutfitAssets = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.AssetValidatedMugshotsOnly).Skip(1)
            .Subscribe(b => _model.AssetValidatedMugshotsOnly = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedCameraMode).Skip(1)
            .Subscribe(mode => _model.SelectedCameraMode = mode).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.VerticalFOV).Skip(1).Subscribe(f => _model.VerticalFOV = f).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.CamX).Skip(1).Subscribe(f => _model.CamX = f).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.CamY).Skip(1).Subscribe(f => _model.CamY = f).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.CamZ).Skip(1).Subscribe(f => _model.CamZ = f).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.CamPitch).Skip(1).Subscribe(f => _model.CamPitch = f).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.CamYaw).Skip(1).Subscribe(f => _model.CamYaw = f).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.CamRoll).Skip(1).Subscribe(f => _model.CamRoll = f).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.HeadTopOffset).Skip(1).Subscribe(f => _model.HeadTopOffset = f).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.HeadBottomOffset).Skip(1).Subscribe(f => _model.HeadBottomOffset = f).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ImageXRes).Skip(1).Subscribe(i => _model.ImageXRes = i).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ImageYRes).Skip(1).Subscribe(i => _model.ImageYRes = i).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.EnableNormalMapHack).Skip(1)
            .Subscribe(b => _model.EnableNormalMapHack = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.UseModdedFallbackTextures).Skip(1)
            .Subscribe(b => _model.UseModdedFallbackTextures = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.OutputDirectory).Skip(1).Subscribe(s => _model.OutputDirectory = s)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedMugshotSearchModePC)
            .Skip(1)
            .Subscribe(mode => _model.SelectedMugshotSearchModePC = mode)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.AppendTimestampToOutputDirectory).Skip(1)
            .Subscribe(b => _model.AppendTimestampToOutputDirectory = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedPatchingMode).Skip(1).Subscribe(pm => _model.PatchingMode = pm)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedTemplateHandlingMode).Skip(1)
            .Subscribe(m =>
            {
                _model.TemplateHandlingMode = m;
                // The NPC list's red template-conflict marks depend on the mode.
                if (_lazyNpcSelectionBar.IsValueCreated)
                    _lazyNpcSelectionBar.Value.RecalculateAllAppModTemplateIndicators();
            })
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedDefaultWigHandlingMode).Skip(1)
            .Subscribe(m => _model.DefaultWigHandlingMode = m).DisposeWith(_disposables);
        // One GLOBAL-default wig-mode selection needs confirming: Forward To Outfit under
        // SkyPatcher mode is the naked-NPC combination; see
        // HandlingModeDisplay.SkyPatcherForwardToOutfitWarning. Checked against the global
        // default only — per-mod overrides are caught at patch time by the pre-run check
        // in VM_Run. Every other mode, Convert To Headparts included, simply takes effect.
        // Buffer(2,1) yields (previous, current) pairs starting with the first user change
        // (the model-loaded value is the first buffered emission, never a trigger), and a
        // decline reverts to the previous selection rather than a hardcoded default.
        this.WhenAnyValue(x => x.SelectedDefaultWigHandlingMode)
            .Buffer(2, 1)
            .Subscribe(pair =>
            {
                var previous = pair[0];
                var current = pair[1];
                if (current == previous || SuppressPopupWarnings) return;
                if (current != WigHandlingMode.ForwardToOutfit || !_model.SkyPatcherDirectivesAvailable) return;

                if (!ScrollableMessageBox.Confirm(
                        HandlingModeDisplay.SkyPatcherForwardToOutfitWarning + "\n\n" + L.T("Settings.HeadEditing.ForwardToOutfitAnyway.Question"),
                        HandlingModeDisplay.SkyPatcherForwardToOutfitWarningTitle, MessageBoxImage.Warning))
                {
                    // Revert on the UI thread after a short delay so the ComboBox
                    // finishes processing the selection first (same pattern as the
                    // override-handling-mode revert).
                    Observable.Timer(TimeSpan.FromMilliseconds(1), RxApp.MainThreadScheduler)
                        .Subscribe(_ => { SelectedDefaultWigHandlingMode = previous; });
                }
            })
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedDefaultWigHandlingMode)
            .Subscribe(_ => UpdateDefaultWigHairTintVisibility())
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedDefaultAntlerHandlingMode).Skip(1)
            .Subscribe(m => _model.DefaultAntlerHandlingMode = m).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedDefaultWigHairTintMode).Skip(1)
            .Subscribe(m => _model.DefaultWigHairTintMode = m).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.EmulateRaceMenuHairSlotTint).Skip(1)
            .Subscribe(b => _model.InternalMugshot.EmulateRaceMenuHairSlotTint = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedAntlerBlockScope).Skip(1)
            .Subscribe(s => _model.ManualAntlerBlockScope = s).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SelectedWigBlockScope).Skip(1)
            .Subscribe(s => _model.ManualWigBlockScope = s).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.PublishForwardedOutfitsToDistributors).Skip(1)
            .Subscribe(b => _model.PublishForwardedOutfitsToDistributors = b).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.AddMissingNpcsOnUpdate).Skip(1).Subscribe(b => _model.AddMissingNpcsOnUpdate = b)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.BatFilePreCommands).Skip(1).Subscribe(s => _model.BatFilePreCommands = s)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.BatFilePostCommands).Skip(1).Subscribe(s => _model.BatFilePostCommands = s)
            .DisposeWith(_disposables);
        // Subscribe to property changes to update the model
        this.WhenAnyValue(x => x.ShowNpcNameInList).Skip(1).Subscribe(b => _model.ShowNpcNameInList = b)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ShowNpcEditorIdInList).Skip(1).Subscribe(b => _model.ShowNpcEditorIdInList = b)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ShowNpcFormKeyInList).Skip(1).Subscribe(b => _model.ShowNpcFormKeyInList = b)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ShowNpcFormIdInList).Skip(1).Subscribe(b => _model.ShowNpcFormIdInList = b)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.NpcListSeparator).Skip(1).Subscribe(s => _model.NpcListSeparator = s)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ShowTemplateStatusInList).Skip(1).Subscribe(b =>
            {
                _model.ShowTemplateStatusInList = b;
                if (_lazyNpcSelectionBar.IsValueCreated)
                    _lazyNpcSelectionBar.Value.ShowTemplateStatusInList = b;
            })
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.TemplateIconPosition).Skip(1).Subscribe(p =>
            {
                _model.TemplateIconPosition = p;
                if (_lazyNpcSelectionBar.IsValueCreated)
                    _lazyNpcSelectionBar.Value.TemplateIconPosition = p;
            })
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.GroupTemplatedNpcsInList).Skip(1).Subscribe(b =>
            {
                _model.GroupTemplatedNpcsInList = b;
                if (_lazyNpcSelectionBar.IsValueCreated)
                    _lazyNpcSelectionBar.Value.GroupTemplatedNpcsInList = b;
            })
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.GroupSameNameNpcsInList).Skip(1).Subscribe(b =>
            {
                _model.GroupSameNameNpcsInList = b;
                if (_lazyNpcSelectionBar.IsValueCreated)
                    _lazyNpcSelectionBar.Value.GroupSameNameNpcsInList = b;
            })
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.HideInheritingTemplatedNpcs).Skip(1).Subscribe(b =>
            {
                _model.HideInheritingTemplatedNpcs = b;
                if (_lazyNpcSelectionBar.IsValueCreated)
                    _lazyNpcSelectionBar.Value.HideInheritingTemplatedNpcs = b;
            })
            .DisposeWith(_disposables);

        // Combine all display setting changes into a single observable to trigger updates
        var npcDisplaySettingsChanged = Observable.Merge(
            this.WhenAnyValue(x => x.ShowNpcNameInList).Select(_ => Unit.Default),
            this.WhenAnyValue(x => x.ShowNpcEditorIdInList).Select(_ => Unit.Default),
            this.WhenAnyValue(x => x.ShowNpcFormKeyInList).Select(_ => Unit.Default),
            this.WhenAnyValue(x => x.ShowNpcFormIdInList).Select(_ => Unit.Default),
            this.WhenAnyValue(x => x.NpcListSeparator).Select(_ => Unit.Default)
        );

        npcDisplaySettingsChanged
            .Skip(5) // Skip the initial values set during construction
            .Throttle(TimeSpan.FromMilliseconds(200), RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                // If the NPC view has been created, tell it to refresh its display names
                if (_lazyNpcSelectionBar.IsValueCreated)
                {
                    _lazyNpcSelectionBar.Value.RefreshAllNpcDisplayNames();
                }
            })
            .DisposeWith(_disposables);

        // Also, update the language change subscription to use the new refresh mechanism
        this.WhenAnyValue(x => x.SelectedLocalizationLanguage)
            .Skip(1) // Skip initial value
            .Subscribe(lang =>
            {
                _model.LocalizationLanguage = lang;
                if (_lazyNpcSelectionBar.IsValueCreated)
                {
                    // This now calls the central refresh method
                    _lazyNpcSelectionBar.Value.RefreshAllNpcDisplayNames();
                }
            })
            .DisposeWith(_disposables);
        
        this.WhenAnyValue(x => x.FixGarbledText)
            .Skip(1)
            .Subscribe(x => 
            {
                _model.FixGarbledText = x;
                if (_lazyNpcSelectionBar.IsValueCreated)
                {
                    _lazyNpcSelectionBar.Value.RefreshAllNpcDisplayNames();
                }
            })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.SuppressPopupWarnings)
            .Skip(1)
            .Subscribe(b => _model.SuppressPopupWarnings = b)
            .DisposeWith(_disposables);
        
        this.WhenAnyValue(x => x.LogActivity)
            .Skip(1)
            .Subscribe(b => _model.LogActivity = b)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.LogStartup)
            .Skip(1)
            .Subscribe(b =>
            {
                _model.LogStartup = b;
                if (b && string.IsNullOrEmpty(ModsFolder))
                {
                    StartupLogger.InitializeFromSettings(true);
                }
            })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.LogRecordProvenance)
            .Skip(1)
            .Subscribe(b =>
            {
                _model.LogRecordProvenance = b;
                // Applied live — RecordProvenanceDiag reads IsEnabled at patch time, so the next
                // run picks this up with no restart (the dev file trigger still force-enables it).
                RecordProvenanceDiag.SetEnabled(b);
            })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.LogAssetProvenance)
            .Skip(1)
            .Subscribe(b =>
            {
                _model.LogAssetProvenance = b;
                // Applied live — AssetProvenanceDiag reads IsEnabled at patch time, so the next
                // run picks this up with no restart (the dev file trigger still force-enables it).
                AssetProvenanceDiag.SetEnabled(b);
            })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.IsLocalizationEnabled)
            .Skip(1) // Skip initial value set from model
            .Subscribe(enabled =>
            {
                if (!enabled)
                {
                    // If localization is disabled, clear the selected language
                    SelectedLocalizationLanguage = null;
                }
                else if (SelectedLocalizationLanguage == null)
                {
                    // If it's enabled and no language is selected, default to English
                    SelectedLocalizationLanguage = Language.English;
                }
            })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.SelectedThemeName)
            .Skip(1) // Skip initial value set from model
            .Where(name => !string.IsNullOrEmpty(name))
            .Subscribe(themeName =>
            {
                _model.ThemeName = themeName;
                ThemeManager.ApplyTheme(themeName);
            })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.SelectedInterfaceLanguage)
            .Skip(1) // Skip initial value set from model
            .Where(option => option != null)
            .Subscribe(option =>
            {
                _model.InterfaceLanguage = option!.Value;
                // Text is looked up when each element loads, so the switch needs a restart. Not
                // relaunched from here: under a mod manager a self-restart would come back
                // outside its virtual file system. The note is written in the chosen language.
                var chosenCode = Localization.InterfaceLanguages.CodeFor(option.Value);
                var current = L.CurrentCode;
                L.Load(chosenCode);
                InterfaceLanguageNote = L.LoadError != null
                    ? L.F("Settings.Display.InterfaceLanguage.LoadError", L.LoadError)
                    : chosenCode == current ? null : L.T("Settings.Display.InterfaceLanguage.RestartNote");
                L.Load(current); // keep this session's text consistent until the restart
            })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.SelectedTabStyle)
            .Skip(1)
            .Subscribe(style => _model.TabStyle = style)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.SelectedNpcSelectionIndicator)
            .Skip(1)
            .Subscribe(indicator =>
            {
                _model.NpcSelectionIndicator = indicator;
                if (_lazyNpcSelectionBar.IsValueCreated)
                    _lazyNpcSelectionBar.Value.NpcSelectionIndicator = indicator;
            })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.AutoAdvanceAfterSelection)
            .Skip(1)
            .Subscribe(b => _model.AutoAdvanceAfterSelection = b)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.SelectedRecordOverrideHandlingMode)
            .Skip(1) // Skip the initial value loaded from the model
            .Subscribe(mode =>
            {
                // Only show the warning if the user selects a mode other than the default 'Ignore'
                if (mode != RecordOverrideHandlingMode.Ignore && !SuppressPopupWarnings)
                {
                    string message = L.T("Settings.Output.OverrideHandlingWarning.Message");

                    if (!ScrollableMessageBox.Confirm(message, L.T("Settings.Output.OverrideHandlingWarning.Title"),
                            MessageBoxImage.Warning))
                    {
                        // If the user clicks "No", use Observable.Timer to schedule the reversion.
                        // This runs on the UI thread after a 1ms delay, breaking the call-stack and ensuring the ComboBox updates.
                        Observable.Timer(TimeSpan.FromMilliseconds(1), RxApp.MainThreadScheduler)
                            .Subscribe(_ =>
                            {
                                SelectedRecordOverrideHandlingMode = RecordOverrideHandlingMode.Ignore;
                            });
                    }
                }

                // Persist the final value to the model. This will be the original value if the
                // user confirmed, or it will be re-triggered with 'Ignore' if they cancelled.
                _model.DefaultRecordOverrideHandlingMode = mode;
                UpdateDefaultOverrideVisibility();
            })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.DefaultOverrideTraversalRoots)
            .Skip(1)
            .Subscribe(value => _model.DefaultOverrideTraversalRoots =
                value == null ? null : new HashSet<NpcRootField>(value))
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.DefaultOverrideTraversalRoots)
            .Select(v => L.F("Settings.Output.OverrideRootsSummary.Label",
                (v ?? NpcRootFieldCatalog.Defaults).Count, NpcRootFieldCatalog.All.Count))
            .ToPropertyEx(this, x => x.DefaultOverrideTraversalRootsSummary)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.DefaultIncludeAllOverrides)
            .Skip(1)
            .Subscribe(value =>
            {
                if (value && !SuppressPopupWarnings)
                {
                    string message = L.T("Settings.Output.IncludeAllWarning.Message");

                    if (!ScrollableMessageBox.Confirm(message, L.T("Settings.Output.IncludeAllWarning.Title")))
                    {
                        Observable.Timer(TimeSpan.FromMilliseconds(1), RxApp.MainThreadScheduler)
                            .Subscribe(_ => { DefaultIncludeAllOverrides = false; });
                    }
                }
                _model.DefaultIncludeAllOverrides = DefaultIncludeAllOverrides;
                UpdateDefaultOverrideVisibility();
            })
            .DisposeWith(_disposables);

        // Buffer(2, 1) yields (previous, current) for every change after the load-time assignment,
        // so a declined confirmation can restore whatever was selected before.
        this.WhenAnyValue(x => x.SelectedOutputBackend)
            .Buffer(2, 1)
            .Subscribe(pair =>
            {
                var previous = pair[0];
                var current = pair[1];
                if (current == previous) return;

                // A declined confirmation puts the previous backend back. That value was chosen
                // before, so it is not asked about again (reverting Recast to SkyPatcher must not
                // raise the SkyPatcher question).
                if (_revertingOutputBackend)
                {
                    _model.OutputBackend = current;
                    return;
                }

                if (current == OutputBackend.SkyPatcher)
                {
                    var message = new StringBuilder(L.T("Settings.Output.SkyPatcherWarning.Message"));

                    // Turning SkyPatcher ON while wigs already forward to outfits lands on
                    // the naked-NPC combination from the other direction, so fold the same
                    // warning into this one dialog rather than firing a second.
                    if (SelectedDefaultWigHandlingMode == WigHandlingMode.ForwardToOutfit)
                    {
                        message.Append("\n\n").Append(HandlingModeDisplay.SkyPatcherForwardToOutfitWarning);
                    }

                    message.Append("\n\n").Append(L.T("Settings.Output.SkyPatcherWarning.Question"));

                    if (!SuppressPopupWarnings &&
                        !ScrollableMessageBox.Confirm(message.ToString(), L.T("Settings.Output.SkyPatcherWarning.Title")))
                    {
                        RevertOutputBackend(previous);
                        return;
                    }
                }
                else if (current == OutputBackend.Recast)
                {
                    // Recast patches at run time like SkyPatcher, so it gets the same confirmation.
                    // Under Hybrid a SkyPatcher .ini carries the outfits (Settings.SkyPatcherDirectivesAvailable),
                    // so the Forward To Outfit warning applies there too. The title says "output", not
                    // "mode": "Recast Mode" is the name of the Hybrid / Recast only setting.
                    var message = new StringBuilder(L.T("Settings.Output.RecastWarning.Message"));

                    if (SelectedRecastMode == RecastMode.Hybrid &&
                        SelectedDefaultWigHandlingMode == WigHandlingMode.ForwardToOutfit)
                    {
                        message.Append("\n\n").Append(HandlingModeDisplay.SkyPatcherForwardToOutfitWarning);
                    }

                    message.Append("\n\n").Append(L.T("Settings.Output.RecastWarning.Question"));

                    if (!SuppressPopupWarnings &&
                        !ScrollableMessageBox.Confirm(message.ToString(), L.T("Settings.Output.RecastWarning.Title")))
                    {
                        RevertOutputBackend(previous);
                        return;
                    }
                }

                _model.OutputBackend = current;
            })
            .DisposeWith(_disposables);

        // Declined: put the previous backend back, after a tick. Set while the ComboBox is still
        // handling its own selection, the value reaches the model but the dropdown keeps showing
        // the declined one (same pattern as the wig-mode and Include All reverts above). The
        // model is not written for the declined value, so until the tick it still holds `previous`.
        void RevertOutputBackend(OutputBackend previous) =>
            Observable.Timer(TimeSpan.FromMilliseconds(1), RxApp.MainThreadScheduler)
                .Subscribe(_ =>
                {
                    _revertingOutputBackend = true;
                    try { SelectedOutputBackend = previous; }
                    finally { _revertingOutputBackend = false; }
                });

        this.WhenAnyValue(x => x.SelectedRecastMode)
            .Skip(1)
            .Subscribe(m => _model.RecastMode = m)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.RecastPatchPriority)
            .Skip(1)
            .Subscribe(p => _model.RecastPatchPriority = p)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.SelectedOutputBackend)
            .Select(b => b == OutputBackend.Recast)
            .ToPropertyEx(this, x => x.IsRecastOptionsVisible)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.AutoEslIfy)
            .Skip(1)
            .Subscribe(b => _model.AutoEslIfy = b)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.AutoSplitOutput)
            .Skip(1)
            .Subscribe(b => _model.AutoSplitOutput = b)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.SplitOutput).Skip(1).Subscribe(b => _model.SplitOutput = b)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SplitOutputByGender).Skip(1).Subscribe(b => _model.SplitOutputByGender = b)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SplitOutputByRace).Skip(1).Subscribe(b => _model.SplitOutputByRace = b)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SplitOutputMaxNpcs).Skip(1).Subscribe(i => _model.SplitOutputMaxNpcs = i)
            .DisposeWith(_disposables);


        // Consolidate all environment update logic into a single, throttled subscription.
        var gameEnvironmentChanged = Observable.Merge(
            this.WhenAnyValue(x => x.SkyrimRelease).Select(_ => Unit.Default),
            this.WhenAnyValue(x => x.SkyrimGamePath).Select(_ => Unit.Default),
            this.WhenAnyValue(x => x.TargetPluginName).Select(_ => Unit.Default));

        gameEnvironmentChanged
            .Skip(3) // Skip the 3 initial values set in the constructor
            .Throttle(TimeSpan.FromMilliseconds(250),
                RxApp.MainThreadScheduler) // Throttle to prevent rapid-fire updates
            .Subscribe(_ => ApplyEnvironmentTargetNow())
            .DisposeWith(_disposables);

        // OAPHs for environment state
        _environmentStateProvider.WhenAnyValue(x => x.Status)
            .ToPropertyEx(this, x => x.EnvironmentStatus)
            .DisposeWith(_disposables);

        _environmentStateProvider.WhenAnyValue(x => x.EnvironmentBuilderError)
            .Select(err => string.IsNullOrWhiteSpace(err) ? string.Empty : L.F("Settings.GameEnvironment.EnvironmentError.Text", err))
            .ToPropertyEx(this, x => x.EnvironmentErrorText)
            .DisposeWith(_disposables);

        // Populate AvailablePluginsForExclusion
        this.WhenAnyValue(x => x.EnvironmentStatus)
            .Select(_ =>
                _environmentStateProvider.Status == EnvironmentStateProvider.EnvironmentStatus.Valid &&
                _environmentStateProvider.LoadOrder != null
                    ? _environmentStateProvider.LoadOrder.Keys
                        .OrderBy(k => k.ToString(), StringComparer.OrdinalIgnoreCase).ToList()
                    : Enumerable.Empty<ModKey>())
            .ObserveOn(RxApp.MainThreadScheduler)
            .ToPropertyEx(this, x => x.AvailablePluginsForExclusion)
            .DisposeWith(_disposables);


        Observable.Merge(
                this.WhenAnyValue(x => x.NonAppearanceModFilterText).Select(_ => Unit.Default),
                this.WhenAnyValue(x => x.CachedNonAppearanceMods.Count)
                    .Select(_ => Unit.Default) // Use Count property
            )
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => { ApplyNonAppearanceFilter(); })
            .DisposeWith(_disposables);

        // Initial value for the banner-visibility flag.
        UpdateHasMissingMasterMods();

        this.WhenAnyValue(x => x.IgnoredModFilterText)
            .Select(_ => Unit.Default)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => { ApplyIgnoredModFilter(); })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.AvailablePluginsForExclusion)
            .Where(list => list != null)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(availablePlugins =>
            {
                var currentUISelctions = ExclusionSelectorViewModel.SaveToModel(); // Save current UI state
                ExclusionSelectorViewModel.LoadFromModel(availablePlugins, currentUISelctions,
                    _environmentStateProvider?.LoadOrder?.ListedOrder?.Select(x => x.ModKey).ToList() ??
                    new List<ModKey>()); // Reload with new available, preserving selections

                // ADDED: Do the same for the new selector
                var currentLoadOrderExclusionSelections =
                    ImportFromLoadOrderExclusionSelectorViewModel.SaveToModel();
                ImportFromLoadOrderExclusionSelectorViewModel.LoadFromModel(availablePlugins,
                    currentLoadOrderExclusionSelections,
                    _environmentStateProvider?.LoadOrder?.ListedOrder?.Select(x => x.ModKey).ToList() ??
                    new List<ModKey>());
            }).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.NormalizeImageDimensions)
            .Skip(1) // Skip the initial value set from the model
            .Subscribe(b => _model.NormalizeImageDimensions = b)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.MaxMugshotsToFit)
            .Skip(1)
            .Subscribe(val => _model.MaxMugshotsToFit = val)
            .DisposeWith(_disposables);

        _saveRequestSubject
            .Throttle(_saveThrottleTime, RxApp.TaskpoolScheduler)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => SaveSettings(writeInBackground: true))
            .DisposeWith(_disposables);

        this.WhenActivated(d =>
        {
            // Rebuild the "NPCs to log" rows from the model now that the NPC menu
            // (source of display strings) is populated.
            LoadLoggedNpcsFromModel();

            // Initial load of exclusions (if EnvironmentStatus might already be true from construction)
            if (EnvironmentStatus == EnvironmentStateProvider.EnvironmentStatus.Valid &&
                AvailablePluginsForExclusion != null && AvailablePluginsForExclusion.Any())
            {
                ExclusionSelectorViewModel.LoadFromModel(AvailablePluginsForExclusion,
                    _model.EasyNpcDefaultPluginExclusions,
                    _environmentStateProvider.LoadOrder?.ListedOrder?.Select(x => x.ModKey).ToList() ??
                    new List<ModKey>());
                ImportFromLoadOrderExclusionSelectorViewModel.LoadFromModel(AvailablePluginsForExclusion,
                    _model.ImportFromLoadOrderExclusions,
                    _environmentStateProvider.LoadOrder?.ListedOrder?.Select(x => x.ModKey).ToList() ??
                    new List<ModKey>());
            }

            // Subscribe to NPC Selection changes for saving LastSelectedNpc
            _lazyNpcSelectionBar.Value
                .WhenAnyValue(x => x.SelectedNpc)
                .Skip(1) // Skip initial
                .Subscribe(npc =>
                {
                    _model.LastSelectedNpcFormKey = npc?.NpcFormKey ?? FormKey.Null;
                    RequestThrottledSave();
                })
                .DisposeWith(d);

            _disposables.Add(d);
        });
        
        this.WhenAnyValue(x => x.MugshotBackgroundColor).Skip(1)
            .Subscribe(brush => _model.MugshotBackgroundColor = brush.Color)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.DefaultLightingJsonString).Skip(1)
            .Subscribe(json => _model.DefaultLightingJsonString = json).DisposeWith(_disposables);

        // --- NEW: JSON validation logic ---
        this.WhenAnyValue(x => x.DefaultLightingJsonString)
            .Select(IsValidJson)
            .ToPropertyEx(this, x => x.IsLightingJsonValid)
            .DisposeWith(_disposables);
    }

    // New method for heavy initialization, called from App.xaml.cs
    public async Task InitializeAsync(VM_SplashScreen? splashReporter)
    {
        const int totalSteps = 3; // Define the total number of steps

        if (_environmentStateProvider.Status != EnvironmentStateProvider.EnvironmentStatus.Valid)
        {
            Thread.Sleep(1000);
        }

        if (_environmentStateProvider.Status != EnvironmentStateProvider.EnvironmentStatus.Valid)
        {
            return;
        }

        try
        {
            // --- STEP 1 ---
            StartupLogger.LogPhase("Settings Init - Step 1: Populate Mod List");
            splashReporter?.UpdateStep(L.F("Settings.Startup.Step1", totalSteps));

            using (ContextualPerformanceTracer.Trace("VM_Settings.PopulateModSettings"))
            {
                // **NEW ORDER: Populate mods first**
                splashReporter?.UpdateProgress(70, L.T("Settings.Startup.PopulatingModList"));
                await _lazyModListVM.Value
                    .PopulateModSettingsAsync(splashReporter); // Base 70%, span 10% (e.g. 70-80)
            }
            StartupLogger.Log("Mod population complete");

            // Sync the freshly-populated VM mod list into Settings.ModSettings NOW,
            // before Step 2 restores the last-viewed NPC and builds its mugshot
            // tiles. Each tile probes the autogen cache on construction
            // (VM_NpcsMenuMugshot.LoadInitialImageAsync →
            // BatchMugshotGenerator.TryGetExistingFreshAutoGenPath), and that
            // probe's freshness check derives an outfit/wig identity by resolving
            // the source mod from the PERSISTED _settings.ModSettings
            // (MakeOutfitIdentityProvider). Until this sync runs, that list is
            // empty on launch, so the provider resolves no mod and computes the
            // winning-override outfit identity instead of the donor's — a spurious
            // mismatch against the PNG's stamped identity that fails the freshness
            // probe. The tile still displays the cached PNG (stale-display
            // fallback), but every cached tile would kick a needless background
            // re-render on every launch. The post-InitializeAsync sync in
            // App.xaml.cs stays as the authoritative pre-BSA-warm sync (this is
            // idempotent).
            try
            {
                _lazyModListVM.Value.SaveModSettingsToModel();
                StartupLogger.Log("VM_Mods → Settings.ModSettings pre-sync (before NPC bar) complete");
            }
            catch (Exception ex)
            {
                StartupLogger.Log("VM_Mods → Settings.ModSettings pre-sync failed: " + ex.Message, "WARN");
            }

            // --- STEP 2 ---
            StartupLogger.LogPhase("Settings Init - Step 2: NPC Selection Bar");
            splashReporter?.UpdateStep(L.F("Settings.Startup.Step2", totalSteps));

            using (ContextualPerformanceTracer.Trace("VM_Settings.InitializeNpcSelectionBar"))
            {
                splashReporter?.UpdateProgress(80, L.T("Settings.Startup.InitializingNpcSelectionBar"));
                await _lazyNpcSelectionBar.Value.InitializeAsync(splashReporter);
            }
            StartupLogger.Log("NPC selection bar initialized");

            // --- STEP 3 ---
            splashReporter?.UpdateStep(L.F("Settings.Startup.Step3", totalSteps));

            if (!_model.HasBeenLaunched && _environmentStateProvider.LoadOrder != null)
            {
                var defaultExclusions = new HashSet<ModKey>();
                var loadOrderSet = new HashSet<ModKey>(_environmentStateProvider.LoadOrder.Keys);

                // 1. Add official master files (DLC, etc.) from the current game release if they are in the load order
                defaultExclusions.UnionWith(_environmentStateProvider.BaseGamePlugins);

                // 2. Add Creation Club plugins by name
                defaultExclusions.UnionWith(_environmentStateProvider.CreationClubPlugins);

                // 3. Add the Unofficial Patch if it exists in the load order
                var ussepKey = ModKey.FromFileName("unofficial skyrim special edition patch.esp");
                if (loadOrderSet.Contains(ussepKey))
                {
                    defaultExclusions.Add(ussepKey);
                }

                _model.ImportFromLoadOrderExclusions = defaultExclusions;
                _model.HasBeenLaunched = true; // Mark defaults as set
            }
            // END: Added Logic

            this.RaisePropertyChanged(nameof(EnvironmentStatus));
            this.RaisePropertyChanged(nameof(EnvironmentErrorText));
            this.RaisePropertyChanged(nameof(AvailablePluginsForExclusion));

            if (EnvironmentStatus == EnvironmentStateProvider.EnvironmentStatus.Valid &&
                AvailablePluginsForExclusion != null)
            {
                ExclusionSelectorViewModel.LoadFromModel(AvailablePluginsForExclusion,
                    _model.EasyNpcDefaultPluginExclusions,
                    _environmentStateProvider.LoadOrder.ListedOrder.Select(x => x.ModKey).ToList());
                ImportFromLoadOrderExclusionSelectorViewModel.LoadFromModel(AvailablePluginsForExclusion,
                    _model.ImportFromLoadOrderExclusions,
                    _environmentStateProvider.LoadOrder.ListedOrder.Select(x => x.ModKey).ToList());
            }

            RefreshNonAppearanceMods();

            // Add the report generation at the very end
            ContextualPerformanceTracer.GenerateDetailedReport("Initial Validation and Load");
        }
        catch (Exception e)
        {
            splashReporter?.ShowMessagesOnClose(L.T("Settings.Startup.InitializationError") + Environment.NewLine +
                                                Environment.NewLine + ExceptionLogger.GetExceptionStack(e));
        }
    }

    // The (release, game path, plugin name) the environment was last resolved for. The throttled
    // subscription and the setup wizard both resolve through ApplyEnvironmentTargetNow; when the
    // wizard has already resolved a target, the throttled echo of the same property changes
    // 250 ms later finds it unchanged and does not rebuild a second time mid-scan.
    private (SkyrimRelease, string, string)? _appliedEnvironmentTarget;

    private void ApplyEnvironmentTargetNow()
    {
        var target = (SkyrimRelease, SkyrimGamePath, TargetPluginName);
        if (_appliedEnvironmentTarget == target) return;
        _appliedEnvironmentTarget = target;

        // 1. Update the model to persist the new settings
        _model.SkyrimRelease = SkyrimRelease;
        _model.SkyrimGamePath = SkyrimGamePath;
        _model.OutputPluginName = TargetPluginName;

        // 2. Set the target and update the environment
        _environmentStateProvider.SetEnvironmentTarget(SkyrimRelease, SkyrimGamePath, TargetPluginName, ResolveOutputModFolderForEnv());
        _environmentStateProvider.UpdateEnvironment();
    }

    // Resolves the absolute folder the patcher writes output plugins into, from the persisted model.
    // Passed to the environment provider so it can exclude this app's own output plugins from the
    // resolved load order before Mutagen maps them (preventing a self-inflicted file lock on re-runs).
    private string? ResolveOutputModFolderForEnv()
    {
        var outDir = _model?.OutputDirectory;
        if (string.IsNullOrWhiteSpace(outDir)) return null;
        return Path.IsPathRooted(outDir)
            ? outDir
            : Path.Combine(_model?.ModsFolder ?? string.Empty, outDir);
    }

    /// <summary>
    /// Copies an unreadable Settings.json to <c>Settings.corrupt-&lt;timestamp&gt;.json</c> so a later
    /// save can't destroy it. Returns the copy's path, or null if the copy failed.
    /// </summary>
    internal static string? PreserveUnreadableSettingsFile(string settingsPath)
    {
        try
        {
            string dir = Path.GetDirectoryName(settingsPath) ?? string.Empty;
            string preserved = Path.Combine(dir, $"Settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(settingsPath, preserved, overwrite: false);
            return preserved;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when this launch found no Settings.json. Gates the welcome dialog that offers the setup
    /// wizard: keyed to the file's absence rather than a persisted flag, so settings files from
    /// before the wizard existed never trigger it and need no migration. Not persisted.
    /// </summary>
    public static bool IsFreshInstall { get; private set; }

    public static Settings LoadSettings()
    {
        string settingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Settings.json");
        Settings? loadedSettings = null;
        if (File.Exists(settingsPath))
        {
            loadedSettings = JSONhandler<Settings>.LoadJSONFile(settingsPath, out bool success, out string exception);
            if (!success || loadedSettings == null) // Add the null check here
            {
                if (success && loadedSettings == null) // Optional: more specific error message
                {
                    exception = L.T("Settings.Load.EmptyOrInvalid");
                }

                // Set the unreadable file aside BEFORE anything can save over it: the exit save
                // (and the throttled autosave) would otherwise replace it with defaults, turning a
                // recoverable file (e.g. truncated by a power cut mid-save) into permanent loss.
                string? preservedPath = PreserveUnreadableSettingsFile(settingsPath);
                string preservedNote = preservedPath != null
                    ? "\n\n" + L.F("Settings.Load.PreservedNote", preservedPath)
                    : string.Empty;

                string backupPath = settingsPath + ".bak";
                var backup = File.Exists(backupPath)
                    ? JSONhandler<Settings>.LoadJSONFile(backupPath, out bool backupOk, out _)
                    : null;
                if (backup != null)
                {
                    ScrollableMessageBox.ShowWarning(
                        L.F("Settings.Load.RestoredFromBackup.Message", settingsPath, exception, backupPath) + preservedNote,
                        L.T("Settings.Load.RestoredFromBackup.Title"));
                    loadedSettings = backup;
                }
                else
                {
                    ScrollableMessageBox.ShowWarning(
                        L.F("Settings.Load.Failed.Message", settingsPath, exception) + preservedNote,
                        L.T("Settings.Load.Failed.Title"));
                    loadedSettings = new Settings(); // Use defaults on error
                }
            }
            NPC_Plugin_Chooser_2.BackEnd.BsaContentsDiag.Log($"LoadSettings: file exists at {settingsPath}, deserialized ModSettings.Count={loadedSettings?.ModSettings?.Count ?? -1}, SkyrimGamePath=[{loadedSettings?.SkyrimGamePath}]");
        }
        else
        {
            IsFreshInstall = true;
            loadedSettings = new Settings(); // Use defaults if file doesn't exist
            // Fresh install: stamp the current schema version so we don't run
            // upgrade migrations on first launch.
            loadedSettings.SchemaVersion = Settings.CurrentSchemaVersion;
            NPC_Plugin_Chooser_2.BackEnd.BsaContentsDiag.Log($"LoadSettings: file did NOT exist at {settingsPath}, using defaults (ModSettings empty)");
        }

        // Ensure defaults for new/potentially missing fields after loading old file
        loadedSettings.OutputPluginName ??= "NPC.esp";
        loadedSettings.OutputDirectory ??= default;
        // AppendTimestampToOutputDirectory default is false (bool default)
        // PatchingMode default is Default (enum default)
        loadedSettings.EasyNpcDefaultPluginExclusions ??= new() { ModKey.FromFileName("Synthesis.esp") };
        loadedSettings.ImportFromLoadOrderExclusions ??= new();
        loadedSettings.BatFilePreCommands ??= string.Empty;
        loadedSettings.BatFilePostCommands ??= string.Empty;
        loadedSettings.NormalizeNpcGroupAssignments();

        // MugshotSourcePriority was added after the initial release. Old
        // Settings.json files lack the field, deserializing as null. Empty or
        // partial lists would silently drop a source, so back-fill missing
        // entries (in default order) at the tail rather than dropping them.
        // Null/empty and partial lists share one path: append whatever is
        // missing in enum (= default) order, so a fresh list comes out as
        // Downloaded → FaceFinder → AutoGeneration → LiveTile and a partial
        // one keeps the user's order with the absentees at the tail.
        loadedSettings.MugshotSourcePriority ??= new List<MugshotSourceType>();
        foreach (MugshotSourceType src in Enum.GetValues(typeof(MugshotSourceType)))
        {
            if (src == MugshotSourceType.None) continue;
            if (!loadedSettings.MugshotSourcePriority.Contains(src))
                loadedSettings.MugshotSourcePriority.Add(src);
        }

        // Schema-version migrations. SchemaVersion's C# initializer is -1
        // (sentinel) so a pre-upgrade Settings.json (which lacks the field)
        // deserializes to -1. Each migration step here flips newly-added
        // pixel-affecting toggles to their "legacy" values so existing
        // autogen mugshot tiles aren't invalidated by the upgrade — the
        // user opts in to the new look via the settings UI.
        if (loadedSettings.SchemaVersion < 1)
        {
            // 2.5.9 introduced ACES tone-mapping + sRGB framebuffer behind
            // EnableToneMapping. Default-true for fresh installs; off for
            // upgrades so the user's pre-2.5.9 autogen tiles stay matching
            // their stamped settings hash.
            loadedSettings.InternalMugshot.EnableToneMapping = false;
        }
        if (loadedSettings.SchemaVersion < 2)
        {
            // 2.5.10 introduced shadow maps for the key light behind
            // EnableShadows. Default-true for fresh installs; off for
            // upgrades so existing autogen tiles aren't invalidated.
            loadedSettings.InternalMugshot.EnableShadows = false;
        }
        if (loadedSettings.SchemaVersion < 3)
        {
            // 2.5.11 introduced screen-space ambient occlusion behind
            // EnableAmbientOcclusion. Same upgrade-preserves-old-look
            // reasoning as the prior steps.
            loadedSettings.InternalMugshot.EnableAmbientOcclusion = false;
        }
        // 3 -> 4: SSAO radius/bias/intensity exposed via UI. No
        // migration step - the float defaults match the hardcoded
        // values 2.5.11 used, so existing v3 PNGs stay valid.
        if (loadedSettings.SchemaVersion < 5)
        {
            // 2.5.13 introduced EnableEyeCatchlight (eye specular spot
            // from the key light). Default-true for fresh installs;
            // off for upgrades so existing tiles stay matching their
            // stamped settings hash.
            loadedSettings.InternalMugshot.EnableEyeCatchlight = false;
        }
        if (loadedSettings.SchemaVersion < 6)
        {
            // 2.5.14 corrected the SSS math. Setting strength to 0 on
            // upgrade means the corrected pipeline contributes zero SSS,
            // so existing v5-stamped tiles match their stamped hash
            // when re-rendered. User opts in to the new SSS look by
            // raising the slider above 0.
            loadedSettings.InternalMugshot.SubsurfaceStrength = 0f;
        }
        if (loadedSettings.SchemaVersion < 7)
        {
            // 2.5.15 made the tone-mapping vignette tunable. Force
            // intensity to 0 on upgrade so the vignette has no visible
            // effect on existing tiles when they re-render. User opts
            // into the vignette by raising intensity in the settings UI.
            loadedSettings.InternalMugshot.VignetteIntensity = 0f;
        }
        loadedSettings.SchemaVersion = Settings.CurrentSchemaVersion;

        return loadedSettings;
    }

    public void RequestThrottledSave()
    {
        _saveRequestSubject.OnNext(Unit.Default);
    }

    /// <summary>Bridges the live drag from the preview UC into the bound
    /// Yaw/Pitch textboxes. Setting the [Reactive] properties fires INPC
    /// (so the TextBoxes refresh in real time) and the WhenAnyValue
    /// subscriptions write through to <see cref="Settings.InternalMugshot"/>,
    /// so we don't have to update the model separately.</summary>
    private void OnAutoFramingYawPitchDragged(float yaw, float pitch)
    {
        InternalYaw = yaw;
        InternalPitch = pitch;
    }

    /// <summary>Re-pulls the Internal-renderer flat properties from the model.
    /// Called after the preview UC's Reset button replaces InternalMugshot
    /// with a fresh defaults instance — without this, the bound TextBoxes
    /// would still display the old values until the next app restart.</summary>
    private void RefreshInternalFromModel()
    {
        var c = _model.InternalMugshot;
        InternalCameraMode = c.CameraMode;
        InternalHeadTopFraction = c.HeadTopFraction;
        InternalHeadBottomFraction = c.HeadBottomFraction;
        InternalYaw = c.Yaw;
        InternalPitch = c.Pitch;
        InternalHairAbovePadding = c.HairAbovePadding;
        InternalIncludeAccessories = c.IncludeAccessories;
        InternalIncludeDefaultOutfit = c.IncludeDefaultOutfit;
        InternalIncludeHeadgear = c.IncludeHeadgear;
        InternalBackgroundColor = new SolidColorBrush(Color.FromRgb(c.BackgroundR, c.BackgroundG, c.BackgroundB));
        InternalOutputWidth = c.OutputWidth;
        InternalOutputHeight = c.OutputHeight;
        InternalVanillaLooseOverridesBsa = c.VanillaLooseOverridesBsa;
        InternalVanillaLooseOverridesModLoose = c.VanillaLooseOverridesModLoose;
        InternalLogRenderLogic = c.LogRenderLogic;
        // Render-pipeline params re-pushed into VM_CharacterViewer by
        // VM_InternalMugshotPreview.SyncSettingsToViewer (called on Reset).
        InternalMugshotPreviewVM?.SyncSettingsToViewer();
    }

    /// <summary>Re-derive each priority item's IsEnabled + DisabledReason from
    /// the current toggle/folder state. Drives the greyed-out styling in the
    /// settings ListBox only — the runtime resolution loop performs its own
    /// per-source eligibility check (file-exists / feature-flag) inside each
    /// TryXxxAsync branch.</summary>
    private void RefreshMugshotSourceEnabledStates()
    {
        foreach (var item in MugshotSourcePriority)
        {
            switch (item.Source)
            {
                case MugshotSourceType.DownloadedMugshots:
                    if (string.IsNullOrWhiteSpace(MugshotsFolder))
                    {
                        item.IsEnabled = false;
                        item.DisabledReason = L.T("Settings.Mugshots.Source.NoFolder");
                    }
                    else if (!Directory.Exists(MugshotsFolder))
                    {
                        item.IsEnabled = false;
                        item.DisabledReason = L.T("Settings.Mugshots.Source.FolderMissing");
                    }
                    else
                    {
                        item.IsEnabled = true;
                        item.DisabledReason = string.Empty;
                    }
                    break;
                case MugshotSourceType.FaceFinder:
                    item.IsEnabled = UseFaceFinderFallback;
                    item.DisabledReason = UseFaceFinderFallback
                        ? string.Empty
                        : L.T("Settings.Mugshots.Source.FaceFinderDisabled");
                    break;
                case MugshotSourceType.AutoGeneration:
                    item.IsEnabled = UsePortraitCreatorFallback;
                    item.DisabledReason = UsePortraitCreatorFallback
                        ? string.Empty
                        : L.T("Settings.Mugshots.Source.AutoGenerationDisabled");
                    break;
                case MugshotSourceType.LiveTile:
                    item.IsEnabled = EnableLiveTilesOnSelection;
                    item.DisabledReason = EnableLiveTilesOnSelection
                        ? string.Empty
                        : L.T("Settings.Mugshots.Source.LiveTilesDisabled");
                    break;
            }
        }
    }

    /// <summary>
    /// Set once a settings restore has written Settings.json and the app is closing: any later save
    /// (the exit save, a pending throttled autosave) would overwrite the restored file with the
    /// in-memory settings the user just chose to replace.
    /// </summary>
    internal static bool SuppressSettingsSaves { get; private set; }

    private static string SettingsFilePath =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Settings.json");

    private void BackUpSettings()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = L.T("Settings.Backup.BackUpDialog.Title"),
            Filter = L.T("Settings.Backup.JsonFilter"),
            FileName = $"NPC2 Settings Backup {DateTime.Now:yyyy-MM-dd HHmm}.json"
        };
        if (dialog.ShowDialog() != true) return;

        // Save first so the backup holds the current state (groups, selections, mod settings),
        // not whatever the last throttled autosave wrote.
        try
        {
            lock (SettingsFileLock)
            {
                SaveSettings();
                File.Copy(SettingsFilePath, dialog.FileName, overwrite: true);
            }
            ScrollableMessageBox.Show(L.F("Settings.Backup.BackedUp.Message", dialog.FileName), L.T("Settings.Backup.BackedUp.Title"));
        }
        catch (Exception ex)
        {
            ScrollableMessageBox.ShowError(L.F("Settings.Backup.BackupFailed.Message", ex.Message), L.T("Settings.Backup.BackupFailed.Title"));
        }
    }

    private void RestoreSettings()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("Settings.Backup.RestoreDialog.Title"),
            Filter = L.T("Settings.Backup.JsonFilter")
        };
        if (dialog.ShowDialog() != true) return;

        var restored = JSONhandler<Settings>.LoadJSONFile(dialog.FileName, out bool ok, out string error);
        if (!ok || restored == null)
        {
            ScrollableMessageBox.ShowError(
                L.F("Settings.Backup.NotReadable.Message", dialog.FileName, error), L.T("Settings.Backup.RestoreFailed.Title"));
            return;
        }

        if (!ScrollableMessageBox.Confirm(
                L.F("Settings.Backup.RestoreConfirm.Message", dialog.FileName),
                L.T("Settings.Backup.RestoreConfirm.Title")))
            return;

        try
        {
            // So a background autosave can't write between the restore and the flag.
            lock (SettingsFileLock)
            {
                SaveSettings(); // current state → becomes the .bak below
                JSONhandler<Settings>.WriteAllTextAtomic(SettingsFilePath, File.ReadAllText(dialog.FileName),
                    SettingsFilePath + ".bak");
                SuppressSettingsSaves = true;
            }
        }
        catch (Exception ex)
        {
            ScrollableMessageBox.ShowError(L.F("Settings.Backup.RestoreError.Message", ex.Message), L.T("Settings.Backup.RestoreFailed.Title"));
            return;
        }

        System.Windows.Application.Current.Shutdown();
    }

    private static readonly object SettingsFileLock = new(); // one writer at a time

    /// <param name="writeInBackground">For the autosave: serializing a large setup (28 MB of
    /// JSON) took 0.4 to 0.6 s on the UI thread after every pick.</param>
    public void SaveSettings(bool writeInBackground = false)
    {
        if (SuppressSettingsSaves) return;
        NPC_Plugin_Chooser_2.BackEnd.BsaContentsDiag.Log($"SaveSettings ENTER — env.Status={_environmentStateProvider.Status} _model.ModSettings.Count={_model.ModSettings.Count}");
        if (_environmentStateProvider.Status != EnvironmentStateProvider.EnvironmentStatus.Valid)
        {
            NPC_Plugin_Chooser_2.BackEnd.BsaContentsDiag.Log($"SaveSettings EARLY RETURN — env not Valid");
            return;
        }

        _model.EasyNpcDefaultPluginExclusions = new HashSet<ModKey>(ExclusionSelectorViewModel.SaveToModel());
        _model.ImportFromLoadOrderExclusions =
            new HashSet<ModKey>(ImportFromLoadOrderExclusionSelectorViewModel.SaveToModel());
        _lazyModListVM.Value.SaveModSettingsToModel();

        string settingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Settings.json");
        _model.ProgramVersion = App.ProgramVersion;
        if (!writeInBackground)
        {
            lock (SettingsFileLock)
            {
                if (!SuppressSettingsSaves) WriteSettingsFile(settingsPath);
            }
            return;
        }

        Task.Run(() =>
        {
            // A collection the UI changes mid-serialization makes the serializer throw: retry.
            // The exit save is synchronous, so the file always ends complete.
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                lock (SettingsFileLock)
                {
                    if (SuppressSettingsSaves) return;
                    if (WriteSettingsFile(settingsPath)) return;
                }
                Thread.Sleep(500); // let the burst of UI changes that broke this attempt pass
            }
        });
    }

    private bool WriteSettingsFile(string settingsPath)
    {
        JSONhandler<Settings>.SaveJSONFile(_model, settingsPath, out bool success, out string exception, keepBackup: true);
        if (!success)
        {
            // Maybe show a non-modal warning or log? Saving happens on exit.
            System.Diagnostics.Debug.WriteLine($"ERROR saving settings: {exception}");
        }
        return success;
    }

    // --- Folder Selection Methods ---
    private async Task SelectGameFolderAsync() // Renamed for consistency, though it wasn't async before
    {
        var dialog = new CommonOpenFileDialog
        {
            IsFolderPicker = true,
            Title = L.T("Settings.GameEnvironment.SelectGameFolder.Title"),
            InitialDirectory = GetSafeInitialDirectory(SkyrimGamePath)
        };

        if (dialog.ShowDialog() == CommonFileDialogResult.Ok)
        {
            SkyrimGamePath = dialog.FileName;
            // SkyrimGamePath change will trigger InitializeAsyncInternal via its WhenAnyValue subscription
        }
    }

    private async Task SelectModsFolderAsync()
    {
        var dialog = new CommonOpenFileDialog
        {
            IsFolderPicker = true,
            Title = L.T("Settings.ModEnvironment.SelectModsFolder.Title"),
            InitialDirectory = GetSafeInitialDirectory(ModsFolder)
        };

        if (dialog.ShowDialog() != CommonFileDialogResult.Ok) return;

        await ApplyModsFolderAsync(dialog.FileName);
    }

    /// <summary>
    /// Opens the setup wizard on the current settings and, on Finish, applies what it collected.
    /// Used by the Settings page button and the fresh-install welcome dialog.
    /// </summary>
    public async Task ShowSetupWizardAsync()
    {
        string modsFolder = ModsFolder ?? string.Empty;
        var initial = new SetupWizardDraft
        {
            ModManager = Directory.Exists(modsFolder) && SetupValidators.IsVortexStagingFolder(modsFolder)
                ? SetupModManager.Vortex
                : SetupModManager.MO2,
            SkyrimRelease = SkyrimRelease,
            SkyrimGamePath = SkyrimGamePath ?? string.Empty,
            ModsFolder = modsFolder,
            FilterByActiveModsMO2 = FilterByActiveModsMO2,
            MO2ModlistPath = MO2ModlistPath ?? string.Empty,
            UseCuratedMugshots = IsFreshInstall || !string.IsNullOrWhiteSpace(MugshotsFolder),
            UseFaceFinder = UseFaceFinderFallback,
            UseAutoGeneration = UsePortraitCreatorFallback,
            UseLiveTiles = EnableLiveTilesOnSelection,
            MugshotsFolder = MugshotsFolder ?? string.Empty,
            // The model keeps these blank while they are the defaults; the wizard shows blank = default too.
            FaceFinderMugshotsFolder = _model.FaceFinderMugshotsFolder,
            AutogenMugshotsFolder = _model.AutogenMugshotsFolder,
            Renderer = SelectedRenderer,
            OutputDirectory = OutputDirectory ?? string.Empty,
            OutputPluginName = TargetPluginName ?? EnvironmentStateProvider.DefaultPluginName,
            PatchingMode = SelectedPatchingMode,
            OutputBackend = SelectedOutputBackend,
            RecastMode = SelectedRecastMode,
        };

        using var wizard = new VM_SetupWizard(initial,
            string.IsNullOrWhiteSpace(ModsFolder) ? null : ModsFolder,
            _model.ModSettings.Count,
            async () => (await _faceFinderClient.GetAllModNamesAsync()).Count);
        // Resolve the owner before constructing the window: when Application.MainWindow is null (it
        // can be, after the splash screen closes), WPF adopts the first new Window as MainWindow, so
        // reading it afterwards returns the wizard itself and setting Owner to it throws.
        var owner = System.Windows.Application.Current.Windows.OfType<System.Windows.Window>()
                        .FirstOrDefault(w => w.IsActive)
                    ?? System.Windows.Application.Current.MainWindow;
        var window = new SetupWizardWindow(wizard);
        if (owner != null && owner != window) window.Owner = owner;
        if (window.ShowDialog() != true) return;

        await ApplySetupWizardAsync(wizard.ToDraft());
    }

    /// <summary>
    /// Applies a finished wizard in dependency order: plain settings, then the game environment
    /// (resolved once, here), then whichever single reload the changes need — a mods-folder scan
    /// covers a filter or mugshot change too, so at most one scan runs.
    /// </summary>
    private async Task ApplySetupWizardAsync(SetupWizardDraft d)
    {
        bool modsFolderChanged = string.IsNullOrWhiteSpace(ModsFolder) ||
                                 !SetupValidators.PathsEqual(ModsFolder, d.ModsFolder);
        bool filterChanged = FilterByActiveModsMO2 != d.FilterByActiveModsMO2 ||
                             !string.Equals(MO2ModlistPath ?? string.Empty, d.MO2ModlistPath, StringComparison.OrdinalIgnoreCase);
        bool mugshotsChanged = d.UseCuratedMugshots &&
                               !string.Equals(MugshotsFolder ?? string.Empty, d.MugshotsFolder, StringComparison.OrdinalIgnoreCase);
        StartupLogger.Log($"Applying setup wizard: modsFolderChanged={modsFolderChanged}, filterChanged={filterChanged}, mugshotsChanged={mugshotsChanged}");

        // The wizard already explained (and had the user acknowledge) what these popups would say.
        bool suppressPopups = SuppressPopupWarnings;
        SuppressPopupWarnings = true;
        try
        {
            OutputDirectory = d.OutputDirectory;
            SelectedPatchingMode = d.PatchingMode;
            SelectedOutputBackend = d.OutputBackend;
            SelectedRecastMode = d.RecastMode;

            UseFaceFinderFallback = d.UseFaceFinder;
            UsePortraitCreatorFallback = d.UseAutoGeneration;
            EnableLiveTilesOnSelection = d.UseLiveTiles;
            SelectedRenderer = d.Renderer;
            FaceFinderMugshotsFolder = string.IsNullOrWhiteSpace(d.FaceFinderMugshotsFolder)
                ? Settings.GetDefaultFaceFinderMugshotsFolder()
                : d.FaceFinderMugshotsFolder;
            AutogenMugshotsFolder = string.IsNullOrWhiteSpace(d.AutogenMugshotsFolder)
                ? Settings.GetDefaultAutogenMugshotsFolder()
                : d.AutogenMugshotsFolder;
            if (d.UseCuratedMugshots) MugshotsFolder = d.MugshotsFolder;
            MoveUnchosenMugshotSourcesLast(d);

            if (filterChanged) _suppressNextActiveModsFilterOffer = true;
            FilterByActiveModsMO2 = d.FilterByActiveModsMO2;
            MO2ModlistPath = d.MO2ModlistPath;

            ModsFolder = d.ModsFolder;
            SkyrimRelease = d.SkyrimRelease;
            SkyrimGamePath = d.SkyrimGamePath;
            TargetPluginName = string.IsNullOrWhiteSpace(d.OutputPluginName)
                ? EnvironmentStateProvider.DefaultPluginName
                : d.OutputPluginName;
            ApplyEnvironmentTargetNow();
        }
        finally
        {
            SuppressPopupWarnings = suppressPopups;
        }

        if (modsFolderChanged) await ApplyModsFolderAsync(d.ModsFolder);
        else if (filterChanged) await ReapplyActiveModsFilterAsync();
        else if (mugshotsChanged) await RelinkMugshotsAsync();

        RequestThrottledSave();
    }

    /// <summary>
    /// Keeps the user's relative order of the sources they chose and moves the ones they did not
    /// choose to the end. Downloaded mugshots stay linked even when unchosen; last place just
    /// stops them winning over the sources the user picked.
    /// </summary>
    private void MoveUnchosenMugshotSourcesLast(SetupWizardDraft d)
    {
        bool IsChosen(MugshotSourceType s) => s switch
        {
            MugshotSourceType.DownloadedMugshots => d.UseCuratedMugshots,
            MugshotSourceType.FaceFinder => d.UseFaceFinder,
            MugshotSourceType.AutoGeneration => d.UseAutoGeneration,
            MugshotSourceType.LiveTile => d.UseLiveTiles,
            _ => false,
        };

        var current = MugshotSourcePriority.Select(i => i.Source).ToList();
        var desired = current.Where(IsChosen).Concat(current.Where(s => !IsChosen(s))).ToList();
        for (int target = 0; target < desired.Count; target++)
        {
            int index = MugshotSourcePriority.ToList().FindIndex(i => i.Source == desired[target]);
            if (index != target) MugshotSourcePriority.Move(index, target);
        }
    }

    /// <summary>
    /// Switches to <paramref name="folder"/>: clears the per-mod settings of the old folder and runs
    /// the full scan. Shared by the folder picker and the setup wizard.
    /// </summary>
    private async Task ApplyModsFolderAsync(string folder)
    {
        StartupLogger.LogPhase("Deferred Mods Folder Selection");
        StartupLogger.Log($"User selected mods folder: {folder}");

        ModsFolder = folder;

        VM_SplashScreen? splashScreen = null;
        try
        {
            // clear existing ModSettings to avoid cross-contamination
            _model.ModSettings.Clear();
            _model.CachedNonAppearanceMods.Clear();
            _model.CachedMissingMasterMods.Clear(); // Keyed on the above; orphans have nothing left to describe.

            // Same reason, for the on-disk half of the analysis output: the per-mod logs are named
            // after mods from the OLD folder, and nothing in the repopulation below will revisit
            // them to clean up. Left behind, they surface as mods the user does not have in the
            // Settings > Rejected NPCs tree.
            AnalysisLogCleaner.ClearAll();
            //

            _lazyMainWindowVm.Value.IsLoadingFolders = true;
            var footerMsg = L.T("Settings.ModEnvironment.FirstAnalysisFooter");
            splashScreen = VM_SplashScreen.InitializeAndShow(App.ProgramVersion, footerMessage: footerMsg);

            // *** FIX: Removed the incorrect Task.Run wrapper. ***
            // The called methods are already async and handle their own threading internally.
            if (_lazyModListVM.IsValueCreated)
            {
                await _lazyModListVM.Value.PopulateModSettingsAsync(splashScreen);

                // Sync VM_Mods.AllModSettings → Settings.ModSettings. PopulateModSettingsAsync
                // writes only to _allModSettingsInternal; without this call the model
                // (which we just cleared at line 1708) stays empty until the next
                // throttled SaveSettings fires. Same root cause as the fresh-install
                // BSA pre-warm bug fixed in App.xaml.cs after the initial InitializeAsync.
                _lazyModListVM.Value.SaveModSettingsToModel();
            }
            StartupLogger.Log("Mod population complete");

            if (_lazyNpcSelectionBar.IsValueCreated)
            {
                await _lazyNpcSelectionBar.Value.InitializeAsync(splashScreen);
            }
            StartupLogger.Log("NPC selection bar initialized");

            if (_lazyModListVM.IsValueCreated)
            {
                _lazyModListVM.Value.ApplyFilters();
            }

            RefreshNonAppearanceMods();
            RejectedNpcs.Invalidate(); // Logs were wiped above and rewritten by the repopulation.
        }
        finally
        {
            StartupLogger.Complete();
            _lazyMainWindowVm.Value.IsLoadingFolders = false;
            // Ensure the splash screen is closed and the main window is re-enabled
            if (splashScreen != null)
            {
                await splashScreen.CloseSplashScreenAsync();
            }
        }
    }

    /// <summary>
    /// Opens the Override Roots dialog for the GLOBAL default — the set every mod entry follows
    /// unless it has its own. Stored as null while it matches the catalog defaults, so an install
    /// that merely looked at the dialog keeps tracking the shipped default rather than freezing
    /// today's copy of it.
    /// </summary>
    private void SetDefaultOverrideTraversalRoots()
    {
        var selectorVm = new VM_OverrideRootSelector(
            DefaultOverrideTraversalRoots ?? NpcRootFieldCatalog.Defaults,
            L.T("Settings.Output.OverrideRootsScope.AllMods"));

        var window = new OverrideRootSelectorWindow
        {
            DataContext = selectorVm,
            ViewModel = selectorVm
        };
        window.Owner = System.Windows.Application.Current.Windows
            .OfType<System.Windows.Window>().SingleOrDefault(x => x.IsActive);
        window.ShowDialog();

        if (selectorVm.HasChanged)
        {
            DefaultOverrideTraversalRoots = selectorVm.IsAtDefaults ? null : selectorVm.GetSelection();
        }
    }

    private bool _reapplyingActiveModsFilter;

    // Set by the setup wizard around its own filter change: it reloads (or scans) without asking,
    // so the throttled offer that its property changes trigger must not ask either.
    private bool _suppressNextActiveModsFilterOffer;

    private async void OfferToReapplyActiveModsFilter()
    {
        if (_suppressNextActiveModsFilterOffer)
        {
            _suppressNextActiveModsFilterOffer = false;
            return;
        }
        if (_reapplyingActiveModsFilter || !_lazyModListVM.IsValueCreated) return;
        if (_environmentStateProvider.Status != EnvironmentStateProvider.EnvironmentStatus.Valid) return;
        // Filter on but no usable file: nothing to apply yet (the user may be about to pick one).
        if (FilterByActiveModsMO2 && (string.IsNullOrWhiteSpace(MO2ModlistPath) || !File.Exists(MO2ModlistPath))) return;

        string message = FilterByActiveModsMO2
            ? L.T("Settings.ModEnvironment.ActiveModsFilter.HideConfirm")
            : L.T("Settings.ModEnvironment.ActiveModsFilter.ShowConfirm");
        if (!ScrollableMessageBox.Confirm(message, L.T("Settings.ModEnvironment.ActiveModsFilter.Title")))
            return;

        await ReapplyActiveModsFilterAsync();
    }

    private async Task ReapplyActiveModsFilterAsync()
    {
        if (_reapplyingActiveModsFilter || !_lazyModListVM.IsValueCreated) return;
        _reapplyingActiveModsFilter = true;
        VM_SplashScreen? splashScreen = null;
        try
        {
            _lazyMainWindowVm.Value.IsLoadingFolders = true;
            splashScreen = VM_SplashScreen.InitializeAndShow(App.ProgramVersion, footerMessage: L.T("Settings.ModEnvironment.ActiveModsFilter.Applying"));

            // Unlike a mods-folder change, the persisted ModSettings are NOT cleared: population
            // reloads them through the filter, which hides (and preserves) the disabled ones.
            _lazyModListVM.Value.SaveModSettingsToModel();
            await _lazyModListVM.Value.PopulateModSettingsAsync(splashScreen);
            _lazyModListVM.Value.SaveModSettingsToModel();

            if (_lazyNpcSelectionBar.IsValueCreated)
            {
                await _lazyNpcSelectionBar.Value.InitializeAsync(splashScreen);
            }
            _lazyModListVM.Value.ApplyFilters();
            RequestThrottledSave();
        }
        catch (Exception ex)
        {
            ScrollableMessageBox.ShowError(L.F("Settings.ModEnvironment.ActiveModsFilter.Error", ExceptionLogger.GetExceptionStack(ex)),
                L.T("Settings.ModEnvironment.ActiveModsFilter.Title"));
        }
        finally
        {
            _lazyMainWindowVm.Value.IsLoadingFolders = false;
            if (splashScreen != null)
            {
                await splashScreen.CloseSplashScreenAsync();
            }
            _reapplyingActiveModsFilter = false;
        }
    }

    private void SelectMO2Modlist()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("Settings.ModEnvironment.SelectModlist.Title"),
            Filter = L.T("Settings.ModEnvironment.ModlistFilter"),
            FileName = "modlist.txt"
        };

        if (!string.IsNullOrWhiteSpace(MO2ModlistPath) && File.Exists(MO2ModlistPath))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(MO2ModlistPath);
        }

        if (dialog.ShowDialog() == true)
        {
            MO2ModlistPath = dialog.FileName;
        }
    }

    private async Task SelectMugshotsFolderAsync()
    {
        var dialog = new CommonOpenFileDialog
        {
            IsFolderPicker = true,
            Title = L.T("Settings.Mugshots.SelectMugshotsFolder.Title"),
            InitialDirectory = GetSafeInitialDirectory(MugshotsFolder)
        };

        if (dialog.ShowDialog() != CommonFileDialogResult.Ok) return;

        MugshotsFolder = dialog.FileName;
        await RelinkMugshotsAsync();
    }

    /// <summary>Re-links mugshots after a Mugshots Folder change (folder picker and setup wizard).</summary>
    private async Task RelinkMugshotsAsync()
    {
        VM_SplashScreen? splashScreen = null;
        try
        {
            _lazyMainWindowVm.Value.IsLoadingFolders = true;
            splashScreen = VM_SplashScreen.InitializeAndShow(App.ProgramVersion, isModal: false);

            // *** FIX: Removed the incorrect Task.Run wrapper. ***
            if (_lazyNpcSelectionBar.IsValueCreated)
            {
                await _lazyNpcSelectionBar.Value.InitializeAsync(splashScreen);
            }

            if (_lazyModListVM.IsValueCreated)
            {
                await _lazyModListVM.Value.PopulateModSettingsAsync(splashScreen);
            }

            if (_lazyModListVM.IsValueCreated)
            {
                _lazyModListVM.Value.ApplyFilters();
            }
        }
        finally
        {
            _lazyMainWindowVm.Value.IsLoadingFolders = false;
            // Ensure the splash screen is closed and the main window is re-enabled
            if (splashScreen != null)
            {
                await splashScreen.CloseSplashScreenAsync();
            }
        }
    }

    private Task SelectFaceFinderMugshotsFolderAsync()
    {
        var dialog = new CommonOpenFileDialog
        {
            IsFolderPicker = true,
            Title = L.T("Settings.Mugshots.SelectFaceFinderCacheFolder.Title"),
            InitialDirectory = GetSafeInitialDirectory(FaceFinderMugshotsFolder,
                Settings.GetDefaultFaceFinderMugshotsFolder())
        };

        if (dialog.ShowDialog() == CommonFileDialogResult.Ok)
        {
            FaceFinderMugshotsFolder = dialog.FileName;
        }
        return Task.CompletedTask;
    }

    private Task SelectAutogenMugshotsFolderAsync()
    {
        var dialog = new CommonOpenFileDialog
        {
            IsFolderPicker = true,
            Title = L.T("Settings.Mugshots.SelectAutogenFolder.Title"),
            InitialDirectory = GetSafeInitialDirectory(AutogenMugshotsFolder,
                Settings.GetDefaultAutogenMugshotsFolder())
        };

        if (dialog.ShowDialog() == CommonFileDialogResult.Ok)
        {
            AutogenMugshotsFolder = dialog.FileName;
        }
        return Task.CompletedTask;
    }

    private async Task SelectOutputDirectoryAsync() // Renamed for consistency
    {
        var dialog = new CommonOpenFileDialog
        {
            IsFolderPicker = true,
            Title = L.T("Settings.Output.SelectOutputDirectory.Title"),
            InitialDirectory = GetSafeInitialDirectory(OutputDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
        };

        if (dialog.ShowDialog() == CommonFileDialogResult.Ok)
        {
            OutputDirectory = dialog.FileName;
        }
    }

    // Helper to get a valid initial directory for folder pickers
    private string GetSafeInitialDirectory(string preferredPath, string fallbackPath = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredPath) && Directory.Exists(preferredPath))
        {
            return preferredPath;
        }

        if (!string.IsNullOrWhiteSpace(fallbackPath) && Directory.Exists(fallbackPath))
        {
            return fallbackPath;
        }

        // Final fallback if neither preferred nor specific fallback exists
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }
    
    private void OpenModLinkerWindow()
    {
        var linkerViewModel = new VM_ModFaceFinderLinker(_model, new FaceFinderClient(_model, _eventLogger), _lazyModListVM.Value);
        var linkerView = new ModFaceFinderLinkerWindow
        {
            DataContext = linkerViewModel
        };
        linkerView.ShowDialog();
    }

    private async Task DeleteCachedFaceFinderImagesAsync()
    {
        if (!_lazyModListVM.IsValueCreated)
        {
            ScrollableMessageBox.ShowWarning(L.T("Settings.Mugshots.ModListNotReady"), L.T("Settings.Mugshots.CannotDelete.Title"));
            return;
        }

        var modSettings = _lazyModListVM.Value.AllModSettings.ToList();
        if (!modSettings.Any())
        {
            ScrollableMessageBox.Show(L.T("Settings.Mugshots.NoModSettings"), L.T("Settings.Mugshots.NoMugshots.Title"));
            return;
        }

        // Create progress window
        var progressVM = new VM_ProgressWindow
        {
            Title = L.T("Settings.Mugshots.Scanning.Title"),
            StatusMessage = SelectedMugshotSearchModeFF == MugshotSearchMode.Fast 
                ? L.T("Settings.Mugshots.FaceFinderDelete.Checking") 
                : L.T("Settings.Mugshots.FaceFinderDelete.Counting"),
            IsIndeterminate = SelectedMugshotSearchModeFF == MugshotSearchMode.Fast
        };

        var progressWindow = new ProgressWindow
        {
            ViewModel = progressVM
        };

        // Try to set the owner, but don't fail if we can't
        try
        {
            var mainWindow = Application.Current.MainWindow;
            if (mainWindow != null && mainWindow != progressWindow)
            {
                progressWindow.Owner = mainWindow;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not set progress window owner: {ex.Message}");
        }

        progressWindow.Show();

        try
        {
            // Declare cachedFiles outside the if/else to ensure it's always initialized
            List<string> cachedFiles = new List<string>();
            int cachedCount = 0;

            if (SelectedMugshotSearchModeFF == MugshotSearchMode.Fast)
            {
                // FAST MODE: Use cached list
                await Task.Run(() =>
                {
                    // Filter cached paths to only existing files
                    cachedFiles = _model.CachedFaceFinderPaths
                        .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        .ToList();

                    // Remove non-existent files from cache
                    var nonExistentFiles = _model.CachedFaceFinderPaths
                        .Where(path => !File.Exists(path))
                        .ToList();

                    if (nonExistentFiles.Any())
                    {
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            foreach (var file in nonExistentFiles)
                            {
                                _model.CachedFaceFinderPaths.Remove(file);
                            }
                            // Persist the FaceFinder cache pruning immediately
                            // (parallel to the Generated-cache pruning above)
                            // so an abnormal exit doesn't leave stale-on-disk
                            // entries.
                            RequestThrottledSave();
                            Debug.WriteLine($"Removed {nonExistentFiles.Count} non-existent FaceFinder files from cache.");
                        });
                    }

                    cachedCount = cachedFiles.Count;
                });
            }
            else
            {
                // COMPREHENSIVE MODE: Scan all folders
                var allMugshotFolders = new List<(VM_ModSetting modSetting, string folder)>();

                // Collect all folders
                foreach (var modSetting in modSettings)
                {
                    if (progressVM.IsCancellationRequested)
                    {
                        progressWindow.Close();
                        return;
                    }

                    foreach (var mugshotFolder in modSetting.MugShotFolderPaths)
                    {
                        if (string.IsNullOrWhiteSpace(mugshotFolder) || !Directory.Exists(mugshotFolder))
                            continue;

                        allMugshotFolders.Add((modSetting, mugshotFolder));
                    }
                }

                if (!allMugshotFolders.Any())
                {
                    progressWindow.Close();
                    ScrollableMessageBox.Show(L.T("Settings.Mugshots.NoMugshotFolders"), L.T("Settings.Mugshots.NoMugshots.Title"));
                    return;
                }

                // Scan for FaceFinder cached files
                progressVM.IsIndeterminate = false;
                progressVM.ProgressMaximum = allMugshotFolders.Count;
                progressVM.StatusMessage = L.T("Settings.Mugshots.FaceFinderDelete.Scanning");

                int foldersScanned = 0;

                await Task.Run(() =>
                {
                    foreach (var (modSetting, mugshotFolder) in allMugshotFolders)
                    {
                        if (progressVM.IsCancellationRequested)
                            return;

                        try
                        {
                            var imageFiles = Directory.EnumerateFiles(mugshotFolder, "*.*", SearchOption.AllDirectories)
                                .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                           f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                           f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase));

                            foreach (var imageFile in imageFiles)
                            {
                                if (progressVM.IsCancellationRequested)
                                    return;

                                // Check if this is a FaceFinder cached image
                                var metadataPath = imageFile + FaceFinderClient.MetadataFileExtension;
                                if (File.Exists(metadataPath))
                                {
                                    try
                                    {
                                        var metadataJson = File.ReadAllText(metadataPath);
                                        var metadata = JsonConvert.DeserializeObject<FaceFinderClient.FaceFinderMetadata>(metadataJson);
                                        
                                        if (metadata?.Source == "FaceFinder")
                                        {
                                            cachedFiles.Add(imageFile);
                                            cachedCount++;
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        Debug.WriteLine($"Error reading metadata for {imageFile}: {ex.Message}");
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"Error scanning folder '{mugshotFolder}': {ex.Message}");
                        }

                        foldersScanned++;
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            progressVM.UpdateProgress(foldersScanned,
                                L.F("Settings.Mugshots.FaceFinderDelete.ScanProgress", cachedCount));
                        });
                    }
                });
            }

            if (progressVM.IsCancellationRequested)
            {
                progressWindow.Close();
                return;
            }

            if (cachedCount == 0 || !cachedFiles.Any())
            {
                progressWindow.Close();
                ScrollableMessageBox.Show(L.T("Settings.Mugshots.FaceFinderDelete.NoneFound"), L.T("Settings.Mugshots.NothingToDelete.Title"));
                return;
            }

            // Close progress window temporarily for confirmation dialog
            progressWindow.Close();

            // Group files by their containing folder for display
            var filesByFolder = cachedFiles
                .GroupBy(file => Path.GetDirectoryName(file) ?? string.Empty)
                .OrderBy(g => g.Key)
                .ToDictionary(g => g.Key, g => g.OrderBy(f => Path.GetFileName(f)).ToList());

            // Build the detailed message
            var messageBuilder = new StringBuilder();
            messageBuilder.AppendLine(L.F("Settings.Mugshots.FaceFinderDelete.Found", cachedFiles.Count, filesByFolder.Count));
            messageBuilder.AppendLine();
            messageBuilder.AppendLine(L.T("Settings.Mugshots.FaceFinderDelete.Permanent"));
            messageBuilder.AppendLine(L.T("Settings.Mugshots.Delete.EmptyFolders"));
            messageBuilder.AppendLine();
            messageBuilder.AppendLine(L.T("Settings.Mugshots.Delete.FilesToDelete"));
            messageBuilder.AppendLine("═══════════════════════════════════════════════════════════");
            messageBuilder.AppendLine();

            foreach (var folderGroup in filesByFolder)
            {
                messageBuilder.AppendLine($"📁 {folderGroup.Key}");
                foreach (var file in folderGroup.Value)
                {
                    messageBuilder.AppendLine($"   • {Path.GetFileName(file)}");
                }
                messageBuilder.AppendLine(); // Empty line between folders
            }

            messageBuilder.AppendLine("═══════════════════════════════════════════════════════════");
            messageBuilder.AppendLine();
            messageBuilder.AppendLine(L.T("Settings.Mugshots.Delete.ContinueQuestion"));

            // Confirm deletion with scrollable list
            if (!ScrollableMessageBox.Confirm(messageBuilder.ToString(), L.T("Settings.Mugshots.Delete.Confirm.Title")))
            {
                return;
            }

            // Reopen progress window for deletion
            progressVM = new VM_ProgressWindow
            {
                Title = L.T("Settings.Mugshots.FaceFinderDelete.Deleting.Title"),
                StatusMessage = L.T("Settings.Mugshots.FaceFinderDelete.Deleting"),
                ProgressMaximum = cachedFiles.Count,
                IsIndeterminate = false
            };

            progressWindow = new ProgressWindow
            {
                ViewModel = progressVM
            };

            // Try to set the owner, but don't fail if we can't
            try
            {
                var mainWindow = Application.Current.MainWindow;
                if (mainWindow != null && mainWindow != progressWindow)
                {
                    progressWindow.Owner = mainWindow;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not set progress window owner: {ex.Message}");
            }

            progressWindow.Show();

            // Perform deletion
            int deletedCount = 0;
            var emptyFoldersToRemove = new Dictionary<VM_ModSetting, List<string>>();

            await Task.Run(() =>
            {
                foreach (var imageFile in cachedFiles)
                {
                    if (progressVM.IsCancellationRequested)
                        return;

                    try
                    {
                        // Find which mod setting this file belongs to
                        var mugshotFolder = modSettings
                            .SelectMany(ms => ms.MugShotFolderPaths.Select(folder => (ms, folder)))
                            .FirstOrDefault(x => imageFile.StartsWith(x.folder, StringComparison.OrdinalIgnoreCase))
                            .ms;

                        // Delete the image file
                        File.Delete(imageFile);
                        deletedCount++;

                        // Delete the metadata file
                        var metadataPath = imageFile + FaceFinderClient.MetadataFileExtension;
                        if (File.Exists(metadataPath))
                        {
                            File.Delete(metadataPath);
                        }

                        // Remove from cache + immediate throttled save so the
                        // entry doesn't survive the next session as a stale
                        // pointer to a now-deleted file.
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            _model.CachedFaceFinderPaths.Remove(imageFile);
                            RequestThrottledSave();
                        });

                        // Clean up empty parent directories
                        if (mugshotFolder != null)
                        {
                            var correspondingFolder = mugshotFolder.MugShotFolderPaths
                                .FirstOrDefault(f => imageFile.StartsWith(f, StringComparison.OrdinalIgnoreCase));

                            if (correspondingFolder != null)
                            {
                                var parentDir = Path.GetDirectoryName(imageFile);
                                while (parentDir != null &&
                                       !parentDir.Equals(correspondingFolder, StringComparison.OrdinalIgnoreCase) &&
                                       Directory.Exists(parentDir) &&
                                       !Directory.EnumerateFileSystemEntries(parentDir).Any())
                                {
                                    try
                                    {
                                        Directory.Delete(parentDir);
                                        Debug.WriteLine($"Deleted empty parent folder: {parentDir}");
                                        parentDir = Path.GetDirectoryName(parentDir);
                                    }
                                    catch (Exception deleteEx)
                                    {
                                        Debug.WriteLine($"Failed to delete empty parent folder '{parentDir}': {deleteEx.Message}");
                                        break;
                                    }
                                }

                                // Check if the root mugshot folder is now empty
                                if (Directory.Exists(correspondingFolder) &&
                                    !Directory.EnumerateFileSystemEntries(correspondingFolder).Any())
                                {
                                    try
                                    {
                                        Directory.Delete(correspondingFolder, true);
                                        Debug.WriteLine($"Deleted empty mugshot folder: {correspondingFolder}");

                                        if (!emptyFoldersToRemove.ContainsKey(mugshotFolder))
                                        {
                                            emptyFoldersToRemove[mugshotFolder] = new List<string>();
                                        }
                                        emptyFoldersToRemove[mugshotFolder].Add(correspondingFolder);
                                    }
                                    catch (Exception deleteDirEx)
                                    {
                                        Debug.WriteLine($"Failed to delete empty folder '{correspondingFolder}': {deleteDirEx.Message}");
                                    }
                                }
                            }
                        }

                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            progressVM.UpdateProgress(deletedCount,
                                L.F("Settings.Mugshots.FaceFinderDelete.Progress", deletedCount, cachedFiles.Count));
                        });
                    }
                    catch (Exception deleteEx)
                    {
                        Debug.WriteLine($"Failed to delete file '{imageFile}': {deleteEx.Message}");
                        // Remove from cache even if delete failed (file doesn't exist)
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            _model.CachedFaceFinderPaths.Remove(imageFile);
                            RequestThrottledSave();
                        });
                    }
                }
            });

            progressWindow.Close();

            if (progressVM.IsCancellationRequested)
            {
                ScrollableMessageBox.Show(L.F("Settings.Mugshots.FaceFinderDelete.Cancelled", deletedCount, cachedFiles.Count),
                    L.T("Settings.Mugshots.Delete.Cancelled.Title"));
            }
            else
            {
                // Update mod settings on the UI thread
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    foreach (var kvp in emptyFoldersToRemove)
                    {
                        var modSetting = kvp.Key;
                        var foldersToRemove = kvp.Value;

                        foreach (var folder in foldersToRemove)
                        {
                            if (modSetting.MugShotFolderPaths.Contains(folder))
                            {
                                modSetting.MugShotFolderPaths.Remove(folder);
                                Debug.WriteLine($"Removed folder '{folder}' from mod setting '{modSetting.DisplayName}'");
                            }
                        }

                        // Recalculate mugshot validity for the mod
                        _lazyModListVM.Value?.RecalculateMugshotValidity(modSetting);
                    }

                    // Refresh the NPC view if it's loaded
                    if (_lazyNpcSelectionBar.IsValueCreated)
                    {
                        _lazyNpcSelectionBar.Value.RefreshCurrentNpcAppearanceSources();
                    }
                });

                ScrollableMessageBox.Show(L.F("Settings.Mugshots.FaceFinderDelete.Done", deletedCount),
                    L.T("Settings.Mugshots.Delete.Complete.Title"));
            }
        }
        catch (Exception ex)
        {
            progressWindow?.Close();
            ScrollableMessageBox.ShowError(L.F("Settings.Mugshots.Delete.Error", ExceptionLogger.GetExceptionStack(ex)));
        }
    }

// --- NEW: Method to launch the color picker dialog ---
    private void SelectBackgroundColor()
    {
        // Note: This requires adding a reference to System.Windows.Forms.dll in your project
        var dialog = new System.Windows.Forms.ColorDialog();

        // Set initial color from the view model
        var initialColor = MugshotBackgroundColor.Color;
        dialog.Color = System.Drawing.Color.FromArgb(initialColor.A, initialColor.R, initialColor.G, initialColor.B);

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            var newColor = dialog.Color;
            MugshotBackgroundColor = new SolidColorBrush(Color.FromArgb(newColor.A, newColor.R, newColor.G, newColor.B));
        }
    }

    /// <summary>Color-picker dialog for the Internal renderer's background.
    /// Mirrors <see cref="SelectBackgroundColor"/>'s shape but writes back to
    /// <see cref="InternalBackgroundColor"/>; the WhenAnyValue subscription
    /// in the constructor decomposes the brush into R/G/B model bytes.</summary>
    private void SelectInternalBackgroundColor()
    {
        var dialog = new System.Windows.Forms.ColorDialog();
        var initialColor = InternalBackgroundColor.Color;
        dialog.Color = System.Drawing.Color.FromArgb(255, initialColor.R, initialColor.G, initialColor.B);

        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            var newColor = dialog.Color;
            InternalBackgroundColor = new SolidColorBrush(Color.FromRgb(newColor.R, newColor.G, newColor.B));
        }
    }

    /// <summary>Generic color-picker plumbing for the FaceGen highlight /
    /// no-highlight swatches. Wraps <c>System.Windows.Forms.ColorDialog</c>
    /// the same way SelectInternalBackgroundColor does, but parameterized
    /// so both color slots share one implementation.</summary>
    private void PickFaceGenColor(Action<SolidColorBrush> setter, Func<Color> getInitial)
    {
        var dialog = new System.Windows.Forms.ColorDialog();
        var initial = getInitial();
        dialog.Color = System.Drawing.Color.FromArgb(255, initial.R, initial.G, initial.B);
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            var c = dialog.Color;
            setter(new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)));
        }
    }

    // --- NEW: Helper to validate JSON string ---
    private bool IsValidJson(string? str)
    {
        if (string.IsNullOrWhiteSpace(str)) return false;
        try
        {
            JsonConvert.DeserializeObject(str);
            return true;
        }
        catch (JsonReaderException)
        {
            return false;
        }
    }
    
    private async Task GenerateAllMugshotsAsync()
    {
        if (!_lazyModListVM.IsValueCreated)
        {
            ScrollableMessageBox.ShowWarning(L.T("Settings.Mugshots.ModListNotReady"), L.T("Settings.Mugshots.CannotGenerate.Title"));
            return;
        }

        var modSettings = _lazyModListVM.Value.AllModSettings.ToList();
        if (modSettings.Count == 0)
        {
            ScrollableMessageBox.Show(L.T("Settings.Mugshots.NoModSettings"), L.T("Settings.Mugshots.NoMods.Title"));
            return;
        }

        // Honor the scope dropdown to the left of the button: "All" (or empty)
        // processes every mod; otherwise restrict the batch to the chosen mod.
        string selectedModScope = SelectedMugshotGenerationMod;
        bool generateForAllMods = string.IsNullOrEmpty(selectedModScope)
                                  || selectedModScope == AllMugshotModsOption;
        if (!generateForAllMods)
        {
            modSettings = modSettings
                .Where(m => string.Equals(m.DisplayName, selectedModScope, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (modSettings.Count == 0)
            {
                ScrollableMessageBox.Show(
                    L.F("Settings.Mugshots.Generate.ModNotFound", selectedModScope),
                    L.T("Settings.Mugshots.Generate.ModNotFound.Title"));
                return;
            }
        }

        if (!UsePortraitCreatorFallback)
        {
            ScrollableMessageBox.ShowWarning(
                L.T("Settings.Mugshots.Generate.RendererDisabled"),
                L.T("Settings.Mugshots.Generate.NothingToGenerate.Title"));
            return;
        }

        // An explicit batch is the user's "check again now": let stamped
        // missing-asset mugshots re-render even if their once-per-session
        // auto-re-render was already spent by a tile load.
        _batchMugshotGenerator.ResetMissingAssetRerenderClaims();

        // Build the work list. We resolve each NPC record once up-front so we
        // can sort by NpcGroupingKey (sex → race → worn-armor → head-parts →
        // hair) inside each mod. This minimizes the number of distinct
        // skeletons / body meshes / textures the renderer touches between
        // adjacent renders, without any NIF parsing.
        var linkCache = _environmentStateProvider.LinkCache;
        if (linkCache == null)
        {
            ScrollableMessageBox.ShowError(
                L.T("Settings.Mugshots.LoadOrderNotReady"),
                L.T("Settings.Mugshots.LoadOrderNotReady.Title"));
            return;
        }

        var workList = new List<(VM_ModSetting Mod, FormKey Npc, string Display, Auxilliary.NpcGroupingKey Key)>();
        foreach (var mod in modSettings)
        {
            if (mod.NpcFormKeysToDisplayName == null || mod.NpcFormKeysToDisplayName.Count == 0) continue;
            // Group all of one mod's NPCs together (so the popup's mod name
            // is meaningful), then sort within the mod by the grouping key.
            var modBucket = new List<(VM_ModSetting Mod, FormKey Npc, string Display, Auxilliary.NpcGroupingKey Key)>(
                mod.NpcFormKeysToDisplayName.Count);
            foreach (var (fk, displayName) in mod.NpcFormKeysToDisplayName)
            {
                if (!linkCache.TryResolve<INpcGetter>(fk, out var npcGetter) || npcGetter == null)
                {
                    // Records that don't resolve in the current load order
                    // can't be rendered — skip silently. The batch counters
                    // never see them so progress totals stay accurate.
                    continue;
                }
                var key = Auxilliary.BuildNpcGroupingKey(npcGetter);
                modBucket.Add((mod, fk, displayName, key));
            }
            modBucket.Sort((a, b) => a.Key.CompareTo(b.Key));
            workList.AddRange(modBucket);
        }

        if (workList.Count == 0)
        {
            ScrollableMessageBox.Show(L.T("Settings.Mugshots.NoNpcs"), L.T("Settings.Mugshots.Generate.NothingToGenerate.Title"));
            return;
        }

        var progressVM = new VM_ProgressWindow
        {
            Title = generateForAllMods ? L.T("Settings.Mugshots.Generate.AllTitle") : L.F("Settings.Mugshots.Generate.ModTitle", selectedModScope),
            StatusMessage = workList.Count == 1
                ? L.F("Settings.Mugshots.Generate.Preparing.One", workList.Count)
                : L.F("Settings.Mugshots.Generate.Preparing.Many", workList.Count),
            CurrentSubItem = string.Empty,
            EtaText = string.Empty,
            CancelButtonText = L.T("Settings.Mugshots.Batch.Abort"),
            ProgressMaximum = workList.Count,
            ProgressValue = 0,
            IsIndeterminate = false,
        };

        var progressWindow = new ProgressWindow { ViewModel = progressVM };

        // Long-running batch: switch the shared ProgressWindow chrome over to
        // a regular minimizable window. Defaults stay tool-window/no-resize/
        // top-most for the brief callers (FaceFinder cache, mugshot delete);
        // mutating the instance here keeps the XAML defaults intact.
        progressWindow.ResizeMode = System.Windows.ResizeMode.CanMinimize;
        progressWindow.WindowStyle = System.Windows.WindowStyle.SingleBorderWindow;
        progressWindow.Topmost = false;
        progressWindow.ShowInTaskbar = true;

        try
        {
            var mainWindow = Application.Current.MainWindow;
            if (mainWindow != null && mainWindow != progressWindow)
            {
                progressWindow.Owner = mainWindow;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not set progress window owner: {ex.Message}");
        }

        progressWindow.Show();

        int generatedCount = 0;
        int skippedCount = 0;
        int failedCount = 0;
        // Internal renders that completed but were discarded because the
        // user toggled AssetValidatedMugshotsOnly and the render reported
        // missing meshes/textures. Counted separately so the summary
        // distinguishes "no source could render this" (failed) from
        // "render produced an incomplete image and we suppressed it".
        int missingAssetSkippedCount = 0;
        // Snapshot the toggle at batch start: the WhenAnyValue write-through
        // could theoretically flip the model mid-batch if the user opens
        // settings while it runs, and we want consistent behavior across the
        // run rather than half-validated / half-not.
        bool assetValidatedOnly = AssetValidatedMugshotsOnly;
        // Generation-only timing for the ETA: pre-existing skips return in
        // milliseconds and would crash the average toward zero (then the ETA
        // creeps back up as real renders start). Tracking time spent only on
        // items that actually produced new bytes, paired with the running
        // rate-of-generation, keeps the estimate stable across mixed batches.
        var etaCalculator = new EtaCalculator();
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await Task.Run(async () =>
            {
                for (int i = 0; i < workList.Count; i++)
                {
                    if (progressVM.IsCancellationRequested) break;

                    var (mod, npcFormKey, displayName, _) = workList[i];

                    // Marshal UI updates onto the dispatcher; everything else
                    // runs on the background pool so the UI stays responsive
                    // (and the popup remains minimizable / draggable).
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        progressVM.CurrentSubItem = $"{mod.DisplayName} — {displayName}";
                        progressVM.StatusMessage = L.F("Settings.Mugshots.Generate.Progress", i + 1, workList.Count);
                    });

                    bool produced = false;
                    var itemStart = stopwatch.Elapsed;
                    try
                    {
                        // The renderer is internally serialized; passing
                        // CancellationToken.None gives "soft abort" semantics
                        // (the in-flight render finishes naturally; the loop
                        // just stops dispatching new ones). Callers expecting
                        // a hard mid-render kill should use the per-tile
                        // pipeline which threads its own token through.
                        var rendererResult = await _batchMugshotGenerator.RunSelectedRendererAsync(
                            npcFormKey, mod, CancellationToken.None, assetValidatedOnly);
                        if (rendererResult.AlreadyCurrent)
                        {
                            produced = true;
                            skippedCount++;
                        }
                        else if (rendererResult.Generated)
                        {
                            produced = true;
                            generatedCount++;
                        }
                        else if (assetValidatedOnly
                                 && (rendererResult.MissingMeshes.Count > 0
                                     || rendererResult.MissingTextures.Count > 0))
                        {
                            // Render completed but the validated-only gate
                            // discarded the bytes. Counted as a deliberate
                            // skip, NOT a failure — the user opted into
                            // this outcome.
                            produced = true;
                            missingAssetSkippedCount++;
                        }

                        if (!produced)
                        {
                            // No path produced a file — record as failure so
                            // the summary is honest. Common causes: NPC's
                            // mod has no folders (Legacy needs a NIF),
                            // mesh resolution failed (Internal).
                            failedCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        failedCount++;
                        Debug.WriteLine($"Generate-all failed for {npcFormKey} ({mod.DisplayName}): {ex.Message}");
                        _eventLogger.Log($"Generate-all failed for {npcFormKey}: {ex.Message}", "BATCH_GEN_ERROR");
                    }

                    // Feed the wall-clock cost of EVERY item (cheap skips/cache hits
                    // included — the user waits for those too) into a recency-weighted
                    // estimator. Projecting from recent throughput rather than a
                    // cumulative average keeps the ETA honest when the heavy renders
                    // are front- or back-loaded in the work list.
                    etaCalculator.RecordItem((stopwatch.Elapsed - itemStart).TotalSeconds);

                    int processed = i + 1;
                    int remaining = workList.Count - processed;
                    TimeSpan? eta = etaCalculator.Estimate(remaining);

                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        progressVM.UpdateProgress(processed);
                        progressVM.SetEta(eta);
                    });
                }
            });
        }
        finally
        {
            stopwatch.Stop();
            try { progressWindow.Close(); }
            catch (Exception ex) { Debug.WriteLine($"Failed to close progress window: {ex.Message}"); }
        }

        var summary = new StringBuilder();
        summary.AppendLine(progressVM.IsCancellationRequested
            ? L.F("Settings.Mugshots.Generate.Aborted", generatedCount + skippedCount + failedCount + missingAssetSkippedCount, workList.Count)
            : L.F("Settings.Mugshots.Generate.Complete", workList.Count));
        summary.AppendLine();
        summary.AppendLine(L.F("Settings.Mugshots.Generate.Summary.Generated", generatedCount));
        summary.AppendLine(L.F("Settings.Mugshots.Generate.Summary.AlreadyCurrent", skippedCount));
        if (missingAssetSkippedCount > 0)
        {
            summary.AppendLine(L.F("Settings.Mugshots.Generate.Summary.SkippedMissingAssets", missingAssetSkippedCount));
        }
        summary.AppendLine(L.F("Settings.Mugshots.Generate.Summary.Failed", failedCount));
        summary.AppendLine();
        summary.AppendLine(L.F("Settings.Mugshots.Batch.Elapsed", FormatElapsed(stopwatch.Elapsed)));

        ScrollableMessageBox.Show(summary.ToString(),
            progressVM.IsCancellationRequested ? L.T("Settings.Mugshots.Generate.Aborted.Title") : L.T("Settings.Mugshots.Generate.Complete.Title"));
    }

    /// <summary>FaceFinder-only batch. Uses the server's mod-level enumeration
    /// (<c>/api/public/mods/search</c> + <c>/api/public/mod/faces/search</c>)
    /// to pre-filter to NPCs the server actually has before issuing any
    /// image downloads — the older per-NPC probe was hitting the API once
    /// per local NPC even though ~90% of those returned empty, wasting most
    /// of the batch on database misses. Two-phase flow:
    /// <list type="number">
    /// <item>Pull the server's full mod catalog (paginated) once, build a
    /// case-insensitive name → id map.</item>
    /// <item>For each local mod whose name maps to a server id, fetch all
    /// of that mod's server-side faces in one paginated call, intersect with
    /// the user's local NPCs, and run cache-check / download on the matches
    /// (one HTTP request per cache miss instead of one per NPC).</item>
    /// </list>
    /// Deliberately orthogonal to the local-renderer "Batch Generate Mugshots"
    /// — neither falls back to the other, so the user can run them
    /// independently and see exactly which source provided what.</summary>
    private async Task BatchDownloadFaceFinderMugshotsAsync()
    {
        if (!_lazyModListVM.IsValueCreated)
        {
            ScrollableMessageBox.ShowWarning(L.T("Settings.Mugshots.ModListNotReady"), L.T("Settings.Mugshots.CannotDownload.Title"));
            return;
        }

        if (!UseFaceFinderFallback)
        {
            ScrollableMessageBox.ShowWarning(
                L.T("Settings.Mugshots.Download.FaceFinderDisabled"),
                L.T("Settings.Mugshots.Download.FaceFinderDisabled.Title"));
            return;
        }

        var modSettings = _lazyModListVM.Value.AllModSettings.ToList();
        if (modSettings.Count == 0)
        {
            ScrollableMessageBox.Show(L.T("Settings.Mugshots.NoModSettings"), L.T("Settings.Mugshots.NoMods.Title"));
            return;
        }

        // When caching is off, the batch can only ask the API "is this
        // available?" — no bytes get persisted. Warn the user up front so
        // they can either enable caching or back out, rather than running
        // a long batch that produces no on-disk artifacts.
        if (!CacheFaceFinderImages)
        {
            var confirmNoCache = MessageBox.Show(
                L.T("Settings.Mugshots.Download.CachingOff"),
                L.T("Settings.Mugshots.Download.CachingOff.Title"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirmNoCache != MessageBoxResult.Yes) return;
        }

        var linkCache = _environmentStateProvider.LinkCache;
        if (linkCache == null)
        {
            ScrollableMessageBox.ShowError(
                L.T("Settings.Mugshots.LoadOrderNotReady"),
                L.T("Settings.Mugshots.LoadOrderNotReady.Title"));
            return;
        }

        // Mods with at least one resolvable NPC in the current load order.
        // We intentionally skip mods with empty NPC lists — the server-side
        // face enumeration would have nothing to intersect against, so the
        // mod-catalog and faces-for-mod calls would both be wasted work.
        var modsWithNpcs = new List<(VM_ModSetting Mod, Dictionary<string, (FormKey FormKey, string Display)> LocalByFormKeyString)>();
        foreach (var mod in modSettings)
        {
            if (mod.NpcFormKeysToDisplayName == null || mod.NpcFormKeysToDisplayName.Count == 0) continue;
            var localByFormKeyString = new Dictionary<string, (FormKey FormKey, string Display)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (fk, displayName) in mod.NpcFormKeysToDisplayName)
            {
                if (!linkCache.TryResolve<INpcGetter>(fk, out var npcGetter) || npcGetter == null) continue;
                // Mirror FaceFinderClient.GetFaceDataAsync's wire format so
                // the server's npc.form_key strings compare cleanly: uppercase
                // 8-char hex id + lowercase plugin filename.
                var keyStr = $"{fk.ID:X8}:{fk.ModKey.FileName.String.ToLowerInvariant()}";
                if (!localByFormKeyString.ContainsKey(keyStr))
                {
                    localByFormKeyString.Add(keyStr, (fk, displayName));
                }
            }
            if (localByFormKeyString.Count > 0)
            {
                modsWithNpcs.Add((mod, localByFormKeyString));
            }
        }

        if (modsWithNpcs.Count == 0)
        {
            ScrollableMessageBox.Show(L.T("Settings.Mugshots.NoNpcs"), L.T("Settings.Mugshots.Download.NothingToDownload.Title"));
            return;
        }

        // Build the progress window now so the user sees the catalog-index
        // phase up front rather than a frozen UI for the first several
        // seconds. The progress maximum is set to the number of mods until
        // we transition to the per-NPC download phase below.
        var progressVM = new VM_ProgressWindow
        {
            Title = L.T("Settings.Mugshots.Download.Title"),
            StatusMessage = L.T("Settings.Mugshots.Download.Indexing"),
            CurrentSubItem = string.Empty,
            EtaText = string.Empty,
            CancelButtonText = L.T("Settings.Mugshots.Batch.Abort"),
            ProgressMaximum = modsWithNpcs.Count,
            ProgressValue = 0,
            IsIndeterminate = true,
        };
        var progressWindow = new ProgressWindow { ViewModel = progressVM };
        progressWindow.ResizeMode = System.Windows.ResizeMode.CanMinimize;
        progressWindow.WindowStyle = System.Windows.WindowStyle.SingleBorderWindow;
        progressWindow.Topmost = false;
        progressWindow.ShowInTaskbar = true;
        try
        {
            var mainWindow = Application.Current.MainWindow;
            if (mainWindow != null && mainWindow != progressWindow)
            {
                progressWindow.Owner = mainWindow;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not set progress window owner: {ex.Message}");
        }
        progressWindow.Show();

        int downloadedCount = 0;        // API hit, bytes fetched + cached.
        int availableCount = 0;         // API hit, caching off (not downloaded).
        int alreadyCachedCount = 0;     // Local cache file present + still current.
        int notAvailableCount = 0;      // Local NPC has no entry on server.
        int errorCount = 0;             // HTTP / parse error.
        int modsResolvedCount = 0;      // Local mods that matched a server mod.
        int modsNotOnServerCount = 0;   // Local mods absent from server catalog.
        // Snapshot the caching toggle once so a mid-batch flip can't
        // half-cache the run.
        bool cacheBytes = CacheFaceFinderImages;
        var etaCalculator = new EtaCalculator();
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await Task.Run(async () =>
            {
                // Phase 1: index the server's mod catalog. One paginated
                // walk amortized across the whole batch.
                Dictionary<string, int> serverMods;
                try
                {
                    // v2 endpoint by default; reverts to the v1 amalgamation walk when
                    // FaceFinderSearchFallback.txt is present next to the exe.
                    serverMods = await _faceFinderClient.SearchAllModsAsync();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"FaceFinder batch: mod catalog fetch failed: {ex.Message}");
                    _eventLogger.Log($"FaceFinder batch: mod catalog fetch failed: {ex.Message}", "FACEFINDER");
                    serverMods = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                }

                if (progressVM.IsCancellationRequested) return;

                // Phase 2: per-mod face enumeration + download. Build a flat
                // list of (mod, localNpcFormKey, displayName, serverFace)
                // tuples so the inner loop can drive the progress bar one
                // tick per NPC regardless of how the mod resolved.
                var workItems = new List<(VM_ModSetting Mod, FormKey Npc, string Display, FaceFinderModFaceResult? Face)>();
                int totalMods = modsWithNpcs.Count;
                int modIndex = 0;
                foreach (var (mod, localByFormKeyString) in modsWithNpcs)
                {
                    if (progressVM.IsCancellationRequested) break;
                    modIndex++;

                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        progressVM.CurrentSubItem = mod.DisplayName;
                        progressVM.StatusMessage = L.F("Settings.Mugshots.Download.IndexingProgress", modIndex, totalMods);
                    });

                    // Resolve the FaceFinder name via the existing manual
                    // mapping table (Settings > "Link Mod Names to
                    // FaceFinder"), falling back to the local display name.
                    string faceFinderModName = mod.DisplayName;
                    if (_model.FaceFinderModNameMappings.TryGetValue(mod.DisplayName, out var mappedNames)
                        && mappedNames.LastOrDefault() is { } lastMappedName)
                    {
                        faceFinderModName = lastMappedName;
                    }

                    if (!serverMods.TryGetValue(faceFinderModName, out int modId))
                    {
                        modsNotOnServerCount++;
                        // Every local NPC for this mod counts as "not on
                        // FaceFinder" — the per-NPC summary line should
                        // still tally them so the user sees the breakdown.
                        notAvailableCount += localByFormKeyString.Count;
                        // Still tick the progress bar by the mod's NPC count
                        // so the bar moves smoothly between mod transitions.
                        foreach (var entry in localByFormKeyString.Values)
                        {
                            workItems.Add((mod, entry.FormKey, entry.Display, null));
                        }
                        continue;
                    }

                    modsResolvedCount++;
                    List<FaceFinderModFaceResult> serverFaces;
                    try
                    {
                        // v2 endpoint by default; same FaceFinderSearchFallback.txt reverts to v1.
                        serverFaces = await _faceFinderClient.SearchFacesForModAsync(modId);
                    }
                    catch (Exception ex)
                    {
                        errorCount++;
                        Debug.WriteLine($"FaceFinder batch: faces fetch failed for {mod.DisplayName} (modId={modId}): {ex.Message}");
                        _eventLogger.Log($"FaceFinder batch faces fetch failed for {mod.DisplayName}: {ex.Message}", "FACEFINDER");
                        // Still enqueue the NPCs so they get a progress tick.
                        foreach (var entry in localByFormKeyString.Values)
                        {
                            workItems.Add((mod, entry.FormKey, entry.Display, null));
                        }
                        continue;
                    }

                    var serverFacesByKey = new Dictionary<string, FaceFinderModFaceResult>(StringComparer.OrdinalIgnoreCase);
                    foreach (var face in serverFaces)
                    {
                        if (!serverFacesByKey.ContainsKey(face.FormKey))
                        {
                            serverFacesByKey.Add(face.FormKey, face);
                        }
                    }

                    foreach (var (keyStr, entry) in localByFormKeyString)
                    {
                        serverFacesByKey.TryGetValue(keyStr, out var face);
                        workItems.Add((mod, entry.FormKey, entry.Display, face));
                    }
                }

                if (progressVM.IsCancellationRequested) return;

                // Phase 3: drive the per-NPC cache-check / download loop
                // off the pre-built work plan.
                int totalNpcs = workItems.Count;
                Application.Current.Dispatcher.Invoke(() =>
                {
                    progressVM.IsIndeterminate = false;
                    progressVM.ProgressMaximum = totalNpcs;
                    progressVM.ProgressValue = 0;
                });

                for (int i = 0; i < workItems.Count; i++)
                {
                    if (progressVM.IsCancellationRequested) break;

                    var (mod, npcFormKey, displayName, face) = workItems[i];
                    var itemStart = stopwatch.Elapsed;

                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        progressVM.CurrentSubItem = $"{mod.DisplayName} — {displayName}";
                        progressVM.StatusMessage = L.F("Settings.Mugshots.Download.Progress", i + 1, totalNpcs);
                    });

                    if (face == null)
                    {
                        // Already counted as notAvailable above (or counted
                        // as part of an errored mod); just advance the bar.
                    }
                    else
                    {
                        try
                        {
                            var ffResult = await _batchMugshotGenerator.ProcessKnownFaceAsync(
                                npcFormKey, mod.DisplayName, face.ImageUrl,
                                face.UpdatedAt, face.ExternalUrl,
                                downloadBytesIfHit: cacheBytes,
                                token: CancellationToken.None);

                            switch (ffResult.Source)
                            {
                                case GenerationSource.FaceFinderCache:
                                    alreadyCachedCount++;
                                    break;
                                case GenerationSource.FaceFinderDownload:
                                    if (ffResult.ProducedFile)
                                    {
                                        downloadedCount++;
                                    }
                                    else
                                    {
                                        // In-memory bytes only — shouldn't
                                        // happen for the batch path (caching
                                        // gate matches cacheBytes), but count
                                        // defensively rather than miscount.
                                        availableCount++;
                                    }
                                    break;
                                case GenerationSource.FaceFinderAvailable:
                                    availableCount++;
                                    break;
                                default:
                                    // ProcessKnownFaceAsync returned None
                                    // (UseFaceFinderFallback flipped off
                                    // mid-run, or an unexpected error
                                    // logged inside the helper).
                                    errorCount++;
                                    break;
                            }
                        }
                        catch (Exception ex)
                        {
                            errorCount++;
                            Debug.WriteLine($"FaceFinder batch failed for {npcFormKey} ({mod.DisplayName}): {ex.Message}");
                            _eventLogger.Log($"FaceFinder batch failed for {npcFormKey}: {ex.Message}", "FACEFINDER");
                        }

                    }

                    // Record the wall-clock cost of every item (instant cache hits and
                    // "not available" entries included) and estimate from recent
                    // throughput, so the ETA tracks the real download mix as it unfolds
                    // instead of lagging behind a cumulative average.
                    etaCalculator.RecordItem((stopwatch.Elapsed - itemStart).TotalSeconds);

                    int processed = i + 1;
                    int remaining = totalNpcs - processed;
                    TimeSpan? eta = etaCalculator.Estimate(remaining);

                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        progressVM.UpdateProgress(processed);
                        progressVM.SetEta(eta);
                    });
                }
            });
        }
        finally
        {
            stopwatch.Stop();
            try { progressWindow.Close(); }
            catch (Exception ex) { Debug.WriteLine($"Failed to close progress window: {ex.Message}"); }
        }

        int totalProcessed = downloadedCount + availableCount + alreadyCachedCount
                             + notAvailableCount + errorCount;
        var summary = new StringBuilder();
        int totalNpcsExpected = modsWithNpcs.Sum(m => m.LocalByFormKeyString.Count);
        summary.AppendLine(progressVM.IsCancellationRequested
            ? L.F("Settings.Mugshots.Download.Aborted", totalProcessed, totalNpcsExpected)
            : L.F("Settings.Mugshots.Download.Complete", totalNpcsExpected));
        summary.AppendLine();
        summary.AppendLine(L.F("Settings.Mugshots.Download.Summary.ModsMatched", modsResolvedCount));
        summary.AppendLine(L.F("Settings.Mugshots.Download.Summary.ModsNotOnServer", modsNotOnServerCount));
        summary.AppendLine();
        summary.AppendLine(L.F("Settings.Mugshots.Download.Summary.Downloaded", downloadedCount));
        summary.AppendLine(L.F("Settings.Mugshots.Download.Summary.AlreadyCached", alreadyCachedCount));
        if (availableCount > 0)
        {
            summary.AppendLine(L.F("Settings.Mugshots.Download.Summary.Available", availableCount));
        }
        summary.AppendLine(L.F("Settings.Mugshots.Download.Summary.NotOnFaceFinder", notAvailableCount));
        if (errorCount > 0)
        {
            summary.AppendLine(L.F("Settings.Mugshots.Download.Summary.Errors", errorCount));
        }
        summary.AppendLine();
        summary.AppendLine(L.F("Settings.Mugshots.Batch.Elapsed", FormatElapsed(stopwatch.Elapsed)));

        ScrollableMessageBox.Show(summary.ToString(),
            progressVM.IsCancellationRequested ? L.T("Settings.Mugshots.Download.Aborted.Title") : L.T("Settings.Mugshots.Download.Complete.Title"));
    }

    private static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1) return $"{(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m {elapsed.Seconds:D2}s";
        if (elapsed.TotalMinutes >= 1) return $"{elapsed.Minutes}m {elapsed.Seconds:D2}s";
        return $"{elapsed.Seconds}s";
    }

    private async Task DeleteAutoGeneratedMugshotsAsync()
    {
        if (!_lazyModListVM.IsValueCreated)
        {
            ScrollableMessageBox.ShowWarning(L.T("Settings.Mugshots.ModListNotReady"), L.T("Settings.Mugshots.CannotDelete.Title"));
            return;
        }

        var modSettings = _lazyModListVM.Value.AllModSettings.ToList();
        if (!modSettings.Any())
        {
            ScrollableMessageBox.Show(L.T("Settings.Mugshots.NoModSettings"), L.T("Settings.Mugshots.NoMugshots.Title"));
            return;
        }

        // Create progress window
        var progressVM = new VM_ProgressWindow
        {
            Title = L.T("Settings.Mugshots.Scanning.Title"),
            StatusMessage = SelectedMugshotSearchModePC == MugshotSearchMode.Fast 
                ? L.T("Settings.Mugshots.AutogenDelete.Checking") 
                : L.T("Settings.Mugshots.AutogenDelete.Counting"),
            IsIndeterminate = SelectedMugshotSearchModePC == MugshotSearchMode.Fast
        };

        var progressWindow = new ProgressWindow
        {
            ViewModel = progressVM
        };

        // Try to set the owner, but don't fail if we can't
        try
        {
            var mainWindow = Application.Current.MainWindow;
            if (mainWindow != null && mainWindow != progressWindow)
            {
                progressWindow.Owner = mainWindow;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not set progress window owner: {ex.Message}");
        }

        progressWindow.Show();

        try
        {
            // Declare autoGenFiles outside the if/else to ensure it's always initialized
            List<string> autoGenFiles = new List<string>();
            int autoGenCount = 0;

            if (SelectedMugshotSearchModePC == MugshotSearchMode.Fast)
            {
                // FAST MODE: Use cached list
                await Task.Run(() =>
                {
                    // Filter cached paths to only existing files
                    autoGenFiles = _model.GeneratedMugshotPaths
                        .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                        .ToList();

                    // Remove non-existent files from cache
                    var nonExistentFiles = _model.GeneratedMugshotPaths
                        .Where(path => !File.Exists(path))
                        .ToList();

                    if (nonExistentFiles.Any())
                    {
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            foreach (var file in nonExistentFiles)
                            {
                                _model.GeneratedMugshotPaths.Remove(file);
                            }
                            // Persist the cache pruning immediately so an
                            // abnormal exit doesn't leave stale-on-disk
                            // entries that no longer exist.
                            RequestThrottledSave();
                            Debug.WriteLine($"Removed {nonExistentFiles.Count} non-existent files from cache.");
                        });
                    }

                    autoGenCount = autoGenFiles.Count;
                });
            }
            else
            {
                // COMPREHENSIVE MODE: Scan all folders
                var allMugshotFolders = new List<(VM_ModSetting modSetting, string folder)>();

                // Collect all folders
                foreach (var modSetting in modSettings)
                {
                    if (progressVM.IsCancellationRequested)
                    {
                        progressWindow.Close();
                        return;
                    }

                    foreach (var mugshotFolder in modSetting.MugShotFolderPaths)
                    {
                        if (string.IsNullOrWhiteSpace(mugshotFolder) || !Directory.Exists(mugshotFolder))
                            continue;

                        allMugshotFolders.Add((modSetting, mugshotFolder));
                    }
                }

                if (!allMugshotFolders.Any())
                {
                    progressWindow.Close();
                    ScrollableMessageBox.Show(L.T("Settings.Mugshots.NoMugshotFolders"), L.T("Settings.Mugshots.NoMugshots.Title"));
                    return;
                }

                // Scan for auto-generated files
                progressVM.IsIndeterminate = false;
                progressVM.ProgressMaximum = allMugshotFolders.Count;
                progressVM.StatusMessage = L.T("Settings.Mugshots.AutogenDelete.Scanning");

                int foldersScanned = 0;

                await Task.Run(() =>
                {
                    foreach (var (modSetting, mugshotFolder) in allMugshotFolders)
                    {
                        if (progressVM.IsCancellationRequested)
                            return;

                        try
                        {
                            var pngFiles = Directory.EnumerateFiles(mugshotFolder, "*.png", SearchOption.AllDirectories);
                            foreach (var pngFile in pngFiles)
                            {
                                if (progressVM.IsCancellationRequested)
                                    return;

                                if (_portraitCreator.IsAutoGenerated(pngFile))
                                {
                                    autoGenFiles.Add(pngFile);
                                    autoGenCount++;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"Error scanning folder '{mugshotFolder}': {ex.Message}");
                        }

                        foldersScanned++;
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            progressVM.UpdateProgress(foldersScanned,
                                L.F("Settings.Mugshots.AutogenDelete.ScanProgress", autoGenCount));
                        });
                    }
                });
            }

            if (progressVM.IsCancellationRequested)
            {
                progressWindow.Close();
                return;
            }

            if (autoGenCount == 0 || !autoGenFiles.Any())
            {
                progressWindow.Close();
                ScrollableMessageBox.Show(L.T("Settings.Mugshots.AutogenDelete.NoneFound"), L.T("Settings.Mugshots.NothingToDelete.Title"));
                return;
            }

            // Close progress window temporarily for confirmation dialog
            progressWindow.Close();

            // Group files by their containing folder for display
            var filesByFolder = autoGenFiles
                .GroupBy(file => Path.GetDirectoryName(file) ?? string.Empty)
                .OrderBy(g => g.Key)
                .ToDictionary(g => g.Key, g => g.OrderBy(f => Path.GetFileName(f)).ToList());

            // Build the detailed message
            var messageBuilder = new StringBuilder();
            messageBuilder.AppendLine(L.F("Settings.Mugshots.AutogenDelete.Found", autoGenFiles.Count, filesByFolder.Count));
            messageBuilder.AppendLine();
            messageBuilder.AppendLine(L.T("Settings.Mugshots.AutogenDelete.Permanent"));
            messageBuilder.AppendLine(L.T("Settings.Mugshots.Delete.EmptyFolders"));
            messageBuilder.AppendLine();
            messageBuilder.AppendLine(L.T("Settings.Mugshots.Delete.FilesToDelete"));
            messageBuilder.AppendLine("═══════════════════════════════════════════════════════════");
            messageBuilder.AppendLine();

            foreach (var folderGroup in filesByFolder)
            {
                messageBuilder.AppendLine($"📁 {folderGroup.Key}");
                foreach (var file in folderGroup.Value)
                {
                    messageBuilder.AppendLine($"   • {Path.GetFileName(file)}");
                }
                messageBuilder.AppendLine(); // Empty line between folders
            }

            messageBuilder.AppendLine("═══════════════════════════════════════════════════════════");
            messageBuilder.AppendLine();
            messageBuilder.AppendLine(L.T("Settings.Mugshots.Delete.ContinueQuestion"));

            // Confirm deletion with scrollable list
            if (!ScrollableMessageBox.Confirm(messageBuilder.ToString(), L.T("Settings.Mugshots.Delete.Confirm.Title")))
            {
                return;
            }

            // Reopen progress window for deletion
            progressVM = new VM_ProgressWindow
            {
                Title = L.T("Settings.Mugshots.AutogenDelete.Deleting.Title"),
                StatusMessage = L.T("Settings.Mugshots.AutogenDelete.Deleting"),
                ProgressMaximum = autoGenFiles.Count,
                IsIndeterminate = false
            };

            progressWindow = new ProgressWindow
            {
                ViewModel = progressVM
            };

            // Try to set the owner, but don't fail if we can't
            try
            {
                var mainWindow = Application.Current.MainWindow;
                if (mainWindow != null && mainWindow != progressWindow)
                {
                    progressWindow.Owner = mainWindow;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not set progress window owner: {ex.Message}");
            }

            progressWindow.Show();

            // Perform deletion
            int deletedCount = 0;
            var emptyFoldersToRemove = new Dictionary<VM_ModSetting, List<string>>();

            await Task.Run(() =>
            {
                foreach (var pngFile in autoGenFiles)
                {
                    if (progressVM.IsCancellationRequested)
                        return;

                    try
                    {
                        // Find which mod setting this file belongs to
                        var mugshotFolder = modSettings
                            .SelectMany(ms => ms.MugShotFolderPaths.Select(folder => (ms, folder)))
                            .FirstOrDefault(x => pngFile.StartsWith(x.folder, StringComparison.OrdinalIgnoreCase))
                            .ms;

                        File.Delete(pngFile);
                        deletedCount++;

                        // Remove from cache + immediate throttled save so the
                        // entry doesn't survive the next session as a stale
                        // pointer to a now-deleted file.
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            _model.GeneratedMugshotPaths.Remove(pngFile);
                            RequestThrottledSave();
                        });

                        // Clean up empty parent directories
                        if (mugshotFolder != null)
                        {
                            var correspondingFolder = mugshotFolder.MugShotFolderPaths
                                .FirstOrDefault(f => pngFile.StartsWith(f, StringComparison.OrdinalIgnoreCase));

                            if (correspondingFolder != null)
                            {
                                var parentDir = Path.GetDirectoryName(pngFile);
                                while (parentDir != null &&
                                       !parentDir.Equals(correspondingFolder, StringComparison.OrdinalIgnoreCase) &&
                                       Directory.Exists(parentDir) &&
                                       !Directory.EnumerateFileSystemEntries(parentDir).Any())
                                {
                                    try
                                    {
                                        Directory.Delete(parentDir);
                                        Debug.WriteLine($"Deleted empty parent folder: {parentDir}");
                                        parentDir = Path.GetDirectoryName(parentDir);
                                    }
                                    catch (Exception deleteEx)
                                    {
                                        Debug.WriteLine($"Failed to delete empty parent folder '{parentDir}': {deleteEx.Message}");
                                        break;
                                    }
                                }

                                // Check if the root mugshot folder is now empty
                                if (Directory.Exists(correspondingFolder) &&
                                    !Directory.EnumerateFileSystemEntries(correspondingFolder).Any())
                                {
                                    try
                                    {
                                        Directory.Delete(correspondingFolder, true);
                                        Debug.WriteLine($"Deleted empty mugshot folder: {correspondingFolder}");

                                        if (!emptyFoldersToRemove.ContainsKey(mugshotFolder))
                                        {
                                            emptyFoldersToRemove[mugshotFolder] = new List<string>();
                                        }
                                        emptyFoldersToRemove[mugshotFolder].Add(correspondingFolder);
                                    }
                                    catch (Exception deleteDirEx)
                                    {
                                        Debug.WriteLine($"Failed to delete empty folder '{correspondingFolder}': {deleteDirEx.Message}");
                                    }
                                }
                            }
                        }

                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            progressVM.UpdateProgress(deletedCount,
                                L.F("Settings.Mugshots.AutogenDelete.Progress", deletedCount, autoGenFiles.Count));
                        });
                    }
                    catch (Exception deleteEx)
                    {
                        Debug.WriteLine($"Failed to delete file '{pngFile}': {deleteEx.Message}");
                        // Remove from cache even if delete failed (file doesn't exist)
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            _model.GeneratedMugshotPaths.Remove(pngFile);
                            RequestThrottledSave();
                        });
                    }
                }
            });

            progressWindow.Close();

            if (progressVM.IsCancellationRequested)
            {
                ScrollableMessageBox.Show(L.F("Settings.Mugshots.AutogenDelete.Cancelled", deletedCount, autoGenFiles.Count),
                    L.T("Settings.Mugshots.Delete.Cancelled.Title"));
            }
            else
            {
                // Update mod settings on the UI thread
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    foreach (var kvp in emptyFoldersToRemove)
                    {
                        var modSetting = kvp.Key;
                        var foldersToRemove = kvp.Value;

                        foreach (var folder in foldersToRemove)
                        {
                            if (modSetting.MugShotFolderPaths.Contains(folder))
                            {
                                modSetting.MugShotFolderPaths.Remove(folder);
                                Debug.WriteLine($"Removed folder '{folder}' from mod setting '{modSetting.DisplayName}'");
                            }
                        }

                        // Recalculate mugshot validity for the mod
                        _lazyModListVM.Value?.RecalculateMugshotValidity(modSetting);
                    }

                    // Refresh the NPC view if it's loaded
                    if (_lazyNpcSelectionBar.IsValueCreated)
                    {
                        _lazyNpcSelectionBar.Value.RefreshCurrentNpcAppearanceSources();
                    }
                });

                ScrollableMessageBox.Show(L.F("Settings.Mugshots.AutogenDelete.Done", deletedCount),
                    L.T("Settings.Mugshots.Delete.Complete.Title"));
            }
        }
        catch (Exception ex)
        {
            progressWindow?.Close();
            ScrollableMessageBox.ShowError(L.F("Settings.Mugshots.Delete.Error", ExceptionLogger.GetExceptionStack(ex)));
        }
    }
    
    /// <summary>
    /// Rebuilds the Mod Import Settings list from the model. Public because VM_Mods calls it after
    /// a Refresh All: that path mutates the cache without going through this VM, so the projection
    /// built here would otherwise keep showing the pre-refresh entries.
    /// </summary>
    public void RefreshNonAppearanceMods()
    {
        CachedNonAppearanceMods = new ObservableCollection<CachedNonAppearanceModEntry>(
            _model.CachedNonAppearanceMods
                .OrderBy(kvp => Path.GetFileName(kvp.Key) ?? kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => new CachedNonAppearanceModEntry(
                    kvp.Key,
                    kvp.Value,
                    _model.CachedMissingMasterMods.TryGetValue(kvp.Key, out var missing) ? missing : null)));
        ApplyNonAppearanceFilter();
        UpdateHasMissingMasterMods();
    }

    private void UpdateHasMissingMasterMods()
    {
        HasMissingMasterMods = CachedNonAppearanceMods?.Any(e => e.IsMissingMasters) ?? false;
    }

    /// <summary>
    /// Clears and repopulates the filtered list based on the current filter text.
    /// </summary>
    private void ApplyNonAppearanceFilter()
    {
        if (CachedNonAppearanceMods == null) return;

        FilteredNonAppearanceMods.Clear();

        var filter = NonAppearanceModFilterText;
        var sourceList = CachedNonAppearanceMods;

        IEnumerable<CachedNonAppearanceModEntry> itemsToDisplay;

        if (string.IsNullOrWhiteSpace(filter))
        {
            itemsToDisplay = sourceList;
        }
        else
        {
            // Filter is applied to the Path
            itemsToDisplay = sourceList.Where(entry =>
                (Path.GetFileName(entry.Path) ?? entry.Path).Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var item in itemsToDisplay)
        {
            FilteredNonAppearanceMods.Add(item);
        }
    }

    // ---- Per-NPC logging list (Settings > Logging) ----

    /// <summary>The user's selected NPCs, sourced from the main NPC menu so the
    /// rows carry the same display string / search fields. Empty until the NPC
    /// menu has been populated.</summary>
    private IEnumerable<VM_NpcsMenuSelection> GetLoggableNpcSource()
    {
        var bar = _lazyNpcSelectionBar.Value;
        var all = bar?.AllNpcs;
        if (all == null) return Enumerable.Empty<VM_NpcsMenuSelection>();
        return all.Where(n => _consistencyProvider.DoesNpcHaveSelection(n.NpcFormKey));
    }

    private VM_LoggedNpc BuildLoggedNpc(FormKey formKey)
    {
        var match = _lazyNpcSelectionBar.Value?.AllNpcs?.FirstOrDefault(n => n.NpcFormKey.Equals(formKey));
        if (match != null)
        {
            return new VM_LoggedNpc(formKey, match.DisplayName, match.NpcName, match.NpcEditorId);
        }
        // Selected NPC not present in the menu (e.g. no longer in the load order):
        // fall back to a FormKey-only row so it can still be seen and removed.
        return new VM_LoggedNpc(formKey, formKey.ToString(), string.Empty, string.Empty);
    }

    private void LoadLoggedNpcsFromModel()
    {
        LoggedNpcs.Clear();
        foreach (var loggedNpc in (_model.NpcsToLog ?? new List<FormKey>())
                 .Select(BuildLoggedNpc)
                 .OrderBy(n => n.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            LoggedNpcs.Add(loggedNpc);
        }
        UpdateNpcLogSearchResults();
    }

    private void UpdateNpcLogSearchResults()
    {
        NpcLogSearchResults.Clear();

        var text = NpcLogSearchText?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            HasNpcLogSearchResults = false;
            return;
        }

        var already = LoggedNpcs.Select(l => l.NpcFormKey).ToHashSet();

        var matches = GetLoggableNpcSource()
            .Where(n => !already.Contains(n.NpcFormKey))
            .Where(n =>
                (n.DisplayName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (n.NpcName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (n.NpcEditorId?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (n.NpcFormKeyString?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderBy(n => n.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .Select(n => new VM_LoggedNpc(n.NpcFormKey, n.DisplayName, n.NpcName, n.NpcEditorId))
            .ToList();

        foreach (var m in matches)
        {
            NpcLogSearchResults.Add(m);
        }

        HasNpcLogSearchResults = NpcLogSearchResults.Count > 0;
    }

    private void AddNpcToLog(VM_LoggedNpc npc)
    {
        if (npc == null || npc.NpcFormKey.IsNull) return;
        if (LoggedNpcs.Any(l => l.NpcFormKey.Equals(npc.NpcFormKey))) return;

        // Insert in sorted position to match the search/menu ordering.
        int insertIndex = 0;
        while (insertIndex < LoggedNpcs.Count &&
               string.Compare(LoggedNpcs[insertIndex].DisplayName, npc.DisplayName, StringComparison.OrdinalIgnoreCase) < 0)
        {
            insertIndex++;
        }
        LoggedNpcs.Insert(insertIndex, npc);

        if (_model.NpcsToLog == null) _model.NpcsToLog = new List<FormKey>();
        if (!_model.NpcsToLog.Contains(npc.NpcFormKey)) _model.NpcsToLog.Add(npc.NpcFormKey);

        NpcLogSearchText = string.Empty; // collapses the match dropdown
        UpdateNpcLogSearchResults();
        RequestThrottledSave();
    }

    private void RemoveNpcFromLog(VM_LoggedNpc npc)
    {
        if (npc == null) return;

        var existing = LoggedNpcs.FirstOrDefault(l => l.NpcFormKey.Equals(npc.NpcFormKey));
        if (existing != null) LoggedNpcs.Remove(existing);
        _model.NpcsToLog?.RemoveAll(fk => fk.Equals(npc.NpcFormKey));

        UpdateNpcLogSearchResults(); // removed NPC may re-appear as a match
        RequestThrottledSave();
    }

    private void AddIgnoredMod()
    {
        var dialog = new CommonOpenFileDialog
        {
            IsFolderPicker = true,
            Multiselect = true,
            Title = L.T("Settings.ModImport.SelectIgnoredFolders.Title"),
            InitialDirectory = GetSafeInitialDirectory(ModsFolder)
        };

        if (dialog.ShowDialog() != CommonFileDialogResult.Ok) return;

        var modsVm = _lazyModListVM.Value;

        foreach (var folderPath in dialog.FileNames)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) continue;

            // Skip if already ignored
            if (!_model.IgnoredMods.Add(folderPath)) continue;

            // Insert in sorted position
            string folderName = Path.GetFileName(folderPath) ?? folderPath;
            int insertIndex = 0;
            for (int i = 0; i < IgnoredMods.Count; i++)
            {
                string existingName = Path.GetFileName(IgnoredMods[i]) ?? IgnoredMods[i];
                if (string.Compare(folderName, existingName, StringComparison.OrdinalIgnoreCase) < 0)
                    break;
                insertIndex = i + 1;
            }
            IgnoredMods.Insert(insertIndex, folderPath);

            // Remove any existing VM_ModSettings that correspond to this folder
            var matchingModSettings = modsVm.AllModSettings
                .Where(ms => ms.CorrespondingFolderPaths.Contains(folderPath, StringComparer.OrdinalIgnoreCase))
                .ToList();
            foreach (var modSetting in matchingModSettings)
            {
                modsVm.RemoveModSetting(modSetting);
            }
        }

        ApplyIgnoredModFilter();
    }

    private void ApplyIgnoredModFilter()
    {
        FilteredIgnoredMods.Clear();

        var filter = IgnoredModFilterText;

        IEnumerable<string> itemsToDisplay;

        if (string.IsNullOrWhiteSpace(filter))
        {
            itemsToDisplay = IgnoredMods;
        }
        else
        {
            itemsToDisplay = IgnoredMods.Where(path =>
                (Path.GetFileName(path) ?? path).Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var item in itemsToDisplay)
        {
            FilteredIgnoredMods.Add(item);
        }
    }

    private async Task RescanCachedModAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            ScrollableMessageBox.ShowWarning(L.F("Settings.ModImport.Rescan.PathMissing", path),
                L.T("Settings.ModImport.Rescan.PathMissing.Title"));
            return;
        }

        var modsVM = _lazyModListVM.Value;

        // Deconstruct the result to get the reason
        var (wasReimported, failureReason) = await modsVM.RescanSingleModFolderAsync(path);

        if (wasReimported)
        {
            _model.CachedNonAppearanceMods.Remove(path);
            _model.CachedMissingMasterMods.Remove(path);

            var itemToRemove = CachedNonAppearanceMods.FirstOrDefault(e => e.Path == path);
            if (itemToRemove != null)
            {
                CachedNonAppearanceMods.Remove(itemToRemove);

                // Also remove from the filtered list bound to the UI
                FilteredNonAppearanceMods.Remove(itemToRemove);
            }

            UpdateHasMissingMasterMods();

            ScrollableMessageBox.Show(
                L.F("Settings.ModImport.Rescan.Success", Path.GetFileName(path)),
                L.T("Settings.ModImport.Rescan.Success.Title"));
        }
        else
        {
            // Now includes the specific failure reason (e.g., "No FaceGen files found")
            ScrollableMessageBox.Show(
                L.F("Settings.ModImport.Rescan.Failed", Path.GetFileName(path), failureReason),
                L.T("Settings.ModImport.Rescan.Failed.Title"));
        }
    }

    public string GetStatusReport()
    {
        StringBuilder sb = new StringBuilder();

        sb.AppendLine(L.F("Settings.StatusReport.ModsFolder", ModsFolder));
        sb.AppendLine(L.F("Settings.StatusReport.MugshotsFolder", MugshotsFolder));
        sb.AppendLine(L.F("Settings.StatusReport.PatchingMode", SelectedPatchingMode));
        sb.AppendLine(L.F("Settings.StatusReport.OutputDirectory", OutputDirectory));
        sb.AppendLine(L.F("Settings.StatusReport.OutputName", TargetPluginName));
        sb.AppendLine(L.F("Settings.StatusReport.DefaultOverrideHandling", SelectedRecordOverrideHandlingMode));
        sb.AppendLine(L.F("Settings.StatusReport.OutputBackend", SelectedOutputBackend) +
                      (SelectedOutputBackend == OutputBackend.Recast ? $" ({SelectedRecastMode})" : ""));
        sb.AppendLine(L.F("Settings.StatusReport.AutoEslIfy", AutoEslIfy));
        sb.AppendLine(L.F("Settings.StatusReport.AutoSplitOutput", AutoSplitOutput));
        return sb.ToString();
    }

    private void UpdateDefaultOverrideVisibility()
    {
        // The entire row is visible when mode is not Ignore
        IsDefaultOverrideHandlingControlsVisible = SelectedRecordOverrideHandlingMode != RecordOverrideHandlingMode.Ignore;
        // The Override Roots button only while the search runs from the NPC ("Include All" does not)
        IsDefaultOverrideSearchRootsVisible = SelectedRecordOverrideHandlingMode != RecordOverrideHandlingMode.Ignore && !DefaultIncludeAllOverrides;
    }

    public void Dispose()
    {
        _disposables.Dispose(); // Dispose all subscriptions
    }
}