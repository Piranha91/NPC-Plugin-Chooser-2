using System;
using System.IO;
using System.Reactive;
using System.Windows; 
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Views; 
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Splat; 
using System.Collections.Generic; 
using System.Collections.ObjectModel; 
using System.Linq; 
using System.Diagnostics;
using System.Net.Http;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.View_Models;

[DebuggerDisplay("{NpcDisplayName}")]
public class VM_ModsMenuMugshot : ReactiveObject, IHasMugshotImage, IDisposable
{
    public delegate VM_ModsMenuMugshot Factory(
        string imagePath,
        FormKey npcFormKey,
        string npcDisplayName,
        VM_Mods parentVMMaster,
        bool isAmbiguousSource,
        List<ModKey> availableSourcePlugins,
        ModKey? currentSourcePlugin,
        VM_ModSetting parentVMModSetting,
        CancellationToken cancellationToken
    );

    private readonly VM_Mods _parentVMMaster;
    private readonly VM_ModSetting _parentVMModSetting;
    private readonly NpcConsistencyProvider _consistencyProvider;
    private readonly Settings _settings;
    private readonly VM_NpcSelectionBar _npcSelectionBar;
    private readonly FaceFinderClient _faceFinderClient;
    private readonly PortraitCreator _portraitCreator;
    private readonly InternalMugshotGenerator _internalMugshotGenerator;
    private readonly GeneratedMugshotTracker _tracker;
    private readonly FaceFinderCacheTracker _faceFinderTracker;
    private readonly MugshotStalenessChecker _stalenessChecker;
    private readonly ImagePacker _imagePacker;
    private readonly Func<VM_InternalMugshotPreview> _internalPreviewFactory;
    private readonly BackEnd.OutfitDistribution.OutfitDisplayResolver _outfitDisplayResolver;
    private readonly DataFolderAssetAttributor _dataFolderAttributor;
    private readonly CancellationToken _cancellationToken;
    private readonly CompositeDisposable _disposables = new();

    public string ImagePath { get; set; }
    public FormKey NpcFormKey { get; }
    public string NpcDisplayName { get; }

    // For a real mugshot this is just the NPC name + FormKey. For a placeholder
    // (HasMugshot == false) it additionally lists the on-disk locations NPC2
    // checks for each mugshot source, so the user knows where to drop a curated
    // image or look for a cached / auto-generated one.
    [ObservableAsProperty] public string ToolTipText { get; }

    [Reactive] public double ImageWidth { get; set; }
    [Reactive] public double ImageHeight { get; set; }

    // HasMugshot is true if ImagePath points to a REAL mugshot, false if it's a placeholder or invalid.
    [Reactive] public bool HasMugshot { get; private set; }
    public bool IsVisible { get; set; }

    [Reactive] public bool IsSelected { get; set; }
    [Reactive] public SolidColorBrush BorderColor { get; set; }
    private readonly SolidColorBrush _selectedBrush = new(Colors.LimeGreen);
    private readonly SolidColorBrush _deselectedBrush = new(Colors.Gray);

    // Backed rather than auto so a LIVE tile reports the mugshot OUTPUT
    // dimensions to the packer regardless of what any bitmap load stored —
    // mirrors VM_NpcsMenuMugshot; see the comment there.
    private int _originalPixelWidth;
    private int _originalPixelHeight;
    private double _originalDipWidth;
    private double _originalDipHeight;
    private double _originalDipDiagonal;
    private int LiveTileOutputWidth => Math.Max(1, _settings.InternalMugshot.OutputWidth);
    private int LiveTileOutputHeight => Math.Max(1, _settings.InternalMugshot.OutputHeight);
    public int OriginalPixelWidth
    {
        get => IsLiveTile ? LiveTileOutputWidth : _originalPixelWidth;
        set => _originalPixelWidth = value;
    }
    public int OriginalPixelHeight
    {
        get => IsLiveTile ? LiveTileOutputHeight : _originalPixelHeight;
        set => _originalPixelHeight = value;
    }
    public double OriginalDipWidth
    {
        get => IsLiveTile ? LiveTileOutputWidth : _originalDipWidth;
        set => _originalDipWidth = value;
    }
    public double OriginalDipHeight
    {
        get => IsLiveTile ? LiveTileOutputHeight : _originalDipHeight;
        set => _originalDipHeight = value;
    }
    public double OriginalDipDiagonal
    {
        get => IsLiveTile
            ? Math.Sqrt((double)LiveTileOutputWidth * LiveTileOutputWidth
                        + (double)LiveTileOutputHeight * LiveTileOutputHeight)
            : _originalDipDiagonal;
        set => _originalDipDiagonal = value;
    }
    [Reactive] public ImageSource? MugshotSource { get; set; }

    // --- Live Tile state (mirrors VM_NpcsMenuMugshot; in the Mods menu the
    // NPC is its own appearance target, so the persisted key's source NPC
    // equals NpcFormKey — which makes a tile made live here also live on the
    // same NPC/mod pair in the NPCs menu, and vice versa). ---
    [Reactive] public bool IsLiveTile { get; private set; }
    [Reactive] public VM_InternalMugshotPreview? LiveTilePreview { get; private set; }
    public bool CanBeLiveTile => !_parentVMModSetting.IsMugshotOnlyEntry && !NpcFormKey.IsNull;

    public bool IsAmbiguousSource { get; }
    public ObservableCollection<ModKey> AvailableSourcePlugins { get; } = new();
    [Reactive] public ModKey? CurrentSourcePlugin { get; set; }

    [Reactive] public bool IsFavorite { get; set; }

    [Reactive] public bool IsLoading { get; private set; }
    [Reactive] public double LoadingIconRadiusModifier { get; set; } = 0.2;

    [Reactive] public bool HasMissingAssets { get; set; } = false;
    [Reactive] public string MissingAssetNotificationText { get; set; } = string.Empty;
    /// <summary>Outfit-asset badge: the outfit/headgear is missing meshes/textures
    /// (re-render-eligible) and/or has a stale-physics-config link (informational —
    /// render correct, never re-stales). Kept separate from the base NPC's
    /// <see cref="HasMissingAssets"/>; see VM_NpcsMenuMugshot.</summary>
    [Reactive] public bool HasMissingOutfitAssets { get; set; } = false;
    [Reactive] public string MissingOutfitAssetsText { get; set; } = string.Empty;
    /// <summary>Data-folder-asset badge: the render pulled non-vanilla assets
    /// from the data folder because they weren't in this mod's Corresponding
    /// Mod Folders (runtime dependencies). Informational only; see
    /// VM_NpcsMenuMugshot.</summary>
    [Reactive] public bool HasDataFolderAssets { get; set; } = false;
    [Reactive] public string DataFolderAssetsText { get; set; } = string.Empty;
    /// <summary>Outfit-conflict badge (Include Outfit overridden at runtime by
    /// SkyPatcher/SPID, or NPC2's SkyPatcher ini not conflict-winning) —
    /// computed live from current configs; see VM_NpcsMenuMugshot.</summary>
    [Reactive] public bool HasOutfitNotice { get; set; } = false;
    [Reactive] public string OutfitNoticeText { get; set; } = string.Empty;

    public VM_ModSetting ParentVMModSetting => _parentVMModSetting;
    public bool CanOpenModFolder => _parentVMModSetting.CorrespondingFolderPaths.Any();
    public bool CanOpenMugshotFolder => HasMugshot;

    public string MugshotFolderPath => HasMugshot && !string.IsNullOrEmpty(ImagePath)
        ? Path.GetDirectoryName(ImagePath)
        : string.Empty;

    public ObservableCollection<ModPageInfo> ModPageUrls { get; } = new();
    [ObservableAsProperty] public bool CanVisitModPage { get; }
    [ObservableAsProperty] public bool HasSingleModPage { get; }

    public ReactiveCommand<Unit, Unit> ToggleFullScreenCommand { get; }
    public ReactiveCommand<Unit, Unit> Show3DPreviewCommand { get; }
    [Reactive] private bool IsShowingAutoGenerated { get; set; }
    [ObservableAsProperty] public bool CanRerenderWithLogging { get; }
    public ReactiveCommand<Unit, Unit> RerenderWithLoggingCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleLiveTileCommand { get; }
    public ReactiveCommand<Unit, Unit> JumpToNpcCommand { get; }
    public ReactiveCommand<ModKey, Unit> SetNpcSourcePluginCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectSameSourcePluginWherePossibleCommand { get; }
    public ReactiveCommand<Unit, Unit> AddToFavoritesCommand { get; }
    public ReactiveCommand<string, Unit> OpenFolderCommand { get; }
    public ReactiveCommand<string, Unit> VisitModPageCommand { get; }

    // Static path for placeholder, consistent with VM_Mods
    private const string PlaceholderResourceRelativePath = @"Resources\No Mugshot.png";

    private static readonly string FullPlaceholderPath =
        Path.Combine(AppContext.BaseDirectory, PlaceholderResourceRelativePath);

    public record ModPageInfo(string DisplayName, string Url);

