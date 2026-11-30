using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Text;
using System.Threading.Tasks;
using SkyRender;
using SkyRender.Character;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;
using NPC_Plugin_Chooser_2.Models;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Splat;

namespace NPC_Plugin_Chooser_2.View_Models;

/// <summary>
/// Wraps a transient <see cref="VM_CharacterViewer"/> for the Settings panel's
/// live mugshot preview. Owns the FormKey-of-NPC-being-previewed, loads it on
/// demand, and exposes the inner VM via <see cref="Viewer"/> so the UC can bind
/// its GL viewport. The Auto/Manual mode plumbing lives in the UC code-behind
/// since it requires direct access to the GLWpfControl mouse events.
/// </summary>
public class VM_InternalMugshotPreview : ReactiveObject, IDisposable
{
    private readonly Settings _settings;
    private readonly Lazy<VM_NpcSelectionBar> _npcSelectionBar;
    private readonly EnvironmentStateProvider _env;
    private readonly NpcMeshResolver _resolver;
    private readonly RenderLogGate _logGate;
    private readonly CompositeDisposable _disposables = new();

    public VM_CharacterViewer Viewer { get; }

    /// <summary>The currently-loaded preview NPC's FormKey (or Null if nothing loaded yet).</summary>
    [Reactive] public FormKey CurrentNpcFormKey { get; private set; } = FormKey.Null;
    [Reactive] public string CurrentNpcDisplayLabel { get; private set; } = "(no NPC loaded)";
    [Reactive] public string StatusText { get; private set; } = "";

    /// <summary>Attire mesh-override warning surface, mirroring the mugshot
    /// tile's missing-asset icon pattern (<see cref="VM_NpcsMenuMugshot"/>).
    /// Set from <see cref="VM_CharacterViewer.MeshOverrideWarnings"/> after each
    /// attire/headgear apply and again on <c>SceneCommitted</c> (the apply may
    /// queue behind a load). Covers unrenderable meshes and meshes rendered on
    /// an incompatible / absent skeleton.</summary>
    [Reactive] public bool HasMissingAssets { get; private set; }
    [Reactive] public string MissingAssetNotificationText { get; private set; } = string.Empty;

    /// <summary>Outfit-asset surface. In the preview every mesh-override warning
    /// is attire (outfit/headgear), so both unrenderable attire meshes and
    /// stale-physics-config links (an attire mesh links an SMP/HDT XML that
    /// doesn't exist — the render is still correct) share this one badge. Kept
    /// separate from <see cref="HasMissingAssets"/> (the base NPC surface, unused
    /// in the preview). The physics part is informational and never marks a
    /// cached mugshot stale.</summary>
    [Reactive] public bool HasMissingOutfitAssets { get; private set; }
    [Reactive] public string MissingOutfitAssetsText { get; private set; } = string.Empty;

    /// <summary>Outfit-conflict banner: set when "Include Outfit" is overridden
    /// at runtime by a SkyPatcher/SPID config, or (SkyPatcher mode) NPC2's own
    /// ini entry is not conflict-winning. Empty = no banner. The provenance
    /// line (which config supplies the displayed outfit) rides along in the
    /// text so the user can see WHY the preview wears what it wears.</summary>
    [Reactive] public bool HasOutfitNotice { get; private set; }
    [Reactive] public string OutfitNoticeText { get; private set; } = string.Empty;

    /// <summary>Antler-removal banner: set when the mod's effective antler mode is
    /// Remove AND this NPC carries an antler the patch will strip (outfit, worn
    /// armor, or FaceGen head part). The preview hides the antler to match the
    /// patched output; this notice tells the user why it's absent. Informational
    /// only — never marks a cached mugshot stale.</summary>
    [Reactive] public bool HasAntlerRemovalNotice { get; private set; }
    [Reactive] public string AntlerRemovalNoticeText { get; private set; } = string.Empty;

    /// <summary>Wig-not-persisted banner: set when this NPC carries a Default-Outfit
    /// wig that the patch will NOT carry into the output (Wig Handling Mode inert AND
    /// the outfit not forwarded). This preview stays OUTPUT-FAITHFUL — such a wig is
    /// left to the ordinary outfit walk, where it behaves like the hood it is
    /// indistinguishable from at the record level and obeys Include Headgear — so the
    /// banner is what tells the user the mod supplies a wig they aren't getting, and
    /// how to keep it. (The mugshot leaves such a wig off and shows its No Wig
    /// badge.) Informational only — never marks a cached mugshot stale.</summary>
    [Reactive] public bool HasWigNotPersistedNotice { get; private set; }
    [Reactive] public string WigNotPersistedNoticeText { get; private set; } = string.Empty;
    [Reactive] public string WigNotPersistedNoticeTooltip { get; private set; } = string.Empty;

    /// <summary>Antlers left in an outfit (Leave As Is) that a SPID/SkyPatcher config
    /// replaces at runtime; the text names the config and the fix.</summary>
    [Reactive] public bool HasAntlerLostNotice { get; private set; }
    [Reactive] public string AntlerLostNoticeText { get; private set; } = string.Empty;

    // --- Antler remedy (the Remedy row under the "Antlers lost in game" banner) ---
    /// <summary>Scope of the Remedy buttons: false = This NPC (a stored
    /// <see cref="RuntimeOutfitAntlerChoice"/> for the patch target), true = Whole Mod (the
    /// mod's Antler Handling Mode).</summary>
    [Reactive] public bool AntlerRemedyWholeMod { get; set; }
    /// <summary>Two-way partner of <see cref="AntlerRemedyWholeMod"/> for the "This NPC"
    /// radio button.</summary>
    public bool AntlerRemedyThisNpc
    {
        get => !AntlerRemedyWholeMod;
        set => AntlerRemedyWholeMod = !value;
    }
    /// <summary>False in plain Create output, which cannot run antler handling at all.</summary>
    [Reactive] public bool CanApplyAntlerRemedy { get; private set; }
    [Reactive] public bool HasAntlerRemedyApplied { get; private set; }
    [Reactive] public string AntlerRemedyAppliedText { get; private set; } = string.Empty;
    public ReactiveCommand<string, Unit> ApplyAntlerRemedyCommand { get; }
    public ReactiveCommand<Unit, Unit> UndoAntlerRemedyCommand { get; }
    private ModSetting? _antlerRemedyMod;
    private FormKey _antlerRemedySource = FormKey.Null;
    private FormKey _antlerRemedyTarget = FormKey.Null;

    // --- "Show This Mod's Outfit" ---
    /// <summary>True when the loaded appearance's own outfit is not the one worn in
    /// game (runtime distributor, unforwarded outfit, inventory template…), so there
    /// is something different to show. Offered only with Include Default Outfit on.</summary>
    [Reactive] public bool IsModOutfitToggleAvailable { get; private set; }
    /// <summary>Renders the appearance mod's own outfit instead of the in-game one.
    /// Preview-only and not persisted; flipping it reloads the attire.</summary>
    public bool ShowModOutfit
    {
        get => _showModOutfit;
        set
        {
            if (_showModOutfit == value) return;
            _showModOutfit = value;
            this.RaisePropertyChanged();
            ReapplyAttireAfterToggle();
        }
    }
    private bool _showModOutfit;
    /// <summary>Badge shown while the mod's outfit is displayed: says it is
    /// overwritten in game, and by what.</summary>
    [Reactive] public bool HasModOutfitNotice { get; private set; }
    [Reactive] public string ModOutfitNoticeText { get; private set; } = string.Empty;

    // --- "Set Antler Head Parts" selector (per-tile 3D popup only) ---
    /// <summary>Whether the antler head-part selector can be offered: the preview
    /// was loaded through an explicit mod (the per-tile 3D popup) and that NPC has
    /// head parts. The Settings-tab embedded preview (active selection) omits it.</summary>
    [Reactive] public bool IsAntlerSelectorAvailable { get; private set; }
    [Reactive] public bool ShowAntlerSelector { get; set; }
    public System.Collections.ObjectModel.ObservableCollection<VM_AntlerHeadPartGroup>
        AntlerHeadPartCandidates { get; } = new();
    public ReactiveCommand<Unit, Unit> ToggleAntlerSelectorCommand { get; }