    public VM_ModsMenuMugshot(
        string imagePath,
        FormKey npcFormKey,
        string npcDisplayName,
        VM_Mods parentVMMaster,
        bool isAmbiguousSource,
        List<ModKey> availableSourcePlugins,
        ModKey? currentSourcePlugin,
        VM_ModSetting parentVMModSetting,
        CancellationToken cancellationToken,
        // --- Auto-resolved by Autofac ---
        NpcConsistencyProvider consistencyProvider,
        Settings settings,
        VM_NpcSelectionBar npcSelectionBar,
        FaceFinderClient faceFinderClient,
        PortraitCreator portraitCreator,
        InternalMugshotGenerator internalMugshotGenerator,
        BatchMugshotGenerator batchGenerator,
        MugshotStalenessChecker stalenessChecker,
        ImagePacker imagePacker,
        Func<VM_InternalMugshotPreview> internalPreviewFactory,
        GeneratedMugshotTracker tracker,
        FaceFinderCacheTracker faceFinderTracker,
        BackEnd.OutfitDistribution.OutfitDisplayResolver outfitDisplayResolver,
        DataFolderAssetAttributor dataFolderAttributor
    )
    {
        _parentVMMaster = parentVMMaster;
        _parentVMModSetting = parentVMModSetting;
        _consistencyProvider = consistencyProvider;
        _settings = settings;
        _npcSelectionBar = npcSelectionBar;
        _faceFinderClient = faceFinderClient;
        _portraitCreator = portraitCreator;
        _internalMugshotGenerator = internalMugshotGenerator;
        _stalenessChecker = stalenessChecker;
        _imagePacker = imagePacker;
        _internalPreviewFactory = internalPreviewFactory;
        _tracker = tracker;
        _faceFinderTracker = faceFinderTracker;
        _outfitDisplayResolver = outfitDisplayResolver;
        _dataFolderAttributor = dataFolderAttributor;
        _cancellationToken = cancellationToken;

        ImagePath = imagePath; // Store the given path (could be real or placeholder)

        NpcFormKey = npcFormKey;
        NpcDisplayName = npcDisplayName;
        IsVisible = true;

        IsFavorite = _settings.FavoriteFaces.Contains((this.NpcFormKey, _parentVMModSetting.DisplayName));
        ListenForFavoriteChanges().DisposeWith(_disposables);

        // START MODIFIED SECTION
        // Set initial selection state based on the consistency provider
        IsSelected = _consistencyProvider.IsModSelected(NpcFormKey, _parentVMModSetting.DisplayName, NpcFormKey);

        // Set initial border color and subscribe to future changes in selection
        BorderColor = IsSelected ? _selectedBrush : _deselectedBrush;
        this.WhenAnyValue(x => x.IsSelected)
            .Skip(1) // Skip the initial value
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(selected => BorderColor = selected ? _selectedBrush : _deselectedBrush)
            .DisposeWith(_disposables);

        // Freeze the brushes to make them thread-safe for background creation
        if (_selectedBrush.CanFreeze) _selectedBrush.Freeze();
        if (_deselectedBrush.CanFreeze) _deselectedBrush.Freeze();

        // Subscribe to global selection changes to keep this mugshot's border up to date
        _consistencyProvider.NpcSelectionChanged
            .Where(args => args.NpcFormKey == this.NpcFormKey)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(args => IsSelected = (args.SelectedModName == _parentVMModSetting.DisplayName &&
                                             args.SourceNpcFormKey.Equals(NpcFormKey)))
            .DisposeWith(_disposables);
        // END MODIFIED SECTION

        IsAmbiguousSource = isAmbiguousSource;
        CurrentSourcePlugin = currentSourcePlugin;

        if (IsAmbiguousSource && availableSourcePlugins != null)
        {
            AvailableSourcePlugins =
                new ObservableCollection<ModKey>(availableSourcePlugins.OrderBy(k => k.FileName.String));
        }

        // Determine if the provided imagePath is a real mugshot or the placeholder
        // Compare against the static FullPlaceholderPath
        bool isActualMugshotFile = !string.IsNullOrWhiteSpace(imagePath) &&
                                   File.Exists(imagePath) &&
                                   !imagePath.Equals(FullPlaceholderPath, StringComparison.OrdinalIgnoreCase);
        HasMugshot = isActualMugshotFile; // Set HasMugshot based on this check

        // Skip the curated pre-load when AutoGen outranks Downloaded in the
        // user's priority order — the priority loop in LoadRealImageAsync
        // should drive AutoGen first, with Downloaded actively loaded on
        // its turn as a fallback if AutoGen produces nothing.
        _ = LoadInitialImageAsync(placeholderOnly: ShouldDeferCuratedLoad());

        // Placeholder tiles get an expanded tooltip listing the expected image
        // paths for each source; real mugshots keep the plain name + FormKey.
        var baseToolTip = $"{NpcDisplayName} ({NpcFormKey})";
        this.WhenAnyValue(x => x.HasMugshot)
            .Select(hasMugshot => hasMugshot
                ? baseToolTip
                : $"{baseToolTip}\n\n{BuildExpectedPathsTooltip()}")
            .ToPropertyEx(this, x => x.ToolTipText)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.ModPageUrls.Count)
            .Select(count => count > 0)
            .ToPropertyEx(this, x => x.CanVisitModPage)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.ModPageUrls.Count)
            .Select(count => count == 1)
            .ToPropertyEx(this, x => x.HasSingleModPage)
            .DisposeWith(_disposables);

        // --- NEW: Parse meta.ini files ---
        foreach (var modPath in _parentVMModSetting.CorrespondingFolderPaths)
        {
            var metaPath = Path.Combine(modPath, "meta.ini");
            if (File.Exists(metaPath))
            {
                var (gameName, modId) = ParseMetaIni(metaPath);
                if (!string.IsNullOrWhiteSpace(gameName) && !string.IsNullOrWhiteSpace(modId))
                {
                    var url = $"https://www.nexusmods.com/{gameName}/mods/{modId}";
                    var folderName = Path.GetFileName(modPath.TrimEnd(Path.DirectorySeparatorChar));
                    ModPageUrls.Add(new ModPageInfo(folderName, url));
                }
            }
        }


        // ToggleFullScreenCommand can now operate on the placeholder too. Also
        // accept an in-memory MugshotSource (auto-generated tiles populate it
        // without going through ImagePath/File.Exists).
        var canToggleFullScreen =
            this.WhenAnyValue(x => x.ImagePath, x => x.MugshotSource,
                (path, src) => src != null
                    || (!string.IsNullOrWhiteSpace(path) && File.Exists(path)));
        ToggleFullScreenCommand =
            ReactiveCommand.Create(ToggleFullScreen, canToggleFullScreen).DisposeWith(_disposables);

        // 3D preview: any non-mugshot-only entry. Base Game ships with empty
        // CorrespondingFolderPaths (records + assets come from the vanilla
        // data folder and BSAs, which the renderer's vanilla scope already
        // covers), so we don't gate on folder count here.
        var canShow3DPreview = Observable.Return(
            !_parentVMModSetting.IsMugshotOnlyEntry
            && !npcFormKey.IsNull);
        Show3DPreviewCommand =
            ReactiveCommand.Create(Show3DPreview, canShow3DPreview).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.IsShowingAutoGenerated, x => x.IsLiveTile,
                (generated, live) => generated && !live &&
                    (ParentVMModSetting.IsAutoGenerated || ParentVMModSetting.CorrespondingFolderPaths.Any()))
            .ToPropertyEx(this, x => x.CanRerenderWithLogging)
            .DisposeWith(_disposables);
        RerenderWithLoggingCommand = ReactiveCommand.CreateFromTask(() => RerenderWithLoggingAsync(batchGenerator),
            this.WhenAnyValue(x => x.CanRerenderWithLogging, x => x.IsLoading, (can, loading) => can && !loading))
            .DisposeWith(_disposables);
        RerenderWithLoggingCommand.ThrownExceptions.Subscribe(ex =>
            ScrollableMessageBox.ShowError(L.F("Mugshots.Errors.GenerateMugshot", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
        // Live tile: same eligibility as the 3D preview.
        ToggleLiveTileCommand = ReactiveCommand.Create(() =>
        {
            if (IsLiveTile) DeactivateLiveTile();
            else ActivateLiveTile();
        }, canShow3DPreview).DisposeWith(_disposables);

        JumpToNpcCommand = ReactiveCommand.Create(JumpToNpc).DisposeWith(_disposables);

        var canSetNpcSource = this.WhenAnyValue(x => x.IsAmbiguousSource).Select(isAmbiguous => isAmbiguous);
        SetNpcSourcePluginCommand = ReactiveCommand.Create<ModKey>(SetNpcSourcePluginInternal, canSetNpcSource)
            .DisposeWith(_disposables);

        SelectSameSourcePluginWherePossibleCommand = ReactiveCommand.Create(() =>
            {
                if (this.CurrentSourcePlugin.HasValue)
                {
                    _parentVMModSetting.SetAndNotifySourcePluginForAll(this.CurrentSourcePlugin.Value);
                }
            },
            this.WhenAnyValue(x => x.IsAmbiguousSource, x => x.CurrentSourcePlugin,
                (ambiguous, source) => ambiguous && source.HasValue)).DisposeWith(_disposables);

        AddToFavoritesCommand = ReactiveCommand.Create(ToggleFavorite).DisposeWith(_disposables);

        OpenFolderCommand = ReactiveCommand.Create<string>(Auxilliary.OpenFolder).DisposeWith(_disposables);
        VisitModPageCommand = ReactiveCommand.Create<string>(Auxilliary.OpenUrl).DisposeWith(_disposables);

        ToggleFullScreenCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Mods.Mugshots.Error.ShowImage", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
        JumpToNpcCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Mods.Mugshots.Error.JumpToNpc", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
        SetNpcSourcePluginCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Mods.Mugshots.Error.SetSourcePlugin", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);

        AddToFavoritesCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Mods.Mugshots.Error.UpdateFavorites", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
        OpenFolderCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Mods.Mugshots.Error.OpenFolder", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
        VisitModPageCommand.ThrownExceptions
            .Subscribe(ex => ScrollableMessageBox.ShowError(L.F("Mods.Mugshots.Error.OpenUrl", ExceptionLogger.GetExceptionStack(ex))))
            .DisposeWith(_disposables);
    }
    
    /// <summary>Loads the tile's initial image. Default behavior: load the
    /// curated file at <see cref="ImagePath"/> if present, otherwise the
    /// placeholder. When <paramref name="placeholderOnly"/> is true, skips
    /// the curated load and shows only the placeholder — used when
    /// AutoGeneration outranks DownloadedMugshots in
    /// <see cref="Settings.MugshotSourcePriority"/>, so the curated doesn't
    /// flicker into view before <see cref="LoadRealImageAsync"/>'s priority
    /// loop decides which source wins.</summary>
    public async Task LoadInitialImageAsync(bool placeholderOnly = false)
    {
        if (MugshotSource != null) return; // Already loaded

        string pathToLoad =
            (!placeholderOnly && !string.IsNullOrWhiteSpace(ImagePath) && File.Exists(ImagePath))
                ? ImagePath
                : FullPlaceholderPath;

        if (!File.Exists(pathToLoad))
        {
            HasMugshot = false;
            return;
        }

        try
        {
            // A curated (non-auto-generated) real file is a real mugshot outright.
            // An auto-generated PNG was historically treated as a placeholder that
            // needs a staleness check, so it loaded dimmed (HasMugshot=false) and
            // only flipped to full opacity after the bounded LoadRealImageAsync
            // re-validation pass — which left fresh, already-correct tiles greyed
            // for seconds while they waited in the render queue behind brand-new
            // NPCs. Do that staleness check up front instead: a fresh auto-gen PNG
            // that no higher-priority source would override is a real mugshot now,
            // so it shows at full opacity immediately and TriggerAsyncMugshotGeneration
            // never queues it. Stale / overridable auto-gen still loads dimmed and
            // goes through the priority loop.
            bool isRealFile = !pathToLoad.Equals(FullPlaceholderPath, StringComparison.OrdinalIgnoreCase);
            bool isAutoGen = isRealFile && _portraitCreator.IsAutoGenerated(pathToLoad);
            HasMugshot = isRealFile && (!isAutoGen || IsFreshAuthoritativeAutoGen(pathToLoad));
            if (HasMugshot && isAutoGen)
            {
                // Mirror the second pass's UpdateUIAfterSuccess so an autogen-only
                // mod still reports valid mugshots when we skip that pass.
                _parentVMModSetting.HasValidMugshots = true;
            }

            // Read PNG metadata too if this is an Internal-renderer auto-generated PNG, so the
            // missing-asset overlay survives across app restarts. Decoupled from
            // the bitmap result so a malformed JSON doesn't prevent the image
            // from showing.
            bool tryReadAssetMeta = isAutoGen;

            // Load bitmap and dimensions on a background thread
            var loadResult = await Task.Run(() =>
            {
                var bmp = new BitmapImage();
                using (var stream = new FileStream(pathToLoad, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = stream;
                    bmp.EndInit();
                }
                bmp.Freeze();

                var dimensions = ImagePacker.GetImageDimensions(pathToLoad);

                List<string> meshes = new();
                List<string> textures = new();
                List<string> physicsNotices = new();
                List<string> missingOutfitAssets = new();
                List<string> dataFolderAssets = new();
                string? faceGenMismatch = null;
                if (tryReadAssetMeta)
                {
                    var json = MugshotPngMetadata.TryRead(pathToLoad);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        InternalMugshotMetadata.TryReadMissingAssets(json, out meshes, out textures);
                        faceGenMismatch = InternalMugshotMetadata.TryReadFaceGenMismatch(json);
                        physicsNotices = InternalMugshotMetadata.TryReadPhysicsConfigNotices(json);
                        missingOutfitAssets = InternalMugshotMetadata.TryReadMissingOutfitAssets(json);
                        dataFolderAssets = InternalMugshotMetadata.TryReadDataFolderAssets(json);
                    }
                }

                // Outfit-conflict notice — live simulation of Include Outfit
                // vs SkyPatcher/SPID for this tile's NPC (its own target in
                // the Mods menu).
                string outfitNotice = ComputeOutfitNoticeSafe();

                return (bmp, dimensions, meshes, textures, physicsNotices, missingOutfitAssets, dataFolderAssets, faceGenMismatch, outfitNotice);
            });

            // Always apply (even with empty lists) so a re-load of a tile whose
            // PNG was regenerated without missing assets clears any stale
            // overlay state from the in-memory VM.
            if (tryReadAssetMeta)
            {
                ApplyMissingAssetNotifications(loadResult.meshes, loadResult.textures, loadResult.faceGenMismatch);
                ApplyOutfitAssetNotices(loadResult.missingOutfitAssets, loadResult.physicsNotices);
                ApplyDataFolderAssetNotices(loadResult.dataFolderAssets);
            }

            OutfitNoticeText = loadResult.outfitNotice;
            HasOutfitNotice = loadResult.outfitNotice.Length > 0;

            // Assign results back on the UI thread
            var bitmap = loadResult.bmp;
            var dims = loadResult.dimensions;
            MugshotSource = bitmap;
            IsShowingAutoGenerated = isAutoGen;
            OriginalPixelWidth = dims.PixelWidth;
            OriginalPixelHeight = dims.PixelHeight;
            OriginalDipWidth = dims.DipWidth;
            OriginalDipHeight = dims.DipHeight;
            OriginalDipDiagonal = Math.Sqrt(dims.DipWidth * dims.DipWidth + dims.DipHeight * dims.DipHeight);
            // MODIFICATION: Only set display dimensions if they haven't been set externally (e.g., by the packer)
            if (ImageWidth == 0 && ImageHeight == 0)
            {
                ImageWidth = OriginalDipWidth;
                ImageHeight = OriginalDipHeight;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error in LoadInitialImageAsync for '{ImagePath}': {ExceptionLogger.GetExceptionStack(ex)}");
            HasMugshot = false;
        }
    }

    /// <summary>True when <paramref name="autoGenPath"/> is a fresh auto-generated
    /// mugshot that no higher-priority enabled source would override — i.e. the
    /// priority loop in <see cref="LoadRealImageAsync"/> would just re-display it.
    /// Lets <see cref="LoadInitialImageAsync"/> treat it as a real mugshot up
    /// front (full opacity, skip the bounded re-validation pass) instead of
    /// loading it dimmed and waiting for a slot behind genuine renders.</summary>
    private bool IsFreshAuthoritativeAutoGen(string autoGenPath)
    {
        if (!IsAutoGenTopSource()) return false;
        // Fresh = staleness checker says no regeneration needed. The Internal
        // renderer's check needs only the PNG path + FormKey; the Legacy branch
        // only uses the NIF path for an SHA compare against stamped metadata, so
        // a null is still correct here (matches BatchMugshotGenerator's reuse path).
        return !_stalenessChecker.NeedsRegeneration(autoGenPath, NpcFormKey);
    }

    /// <summary>True when AutoGeneration is the source the priority loop would
    /// settle on for a tile whose only on-disk image is auto-generated. Downloaded
    /// can't override here (an auto-gen ImagePath means the pre-scan found no
    /// curated mugshot), but FaceFinder can fetch a brand-new image even on a
    /// cache miss, so don't short-circuit when it's enabled and ranked above
    /// AutoGen — let the priority loop give it its turn.</summary>
    private bool IsAutoGenTopSource()
    {
        if (!_settings.UsePortraitCreatorFallback) return false;
        var priority = _settings.MugshotSourcePriority;
        if (priority == null) return true;
        int autoGenIdx = priority.IndexOf(MugshotSourceType.AutoGeneration);
        if (autoGenIdx < 0) return false;
        if (_settings.UseFaceFinderFallback)
        {
            int faceFinderIdx = priority.IndexOf(MugshotSourceType.FaceFinder);
            if (faceFinderIdx >= 0 && faceFinderIdx < autoGenIdx) return false;
        }
        return true;
    }

    private void ToggleFullScreen()
    {
        if (MugshotSource == null && (string.IsNullOrEmpty(ImagePath) || !File.Exists(ImagePath)))
        {
            ScrollableMessageBox.ShowWarning(L.T("Mods.Mugshots.Error.ImageNotFound"));
            return;
        }

        // Prioritize the in-memory source, otherwise fall back to the path.
        var fullScreenVM = MugshotSource != null
            ? new VM_FullScreenImage(MugshotSource)
            : new VM_FullScreenImage(ImagePath);

        var fullScreenView = Locator.Current.GetService<IViewFor<VM_FullScreenImage>>() as Window;
        if (fullScreenView != null)
        {
            fullScreenView.DataContext = fullScreenVM;
            fullScreenView.ShowDialog();
        }
        else
        {
            ScrollableMessageBox.ShowError(L.T("Mods.Mugshots.Error.CreateFullScreenView"));
        }
    }

    /// <summary>
    /// Launches the per-tile 3D preview popup scoped to this tile's source
    /// mod (records + assets resolved against
    /// <see cref="_parentVMModSetting"/>'s plugins / folders rather than
    /// the user's currently-selected appearance mod). The popup hosts
    /// <see cref="UC_InternalMugshotPreview"/> in a fresh
    /// <see cref="VM_InternalMugshotPreview"/> instance — its own GL
    /// context, independent of the Settings-panel preview, so the two can
    /// coexist without trampling each other's scene state.
    /// </summary>
    private void Show3DPreview()
    {
        try
        {
            var inner = _internalPreviewFactory();
            // Popup attire toggles are non-persistent overrides of the Settings-
            // tab defaults — seeded from them, but never written back.
            inner.PersistAttireToggles = false;
            var modSetting = _parentVMModSetting.SaveToModel();
            var title = L.F("Mods.Mugshots.Preview3DTitle", NpcDisplayName, _parentVMModSetting.DisplayName);
            var fsVm = new VM_FullScreen3DPreview(inner, _settings, title);

            if (Locator.Current.GetService<IViewFor<VM_FullScreen3DPreview>>() is not Window window)
            {
                ScrollableMessageBox.ShowError(L.T("Mods.Mugshots.Error.Create3DPreviewView"));
                return;
            }
            window.DataContext = fsVm;
            // Trigger the load AFTER the window's UC has been initialized so
            // its GLWpfControl is attached and ready to consume the queued
            // scene rebuild. Fire-and-forget — exceptions surface in the
            // inner VM's StatusText, no need to block here.
            window.Loaded += async (_, _) =>
            {
                try { await inner.LoadAsync(NpcFormKey, modSetting); }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Show3DPreview: LoadAsync failed: {ExceptionLogger.GetExceptionStack(ex)}");
                }
            };
            // Non-modal Show() so the main UI stays interactive and the
            // preview gets its own taskbar entry (ShowInTaskbar=True on the
            // window). Owner ties the preview to app lifecycle + keeps
            // CenterOwner positioning. Application.Current.MainWindow is
            // unreliable here (see VM_ModSetting.ShowMissingPluginsWindow)
            // and has been observed to return the freshly-resolved preview
            // itself, so search the live windows and exclude self.
            var loadedOtherWindows = Application.Current?.Windows
                .OfType<Window>()
                .Where(w => w != window && w.IsLoaded)
                .ToList();
            window.Owner = loadedOtherWindows?.FirstOrDefault(w => w.IsActive)
                           ?? loadedOtherWindows?.FirstOrDefault();
            // The inner VM's Dispose tears down its VM_CharacterViewer +
            // GL state. Without this the renderer thread holds resources
            // until the GC runs, which could collide with a subsequent
            // Show3DPreview from the same tile. Wired to Closed since
            // Show() returns immediately rather than blocking like
            // ShowDialog did. FullScreen3DPreviewView.OnClosed normally gets
            // there first, disposing with the popup's own GL context current
            // (deleting GL objects under a sibling preview's context would
            // destroy that window's identically-numbered ones); Dispose is
            // idempotent, so this stays as the safety net.
            window.Closed += (_, _) => inner.Dispose();
            window.Show();
        }
        catch (Exception ex)
        {
            ScrollableMessageBox.ShowError(
                L.F("Mods.Mugshots.Error.Open3DPreview", ExceptionLogger.GetExceptionStack(ex)));
        }
    }

    // -------- Live Tile activation / deactivation (mirrors VM_NpcsMenuMugshot;
    // see the comments there for the GL-teardown ordering rationale and for why
    // live-tile state is deliberately transient — no persistence, forgotten on
    // mod switch and app restart) --------

    public void ActivateLiveTile()
    {
        if (LiveTilePreview != null) return;
        if (!CanBeLiveTile) return;
        try
        {
            var inner = _internalPreviewFactory();
            inner.PersistAttireToggles = false;
            var modSetting = _parentVMModSetting.SaveToModel();

            LiveTilePreview = inner;
            IsLiveTile = true;
            _parentVMMaster.RequestMugshotResize();

            _ = LoadLiveTileAsync(inner, modSetting);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"ActivateLiveTile failed for {NpcDisplayName}: {ExceptionLogger.GetExceptionStack(ex)}");
            DeactivateLiveTile();
        }
    }

    private async Task LoadLiveTileAsync(VM_InternalMugshotPreview inner, ModSetting modSetting)
    {
        try
        {
            await inner.LoadAsync(NpcFormKey, modSetting);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"Live tile LoadAsync failed for {NpcDisplayName}: {ExceptionLogger.GetExceptionStack(ex)}");
        }
    }

    public void DeactivateLiveTile()
    {
        var preview = LiveTilePreview;
        if (preview == null && !IsLiveTile) return;

        IsLiveTile = false;
        if (preview != null && !preview.RequestViewShutdown())
        {
            preview.Dispose();
        }
        LiveTilePreview = null;
        _parentVMMaster.RequestMugshotResize();
    }

    // Keeps the "Add to / Remove from Favorites" menu item in step with the Favorites window.
    internal IDisposable ListenForFavoriteChanges() =>
        VM_FavoriteFaces.FavoritesChanged
            .Subscribe(_ => IsFavorite = _settings.FavoriteFaces.Contains((this.NpcFormKey, _parentVMModSetting.DisplayName)));

    private void ToggleFavorite()
    {
        var favoriteTuple = (this.NpcFormKey, _parentVMModSetting.DisplayName);
        if (IsFavorite)
        {
            _settings.FavoriteFaces.Remove(favoriteTuple);
            IsFavorite = false;
            Debug.WriteLine($"Removed {favoriteTuple} from favorites.");
        }
        else
        {
            _settings.FavoriteFaces.Add(favoriteTuple);
            IsFavorite = true;
            Debug.WriteLine($"Added {favoriteTuple} to favorites.");
        }
        VM_FavoriteFaces.NotifyFavoritesChanged();
    }

    private void JumpToNpc()
    {
        _parentVMMaster.NavigateToNpc(NpcFormKey);
    }

    private void SetNpcSourcePluginInternal(ModKey selectedPluginKey)
    {
        if (!IsAmbiguousSource)
        {
            Debug.WriteLine(
                $"SetNpcSourcePluginInternal called for non-ambiguous NPC {NpcFormKey}. This should not happen.");
            return;
        }

        if (selectedPluginKey.IsNull)
        {
            Debug.WriteLine($"SetNpcSourcePluginInternal called with a null/invalid ModKey for NPC {NpcFormKey}.");
            return;
        }

        // Call back to the parent VM_ModSetting to handle the logic
        // It returns true if the underlying data was actually changed and RefreshNpcLists was called.
        bool successfullyUpdated = _parentVMModSetting.SetSingleNpcSourcePlugin(NpcFormKey, selectedPluginKey);

        if (successfullyUpdated)
        {
            // The parent VM_ModSetting has updated its NpcSourcePluginMap.
            // Now, this specific VM_ModsMenuMugshot instance should update its own CurrentSourcePlugin
            // to reflect the new choice for the context menu checkmark.
            // We can re-fetch it from the parent's map.
            if (_parentVMModSetting.NpcPluginDisambiguation.TryGetValue(this.NpcFormKey, out var newResolvedSource))
            {
                this.CurrentSourcePlugin = newResolvedSource;
            }
            else
            {
                // This case should be rare if SetSingleNpcSourcePlugin succeeded and RefreshNpcLists ran.
                // It implies the NPC might have been removed or is no longer ambiguous after the refresh.
                // For safety, set to null or the passed key.
                this.CurrentSourcePlugin = selectedPluginKey;
                Debug.WriteLine(
                    $"Warning: Could not re-resolve source for NPC {NpcFormKey} from NpcSourcePluginMap after setting. Displayed checkmark might be based on direct selection.");
            }
        }
        // No need to call anything on _parentVMMaster (VM_Mods) to refresh the whole panel.
    }

    private async Task HandleSuccessfulDownload(byte[] imageData, FaceFinderResult faceData, string baseSavePath,
        CancellationToken token)
    {
        string finalImagePath;
        if (_settings.CacheFaceFinderImages)
        {
            // Unrecognized bytes (e.g. an HTML error page) throw, as ImageSharp's DetectFormat did,
            // rather than being cached under an image extension.
            var extension = ImageHeaderReader.DetectExtension(imageData)
                            ?? throw new NotSupportedException("Downloaded FaceFinder data is not a recognized image format.");
            finalImagePath = $"{baseSavePath}.{extension}";

            Directory.CreateDirectory(Path.GetDirectoryName(finalImagePath)!);
            try
            {
                await File.WriteAllBytesAsync(finalImagePath, imageData, token);
                // WriteMetadataAsync also adds the path to CachedFaceFinderPaths
                // on its own, but goes via a bare HashSet.Add — wrap with the
                // FaceFinder tracker afterwards so the addition fires
                // RequestThrottledSave for crash-safe persistence.
                await _faceFinderClient.WriteMetadataAsync(finalImagePath, faceData);
                _faceFinderTracker.Track(finalImagePath);
            }
            catch
            {
                // Partial-write defense scoped to the FaceFinder cache (NOT
                // GeneratedMugshotPaths — these two cache buckets are
                // deliberately disjoint so "Delete All Auto-Generated" and
                // "Delete Cached FaceFinder Images" don't cross-delete).
                _faceFinderTracker.TrackIfFileExists(finalImagePath);
                throw;
            }

            SetImageSource(finalImagePath);
            Debug.WriteLine($"Downloaded and cached mugshot for {NpcFormKey} as .{extension}");
        }
        else
        {
            finalImagePath = "in-memory";
            SetImageSourceFromMemory(imageData);
            Debug.WriteLine($"Downloaded mugshot for {NpcFormKey} into memory (no cache).");
        }

        await UpdateUIAfterSuccess();
    }

    private async Task UpdateUIAfterSuccess()
    {
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            _parentVMModSetting.HasValidMugshots = true;
        });
    }

    private async Task RerenderWithLoggingAsync(BatchMugshotGenerator generator)
    {
        _npcSelectionBar.SyncModSettingsForRender();
        IsLoading = true;
        try
        {
            var result = await Task.Run(() => generator.RunSelectedRendererAsync(NpcFormKey, ParentVMModSetting,
                _cancellationToken, forceRegenerate: true, bypassSourceGate: true, logThisRender: true));
            if (_cancellationToken.IsCancellationRequested) return;
            if (!result.Generated || result.OutputPath == null)
            {
                ScrollableMessageBox.ShowWarning(L.F("Mugshots.Generate.Failed", NpcDisplayName, ParentVMModSetting.DisplayName)
                    + Environment.NewLine + L.T("Mugshots.Generate.FailedNoImage"), L.T("Mugshots.Generate.FailedTitle"));
                return;
            }

            if (result.Source == GenerationSource.InternalRenderer)
            {
                ApplyMissingAssetNotifications(result.MissingMeshes, result.MissingTextures, result.FaceGenMismatch);
                ApplyOutfitAssetNotices(result.MissingOutfitAssets, result.PhysicsConfigNotices);
                ApplyDataFolderAssetNotices(result.DataFolderAssets);
                _ = RefreshOutfitNoticeAsync();
            }
            SetImageSource(result.OutputPath, autoGenerated: true);
            await UpdateUIAfterSuccess();
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested) { }
        finally { IsLoading = false; }
    }

    public async Task LoadRealImageAsync()
    {
        try
        {
            IsLoading = true;
            if (_cancellationToken.IsCancellationRequested) return;

            bool deferCurated = ShouldDeferCuratedLoad();

            // Walk the user's mugshot-source priority order. Each branch owns
            // its own cache-lookup / freshness / fetch logic and returns true
            // when it produced a result. The Downloaded branch either:
            //  - reports the curated mugshot the constructor wired into
            //    ImagePath (already loaded by LoadInitialImageAsync), or
            //  - actively loads it when curated was deferred (AutoGen outranks
            //    Downloaded), so curated still appears as a fallback if higher-
            //    priority sources produced nothing.
            foreach (var source in _settings.MugshotSourcePriority)
            {
                if (_cancellationToken.IsCancellationRequested) return;

                bool handled = source switch
                {
                    MugshotSourceType.DownloadedMugshots => deferCurated
                                                            ? TryLoadCuratedMugshot()
                                                            : IsDownloadedMugshotAvailable(),
                    MugshotSourceType.FaceFinder         => _settings.UseFaceFinderFallback
                                                            && await TryFaceFinderSourceAsync(),
                    MugshotSourceType.AutoGeneration     => _settings.UsePortraitCreatorFallback
                                                            && await TryAutoGenerationSourceAsync(),
                    _ => false,
                };

                if (handled) return;
            }
        }
        catch (TaskCanceledException)
        {
            /* Swallow cancellation */
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error loading real image for {NpcFormKey}: {ExceptionLogger.GetExceptionStack(ex)}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Downloaded-Mugshots branch of the priority loop in
    /// non-deferred mode. Returns true when ImagePath points to a real,
    /// non-placeholder, non-auto-generated file — i.e. a user-curated mugshot
    /// the constructor + LoadInitialImageAsync already wired up. Bypasses
    /// the (possibly not-yet-validated) HasMugshot field by re-checking the
    /// predicate directly.</summary>
    private bool IsDownloadedMugshotAvailable()
    {
        return !string.IsNullOrWhiteSpace(ImagePath)
               && File.Exists(ImagePath)
               && !ImagePath.Equals(FullPlaceholderPath, StringComparison.OrdinalIgnoreCase)
               && !_portraitCreator.IsAutoGenerated(ImagePath);
    }

    /// <summary>True when AutoGeneration appears before DownloadedMugshots in
    /// <see cref="Settings.MugshotSourcePriority"/>. Drives the deferral of
    /// the curated-image load in <see cref="LoadInitialImageAsync"/> so the
    /// priority loop renders AutoGen first; the Downloaded branch then
    /// actively loads curated only if AutoGen (and FaceFinder, if also ahead)
    /// produce nothing.</summary>
    private bool ShouldDeferCuratedLoad()
    {
        var priority = _settings.MugshotSourcePriority;
        if (priority == null) return false;
        int autoGenIdx = priority.IndexOf(MugshotSourceType.AutoGeneration);
        int downloadedIdx = priority.IndexOf(MugshotSourceType.DownloadedMugshots);
        return autoGenIdx >= 0 && downloadedIdx >= 0 && autoGenIdx < downloadedIdx;
    }

    /// <summary>Deferred-mode entry into the Downloaded source. Actively
    /// loads the curated mugshot from <see cref="ImagePath"/> if it's a
    /// real, non-placeholder, non-auto-generated file. Returns true on
    /// successful load. Bypasses LoadInitialImageAsync's "already loaded"
    /// gate since that already fired in placeholder-only mode and won't re-run.</summary>
    private bool TryLoadCuratedMugshot()
    {
        if (!IsDownloadedMugshotAvailable()) return false;
        SetImageSource(ImagePath);
        return true;
    }

    /// <summary>FaceFinder branch of the priority loop. Looks for a fresh
    /// cached image in the FaceFinder cache folder; on miss / staleness,
    /// queries the FaceFinder API and downloads. Returns true on cache hit
    /// or successful download.</summary>
    private async Task<bool> TryFaceFinderSourceAsync()
    {
        var baseCacheFolder = Settings.GetEffectiveFaceFinderMugshotsFolder(_settings);
        var saveFolder = Path.Combine(baseCacheFolder, _parentVMModSetting.DisplayName);
        var baseSavePath = Path.Combine(saveFolder, NpcFormKey.ModKey.ToString(), $"{NpcFormKey.ID:X8}");

        var existingCachedFile = Auxilliary.FindExistingCachedImage(baseSavePath);

        if (existingCachedFile != null)
        {
            var metadata = await _faceFinderClient.ReadMetadataAsync(existingCachedFile);
            if (metadata?.ExternalUrl != null && ModPageUrls.All(p => p.Url != metadata.ExternalUrl))
            {
                ModPageUrls.Add(new ModPageInfo("FaceFinder", metadata.ExternalUrl));
            }

            bool isStale = await _faceFinderClient.IsCacheStaleAsync(existingCachedFile, NpcFormKey,
                _parentVMModSetting.DisplayName);

            if (!isStale)
            {
                Debug.WriteLine($"Using valid cached mugshot: {Path.GetFileName(existingCachedFile)}");
                if (ImagePath != existingCachedFile)
                {
                    SetImageSource(existingCachedFile);
                }
                return true;
            }
        }

        // Cache empty or stale — try the FaceFinder API.
        var faceData = await _faceFinderClient.GetFaceDataAsync(NpcFormKey, _parentVMModSetting.DisplayName);
        if (faceData != null && !string.IsNullOrWhiteSpace(faceData.ImageUrl))
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(faceData.ExternalUrl) &&
                    ModPageUrls.All(p => p.Url != faceData.ExternalUrl))
                {
                    ModPageUrls.Add(new ModPageInfo("FaceFinder", faceData.ExternalUrl));
                }

                using var client = new HttpClient();
                var imageData = await client.GetByteArrayAsync(faceData.ImageUrl, _cancellationToken);
                await HandleSuccessfulDownload(imageData, faceData, baseSavePath, _cancellationToken);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to download from FaceFinder for {NpcFormKey}: {ExceptionLogger.GetExceptionStack(ex)}");
            }
        }

        return false;
    }

    /// <summary>Auto-generation branch of the priority loop. Reuses an existing
    /// fresh PNG at the AutoGen path; otherwise renders via the selected
    /// renderer (Internal in-process or Legacy NPC Portrait Creator). Returns
    /// true on reuse or successful render.</summary>
    private async Task<bool> TryAutoGenerationSourceAsync()
    {
        // Mugshot-only / phantom mod entries (e.g. an entry NPC2 synthesized
        // from a leftover empty subfolder under MugshotsFolder, or a
        // FaceFinder-discovery entry whose Nexus mod isn't installed locally)
        // have no CorrespondingFolderPaths. The renderer would still produce
        // a render against the vanilla scope alone, attributing a generic
        // base-game face to this mod's name — visually misleading, and the
        // resulting PNG would be self-registered into the entry's
        // MugShotFolderPaths, perpetuating the phantom every session.
        // BaseGame / CC synthesized entries (IsAutoGenerated=true) intentionally
        // have empty CorrespondingFolderPaths and DO want the vanilla-scoped
        // render, so allow those through.
        if (!ParentVMModSetting.CorrespondingFolderPaths.Any()
            && !ParentVMModSetting.IsAutoGenerated)
        {
            Debug.WriteLine($"Skipping autogen for {ParentVMModSetting.DisplayName}; mod has no installable data (no CorrespondingFolderPaths).");
            return false;
        }

        var baseAutoGenFolder = Settings.GetEffectiveAutogenMugshotsFolder(_settings);
        var saveFolder = Path.Combine(baseAutoGenFolder, ParentVMModSetting.DisplayName);
        var pngSavePath = Path.Combine(saveFolder, NpcFormKey.ModKey.ToString(), $"{NpcFormKey.ID:X8}.png");

        bool autoGen =
            ParentVMModSetting.DisplayName == VM_Mods.BaseGameModSettingName ||
            ParentVMModSetting.DisplayName == VM_Mods.CreationClubModsettingName;

        // The Internal renderer consults the FaceGen NIF for neither the
        // staleness check (MugshotStalenessChecker ignores legacyNifPath unless
        // the active renderer is Legacy) nor the render itself, so skip the
        // FindNpcNifPath BSA search/extraction on that path. Fired once per
        // tile, it was a dominant CPU cost when opening a mod with hundreds of
        // NPCs — pure wasted work for the (default) Internal renderer. Resolve
        // it lazily, only for Legacy.
        string nifPath = _settings.SelectedRenderer == MugshotRenderer.Internal
            ? string.Empty
            : await _portraitCreator.FindNpcNifPath(NpcFormKey, _parentVMModSetting);

        // Skip regeneration if a fresh PNG already exists for the active renderer.
        if (File.Exists(pngSavePath) &&
            !_stalenessChecker.NeedsRegeneration(pngSavePath, NpcFormKey, nifPath,
                _parentVMModSetting.CorrespondingFolderPaths, autoGen,
                effectiveOutfitIdentityProvider: ComputeOutfitIdentityStamp))
        {
            SetImageSource(pngSavePath, autoGenerated: true);
            await UpdateUIAfterSuccess();
            return true;
        }

        bool generated = false;

        if (_settings.SelectedRenderer == MugshotRenderer.Internal)
        {
            // Tile's source mod — every tile must render its own mod's
            // appearance (not the user's currently-selected mod).
            var sourceMod = _settings.ModSettings.FirstOrDefault(m => m.DisplayName == _parentVMModSetting.DisplayName);
            var missingMeshes = new List<string>();
            var missingTextures = new List<string>();
            var faceGenMismatch = new List<string>();
            var physicsNotices = new List<string>();
            var missingOutfitAssets = new List<string>();
            var dataFolderAssets = new List<string>();
            generated = await _internalMugshotGenerator.GenerateAsync(
                NpcFormKey, sourceMod, pngSavePath, _cancellationToken,
                missingMeshes, missingTextures, faceGenMismatchOut: faceGenMismatch,
                physicsConfigNoticesOut: physicsNotices,
                missingOutfitAssetsOut: missingOutfitAssets,
                dataFolderFallbackAssetsOut: dataFolderAssets);
            ApplyMissingAssetNotifications(missingMeshes, missingTextures,
                faceGenMismatch.Count > 0 ? faceGenMismatch[0] : null);
            ApplyOutfitAssetNotices(missingOutfitAssets, physicsNotices);
            ApplyDataFolderAssetNotices(dataFolderAssets);
            _ = RefreshOutfitNoticeAsync();
        }
        else if (!string.IsNullOrWhiteSpace(nifPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(pngSavePath)!);
            generated = await _portraitCreator.GeneratePortraitAsync(nifPath, _parentVMModSetting.CorrespondingFolderPaths,
                pngSavePath, _cancellationToken);
        }

        if (generated)
        {
            Debug.WriteLine($"Generated mugshot for {NpcFormKey}.");
            SetImageSource(pngSavePath, autoGenerated: true);
            await UpdateUIAfterSuccess();
            return true;
        }

        return false;
    }

    /// <summary>Current depicted-outfit identity stamp for this tile (the NPC
    /// is its own patch target in the Mods menu) — the staleness checker's
    /// v12 comparison input.</summary>
    private string ComputeOutfitIdentityStamp()
    {
        var sourceMod = _settings.ModSettings.FirstOrDefault(m => m.DisplayName == _parentVMModSetting.DisplayName);
        var (includeOutfit, _) = _settings.GetEffectiveAttireFlags(NpcFormKey);
        return _outfitDisplayResolver.ResolveForDisplay(NpcFormKey, NpcFormKey, sourceMod, includeOutfit).IdentityStamp
               + _outfitDisplayResolver.ComputeWigIdentitySuffix(NpcFormKey, sourceMod, includeOutfit);
    }

    /// <summary>Computes the outfit-conflict notice for this tile. Empty =
    /// no conflict. Safe on background threads.</summary>
    private string ComputeOutfitNoticeSafe()
    {
        try
        {
            var sourceMod = _settings.ModSettings.FirstOrDefault(m => m.DisplayName == _parentVMModSetting.DisplayName);
            if (sourceMod == null) return string.Empty;
            var (includeOutfit, _) = _settings.GetEffectiveAttireFlags(NpcFormKey);
            var result = _outfitDisplayResolver.ResolveForDisplay(NpcFormKey, NpcFormKey, sourceMod, includeOutfit);
            if (string.IsNullOrEmpty(result.WarningText)) return string.Empty;

            var sbNotice = new System.Text.StringBuilder(result.WarningText);
            if (!string.IsNullOrEmpty(result.SourceDetail))
            {
                sbNotice.Append("\n\n").Append(L.F("Mods.Mugshots.OutfitNotice.DisplayedOutfit", result.SourceDetail));
            }
            foreach (var approx in result.Approximations)
            {
                sbNotice.Append('\n').Append(L.F("Mods.Mugshots.OutfitNotice.Approximated", approx));
            }
            return sbNotice.ToString();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"ComputeOutfitNoticeSafe failed for {NpcFormKey}: {ex.Message}");
            return string.Empty;
        }
    }

    /// <summary>Recomputes <see cref="OutfitNoticeText"/> off the UI thread
    /// and applies it. Fire-and-forget from load/generation paths.</summary>
    private async Task RefreshOutfitNoticeAsync()
    {
        var notice = await Task.Run(ComputeOutfitNoticeSafe);
        OutfitNoticeText = notice;
        HasOutfitNotice = notice.Length > 0;
    }

    /// <summary>Sets the unified missing-asset overlay state from the two
    /// lists the internal mugshot generator populated. Both empty clears
    /// the overlay; otherwise the overlay shows and the tooltip lists
    /// each kind under its own heading, omitting any section with no
    /// entries so the tooltip stays compact.</summary>
    private void ApplyMissingAssetNotifications(
        IReadOnlyList<string> missingMeshes,
        IReadOnlyList<string> missingTextures,
        string? faceGenMismatch = null)
    {
        _metaMissingMeshes = missingMeshes ?? Array.Empty<string>();
        _metaMissingTextures = missingTextures ?? Array.Empty<string>();
        _metaFaceGenMismatch = string.IsNullOrWhiteSpace(faceGenMismatch) ? null : faceGenMismatch;
        RebuildMissingAssetBadge();
    }

    // --- Mod Issues scan overlay -------------------------------------------
    // The Mod Issues tab annotates tiles with scan-detected problems. The
    // tile's own async image load re-applies metadata-derived notifications
    // (deliberately, even with empty lists, to clear stale state), which would
    // silently wipe a value set from outside — so both sources are STORED and
    // the badge text is recomposed from them after either changes. The
    // recomposition also deduplicates: a path the scan text already lists is
    // dropped from the metadata section (both detectors find the same missing
    // files, and pre-dedupe every such file appeared twice in one tooltip —
    // user-reported 2026-08-21), and the metadata's FaceGen-mismatch paragraph
    // yields to the scan's richer dark-face rows. Metadata-only signals (decode
    // failures, stale render state) keep their lines.
    private IReadOnlyList<string> _metaMissingMeshes = Array.Empty<string>();
    private IReadOnlyList<string> _metaMissingTextures = Array.Empty<string>();
    private string? _metaFaceGenMismatch;
    private string? _scanIssueOverlayText;
    private HashSet<string>? _scanCoveredPaths;
    private bool _scanCoversDarkFace;

    /// <summary>Mod Issues tab only: the scanned mod's plugin(s) whose record
    /// verdicts hit this NPC, shown as the caption's top line (multi-plugin mods;
    /// empty hides the line). Set once at tile creation, before display.</summary>
    [Reactive] public string ScanRecordPluginText { get; set; } = string.Empty;

    /// <summary>Overlays scan-detected issue text onto the missing-asset badge.
    /// Persists across the tile's own metadata refreshes and deliberately
    /// ignores the ShowMissingNpcAssetsIcon display gate — on the Mod Issues
    /// tab the badge IS the content.
    /// <para><paramref name="coveredPaths"/>: the asset paths the scan text
    /// lists; matching entries drop out of the metadata-derived sections so one
    /// file is never reported twice in the same tooltip.
    /// <paramref name="coversDarkFace"/> does the same for the metadata's
    /// FaceGen-mismatch paragraph when the scan carries dark-face /
    /// missing-head-part-plugin rows for this NPC.</para></summary>
    public void ApplyScanIssueOverlay(string text,
        IEnumerable<string>? coveredPaths = null, bool coversDarkFace = false)
    {
        _scanIssueOverlayText = string.IsNullOrWhiteSpace(text) ? null : text;
        _scanCoveredPaths = _scanIssueOverlayText == null
            ? null
            : coveredPaths?.Select(NormalizeForCoverMatch).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _scanCoversDarkFace = _scanIssueOverlayText != null && coversDarkFace;
        RebuildMissingAssetBadge();
    }

    private void RebuildMissingAssetBadge()
    {
        MissingAssetNotificationText = ComposeMissingAssetBadgeText(
            _metaMissingMeshes, _metaMissingTextures, _metaFaceGenMismatch,
            _settings.InternalMugshot.ShowMissingNpcAssetsIcon,
            _scanIssueOverlayText, _scanCoveredPaths, _scanCoversDarkFace);
        HasMissingAssets = MissingAssetNotificationText.Length > 0;
    }

    /// <summary>Pure composition of the missing-asset badge tooltip from its two
    /// sources: render/PNG metadata (gated by the display toggle) and the Mod
    /// Issues scan overlay (never gated — on that tab the badge IS the content).
    /// Metadata mesh/texture lines whose path the scan already lists are dropped,
    /// and the metadata FaceGen-mismatch paragraph is dropped when the scan's
    /// dark-face rows cover it. Internal for tests.</summary>
    internal static string ComposeMissingAssetBadgeText(
        IReadOnlyList<string> metaMissingMeshes,
        IReadOnlyList<string> metaMissingTextures,
        string? metaFaceGenMismatch,
        bool showMetadataSections,
        string? scanText,
        IReadOnlySet<string>? scanCoveredPaths,
        bool scanCoversDarkFace)
    {
        var sb = new System.Text.StringBuilder();
        if (showMetadataSections)
        {
            bool Covered(string p) =>
                scanCoveredPaths is { Count: > 0 } &&
                scanCoveredPaths.Contains(NormalizeForCoverMatch(p));

            var meshes = metaMissingMeshes.Where(p => !Covered(p)).ToList();
            var textures = metaMissingTextures.Where(p => !Covered(p)).ToList();
            bool hasFaceGen = !string.IsNullOrWhiteSpace(metaFaceGenMismatch) && !scanCoversDarkFace;

            if (meshes.Count > 0)
            {
                sb.Append(L.T("Mods.Mugshots.Missing.MeshPaths"));
                foreach (var p in meshes) sb.Append('\n').Append(p);
            }
            if (textures.Count > 0)
            {
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(L.T("Mods.Mugshots.Missing.TexturePaths"));
                foreach (var p in textures) sb.Append('\n').Append(p);
            }
            if (hasFaceGen)
            {
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(metaFaceGenMismatch);
            }
        }
        if (scanText != null)
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(scanText);
        }
        return sb.ToString();
    }

    /// <summary>Comparison form for scan-vs-metadata path matching: both sides
    /// are data-relative game paths, but separators/leading slashes can differ
    /// between the renderer's stamps and the scanner's regularized rows.</summary>
    private static string NormalizeForCoverMatch(string path)
        => path.Replace('/', '\\').TrimStart('\\').Trim();

    // Outfit twin of the pair above: scan-detected outfit/headgear issues route
    // to the Missing Outfit Assets badge, survive ApplyOutfitAssetNotices'
    // deliberate rebuild-from-metadata the same way, and dedupe the same way —
    // except outfit metadata entries are prose lines rather than bare paths, so
    // a line is dropped when it CONTAINS a scan-listed path. Physics-config
    // notices are never dropped (the scan has no physics coverage).
    private IReadOnlyList<string> _metaMissingOutfitAssets = Array.Empty<string>();
    private IReadOnlyList<string> _metaPhysicsNotices = Array.Empty<string>();
    private string? _scanOutfitOverlayText;
    private HashSet<string>? _scanOutfitCoveredPaths;

    /// <summary>Overlays scan-detected OUTFIT issue text onto the missing-outfit-assets
    /// badge. See <see cref="ApplyScanIssueOverlay"/> for the semantics.</summary>
    public void ApplyScanOutfitIssueOverlay(string text, IEnumerable<string>? coveredPaths = null)
    {
        _scanOutfitOverlayText = string.IsNullOrWhiteSpace(text) ? null : text;
        _scanOutfitCoveredPaths = _scanOutfitOverlayText == null
            ? null
            : coveredPaths?.Select(NormalizeForCoverMatch).ToHashSet(StringComparer.OrdinalIgnoreCase);
        RebuildOutfitAssetBadge();
    }

    private void RebuildOutfitAssetBadge()
    {
        MissingOutfitAssetsText = ComposeOutfitAssetBadgeText(
            _metaMissingOutfitAssets, _metaPhysicsNotices,
            _settings.InternalMugshot.ShowMissingOutfitAssetsIcon,
            _scanOutfitOverlayText, _scanOutfitCoveredPaths);
        HasMissingOutfitAssets = MissingOutfitAssetsText.Length > 0;
    }

    /// <summary>Outfit twin of <see cref="ComposeMissingAssetBadgeText"/>.
    /// Internal for tests.</summary>
    internal static string ComposeOutfitAssetBadgeText(
        IReadOnlyList<string> metaMissingOutfitAssets,
        IReadOnlyList<string> metaPhysicsNotices,
        bool showMetadataSections,
        string? scanText,
        IReadOnlySet<string>? scanCoveredPaths)
    {
        var sb = new System.Text.StringBuilder();
        if (showMetadataSections)
        {
            bool LineCovered(string line)
            {
                if (scanCoveredPaths is not { Count: > 0 }) return false;
                string normalized = line.Replace('/', '\\');
                foreach (var covered in scanCoveredPaths)
                {
                    if (normalized.Contains(covered, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }

            var assets = metaMissingOutfitAssets.Where(l => !LineCovered(l)).ToList();
            if (assets.Count > 0)
            {
                sb.Append(L.T("Mods.Mugshots.Missing.OutfitAssets"));
                foreach (var p in assets) sb.Append('\n').Append(p);
            }
            if (metaPhysicsNotices.Count > 0)
            {
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(L.T("Mods.Mugshots.Missing.PhysicsConfig"))
                  .Append("\n - ")
                  .Append(string.Join("\n - ", metaPhysicsNotices));
            }
        }
        if (scanText != null)
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(scanText);
        }
        return sb.ToString();
    }

    /// <summary>Sets the outfit-asset badge from render output or stamped
    /// metadata: missing outfit/headgear meshes+textures (re-render-eligible) and/or
    /// stale-physics-config links (informational). Always applied (even with both
    /// empty) so regenerating a fixed mod clears a previous notice.</summary>
    private void ApplyOutfitAssetNotices(
        IReadOnlyList<string>? missingOutfitAssets,
        IReadOnlyList<string>? physicsNotices)
    {
        _metaMissingOutfitAssets = missingOutfitAssets ?? Array.Empty<string>();
        _metaPhysicsNotices = physicsNotices ?? Array.Empty<string>();
        RebuildOutfitAssetBadge();
    }

    /// <summary>Sets the data-folder-asset badge from render output or stamped
    /// metadata; see VM_NpcsMenuMugshot's twin for semantics. No scan-overlay
    /// merge — the Mod Issues scan doesn't feed this badge. The immediate text
    /// lists paths only; a background pass then re-composes it with each asset's
    /// supplying mod folder(s) cross-referenced from the parent Mods folder
    /// (the stamp itself stays paths-only — provider names would go stale
    /// inside PNGs, and the tooltip is only read on hover, long after the
    /// enrichment lands).</summary>
    private void ApplyDataFolderAssetNotices(IReadOnlyList<string>? dataFolderAssets)
    {
        int version = System.Threading.Interlocked.Increment(ref _dataFolderNoticeVersion);
        if (dataFolderAssets is not { Count: > 0 }
            || !_settings.InternalMugshot.ShowDataFolderAssetsIcon)
        {
            HasDataFolderAssets = false;
            DataFolderAssetsText = string.Empty;
            return;
        }

        DataFolderAssetsText = DataFolderAssetAttributor.ComposeNoticeText(
            _parentVMModSetting.DisplayName, dataFolderAssets, providersByPath: null);
        HasDataFolderAssets = true;
        _ = EnrichDataFolderAssetNoticesAsync(dataFolderAssets, version);
    }

    /// <summary>Guards a stale enrichment from overwriting a newer notice set
    /// (tiles re-apply notices on regeneration while a lookup may be in flight).</summary>
    private int _dataFolderNoticeVersion;

    private async Task EnrichDataFolderAssetNoticesAsync(IReadOnlyList<string> paths, int version)
    {
        try
        {
            var providers = await Task.Run(() =>
            {
                var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in paths)
                {
                    if (!map.ContainsKey(p)) map[p] = _dataFolderAttributor.GetProviders(p);
                }
                return map;
            }).ConfigureAwait(false);

            if (providers.Values.All(v => v.Count == 0)) return; // nothing attributable — keep the paths-only text
            if (System.Threading.Volatile.Read(ref _dataFolderNoticeVersion) != version) return;
            DataFolderAssetsText = DataFolderAssetAttributor.ComposeNoticeText(
                _parentVMModSetting.DisplayName, paths, providers);
        }
        catch (Exception ex)
        {
            // Attribution is a nicety; the paths-only tooltip stands.
            Debug.WriteLine($"EnrichDataFolderAssetNotices failed for {NpcFormKey}: {ex.Message}");
        }
    }

    /// <summary>Builds the placeholder tooltip body listing where NPC2 looks
    /// for (and writes) this NPC's mugshot under each source. Mirrors the path
    /// conventions used by the priority loop in <see cref="LoadRealImageAsync"/>
    /// and <see cref="BatchMugshotGenerator"/>: curated images live under the
    /// mod's MugShotFolderPaths, FaceFinder images in the FaceFinder cache, and
    /// auto-generated images in the AutoGen folder — all keyed by
    /// <c>&lt;Plugin&gt;\{FormID:X8}</c>.</summary>
    private string BuildExpectedPathsTooltip()
    {
        var modKey = NpcFormKey.ModKey.ToString();
        var fileStem = $"{NpcFormKey.ID:X8}";
        var sb = new System.Text.StringBuilder();

        sb.Append(L.T("Mods.Mugshots.ExpectedPaths.Header"));

        // Curated (user-supplied) mugshots: <MugshotFolder>\<Plugin>\<FormID>.png
        sb.Append("\n\n").Append(L.T("Mods.Mugshots.ExpectedPaths.Curated"));
        var mugFolders = _parentVMModSetting.MugShotFolderPaths;
        if (mugFolders != null && mugFolders.Count > 0)
        {
            foreach (var folder in mugFolders)
            {
                sb.Append('\n').Append(Path.Combine(folder, modKey, $"{fileStem}.png"));
            }
        }
        else if (!string.IsNullOrWhiteSpace(_settings.MugshotsFolder))
        {
            // No curated folder is linked yet (none exists on disk at
            // <MugshotsFolder>\<ModName>), so show the conventional location NPC2
            // would discover a curated image at if one were dropped there.
            sb.Append('\n').Append(Path.Combine(
                _settings.MugshotsFolder, _parentVMModSetting.DisplayName, modKey, $"{fileStem}.png"));
        }
        else
        {
            sb.Append('\n').Append(L.T("Mods.Mugshots.ExpectedPaths.NoMugshotsFolder"));
        }

        // FaceFinder cache: <FaceFinderCache>\<ModName>\<Plugin>\<FormID>.<ext>
        var faceFinderPath = Path.Combine(
            BatchMugshotGenerator.GetFaceFinderModFolder(_settings, _parentVMModSetting.DisplayName),
            modKey, $"{fileStem}.png");
        sb.Append("\n\n").Append(L.T("Mods.Mugshots.ExpectedPaths.FaceFinderCache")).Append('\n').Append(faceFinderPath);

        // Auto-generated: <AutoGenMugshots>\<ModName>\<Plugin>\<FormID>.png
        var autoGenPath = BatchMugshotGenerator.GetAutoGenSavePath(
            _settings, _parentVMModSetting.DisplayName, NpcFormKey);
        sb.Append("\n\n").Append(L.T("Mods.Mugshots.ExpectedPaths.AutoGenerated")).Append('\n').Append(autoGenPath);

        return sb.ToString();
    }

    private void SetImageSource(string path, bool autoGenerated = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        // This is the key to updating the UI from a background thread.
        // We create and freeze the BitmapImage, which makes it thread-safe.
        var bitmap = new BitmapImage();
        // Load the image via a FileStream to bypass WPF's URI caching.
        // This ensures that if the file is overwritten on disk, we load the new version.
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read))
        {
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad; // needed to release the file lock after loading
            bitmap.StreamSource = stream;
            bitmap.EndInit();
        }

        bitmap.Freeze(); // IMPORTANT: Makes the image cross-thread accessible
        this.MugshotSource = bitmap;
        this.ImagePath = path;
        this.HasMugshot = true;
        IsShowingAutoGenerated = autoGenerated;
        
        var (pixelWidth, pixelHeight, dipWidth, dipHeight) = ImagePacker.GetImageDimensions(path);
        OriginalPixelWidth = pixelWidth;
        OriginalPixelHeight = pixelHeight;
        OriginalDipWidth = dipWidth;
        OriginalDipHeight = dipHeight;
        OriginalDipDiagonal = Math.Sqrt(dipWidth * dipWidth + dipHeight * dipHeight);
        // Preserve the display size the packer already gave the placeholder this
        // image replaces — otherwise a freshly generated mugshot momentarily
        // balloons to its native resolution (the tile Border binds Width/Height
        // to these) until the next packer pass. The Border's UniformToFill makes
        // the new image fill the existing box cleanly. Original* above is still
        // updated so the final repack (fired by OnTileGenerationComplete once
        // generation finishes) computes the correct size from native dims. Only
        // adopt native dims when no display size has been assigned yet.
        if (ImageWidth == 0 && ImageHeight == 0)
        {
            ImageWidth = OriginalDipWidth;
            ImageHeight = OriginalDipHeight;
        }
    }

    private void SetImageSourceFromMemory(byte[] imageData)
    {
        if (imageData == null || imageData.Length == 0) return;

        var bitmap = new BitmapImage();
        using (var stream = new MemoryStream(imageData))
        {
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
        }

        bitmap.Freeze();

        this.MugshotSource = bitmap;
        this.ImagePath = "in-memory";
        IsShowingAutoGenerated = false;
        this.HasMugshot = true; // A real image was loaded

        // Header dimensions; the bitmap decoded above from the same bytes is the fallback.
        if (!ImageHeaderReader.TryGetDimensions(imageData, out int width, out int height))
        {
            width = bitmap.PixelWidth;
            height = bitmap.PixelHeight;
        }
        OriginalPixelWidth = width;
        OriginalPixelHeight = height;
        OriginalDipWidth = width;
        OriginalDipHeight = height;
        OriginalDipDiagonal = Math.Sqrt(OriginalDipWidth * OriginalDipWidth + OriginalDipHeight * OriginalDipHeight);
        

    }

    private (string? gameName, string? modId) ParseMetaIni(string filePath)
    {
        string? gameName = null;
        string? modId = null;
        try
        {
            var lines = File.ReadAllLines(filePath);
            foreach (var line in lines)
            {
                if (line.StartsWith("gameName=", StringComparison.OrdinalIgnoreCase))
                {
                    gameName = line.Split('=').Last().Trim();
                    // Add special case for SkyrimSE
                    if (gameName.Equals("SkyrimSE", StringComparison.OrdinalIgnoreCase))
                    {
                        gameName = "skyrimspecialedition";
                    }
                }
                else if (line.StartsWith("modid=", StringComparison.OrdinalIgnoreCase))
                {
                    modId = line.Split('=').Last().Trim();
                }

                if (gameName != null && modId != null) break;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error parsing {filePath}: {ExceptionLogger.GetExceptionStack(ex)}");
        }

        return (gameName, modId);
    }

    public void Dispose()
    {
        // Tear down a live viewport with its own GL context current (via the
        // view's ViewShutdownRequested handler) before the tile dies — mods
        // tiles are disposed on every mod switch. Live-tile state is
        // transient by design: a fresh tile set starts static.
        DeactivateLiveTile();
        _disposables.Dispose();
    }
}