    private ModSetting? _antlerSelectorModSetting;
    private FormKey _antlerSelectorNpcFormKey = FormKey.Null;
    private bool _suppressAntlerRepopulate;

    // --- "Set Wig Meshes" selector (per-tile 3D popup only) ---
    /// <summary>Whether the skin-carried-wig selector can be offered: the preview
    /// was loaded through an explicit mod (the per-tile 3D popup) and that NPC's
    /// WornArmor carries hair-slot ArmorAddon(s). Rows are the WNAM hair ARMAs;
    /// checking marks one as a wig, unchecking an auto-detected one vetoes the
    /// scan (both directions persisted on Settings, keyed by ARMA EditorID).</summary>
    [Reactive] public bool IsWigSelectorAvailable { get; private set; }
    [Reactive] public bool ShowWigSelector { get; set; }
    public System.Collections.ObjectModel.ObservableCollection<VM_WigArmatureCandidate>
        WigArmatureCandidates { get; } = new();
    public ReactiveCommand<Unit, Unit> ToggleWigSelectorCommand { get; }

    private ModSetting? _wigSelectorModSetting;
    private FormKey _wigSelectorNpcFormKey = FormKey.Null;
    private bool _suppressWigRepopulate;

    // --- Converted-wig hair colour toggle + "Keep for this NPC" (per-tile 3D popup only) ---
    /// <summary>The Auto / On / Off toggle and the Keep box. Offered only when the loaded NPC's
    /// wig is converted to head parts and can take a hair colour; while offered, the wig is drawn
    /// as the toggle's mode would bake it (see <see cref="LoadWigTintState"/>).</summary>
    public VM_WigHairTintPreview WigTint { get; }

    // Non-persistent override state for the full-screen popup (see
    // PersistAttireToggles). Seeded from the persisted defaults at construction.
    private bool _localIncludeDefaultOutfit;
    private bool _localIncludeHeadgear;

    /// <summary>When true (default — the Settings-tab embedded preview and the
    /// mugshot defaults), the attire toggles read/write the persisted
    /// <see cref="InternalMugshotSettings"/>. When false (the full-screen 3D
    /// popup), they are NON-persistent overrides seeded from the persisted
    /// defaults; changes affect only this preview instance and never write back
    /// to settings.</summary>
    public bool PersistAttireToggles { get; set; } = true;

    /// <summary>"Include Default Outfit": ON renders the NPC's DefaultOutfit
    /// attire (body armor hides the nude body it covers); OFF is the plain skin
    /// preview.</summary>
    public bool IncludeDefaultOutfit
    {
        get => PersistAttireToggles ? _settings.InternalMugshot.IncludeDefaultOutfit : _localIncludeDefaultOutfit;
        set
        {
            if (IncludeDefaultOutfit == value) return;
            if (PersistAttireToggles)
            {
                _settings.InternalMugshot.IncludeDefaultOutfit = value;
                PersistThrottled();
            }
            else _localIncludeDefaultOutfit = value;
            this.RaisePropertyChanged();
            ReapplyAttireAfterToggle();
        }
    }

    /// <summary>"Include headgear": ON renders worn/outfit head-slot armor with
    /// hair hidden, as in game; OFF (default) shows hair/face.</summary>
    public bool IncludeHeadgear
    {
        get => PersistAttireToggles ? _settings.InternalMugshot.IncludeHeadgear : _localIncludeHeadgear;
        set
        {
            if (IncludeHeadgear == value) return;
            if (PersistAttireToggles)
            {
                _settings.InternalMugshot.IncludeHeadgear = value;
                PersistThrottled();
            }
            else _localIncludeHeadgear = value;
            this.RaisePropertyChanged();
            ReapplyAttireAfterToggle();
        }
    }

    /// <summary>Re-applies the attire overrides on the embedded Settings-tab
    /// preview after the persisted defaults change via the Settings-panel
    /// checkboxes (whose overlay toggles are hidden there). Raises change
    /// notification so any bound toggle UI refreshes.</summary>
    public void ReapplyAttireFromSettings()
    {
        this.RaisePropertyChanged(nameof(IncludeDefaultOutfit));
        this.RaisePropertyChanged(nameof(IncludeHeadgear));
        ReapplyAttireAfterToggle();
    }

    // Last explicit ModSetting for the "Show 3D Preview" popup path. When
    // non-null, GL-context-reset re-fires re-uses this scope; when null,
    // the re-fire falls back to the active selection (Settings-panel path).
    private ModSetting? _lastExplicitModSetting;
    /// <summary>Patch-target FormKey of the last explicit (per-tile) load —
    /// differs from <see cref="CurrentNpcFormKey"/> for guest appearances.
    /// Preserved so toggle/context-reset reloads keep simulating runtime
    /// outfit distribution against the right NPC.</summary>
    private FormKey? _lastExplicitTargetNpcFormKey;

    // Active render-log capture session (see BeginRenderLogSession). Held past
    // LoadAsync because the renderer-side work the log exists to document
    // (scene build, attire mesh overrides, AlternateTextures matching, texture
    // loads) drains on a later render tick; closed on the SceneCommitted that
    // follows the load. The generation counter keeps a stale commit from a
    // superseded load from closing the newer load's session.
    private IDisposable? _renderLogCaptureScope;
    private int _renderLogCaptureGeneration;

    public ReactiveCommand<Unit, Unit> LoadSelectedNpcCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetCommand { get; }

    /// <summary>
    /// Raised by the wrapper after a successful load so the hosting UC can
    /// re-apply auto-framing (in Auto mode) or refresh the yellow crop overlay.
    /// </summary>
    public event Action? PreviewLoaded;

    /// <summary>
    /// Raised by <see cref="RequestViewShutdown"/> so the hosting view (a live
    /// mugshot tile's <see cref="Views.UC_LiveTileViewport"/>) can tear down its
    /// GL resources with its own context current before this VM is disposed.
    /// The tile VM cannot call the view directly (MVVM), and disposing this VM
    /// without the owning GL context current would issue GL.Delete* into
    /// whichever sibling context happened to be current — the documented
    /// cross-context ID-collision hazard.
    /// </summary>
    public event Action? ViewShutdownRequested;

    /// <summary>
    /// Optional camera pose the hosting <see cref="Views.UC_LiveTileViewport"/>
    /// applies on scene commit INSTEAD of the mugshot framing. Set by the
    /// Compare window's launcher so a live tile's analogue opens at the same
    /// angle the source tile is currently showing (an untouched tile's pose is
    /// the mugshot framing anyway, so copying is always correct). Null = normal
    /// mugshot framing.
    /// </summary>
    public (float Azimuth, float Elevation, float Distance,
        float TargetX, float TargetY, float TargetZ)? InitialCameraPose { get; set; }

    /// <summary>
    /// Asks the hosting view (if any) to run its GL teardown, which disposes
    /// this VM as its final step. Returns false when no view ever attached —
    /// the caller must then dispose this VM itself (safe: no view means no GL
    /// context, so no GL objects were ever created for it).
    /// </summary>
    public bool RequestViewShutdown()
    {
        var handler = ViewShutdownRequested;
        if (handler == null) return false;
        handler.Invoke();
        return true;
    }

    public VM_InternalMugshotPreview(
        VM_CharacterViewer viewer,
        Settings settings,
        Lazy<VM_NpcSelectionBar> npcSelectionBar,
        EnvironmentStateProvider env,
        NpcMeshResolver resolver,
        RenderLogGate logGate,
        RaceMenuDetector raceMenuDetector)
    {
        Viewer = viewer;
        _settings = settings;
        _npcSelectionBar = npcSelectionBar;
        _env = env;
        _resolver = resolver;
        _logGate = logGate;

        WigTint = new VM_WigHairTintPreview(settings, () => raceMenuDetector.State, PersistThrottled);
        WigTint.RenderInvalidated += OnWigTintRenderInvalidated;
        WigTint.DisposeWith(_disposables);

        // Seed the non-persistent popup override state from the persisted
        // defaults. Harmless for the persistent (Settings-tab) instance, which
        // reads settings directly via PersistAttireToggles.
        _localIncludeDefaultOutfit = settings.InternalMugshot.IncludeDefaultOutfit;
        _localIncludeHeadgear = settings.InternalMugshot.IncludeHeadgear;

        LoadSelectedNpcCommand = ReactiveCommand.CreateFromTask(LoadSelectedNpcAsync).DisposeWith(_disposables);
        ResetCommand = ReactiveCommand.Create(ResetSettingsToDefaults).DisposeWith(_disposables);
        ToggleAntlerSelectorCommand = ReactiveCommand.Create(() => { ShowAntlerSelector = !ShowAntlerSelector; })
            .DisposeWith(_disposables);
        ToggleWigSelectorCommand = ReactiveCommand.Create(() => { ShowWigSelector = !ShowWigSelector; })
            .DisposeWith(_disposables);
        ApplyAntlerRemedyCommand = ReactiveCommand.CreateFromTask<string>(ApplyAntlerRemedyAsync)
            .DisposeWith(_disposables);
        UndoAntlerRemedyCommand = ReactiveCommand.CreateFromTask(UndoAntlerRemedyAsync)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.AntlerRemedyWholeMod)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(AntlerRemedyThisNpc)))
            .DisposeWith(_disposables);

        // When the host UC's GL context is reset (WPF recreated the UC; see
        // UC_InternalMugshotPreview.GlControl_OnRender), the renderer drops all
        // GL IDs and the previously-loaded scene with them. Re-fire the last
        // load so the user sees their NPC instead of an empty viewport — they
        // shouldn't need to click Reload after every tab switch.
        Viewer.GlContextReset += OnViewerGlContextReset;

        // Refresh the attire mesh-override warning surface once the scene commits:
        // ApplyMeshOverrides (fired right after a load) queues behind the in-flight
        // rebuild and only drains here, so this is when MeshOverrideWarnings first
        // reflects the real apply result.
        Viewer.SceneCommitted += OnViewerSceneCommitted;

        // ...and again on an override-only apply, which has no scene commit to
        // ride in on. ApplyMeshOverrides is a queue for interactive hosts (the
        // GL work has to wait for the render callback that owns our context), so
        // the warning surface can only be read once the renderer says it landed.
        Viewer.MeshOverridesApplied += OnViewerMeshOverridesApplied;

        // Push saved render-pipeline params into the lib viewer once so the
        // shared UC_CharacterViewerRenderPanel (bound to Viewer) shows the
        // user's persisted values from app start, not the lib defaults.
        SyncSettingsToViewer();

        // Mirror edits back: any WhenAnyValue tick on a render-pipeline
        // property writes through to _settings.InternalMugshot.* and asks
        // VM_Settings to throttled-save. Skip(1) so the initial value
        // emission doesn't spam saves before the user has touched anything.
        Viewer.WhenAnyValue(x => x.RenderMissingTextureAsWireframe).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.RenderMissingTextureAsWireframe = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.EnableToneMapping).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.EnableToneMapping = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.EnableShadows).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.EnableShadows = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.ExcludeHairShadowCaster).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.ExcludeHairShadowCaster = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.SoftenShadowEdges).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.SoftenShadowEdges = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.ShadowPcfRadius).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.ShadowPcfRadius = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.TightShadowFrustum).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.TightShadowFrustum = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.ShadowFrustumRadius).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.ShadowFrustumRadius = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.EnableAmbientOcclusion).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.EnableAmbientOcclusion = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.SsaoRadius).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.SsaoRadius = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.SsaoBias).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.SsaoBias = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.SsaoIntensity).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.SsaoIntensity = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.SsaoThickness).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.SsaoThickness = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.SsaoHairGap).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.SsaoHairGap = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.EnableEyeCatchlight).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.EnableEyeCatchlight = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.SubsurfaceStrength).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.SubsurfaceStrength = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.VignetteRadius).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.VignetteRadius = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.VignetteIntensity).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.VignetteIntensity = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.SkinSaturationBoost).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.SkinSaturationBoost = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.Exposure).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.Exposure = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.TonemapHairRelief).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.TonemapHairRelief = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.HairAlbedoCompensate).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.HairAlbedoCompensate = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.DaylightBoost).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.DaylightBoost = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.DaylightBoostIntensity).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.DaylightBoostIntensity = v; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.EnableBloom).Skip(1)
            .Subscribe(b => { _settings.InternalMugshot.EnableBloom = b; PersistThrottled(); }).DisposeWith(_disposables);
        Viewer.WhenAnyValue(x => x.BloomIntensity).Skip(1)
            .Subscribe(v => { _settings.InternalMugshot.BloomIntensity = v; PersistThrottled(); }).DisposeWith(_disposables);

        // RenderMissingTextureAsWireframe is consumed at mesh-upload time, so
        // the lib raises ReloadRequested when it changes. Re-load the current
        // NPC so the new wireframe-vs-cull decision applies to already-loaded
        // shapes. Hosts call their own load path here since the lib doesn't
        // know how to resolve scopes / mod settings.
        Viewer.ReloadRequested += OnViewerReloadRequested;
    }

    /// <summary>Pushes every persisted render-pipeline param from
    /// <c>_settings.InternalMugshot</c> into <see cref="Viewer"/>. Called once
    /// at construction (so the shared render panel binds to current values
    /// from the start) and again from VM_Settings.RefreshInternalFromModel
    /// after a Reset so the panel updates without reloading the UC.</summary>
    public void SyncSettingsToViewer()
    {
        var c = _settings.InternalMugshot;
        Viewer.RenderMissingTextureAsWireframe = c.RenderMissingTextureAsWireframe;
        Viewer.EnableToneMapping = c.EnableToneMapping;
        Viewer.EnableShadows = c.EnableShadows;
        Viewer.ExcludeHairShadowCaster = c.ExcludeHairShadowCaster;
        Viewer.SoftenShadowEdges = c.SoftenShadowEdges;
        Viewer.ShadowPcfRadius = c.ShadowPcfRadius;
        Viewer.TightShadowFrustum = c.TightShadowFrustum;
        Viewer.ShadowFrustumRadius = c.ShadowFrustumRadius;
        Viewer.EnableAmbientOcclusion = c.EnableAmbientOcclusion;
        Viewer.SsaoRadius = c.SsaoRadius;
        Viewer.SsaoBias = c.SsaoBias;
        Viewer.SsaoIntensity = c.SsaoIntensity;
        Viewer.SsaoThickness = c.SsaoThickness;
        Viewer.SsaoHairGap = c.SsaoHairGap;
        Viewer.EnableEyeCatchlight = c.EnableEyeCatchlight;
        Viewer.SubsurfaceStrength = c.SubsurfaceStrength;
        Viewer.VignetteRadius = c.VignetteRadius;
        Viewer.VignetteIntensity = c.VignetteIntensity;
        Viewer.SkinSaturationBoost = c.SkinSaturationBoost;
        Viewer.Exposure = c.Exposure;
        Viewer.TonemapHairRelief = c.TonemapHairRelief;
        Viewer.HairAlbedoCompensate = c.HairAlbedoCompensate;
        Viewer.DaylightBoost = c.DaylightBoost;
        Viewer.DaylightBoostIntensity = c.DaylightBoostIntensity;
        Viewer.EnableBloom = c.EnableBloom;
        Viewer.BloomIntensity = c.BloomIntensity;
        Viewer.BackgroundColor = System.Windows.Media.Color.FromRgb(
            c.BackgroundR, c.BackgroundG, c.BackgroundB);
    }

    /// <summary>Calls VM_Settings.RequestThrottledSave via Splat. Resolved
    /// lazily because VM_Settings -> VM_InternalMugshotPreview is already a
    /// dependency edge; resolving the reverse via the container instead of
    /// a constructor parameter keeps the cycle implicit.</summary>
    private void PersistThrottled()
    {
        var vmSettings = Locator.Current.GetService<VM_Settings>();
        vmSettings?.RequestThrottledSave();
    }

    /// <summary>Pushes the combined attire/headgear override set through the
    /// renderer's replace-on-reapply mesh channel (one call, full current set),
    /// then refreshes the warning surface. The apply is always deferred to a
    /// render callback — behind an in-flight load if there is one, otherwise to
    /// the next tick — so this refresh only reflects the PREVIOUS set. The real
    /// one happens on <c>MeshOverridesApplied</c> (and <c>SceneCommitted</c>
    /// after a load); this call just clears the surface promptly when the
    /// renderer isn't going to report anything.</summary>
    private void ApplyAttireOverrides(IReadOnlyList<MeshOverride> overrides)
    {
        Viewer.ApplyMeshOverrides(overrides);
        UpdateMeshOverrideWarning();
    }

    /// <summary>Mirrors <see cref="VM_CharacterViewer.MeshOverrideWarningDetails"/>
    /// onto the two warning surfaces (missing-asset icon vs the informational
    /// stale-physics-config icon). Called after each apply and on scene
    /// commit.</summary>
    private void UpdateMeshOverrideWarning()
    {
        var warnings = Viewer.MeshOverrideWarningDetails;
        var assetWarnings = new List<string>();
        var physicsNotices = new List<string>();
        if (warnings != null)
            foreach (var w in warnings)
                (w.Kind == MeshOverrideWarningKind.StalePhysicsConfig
                    ? physicsNotices : assetWarnings).Add(w.Message);

        // All mesh-override warnings are attire (outfit/headgear); the preview has
        // no base-NPC missing-asset surface, so everything routes to the outfit
        // badge. Unrenderable attire meshes and stale-physics links share one icon;
        // the tooltip enumerates each under its own heading.
        HasMissingAssets = false;
        MissingAssetNotificationText = string.Empty;

        if (assetWarnings.Count == 0 && physicsNotices.Count == 0)
        {
            HasMissingOutfitAssets = false;
            MissingOutfitAssetsText = string.Empty;
            return;
        }

        var sb = new System.Text.StringBuilder();
        if (assetWarnings.Count > 0)
        {
            sb.Append("Some attire/headgear preview meshes couldn't be rendered correctly ")
              .Append("(mesh not found, missing skinning bones, or an incompatible/absent skeleton):")
              .Append(Environment.NewLine).Append(" - ")
              .Append(string.Join(Environment.NewLine + " - ", assetWarnings));
        }
        if (physicsNotices.Count > 0)
        {
            if (assetWarnings.Count > 0) sb.Append(Environment.NewLine).Append(Environment.NewLine);
            sb.Append("An attire mesh references an SMP/HDT physics config that doesn't exist ")
              .Append("(a stale link inside the mod). The preview is rendered correctly; ")
              .Append("in game the piece's physics likely won't load:")
              .Append(Environment.NewLine).Append(" - ")
              .Append(string.Join(Environment.NewLine + " - ", physicsNotices));
        }

        HasMissingOutfitAssets = true;
        MissingOutfitAssetsText = sb.ToString();
    }

    /// <summary>Mirrors the renderer's post-apply warning set onto this VM's
    /// badges. Marshalled because the event is raised from the render callback.</summary>
    private void OnViewerMeshOverridesApplied()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(new Action(UpdateMeshOverrideWarning));
        else
            UpdateMeshOverrideWarning();
    }

    private void OnViewerSceneCommitted()
    {
        // Snapshot the session generation on the event (render) thread; the
        // dispatched close is a no-op if a newer load has begun a new session
        // by the time it runs.
        int captureGeneration = _renderLogCaptureGeneration;
        void Handle()
        {
            UpdateMeshOverrideWarning();
            // The commit that follows a load is when the queued attire
            // overrides have drained (mesh build, AlternateTextures matching,
            // texture loads) — the render-log session can close now that the
            // full apply trace has been captured.
            EndRenderLogSession(captureGeneration);
        }
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(new Action(Handle));
        else
            Handle();
    }

    /// <summary>Re-applies the attire/headgear overrides after a toggle flip.
    /// Goes through the load path so the new toggle state is picked up by
    /// <c>LoadAsync</c>'s attire resolve. Note the reload itself usually
    /// short-circuits inside the renderer — same NPC, same identity, no head
    /// override — so what actually changes the scene is the
    /// <c>ApplyMeshOverrides</c> call that follows.
    ///
    /// <para>That apply does GL work and must not run here: it would land in
    /// whichever preview popup's context was current on the UI thread, which is
    /// the sibling's as often as ours. CV.R 2.7.0 makes the call a queue for
    /// interactive hosts and drains it on the render callback, so this method
    /// deliberately does NOT force a rebuild to get the queueing behaviour (the
    /// antler / wig designation paths call ForceRebuildNextLoad because their
    /// change is applied at mesh-install time, which is a different reason).</para></summary>
    private async void ReapplyAttireAfterToggle()
    {
        try { await ReloadCurrentAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                "VM_InternalMugshotPreview: attire re-apply after toggle failed: " + ex.Message);
        }
    }

    /// <summary>Reloads the current NPC through the same scope it was last loaded
    /// with (explicit per-tile mod, else the active selection).</summary>
    private Task ReloadCurrentAsync()
    {
        if (CurrentNpcFormKey.IsNull) return Task.CompletedTask;
        return _lastExplicitModSetting != null
            ? LoadAsync(CurrentNpcFormKey, _lastExplicitModSetting, _lastExplicitTargetNpcFormKey)
            : LoadAsync(CurrentNpcFormKey);
    }

    private async void OnViewerReloadRequested()
    {
        if (CurrentNpcFormKey.IsNull) return;
        try
        {
            if (_lastExplicitModSetting != null)
                await LoadAsync(CurrentNpcFormKey, _lastExplicitModSetting, _lastExplicitTargetNpcFormKey).ConfigureAwait(false);
            else
                await LoadAsync(CurrentNpcFormKey).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                "VM_InternalMugshotPreview: re-load after ReloadRequested failed: " + ex.Message);
        }
    }

    private async void OnViewerGlContextReset()
    {
        if (CurrentNpcFormKey.IsNull) return;
        try
        {
            // If the last load came through the per-tile popup path, re-fire
            // with the same ModSetting; otherwise fall back to active-selection
            // resolution. Without this branch, the popup would silently switch
            // to the user's globally-selected mod after a context reset.
            if (_lastExplicitModSetting != null)
            {
                await LoadAsync(CurrentNpcFormKey, _lastExplicitModSetting, _lastExplicitTargetNpcFormKey).ConfigureAwait(false);
            }
            else
            {
                await LoadAsync(CurrentNpcFormKey).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                "VM_InternalMugshotPreview: re-load after GlContextReset failed: " + ex.Message);
        }
    }

    /// <summary>Loads the NPC currently highlighted in the NPC list (if any).</summary>
    private async Task LoadSelectedNpcAsync()
    {
        var fk = _npcSelectionBar.Value?.SelectedNpc?.NpcFormKey ?? _settings.LastSelectedNpcFormKey;
        if (fk.IsNull)
        {
            StatusText = "No NPC selected — pick one from the NPCs tab first.";
            return;
        }
        await LoadAsync(fk);
    }

    public async Task LoadAsync(FormKey formKey)
    {
        if (formKey.IsNull) return;
        if (_env.LinkCache == null)
        {
            StatusText = "Environment not ready yet.";
            return;
        }

        _lastExplicitModSetting = null;
        _lastExplicitTargetNpcFormKey = null;
        BeginRenderLogSession(formKey, modName: "ActiveSelection");
        try
        {
            StatusText = $"Loading {formKey}…";
            // Strict per-mod asset-resolution chain (vanilla + active mod's
            // CorrespondingFolderPaths/ModKeys). The VM snapshots this
            // property at LoadAsync entry and clears it after SceneCommitted
            // so per-load state can't leak into the next load.
            // AdditionalScopes (1.2.0+) supersedes AdditionalDataFolders.
            Viewer.AdditionalScopes = _resolver.BuildResolutionScopesForActiveSelection(formKey);
            ApplyAdvancedResolutionToggles();
            // Resolve mesh paths EXPLICITLY and feed the path-accepting LoadAsync,
            // mirroring the per-tile overload below, instead of going through
            // LoadByIdentityAsync + the INpcMeshDataSource adapter. That identity
            // route memoizes ResolvedNpcMeshPaths in the rendering tier keyed on
            // (FormKey, LinkCache token) — but ResolveForActiveSelection depends on
            // the user's CURRENT appearance selection, which can change without an
            // environment rebuild, so the memo served the PREVIOUS selection's
            // record resolution (head parts / worn armor / TXST) after a switch.
            // Resolution is a cheap record walk; skipping the memo is correct.
            WigTint.Clear(); // the hair colour toggle belongs to the per-tile popup
            var paths = _resolver.ResolveForActiveSelection(formKey);
            if (paths == null)
            {
                StatusText = $"Could not resolve mesh paths for {formKey}";
                return;
            }

            var identity = new NpcIdentity(formKey.ToString(), formKey.ToString());
            await Viewer.LoadAsync(identity, paths);

            CurrentNpcFormKey = formKey;
            CurrentNpcDisplayLabel = formKey.ToString();
            StatusText = $"Loaded {formKey}";

            // Attire / headgear (Include Default Outfit / Include headgear). Scoped
            // to the user's active appearance selection, matching the mesh load.
            // "Show This Mod's Outfit" is a 3D-popup feature (explicit-mod path below);
            // this Settings-tab preview hides its attire overlay, so it isn't offered here.
            var attire = _resolver.ResolveAttireMeshOverridesForActiveSelection(
                formKey, IncludeDefaultOutfit, IncludeHeadgear, out var outfitDisplay);
            ApplyAttireOverrides(attire);
            SetModOutfitState(null);
            ApplyOutfitNotice(outfitDisplay);
            SetAntlerRemovalNotice(_resolver.AntlerRemovalAppliesForActiveSelection(formKey));
            var selectedMod = _resolver.GetSelectedModSetting(formKey, out var selectedSource);
            UpdateAntlerRemedy(selectedSource, selectedMod, formKey);
            SetWigNotPersistedNotice(_resolver.WigNotPersistedAppliesForActiveSelection(formKey));
            ClearAntlerSelector(); // no explicit mod scope on the active-selection path
            ClearWigSelector();

            PreviewLoaded?.Invoke();
        }
        catch (Exception ex)
        {
            StatusText = $"Load failed: {ex.Message}";
            System.Diagnostics.Debug.WriteLine("VM_InternalMugshotPreview: " + ExceptionLogger.GetExceptionStack(ex));
            // A failed load may never reach SceneCommitted — close the session
            // here so the log gate isn't left forced-on indefinitely.
            EndRenderLogSession(_renderLogCaptureGeneration);
        }
    }

    /// <summary>
    /// Loads <paramref name="formKey"/> rendered through the explicit
    /// <paramref name="modSetting"/>'s plugins + folders rather than the
    /// user's globally-selected appearance mod. Used by the per-tile
    /// "Show 3D Preview" popup so each mugshot tile renders the appearance
    /// owned by its own source mod, regardless of the user's active
    /// selection. Bypasses the <see cref="INpcMeshDataSource"/> adapter
    /// (which reads from the consistency provider) by resolving paths +
    /// scopes directly via <see cref="NpcMeshResolver"/> and feeding them
    /// into the underlying viewer's path-accepting <c>LoadAsync</c>.
    /// </summary>
    public async Task LoadAsync(FormKey formKey, ModSetting? modSetting, FormKey? targetNpcFormKey = null)
    {
        if (formKey.IsNull) return;
        if (_env.LinkCache == null)
        {
            StatusText = "Environment not ready yet.";
            return;
        }

        _lastExplicitModSetting = modSetting;
        _lastExplicitTargetNpcFormKey = targetNpcFormKey;
        BeginRenderLogSession(formKey, modSetting?.DisplayName ?? "Unscoped");
        try
        {
            StatusText = $"Loading {formKey}…";
            // formKey (the appearance source) is what the mugshot tile passes, so
            // the popup gets the same origin scope its tile had. Without it this
            // path resolved against vanilla + the tile's mod only.
            Viewer.AdditionalScopes = _resolver.BuildResolutionScopes(modSetting, formKey);
            ApplyAdvancedResolutionToggles();
            // Before the meshes are resolved: while the hair colour toggle is offered, the wig is
            // drawn as the toggle's mode would bake it, not as the mugshot setting says.
            LoadWigTintState(formKey, modSetting, targetNpcFormKey);
            var paths = _resolver.Resolve(formKey, modSetting, WigTint.RenderTintOverride, targetNpcFormKey);
            _lastResolvedPaths = paths;
            _lastResolvedPathsNpc = formKey;
            if (paths == null)
            {
                StatusText = $"Could not resolve mesh paths for {formKey}";
                return;
            }

            var identity = new NpcIdentity(formKey.ToString(), formKey.ToString());
            await Viewer.LoadAsync(identity, paths);

            CurrentNpcFormKey = formKey;
            CurrentNpcDisplayLabel = formKey.ToString();
            StatusText = $"Loaded {formKey}";

            // Attire / headgear (Include Default Outfit / Include headgear),
            // resolved through this tile's explicit mod scope. targetNpcFormKey
            // (the patch target; differs from formKey for guest appearances)
            // keys the runtime-distribution simulation.
            var attire = _resolver.ResolveAttireMeshOverrides(
                formKey, modSetting, IncludeDefaultOutfit, IncludeHeadgear,
                targetNpcFormKey, out var outfitDisplay, showModOutfit: ShowModOutfit);
            ApplyAttireOverrides(attire);
            SetModOutfitState(_resolver.CompareModOutfit(formKey, modSetting, targetNpcFormKey));
            ApplyOutfitNotice(outfitDisplay);
            SetAntlerRemovalNotice(_resolver.AntlerRemovalApplies(formKey, modSetting));
            UpdateAntlerRemedy(formKey, modSetting, targetNpcFormKey ?? formKey);
            SetWigNotPersistedNotice(_resolver.WigNotPersistedApplies(formKey, modSetting, targetNpcFormKey));
            PopulateAntlerSelector(modSetting, formKey);
            PopulateWigSelector(modSetting, formKey);

            PreviewLoaded?.Invoke();
        }
        catch (Exception ex)
        {
            StatusText = $"Load failed: {ex.Message}";
            System.Diagnostics.Debug.WriteLine("VM_InternalMugshotPreview: " + ExceptionLogger.GetExceptionStack(ex));
            // A failed load may never reach SceneCommitted — close the session
            // here so the log gate isn't left forced-on indefinitely.
            EndRenderLogSession(_renderLogCaptureGeneration);
        }
    }

    /// <summary>
    /// Decides whether the converted-wig hair colour toggle is offered for this load and hands
    /// the toggle what Auto needs. Offered when all of these hold:
    /// <list type="number">
    /// <item>the wig mode that applies to the NPC being patched is Convert To Head Parts
    /// (<c>Settings.GetEffectiveWigModeForNpc</c>, asked of the NPC's winning record);</item>
    /// <item>the appearance has an effective wig (<see cref="Settings.GetEffectiveNpcWigSources"/>);</item>
    /// <item>the one wig the converter would take is found
    /// (<see cref="NpcMeshResolver.ResolveWigTintCarrier"/>), and its mesh, when it could be read,
    /// has a HairTint shape.</item>
    /// </list>
    /// A failure to work any of this out hides the toggle; the preview then loads as before.
    /// </summary>
    private void LoadWigTintState(FormKey formKey, ModSetting? modSetting, FormKey? targetNpcFormKey)
    {
        try
        {
            var target = targetNpcFormKey ?? formKey;
            if (modSetting == null || _env.LinkCache is not { } linkCache)
            {
                WigTint.Clear();
                return;
            }

            // The mode of the NPC being patched, with a stored answer only while its conflict
            // exists (N6 gap c: a stale "convert" no longer offers the toggle).
            linkCache.TryResolve<Mutagen.Bethesda.Skyrim.INpcGetter>(target, out var winningRecord);
            bool converts = _resolver.GetEffectiveWigModeForNpc(target, formKey, modSetting, winningRecord) ==
                            WigHandlingMode.ConvertToHeadParts;
            bool hasWig = converts && _settings.GetEffectiveNpcWigSources(modSetting, formKey).Count > 0;
            var carrier = hasWig ? _resolver.ResolveWigTintCarrier(formKey, modSetting) : null;

            WigTint.Load(modSetting, target,
                WigHairTintPreviewRules.IsEligible(converts, hasWig, carrier != null, carrier?.HasHairTintShape),
                carrier?.ArmorSlotMask ?? 0, carrier?.AddonSlotMask ?? 0);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("VM_InternalMugshotPreview: wig hair colour state failed: " + ex.Message);
            WigTint.Clear();
        }
    }

    /// <summary>The meshes last resolved for the loaded NPC; their record hair color is what an
    /// in-place recolor needs (<see cref="OnWigTintRenderInvalidated"/>).</summary>
    private ResolvedNpcMeshPaths? _lastResolvedPaths;
    private FormKey _lastResolvedPathsNpc = FormKey.Null;

    /// <summary>The hair colour toggle was flipped. Only the worn wigs' tint depends on it, so the
    /// loaded scene is recolored in place (the same tint a full load would give, see
    /// <c>NpcMeshResolver.WornHairSlotTintFor</c>). Only when the viewer has no settled scene to
    /// recolor is the NPC drawn again, with a forced rebuild because the tint is applied when the
    /// meshes are installed.</summary>
    private async void OnWigTintRenderInvalidated()
    {
        if (CurrentNpcFormKey.IsNull) return;
        // The paths must be the shown NPC's: a load that resolved but then failed leaves the
        // previous NPC on screen.
        if (_lastResolvedPaths != null && _lastResolvedPathsNpc == CurrentNpcFormKey &&
            Viewer.SetWornHairSlotTint(_resolver.WornHairSlotTintFor(WigTint.RenderTintOverride,
                _lastResolvedPaths.HairColorRgb)))
        {
            return;
        }
        Viewer.ForceRebuildNextLoad();
        try { await ReloadCurrentAsync(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("VM_InternalMugshotPreview: wig hair colour reload failed: " + ex.Message);
        }
    }

    /// <summary>Applies the outfit-conflict banner + provenance line from an
    /// effective-outfit resolution. Warnings (Include Outfit overridden /
    /// NPC2's SkyPatcher ini losing) drive the banner; a conflict-free
    /// runtime-distributed outfit only annotates <see cref="StatusText"/> so
    /// the user can still see why the preview wears what it wears.</summary>
    private void ApplyOutfitNotice(BackEnd.OutfitDistribution.OutfitDisplayResult outfitDisplay)
    {
        if (!string.IsNullOrEmpty(outfitDisplay.WarningText))
        {
            var sb = new StringBuilder(outfitDisplay.WarningText);
            foreach (var approx in outfitDisplay.Approximations)
            {
                sb.Append("\nNote: approximated — ").Append(approx);
            }
            OutfitNoticeText = sb.ToString();
            HasOutfitNotice = true;
        }
        else
        {
            OutfitNoticeText = string.Empty;
            HasOutfitNotice = false;
            if (!string.IsNullOrEmpty(outfitDisplay.SourceDetail))
            {
                StatusText += $" — outfit via {outfitDisplay.SourceDetail}";
            }
        }
    }

    /// <summary>Sets the antler-removal banner from the resolver's per-NPC check
    /// (antler mode Remove + this NPC actually carries a strippable antler). The
    /// preview already hides the antler; this explains the absence.</summary>
    private void SetAntlerRemovalNotice(bool applies)
    {
        HasAntlerRemovalNotice = applies;
        AntlerRemovalNoticeText = applies
            ? "Antlers are removed from this NPC in the patched output (this mod's Antler Handling Mode is "
              + "Remove) and are hidden here to match."
            : string.Empty;
    }

    private void SetAntlerLostNotice(string notice)
    {
        HasAntlerLostNotice = notice.Length > 0;
        AntlerLostNoticeText = notice;
    }

    /// <summary>Refreshes the antler-lost banner, its Remedy row and the applied-remedy banner
    /// for the loaded selection, and remembers that selection for the Remedy buttons.</summary>
    private void UpdateAntlerRemedy(FormKey sourceFormKey, ModSetting? modSetting, FormKey targetNpcFormKey)
    {
        _antlerRemedyMod = modSetting;
        _antlerRemedySource = sourceFormKey;
        _antlerRemedyTarget = targetNpcFormKey;
        SetAntlerLostNotice(_resolver.AntlerRuntimeLossNotice(sourceFormKey, modSetting, targetNpcFormKey));
        AntlerRemedyAppliedText = _resolver.AntlerRemedyAppliedNotice(sourceFormKey, modSetting, targetNpcFormKey);
        HasAntlerRemedyApplied = AntlerRemedyAppliedText.Length > 0;
        CanApplyAntlerRemedy = _settings.WigHandlingActiveForOutputMode;
    }

    /// <summary>
    /// A Remedy button: "Convert" or "Skin". This NPC stores a
    /// <see cref="RuntimeOutfitAntlerChoice"/> for the patch target (acted on while the loss
    /// lasts); Whole Mod sets the mod's Antler Handling Mode, through its row in the Mods list so
    /// the dropdown and the next save agree, and on the ModSetting this preview holds so the
    /// reload shows it at once.
    /// </summary>
    private async Task ApplyAntlerRemedyAsync(string kind)
    {
        var mod = _antlerRemedyMod;
        if (mod == null || _antlerRemedyTarget.IsNull || !_settings.WigHandlingActiveForOutputMode) return;
        bool convert = string.Equals(kind, "Convert", StringComparison.OrdinalIgnoreCase);

        if (AntlerRemedyWholeMod)
        {
            var mode = convert ? AntlerHandlingMode.ConvertToHeadParts : AntlerHandlingMode.ForwardToSkin;
            var modRow = Locator.Current.GetService<VM_Mods>()?.AllModSettings
                .FirstOrDefault(m => string.Equals(m.DisplayName, mod.DisplayName, StringComparison.Ordinal));
            if (modRow != null) modRow.OverrideAntlerHandlingMode = mode;
            mod.ModAntlerHandlingMode = mode;
            foreach (var persisted in _settings.ModSettings.Where(m =>
                         string.Equals(m.DisplayName, mod.DisplayName, StringComparison.Ordinal)))
            {
                persisted.ModAntlerHandlingMode = mode;
            }
        }
        else
        {
            var choice = convert ? RuntimeOutfitAntlerChoice.ConvertToHeadParts : RuntimeOutfitAntlerChoice.ForwardToSkin;
            var coordinator = Locator.Current.GetService<WigHeadgearChoiceCoordinator>();
            if (coordinator != null)
            {
                if (!coordinator.RememberRuntimeOutfitAntler(_antlerRemedyTarget, choice))
                {
                    StatusText = "A patch run is in progress; try the remedy again when it ends.";
                    return;
                }
            }
            else
            {
                _settings.SetRuntimeOutfitAntlerChoice(_antlerRemedyTarget, choice);
            }
        }
        PersistThrottled();
        await ReloadAfterAntlerRemedyAsync();
    }

    /// <summary>Forgets the This NPC remedy stored for the loaded patch target.</summary>
    private async Task UndoAntlerRemedyAsync()
    {
        if (_antlerRemedyTarget.IsNull) return;
        var coordinator = Locator.Current.GetService<WigHeadgearChoiceCoordinator>();
        if (coordinator != null)
        {
            if (!coordinator.ForgetRuntimeOutfitAntler(_antlerRemedyTarget))
            {
                StatusText = "A patch run is in progress; undo the remedy when it ends.";
                return;
            }
        }
        else
        {
            _settings.RemoveRuntimeOutfitAntlerChoices(new[] { _antlerRemedyTarget });
        }
        PersistThrottled();
        await ReloadAfterAntlerRemedyAsync();
    }

    private async Task ReloadAfterAntlerRemedyAsync()
    {
        try { await ReloadCurrentAsync(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("VM_InternalMugshotPreview: antler remedy reload failed: " + ex.Message);
        }
    }

    /// <summary>Offers the "Show This Mod's Outfit" toggle when the mod's outfit differs
    /// from the in-game one, and shows the explanatory badge while it is displayed.</summary>
    private void SetModOutfitState(BackEnd.OutfitDistribution.ModOutfitComparison? comparison)
    {
        IsModOutfitToggleAvailable = comparison != null && IncludeDefaultOutfit;
        HasModOutfitNotice = IsModOutfitToggleAvailable && ShowModOutfit;
        ModOutfitNoticeText = HasModOutfitNotice ? comparison!.InGameDescription : string.Empty;
    }

    /// <summary>Applies the "wig won't be in your output" banner. The headline is
    /// the visible text; the fix advice rides in the tooltip so the banner stays
    /// one line over the render.</summary>
    private void SetWigNotPersistedNotice(WigPersistenceResult persistence)
    {
        HasWigNotPersistedNotice = persistence.AnyDropped;
        WigNotPersistedNoticeText = persistence.AnyDropped ? persistence.Headline : string.Empty;
        WigNotPersistedNoticeTooltip = persistence.AnyDropped
            ? persistence.Headline + "\n\n" + persistence.FixAdvice
            : string.Empty;
    }

    /// <summary>Rebuilds the antler head-part selector list for the loaded NPC
    /// (explicit-mod / popup path only). Skipped during a designation-triggered
    /// reload so the list the user is interacting with isn't rebuilt underneath
    /// them.</summary>
    private void PopulateAntlerSelector(ModSetting? modSetting, FormKey formKey)
    {
        if (_suppressAntlerRepopulate) return;
        ClearAntlerSelectorItems();
        _antlerSelectorModSetting = modSetting;
        _antlerSelectorNpcFormKey = formKey;
        if (modSetting == null)
        {
            IsAntlerSelectorAvailable = false;
            ShowAntlerSelector = false;
            return;
        }

        foreach (var g in _resolver.GetAntlerHeadPartCandidates(formKey, modSetting))
        {
            var group = new VM_AntlerHeadPartGroup(g);
            group.DesignationsChanged += OnGroupDesignationsChanged;
            group.HoverChanged += OnCandidateHoverChanged;
            foreach (var shape in group.ExtraShapes)
                shape.HoverChanged += OnCandidateHoverChanged;
            AntlerHeadPartCandidates.Add(group);
        }
        IsAntlerSelectorAvailable = AntlerHeadPartCandidates.Count > 0;
        if (!IsAntlerSelectorAvailable) ShowAntlerSelector = false;
    }

    private void ClearAntlerSelector()
    {
        ClearAntlerSelectorItems();
        _antlerSelectorModSetting = null;
        IsAntlerSelectorAvailable = false;
        ShowAntlerSelector = false;
    }

    private void ClearAntlerSelectorItems()
    {
        foreach (var group in AntlerHeadPartCandidates)
        {
            group.DesignationsChanged -= OnGroupDesignationsChanged;
            group.HoverChanged -= OnCandidateHoverChanged;
            foreach (var shape in group.ExtraShapes)
                shape.HoverChanged -= OnCandidateHoverChanged;
            group.Detach();
        }
        AntlerHeadPartCandidates.Clear();
    }

    /// <summary>Row hover → glow-highlight the matching baked head shape(s) in the
    /// viewport (cleared on leave). A parent-group row highlights the whole head
    /// part; a shape row highlights just that shape.</summary>
    private void OnCandidateHoverChanged(IAntlerHoverTarget target, bool entered)
    {
        try { Viewer.SetHighlightedShapeNames(entered ? target.ShapeNames : null); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("VM_InternalMugshotPreview: antler highlight failed: " + ex.Message);
        }
    }

    /// <summary>A designation change within a head-part group (the parent
    /// whole-head-part toggle or an ExtraPart child toggle) → re-sync the manual
    /// designations (persisted on Settings, keyed by EditorID: the head part's own
    /// EditorID for whole removal, each ExtraPart's for a single shape), make the
    /// mod's Antler Handling dropdown appear, and reload once so the hides / notice
    /// update.</summary>
    private async void OnGroupDesignationsChanged(VM_AntlerHeadPartGroup group)
    {
        var mod = _antlerSelectorModSetting;
        if (mod == null) return;
        string modName = mod.DisplayName;

        // Parent = "remove whole head part", keyed on the head part's own EditorID.
        if (group.CanToggle && !string.IsNullOrEmpty(group.MainShapeName))
        {
            if (group.IsMainDesignated)
                _settings.AddManualAntlerHeadPart(group.MainShapeName, modName, _antlerSelectorNpcFormKey);
            else
                _settings.RemoveManualAntlerHeadPart(group.MainShapeName, modName, _antlerSelectorNpcFormKey);
        }

        // ExtraPart children, keyed on each ExtraPart's EditorID.
        foreach (var shape in group.ExtraShapes)
        {
            if (!shape.CanToggle || string.IsNullOrEmpty(shape.ShapeName)) continue; // auto shapes owned by the scan
            if (shape.IsDesignated)
                _settings.AddManualAntlerHeadPart(shape.ShapeName, modName, _antlerSelectorNpcFormKey);
            else
                _settings.RemoveManualAntlerHeadPart(shape.ShapeName, modName, _antlerSelectorNpcFormKey);
        }
        PersistThrottled();

        // A manual-only mod needs its Antler Handling dropdown to appear so the
        // user can set Remove.
        Locator.Current.GetService<VM_Mods>()?.RefreshModSettingAntlerState(modName);

        // Reload so HideHeadShapeNames (hide) + the removal notice reflect it,
        // without rebuilding the list the user is clicking in. HideHeadShapeNames
        // is applied at mesh-install time, so the SAME-NPC reload must force a
        // full rebuild (the same-identity short-circuit would otherwise skip it,
        // leaving the shape visible until a close+reopen). Clear the lingering
        // hover glow first — the rebuilt scene has fresh meshes.
        try { Viewer.SetHighlightedShapeNames(null); } catch { /* best-effort */ }
        Viewer.ForceRebuildNextLoad();
        _suppressAntlerRepopulate = true;
        try { await ReloadCurrentAsync(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("VM_InternalMugshotPreview: antler designation reload failed: " + ex.Message);
        }
        finally { _suppressAntlerRepopulate = false; }
    }

    /// <summary>Rebuilds the skin-carried-wig selector list for the loaded NPC
    /// (explicit-mod / popup path only). Skipped during a designation-triggered
    /// reload so the list the user is interacting with isn't rebuilt underneath
    /// them.</summary>
    private void PopulateWigSelector(ModSetting? modSetting, FormKey formKey)
    {
        if (_suppressWigRepopulate) return;
        ClearWigSelectorItems();
        _wigSelectorModSetting = modSetting;
        _wigSelectorNpcFormKey = formKey;
        if (modSetting == null)
        {
            IsWigSelectorAvailable = false;
            ShowWigSelector = false;
            return;
        }

        foreach (var c in _resolver.GetWigArmatureCandidates(formKey, modSetting))
        {
            var row = new VM_WigArmatureCandidate(c);
            row.UserToggled += OnWigCandidateToggled;
            row.HoverChanged += OnCandidateHoverChanged;
            WigArmatureCandidates.Add(row);
        }
        IsWigSelectorAvailable = WigArmatureCandidates.Count > 0;
        if (!IsWigSelectorAvailable) ShowWigSelector = false;
    }

    private void ClearWigSelector()
    {
        ClearWigSelectorItems();
        _wigSelectorModSetting = null;
        IsWigSelectorAvailable = false;
        ShowWigSelector = false;
    }

    private void ClearWigSelectorItems()
    {
        foreach (var row in WigArmatureCandidates)
        {
            row.UserToggled -= OnWigCandidateToggled;
            row.HoverChanged -= OnCandidateHoverChanged;
        }
        WigArmatureCandidates.Clear();
    }

    /// <summary>A wig-row toggle → persist the designation in the right
    /// direction (auto-detected rows toggle the "is NOT a wig" veto list;
    /// undetected rows toggle the positive list), make the mod's Wig Handling
    /// dropdown appear, and reload once so the facegen-hair hide parity
    /// reflects the new effective wig set.</summary>
    private async void OnWigCandidateToggled(VM_WigArmatureCandidate row)
    {
        var mod = _wigSelectorModSetting;
        if (mod == null || string.IsNullOrEmpty(row.EditorId)) return;
        string modName = mod.DisplayName;

        if (row.IsAutoDetected)
        {
            // Scan says wig: unchecking records a veto, re-checking clears it.
            if (row.IsChecked)
                _settings.RemoveManualWigArmature(row.EditorId, modName, _wigSelectorNpcFormKey, isWig: false);
            else
                _settings.AddManualWigArmature(row.EditorId, modName, _wigSelectorNpcFormKey, isWig: false);
        }
        else
        {
            // Scan missed it: checking promotes, unchecking withdraws.
            if (row.IsChecked)
                _settings.AddManualWigArmature(row.EditorId, modName, _wigSelectorNpcFormKey, isWig: true);
            else
                _settings.RemoveManualWigArmature(row.EditorId, modName, _wigSelectorNpcFormKey, isWig: true);
        }
        PersistThrottled();

        // A manual-only mod needs its Wig Handling dropdown to appear so the
        // user can pick ConvertToHeadParts.
        Locator.Current.GetService<VM_Mods>()?.RefreshModSettingWigState(modName);

        // Reload so the facegen-hair hide (ConvertToHeadParts parity) reflects
        // the new effective set; the hide applies at mesh-install time so the
        // same-NPC reload must force a full rebuild.
        try { Viewer.SetHighlightedShapeNames(null); } catch { /* best-effort */ }
        Viewer.ForceRebuildNextLoad();
        _suppressWigRepopulate = true;
        try { await ReloadCurrentAsync(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("VM_InternalMugshotPreview: wig designation reload failed: " + ex.Message);
        }
        finally { _suppressWigRepopulate = false; }
    }

    /// <summary>Begins a render-log session for one preview load: closes any
    /// prior session, then opens the capture via
    /// <see cref="MaybeStartRenderLogCapture"/>. Ended by the SceneCommitted
    /// that follows the load (<see cref="OnViewerSceneCommitted"/>), by the
    /// load's catch block, by the next load, or by <see cref="Dispose"/> —
    /// NOT by LoadAsync returning, because the renderer applies the scene and
    /// the attire overrides on a later render tick and the capture must span
    /// that work to document outfit asset resolution.</summary>
    private void BeginRenderLogSession(FormKey formKey, string modName)
    {
        _renderLogCaptureScope?.Dispose();
        _renderLogCaptureGeneration++;
        _renderLogCaptureScope = MaybeStartRenderLogCapture(formKey, modName);
    }

    /// <summary>Closes the active render-log session if
    /// <paramref name="generation"/> still identifies it; a stale generation
    /// (a newer load already began its own session) is a no-op. Always called
    /// on the UI thread (LoadAsync flow or dispatched from SceneCommitted), so
    /// no locking is needed.</summary>
    private void EndRenderLogSession(int generation)
    {
        if (generation != _renderLogCaptureGeneration) return;
        var scope = _renderLogCaptureScope;
        _renderLogCaptureScope = null;
        scope?.Dispose();
    }

    /// <summary>If <see cref="InternalMugshotSettings.LogRenderLogic"/> is on,
    /// opens a per-render capture session writing to
    /// <c>&lt;ExeDir&gt;\RenderLogs\&lt;modName&gt;_&lt;NpcLabel&gt;_Preview.txt</c> and forces the
    /// shared <see cref="RenderLogGate.Verbose"/> flag on for the
    /// session's duration. Disposing the returned scope flushes the file and
    /// restores the prior verbose state. When the toggle is off, returns a
    /// no-op disposable. Lifecycle is owned by
    /// <see cref="BeginRenderLogSession"/>/<see cref="EndRenderLogSession"/>.</summary>
    private IDisposable MaybeStartRenderLogCapture(FormKey formKey, string modName)
    {
        if (!_settings.InternalMugshot.LogRenderLogic) return EmptyDisposable.Instance;

        // Sanitize all fields — FormKey.ToString() is "xxxxxxxx:Plugin.esp",
        // the colon is illegal in Windows filenames; mod display names and
        // NPC display names can legitimately contain slashes / colons too.
        string npcLabel = _npcSelectionBar.Value?.AllNpcs.FirstOrDefault(n => n.NpcFormKey.Equals(formKey))?.DisplayName
                          ?? formKey.ToString();
        string safeModName = SanitizeForFileName(modName);
        string safeNpcLabel = SanitizeForFileName(npcLabel);
        string folder = Path.Combine(AppContext.BaseDirectory, "RenderLogs");
        // "_Preview" suffix mirrors the offscreen mugshot path's "_Mugshot"
        // suffix so the two render paths' files for the same NPC sort next to
        // each other and are easy to diff when debugging tile-vs-preview
        // discrepancies.
        string filePath = Path.Combine(folder, $"{safeModName}_{safeNpcLabel}_Preview.txt");

        bool prevVerbose = _logGate.Verbose;
        _logGate.Verbose = true;
        var capture = RenderLogCapture.BeginCapture(filePath,
            $"NPC2 Preview Render Log — Mod=[{modName}] NPC=[{formKey}]");

        return new ActionDisposable(() =>
        {
            try { capture.Dispose(); }
            finally { _logGate.Verbose = prevVerbose; }
        });
    }

    private static string SanitizeForFileName(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "_";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
        }
        return new string(chars);
    }

    private sealed class ActionDisposable : IDisposable
    {
        private Action? _action;
        public ActionDisposable(Action action) { _action = action; }
        public void Dispose() { var a = _action; _action = null; a?.Invoke(); }
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    /// <summary>Pushes the user's current advanced asset-resolution toggles
    /// onto the underlying viewer VM so the next render sees them. Pulled
    /// out so both <see cref="LoadAsync(FormKey)"/> overloads stay
    /// in sync.</summary>
    private void ApplyAdvancedResolutionToggles()
    {
        // Asset-resolution toggles: still pushed at LoadAsync entry because
        // they only matter when the resolver runs. Render-pipeline params
        // are kept in sync continuously by the bridge subscriptions in the
        // constructor (lib UC -> Viewer -> _settings.InternalMugshot.*),
        // so they don't need to be re-pushed here.
        Viewer.VanillaLooseOverridesBsa = _settings.InternalMugshot.VanillaLooseOverridesBsa;
        Viewer.VanillaLooseOverridesModLoose = _settings.InternalMugshot.VanillaLooseOverridesModLoose;
        // Engine-order resolution (CV.R 2.8.0+): always on for NPC2 renders —
        // the preview simulates what the game will resolve after patching, so
        // out-of-scope assets fall back to enabled load-order archives instead
        // of rendering as missing. Not user-toggleable by design.
        Viewer.AllowLoadOrderFallback = true;
    }

    private void ResetSettingsToDefaults()
    {
        var defaults = new InternalMugshotSettings();
        var current = _settings.InternalMugshot;
        // Preserve the user's persisted lighting presets — those aren't tunable
        // via the Reset button, only via the lighting dropdown's Save/Delete.
        defaults.UserLightingLayouts = current.UserLightingLayouts;
        defaults.UserLightingColorSchemes = current.UserLightingColorSchemes;
        _settings.InternalMugshot = defaults;
        StatusText = "Reset to defaults.";
        // The VM_Settings flat properties drive the underlying model; we also
        // need to push these defaults back into them for the UI to reflect.
        // The host VM_Settings owns those properties, so it watches a reset signal.
        ResetRequested?.Invoke();
    }

    /// <summary>Raised by the Reset button so the host VM_Settings can
    /// refresh its bound flat properties from the new InternalMugshotSettings.</summary>
    public event Action? ResetRequested;

    /// <summary>Raised while the user drags-to-rotate the model in Auto
    /// camera mode. Carries the new yaw/elevation. The host
    /// <c>VM_Settings</c> subscribes and forwards to its bound
    /// <c>InternalYaw</c>/<c>InternalPitch</c> properties so the Yaw and
    /// Pitch textboxes live-update during the drag (and the model gets
    /// written through via the existing WhenAnyValue subscription).</summary>
    public event Action<float, float>? AutoFramingYawPitchDragged;

    /// <summary>Invoked by <see cref="UC_InternalMugshotPreview"/> after each
    /// throttled refit during a drag. See <see cref="AutoFramingYawPitchDragged"/>.</summary>
    public void RaiseAutoFramingYawPitchDragged(float yaw, float pitch)
    {
        AutoFramingYawPitchDragged?.Invoke(yaw, pitch);
    }

    public void Dispose()
    {
        Viewer.GlContextReset -= OnViewerGlContextReset;
        Viewer.SceneCommitted -= OnViewerSceneCommitted;
        Viewer.MeshOverridesApplied -= OnViewerMeshOverridesApplied;
        ClearAntlerSelectorItems();
        _renderLogCaptureScope?.Dispose();
        _renderLogCaptureScope = null;
        _disposables.Dispose();
        Viewer.Dispose();
    }
}
