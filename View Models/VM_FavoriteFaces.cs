using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading.Tasks;
using System.Windows;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Views;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Splat;

namespace NPC_Plugin_Chooser_2.View_Models;

public class VM_FavoriteFaces : ReactiveObject, IActivatableViewModel, IDisposable, ISearchFilterHost
{
    public delegate VM_FavoriteFaces Factory(FavoriteFacesMode mode, VM_NpcsMenuSelection? targetNpcForApply);
    
    public enum FavoriteFacesMode
    {
        Share, // Launched from global "Favs" button
        Apply // Launched from NPC context menu to apply a favorite
    }

    // Dependencies
    private readonly Settings _settings;
    private readonly EnvironmentStateProvider _environmentStateProvider;
    private readonly NpcConsistencyProvider _consistencyProvider;
    private readonly VM_NpcSelectionBar _npcsViewModel;
    private readonly VM_Mods _modsViewModel;
    private readonly Lazy<VM_MainWindow> _lazyMainWindowVm;
    private readonly VM_NpcsMenuSelection? _targetNpcForApply;
    private readonly FavoriteMugshotFactory _favoriteMugshotFactory;
    private readonly RecordHandler _recordHandler;
    private readonly CompositeDisposable _disposables = new();
    private CancellationTokenSource? _imageLoadCts;
    private readonly SerialDisposable _tileSizeWatch = new();
    private bool _loadingFavorites;

    // Call after any change to Settings.FavoriteFaces (UI thread): open Favorites windows and the
    // mugshot menus in the NPC and Mods views follow it.
    private static readonly Subject<Unit> FavoritesChangedSubject = new();
    public static IObservable<Unit> FavoritesChanged => FavoritesChangedSubject;
    public static void NotifyFavoritesChanged() => FavoritesChangedSubject.OnNext(Unit.Default);

    public ViewModelActivator Activator { get; } = new();
    public FavoriteFacesMode Mode { get; }
    public bool IsShareMode => Mode == FavoriteFacesMode.Share;
    public bool IsApplyMode => Mode == FavoriteFacesMode.Apply;

    // UI Properties
    // One notification per load or filter pass instead of one per favorite.
    public BulkObservableCollection<VM_SummaryMugshot> FavoriteMugshots { get; } = new();
    public BulkObservableCollection<VM_SummaryMugshot> FilteredFavoriteMugshots { get; } = new();
    [Reactive] public VM_SummaryMugshot? SelectedMugshot { get; set; }
    [Reactive] public VM_NpcsMenuSelection? CurrentTargetNpc { get; private set; }

    // --- Filter Properties (mirrors the NPCs menu's multi-field filter) ---
    // Display-only sentinel for the group filter; never saved (compared only with items of this list).
    private static string AllFavoritesGroup => L.T("Favorites.Groups.AllFavorites");

    [Reactive] public FavoriteFaceSearchType SearchType1 { get; set; } = FavoriteFaceSearchType.Name;
    [Reactive] public FavoriteFaceSearchType SearchType2 { get; set; } = FavoriteFaceSearchType.Mod;
    [Reactive] public FavoriteFaceSearchType SearchType3 { get; set; } = FavoriteFaceSearchType.Group;

    [Reactive] public string SearchText1 { get; set; } = string.Empty;
    [Reactive] public string SearchText2 { get; set; } = string.Empty;
    [Reactive] public string SearchText3 { get; set; } = string.Empty;

    // Per-row Is / Is Not — inverts that row's predicate before it joins the AND/OR set.
    [Reactive] public FilterInversionType SearchInversion1 { get; set; } = FilterInversionType.Is;
    [Reactive] public FilterInversionType SearchInversion2 { get; set; } = FilterInversionType.Is;
    [Reactive] public FilterInversionType SearchInversion3 { get; set; } = FilterInversionType.Is;

    [Reactive] public GenderFilterType SelectedGenderFilter1 { get; set; } = GenderFilterType.Any;
    [Reactive] public GenderFilterType SelectedGenderFilter2 { get; set; } = GenderFilterType.Any;
    [Reactive] public GenderFilterType SelectedGenderFilter3 { get; set; } = GenderFilterType.Any;

    [Reactive] public UniquenessFilterType SelectedUniquenessFilter1 { get; set; } = UniquenessFilterType.Any;
    [Reactive] public UniquenessFilterType SelectedUniquenessFilter2 { get; set; } = UniquenessFilterType.Any;
    [Reactive] public UniquenessFilterType SelectedUniquenessFilter3 { get; set; } = UniquenessFilterType.Any;

    [Reactive] public string? SelectedGroupFilter1 { get; set; }
    [Reactive] public string? SelectedGroupFilter2 { get; set; }
    [Reactive] public string? SelectedGroupFilter3 { get; set; }

    [Reactive] public SearchLogic CurrentSearchLogic { get; set; } = SearchLogic.AND;
    [Reactive] public bool HideUsedFaces { get; set; }

    // Per-row input-control visibility (mirrors NpcsView: the row's text box
    // collapses and the matching combo shows when the selected type needs a picker).
    [ObservableAsProperty] public bool IsGenderSearch1 { get; }
    [ObservableAsProperty] public bool IsGenderSearch2 { get; }
    [ObservableAsProperty] public bool IsGenderSearch3 { get; }
    [ObservableAsProperty] public bool IsUniquenessSearch1 { get; }
    [ObservableAsProperty] public bool IsUniquenessSearch2 { get; }
    [ObservableAsProperty] public bool IsUniquenessSearch3 { get; }
    [ObservableAsProperty] public bool IsGroupSearch1 { get; }
    [ObservableAsProperty] public bool IsGroupSearch2 { get; }
    [ObservableAsProperty] public bool IsGroupSearch3 { get; }
    [ObservableAsProperty] public Func<IEnumerable<string?>>? SearchOptions1 { get; }
    [ObservableAsProperty] public Func<IEnumerable<string?>>? SearchOptions2 { get; }
    [ObservableAsProperty] public Func<IEnumerable<string?>>? SearchOptions3 { get; }

    [ObservableAsProperty] public bool IsRaceSearch1 { get; }
    [ObservableAsProperty] public bool IsRaceSearch2 { get; }
    [ObservableAsProperty] public bool IsRaceSearch3 { get; }

    // Distinct race Names + EditorIDs for the Race filter's editable combo, read from
    // Settings.CachedFilterRaces (the NPCs menu populates that cache during init).
    public ObservableCollection<string> AvailableRaces { get; } = new();

    public ReactiveCommand<Unit, Unit> ClearFiltersCommand { get; }

    // --- Favorite Groups (a separate namespace from NPC groups; members are
    // favorite faces, keyed by their (source NpcFormKey, ModName) pair) ---
    [Reactive] public string SelectedFavoriteGroupName { get; set; } = string.Empty;
    public ObservableCollection<string> AvailableFavoriteGroups { get; } = new();
    public ReactiveCommand<Unit, Unit> AddCurrentFavoriteToGroupCommand { get; }
    public ReactiveCommand<Unit, Unit> RemoveCurrentFavoriteFromGroupCommand { get; }
    public ReactiveCommand<Unit, Unit> AddAllVisibleFavoritesToGroupCommand { get; }
    public ReactiveCommand<Unit, Unit> RemoveAllVisibleFavoritesFromGroupCommand { get; }

    // --- Batch actions (whole-mod favorite add/remove) ---
    public ReactiveCommand<Unit, Unit> AddAllFavoritesFromModCommand { get; }
    public ReactiveCommand<Unit, Unit> RemoveAllFavoritesFromModCommand { get; }

    // Lazily-built source-NPC lookup used to resolve Gender/Uniqueness/Race for a
    // favorite from the main menu's NPC view models. AllNpcs is stable for the
    // window's lifetime, so building it once is safe.
    private Dictionary<FormKey, VM_NpcsMenuSelection>? _sourceNpcMap;

    // Source NPCs that aren't in the load order, read from the favorite's own mod.
    private readonly Dictionary<(FormKey Npc, string Mod), NpcDisplayData?> _modSourceData = new();

    // Zoom Control Properties
    [Reactive] public double ZoomLevel { get; set; }
    [Reactive] public bool IsZoomLocked { get; set; }
    private readonly ISubject<Unit> _refreshImageSizesSubject = new Subject<Unit>();
    public IObservable<Unit> RefreshImageSizesObservable => _refreshImageSizesSubject.AsObservable();
    [Reactive] public bool HasUserManuallyZoomed { get; set; }
    private const double _minZoomPercentage = 1.0;
    private const double _maxZoomPercentage = 1000.0;
    private const double _zoomStepPercentage = 2.5;
    public int MaxMugshotsToFit => _settings.MaxMugshotsToFit;

    // Commands
    public ReactiveCommand<Unit, Unit> ApplyCommand { get; }
    public ReactiveCommand<Unit, Unit> MakeAvailableCommand { get; }
    public ReactiveCommand<Unit, Unit> ShareWithNpcCommand { get; }
    public ReactiveCommand<Unit, Unit> RemoveFromFavoritesCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelCommand { get; } // For Apply mode
    public ReactiveCommand<Unit, Unit> CloseCommand { get; } // For Share mode
    public ReactiveCommand<Unit, Unit> ZoomInCommand { get; }
    public ReactiveCommand<Unit, Unit> ZoomOutCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetZoomCommand { get; }
    
    public delegate VM_SummaryMugshot FavoriteMugshotFactory(
        string imagePath,
        FormKey targetNpcFormKey,
        FormKey sourceNpcFormKey,
        string npcDisplayName,
        string modDisplayName,
        string sourceNpcDisplayName,
        bool isGuest, bool isAmbiguous, bool hasIssue, string issueText, bool hasNoData, string noDataText, bool hasMugshot,
        VM_ModSetting? associatedModSetting
    );

    public delegate void CloseWindowAction();

    public event CloseWindowAction? RequestClose;

    public VM_FavoriteFaces(
        Settings settings,
        EnvironmentStateProvider environmentStateProvider,
        NpcConsistencyProvider consistencyProvider,
        VM_NpcSelectionBar npcsViewModel,
        VM_Mods modsViewModel,
        Lazy<VM_MainWindow> lazyMainWindowVm,
        FavoriteFacesMode mode,
        VM_NpcsMenuSelection? targetNpcForApply,
        FavoriteMugshotFactory favoriteMugshotFactory,
        RecordHandler recordHandler)
    {
        _settings = settings;
        _environmentStateProvider = environmentStateProvider;
        _consistencyProvider = consistencyProvider;
        _npcsViewModel = npcsViewModel;
        _modsViewModel = modsViewModel;
        _lazyMainWindowVm = lazyMainWindowVm;
        _favoriteMugshotFactory = favoriteMugshotFactory;
        _recordHandler = recordHandler;
        Mode = mode;
        _targetNpcForApply = targetNpcForApply;
        
        if (Mode == FavoriteFacesMode.Apply)
        {
            CurrentTargetNpc = _targetNpcForApply;
        }
        else // Share Mode
        {
            _npcsViewModel.WhenAnyValue(x => x.SelectedNpc)
                .BindTo(this, x => x.CurrentTargetNpc)
                .DisposeWith(_disposables);
        }

        var canExecuteWithSelection = this.WhenAnyValue(x => x.SelectedMugshot)
            .Select(mugshot => mugshot != null);

        ApplyCommand = ReactiveCommand.Create(ApplyFavorite, canExecuteWithSelection).DisposeWith(_disposables);
        MakeAvailableCommand = ReactiveCommand.Create(MakeFavoriteAvailable, canExecuteWithSelection)
            .DisposeWith(_disposables);
        ShareWithNpcCommand = ReactiveCommand.Create(ShareFavoriteWithNpc, canExecuteWithSelection)
            .DisposeWith(_disposables);
        RemoveFromFavoritesCommand = ReactiveCommand.Create(RemoveSelectedFavorite, canExecuteWithSelection)
            .DisposeWith(_disposables);
        CancelCommand = ReactiveCommand.Create(() => RequestClose?.Invoke()).DisposeWith(_disposables);
        CloseCommand = ReactiveCommand.Create(() => RequestClose?.Invoke()).DisposeWith(_disposables);

        // --- Favorite Group commands ---
        var canActOnCurrentFavorite = this.WhenAnyValue(
            x => x.SelectedMugshot,
            x => x.SelectedFavoriteGroupName,
            (mugshot, groupName) => mugshot != null && !string.IsNullOrWhiteSpace(groupName));
        var canActOnVisibleFavorites = this.WhenAnyValue(
            x => x.FilteredFavoriteMugshots.Count,
            x => x.SelectedFavoriteGroupName,
            (count, groupName) => count > 0 && !string.IsNullOrWhiteSpace(groupName));

        AddCurrentFavoriteToGroupCommand =
            ReactiveCommand.Create(AddCurrentFavoriteToGroup, canActOnCurrentFavorite).DisposeWith(_disposables);
        RemoveCurrentFavoriteFromGroupCommand =
            ReactiveCommand.Create(RemoveCurrentFavoriteFromGroup, canActOnCurrentFavorite).DisposeWith(_disposables);
        AddAllVisibleFavoritesToGroupCommand =
            ReactiveCommand.Create(AddAllVisibleFavoritesToGroup, canActOnVisibleFavorites).DisposeWith(_disposables);
        RemoveAllVisibleFavoritesFromGroupCommand =
            ReactiveCommand.Create(RemoveAllVisibleFavoritesFromGroup, canActOnVisibleFavorites).DisposeWith(_disposables);

        // --- Batch action commands (always available: they pick their own mod) ---
        AddAllFavoritesFromModCommand =
            ReactiveCommand.Create(() => RunBatchModFavoriteAction(FavoriteBatchAction.Add)).DisposeWith(_disposables);
        RemoveAllFavoritesFromModCommand =
            ReactiveCommand.Create(() => RunBatchModFavoriteAction(FavoriteBatchAction.Remove)).DisposeWith(_disposables);

        // Clear Filters Command — the "Clear" button beside the AND/OR radios. Shares its
        // body with the Ctrl+Shift+C hotkey so the two can never drift apart.
        ClearFiltersCommand = ReactiveCommand.Create(ClearSearchFilters).DisposeWith(_disposables);

        // Zoom setup
        ZoomLevel = Math.Max(_minZoomPercentage, Math.Min(_maxZoomPercentage, _settings.NpcsViewZoomLevel));
        IsZoomLocked = _settings.NpcsViewIsZoomLocked;

        ZoomInCommand = ReactiveCommand.Create(() =>
        {
            HasUserManuallyZoomed = true;
            ZoomLevel = Math.Min(_maxZoomPercentage, ZoomLevel + _zoomStepPercentage);
        }).DisposeWith(_disposables);
        ZoomOutCommand = ReactiveCommand.Create(() =>
        {
            HasUserManuallyZoomed = true;
            ZoomLevel = Math.Max(_minZoomPercentage, ZoomLevel - _zoomStepPercentage);
        }).DisposeWith(_disposables);
        ResetZoomCommand = ReactiveCommand.Create(() =>
        {
            IsZoomLocked = false;
            HasUserManuallyZoomed = false;
            _refreshImageSizesSubject.OnNext(Unit.Default);
        }).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.ZoomLevel).Skip(1).Throttle(TimeSpan.FromMilliseconds(100))
            .Subscribe(zoom =>
            {
                if (IsZoomLocked || HasUserManuallyZoomed) _refreshImageSizesSubject.OnNext(Unit.Default);
            }).DisposeWith(_disposables);

        // Per-row input-control visibility (which picker/textbox to show).
        this.WhenAnyValue(x => x.SearchType1).Select(t => t == FavoriteFaceSearchType.Gender)
            .ToPropertyEx(this, x => x.IsGenderSearch1).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType2).Select(t => t == FavoriteFaceSearchType.Gender)
            .ToPropertyEx(this, x => x.IsGenderSearch2).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType3).Select(t => t == FavoriteFaceSearchType.Gender)
            .ToPropertyEx(this, x => x.IsGenderSearch3).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType1).Select(t => t == FavoriteFaceSearchType.Uniqueness)
            .ToPropertyEx(this, x => x.IsUniquenessSearch1).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType2).Select(t => t == FavoriteFaceSearchType.Uniqueness)
            .ToPropertyEx(this, x => x.IsUniquenessSearch2).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType3).Select(t => t == FavoriteFaceSearchType.Uniqueness)
            .ToPropertyEx(this, x => x.IsUniquenessSearch3).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType1).Select(t => t == FavoriteFaceSearchType.Group)
            .ToPropertyEx(this, x => x.IsGroupSearch1).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType2).Select(t => t == FavoriteFaceSearchType.Group)
            .ToPropertyEx(this, x => x.IsGroupSearch2).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType3).Select(t => t == FavoriteFaceSearchType.Group)
            .ToPropertyEx(this, x => x.IsGroupSearch3).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType1).Select(GetSearchOptions)
            .ToPropertyEx(this, x => x.SearchOptions1).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType2).Select(GetSearchOptions)
            .ToPropertyEx(this, x => x.SearchOptions2).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType3).Select(GetSearchOptions)
            .ToPropertyEx(this, x => x.SearchOptions3).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.SearchType1).Select(t => t == FavoriteFaceSearchType.Race)
            .ToPropertyEx(this, x => x.IsRaceSearch1).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType2).Select(t => t == FavoriteFaceSearchType.Race)
            .ToPropertyEx(this, x => x.IsRaceSearch2).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType3).Select(t => t == FavoriteFaceSearchType.Race)
            .ToPropertyEx(this, x => x.IsRaceSearch3).DisposeWith(_disposables);

        // Seed the Race combo from the shared cache the NPCs menu builds during init.
        foreach (var race in _settings.CachedFilterRaces)
            AvailableRaces.Add(race);

        // When a row's type changes, clear inputs that no longer apply so a hidden
        // filter can't silently keep narrowing results (mirrors NpcsView).
        this.WhenAnyValue(x => x.SearchType1).ObserveOn(RxApp.MainThreadScheduler).Subscribe(type =>
        {
            if (type is FavoriteFaceSearchType.Group or FavoriteFaceSearchType.Gender or FavoriteFaceSearchType.Uniqueness)
                SearchText1 = string.Empty;
            if (type != FavoriteFaceSearchType.Group) SelectedGroupFilter1 = null;
        }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType2).ObserveOn(RxApp.MainThreadScheduler).Subscribe(type =>
        {
            if (type is FavoriteFaceSearchType.Group or FavoriteFaceSearchType.Gender or FavoriteFaceSearchType.Uniqueness)
                SearchText2 = string.Empty;
            if (type != FavoriteFaceSearchType.Group) SelectedGroupFilter2 = null;
        }).DisposeWith(_disposables);
        this.WhenAnyValue(x => x.SearchType3).ObserveOn(RxApp.MainThreadScheduler).Subscribe(type =>
        {
            if (type is FavoriteFaceSearchType.Group or FavoriteFaceSearchType.Gender or FavoriteFaceSearchType.Uniqueness)
                SearchText3 = string.Empty;
            if (type != FavoriteFaceSearchType.Group) SelectedGroupFilter3 = null;
        }).DisposeWith(_disposables);

        // Normalize deserialized group sets to case-insensitive membership (JSON
        // round-trips a HashSet with the default comparer), then seed the combos.
        foreach (var assignment in _settings.FavoriteFacesGroupAssignments)
        {
            if (!Equals(assignment.Groups.Comparer, StringComparer.OrdinalIgnoreCase))
                assignment.Groups = new HashSet<string>(assignment.Groups, StringComparer.OrdinalIgnoreCase);
        }
        UpdateAvailableFavoriteGroups();

        // Update the shared settings before the window can close, independently of search throttling.
        HideUsedFaces = _settings.HideUsedFavoriteFaces;
        this.WhenAnyValue(x => x.HideUsedFaces).Skip(1)
            .Subscribe(hide =>
            {
                _settings.HideUsedFavoriteFaces = hide;
                ApplyFilters();
            })
            .DisposeWith(_disposables);

        // Filter subscription — recompute the filtered set when any row (or the
        // AND/OR logic) changes. Each row bundles its 6 inputs into one Unit stream.
        var filter1Changes = this.WhenAnyValue(
            x => x.SearchText1, x => x.SearchType1, x => x.SearchInversion1, x => x.SelectedGenderFilter1, x => x.SelectedUniquenessFilter1, x => x.SelectedGroupFilter1,
            (_, _, _, _, _, _) => Unit.Default);
        var filter2Changes = this.WhenAnyValue(
            x => x.SearchText2, x => x.SearchType2, x => x.SearchInversion2, x => x.SelectedGenderFilter2, x => x.SelectedUniquenessFilter2, x => x.SelectedGroupFilter2,
            (_, _, _, _, _, _) => Unit.Default);
        var filter3Changes = this.WhenAnyValue(
            x => x.SearchText3, x => x.SearchType3, x => x.SearchInversion3, x => x.SelectedGenderFilter3, x => x.SelectedUniquenessFilter3, x => x.SelectedGroupFilter3,
            (_, _, _, _, _, _) => Unit.Default);
        var logicChanges = this.WhenAnyValue(x => x.CurrentSearchLogic).Select(_ => Unit.Default);

        // Bulk changes (including Clear All) raise one event per NPC. Filter once per burst.
        var selectionChanges = _consistencyProvider.NpcSelectionChanged
            .Where(_ => HideUsedFaces)
            .Select(_ => Unit.Default);

        Observable.Merge(filter1Changes, filter2Changes, filter3Changes, logicChanges, selectionChanges)
            .Throttle(TimeSpan.FromMilliseconds(150))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => ApplyFilters())
            .DisposeWith(_disposables);

        // Also refresh filters when the source collection changes
        FavoriteMugshots.CollectionChanged += (s, e) => ApplyFilters();

        FavoritesChangedSubject
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => SyncWithSettings())
            .DisposeWith(_disposables);

        this.WhenActivated((CompositeDisposable d) => { LoadFavoritesAsync().ConfigureAwait(false); });
    }

    /// <summary>
    /// Backs both the "Clear" button and the Ctrl+Shift+C hotkey: resets the filter *values*,
    /// leaving the chosen search-field types (and the AND/OR logic) in place. See
    /// <see cref="ISearchFilterHost.ClearSearchFilters"/>.
    ///
    /// Every value is reset regardless of which type its row is currently showing, since a
    /// stale value on a hidden control would come back into effect the moment the user
    /// reselects that type. Unlike the NPCs view, every type offered here has a neutral value
    /// (blank text, no group, Gender/Uniqueness "Any"), so no row ever has to give up its type.
    ///
    /// The setters feed the throttled pipeline in the constructor, so this coalesces into a
    /// single <see cref="ApplyFilters"/> pass.
    /// </summary>
    public void ClearSearchFilters()
    {
        SearchText1 = string.Empty;
        SearchText2 = string.Empty;
        SearchText3 = string.Empty;
        SelectedGroupFilter1 = null;
        SelectedGroupFilter2 = null;
        SelectedGroupFilter3 = null;
        SelectedGenderFilter1 = GenderFilterType.Any;
        SelectedGenderFilter2 = GenderFilterType.Any;
        SelectedGenderFilter3 = GenderFilterType.Any;
        SelectedUniquenessFilter1 = UniquenessFilterType.Any;
        SelectedUniquenessFilter2 = UniquenessFilterType.Any;
        SelectedUniquenessFilter3 = UniquenessFilterType.Any;
        SearchInversion1 = FilterInversionType.Is;
        SearchInversion2 = FilterInversionType.Is;
        SearchInversion3 = FilterInversionType.Is;
    }

    private void ApplyFilters()
    {
        var predicates = new List<Func<VM_SummaryMugshot, bool>>();
        AddRowPredicate(SearchType1, SearchInversion1, SearchText1, SelectedGenderFilter1, SelectedUniquenessFilter1, SelectedGroupFilter1, predicates);
        AddRowPredicate(SearchType2, SearchInversion2, SearchText2, SelectedGenderFilter2, SelectedUniquenessFilter2, SelectedGroupFilter2, predicates);
        AddRowPredicate(SearchType3, SearchInversion3, SearchText3, SelectedGenderFilter3, SelectedUniquenessFilter3, SelectedGroupFilter3, predicates);

        IEnumerable<VM_SummaryMugshot> results = FavoriteMugshots;
        if (HideUsedFaces)
        {
            var faceUsage = _consistencyProvider.FaceUsage;
            bool IsUsed(VM_SummaryMugshot m) => faceUsage.GetUsers(m.SourceNpcFormKey, m.ModDisplayName).Count > 0;
            results = results.Where(m => !IsUsed(m));
            if (SelectedMugshot is { } selected && IsUsed(selected))
            {
                selected.IsSelected = false;
                SelectedMugshot = null;
            }
        }

        if (predicates.Count > 0)
        {
            results = CurrentSearchLogic == SearchLogic.AND
                ? results.Where(m => predicates.All(p => p(m)))
                : results.Where(m => predicates.Any(p => p(m)));
        }

        var shown = results.ToList();
        var shownSet = new HashSet<VM_SummaryMugshot>(shown);
        foreach (var m in FavoriteMugshots) m.IsFilteredIn = shownSet.Contains(m);
        FilteredFavoriteMugshots.ReplaceAll(shown);

        // Trigger image size refresh after filtering
        if (!IsZoomLocked && !HasUserManuallyZoomed)
        {
            _refreshImageSizesSubject.OnNext(Unit.Default);
        }
    }

    /// <summary>
    /// Builds one search row's criterion and adds it to <paramref name="predicates"/>,
    /// flipped when the row is set to "Is Not". A row that yields no criterion (empty
    /// text box, Group left on "All Favorites") stays inactive regardless of Is/Is Not —
    /// inverting "no filter" is still "no filter", not "match nothing". The Gender and
    /// Uniqueness "Any" options are real always-true criteria rather than absent ones,
    /// so "Is Not / Any" correctly matches nothing.
    /// </summary>
    private void AddRowPredicate(
        FavoriteFaceSearchType type, FilterInversionType inversion, string? searchText,
        GenderFilterType genderFilter, UniquenessFilterType uniquenessFilter, string? groupFilter,
        List<Func<VM_SummaryMugshot, bool>> predicates)
    {
        Func<VM_SummaryMugshot, bool>? criterion;
        switch (type)
        {
            case FavoriteFaceSearchType.Gender:
                criterion = m => CheckGender(m, genderFilter);
                break;
            case FavoriteFaceSearchType.Uniqueness:
                criterion = m => CheckUniqueness(m, uniquenessFilter);
                break;
            case FavoriteFaceSearchType.Group:
                criterion = BuildGroupPredicate(groupFilter);
                break;
            case FavoriteFaceSearchType.Race:
                criterion = BuildRacePredicate(searchText);
                break;
            default:
                criterion = BuildTextPredicate(type, searchText);
                break;
        }

        if (criterion == null) return;

        var match = criterion;
        predicates.Add(inversion == FilterInversionType.IsNot ? m => !match(m) : match);
    }

    private Func<IEnumerable<string?>>? GetSearchOptions(FavoriteFaceSearchType type) =>
        type == FavoriteFaceSearchType.Mod ? () => FavoriteMugshots.Select(favorite => favorite.ModDisplayName) : null;

    private Func<VM_SummaryMugshot, bool>? BuildTextPredicate(FavoriteFaceSearchType type, string? searchText)
    {
        if (string.IsNullOrWhiteSpace(searchText)) return null;
        var text = searchText.Trim();
        switch (type)
        {
            case FavoriteFaceSearchType.Name:
                return m =>
                    (m.NpcDisplayName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (m.SourceNpcDisplayName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);
            case FavoriteFaceSearchType.EditorID:
                return m => EditorIdMatches(m, text);
            case FavoriteFaceSearchType.FormKey:
                return m =>
                    m.TargetNpcFormKey.ToString().Contains(text, StringComparison.OrdinalIgnoreCase) ||
                    m.SourceNpcFormKey.ToString().Contains(text, StringComparison.OrdinalIgnoreCase);
            case FavoriteFaceSearchType.Mod:
                return m => m.ModDisplayName?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false;
            default:
                return null;
        }
    }

    private bool EditorIdMatches(VM_SummaryMugshot mugshot, string searchText)
    {
        // Target == Source for a favorite, but resolve both for robustness.
        if (_environmentStateProvider.LinkCache.TryResolve<INpcGetter>(mugshot.TargetNpcFormKey, out var targetGetter)
            && targetGetter.EditorID != null
            && targetGetter.EditorID.Contains(searchText, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (_environmentStateProvider.LinkCache.TryResolve<INpcGetter>(mugshot.SourceNpcFormKey, out var sourceGetter)
            && sourceGetter.EditorID != null
            && sourceGetter.EditorID.Contains(searchText, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private bool CheckGender(VM_SummaryMugshot mugshot, GenderFilterType filterType)
    {
        if (filterType == GenderFilterType.Any) return true;
        // Source NPC not resolvable (e.g. mugshot-only) => unknown gender, so it drops
        // out of a concrete filter.
        var source = GetSourceData(mugshot);
        return filterType switch
        {
            GenderFilterType.Male => source?.Gender == Gender.Male,
            GenderFilterType.Female => source?.Gender == Gender.Female,
            _ => true
        };
    }

    private bool CheckUniqueness(VM_SummaryMugshot mugshot, UniquenessFilterType filterType)
    {
        if (filterType == UniquenessFilterType.Any) return true;
        var source = GetSourceData(mugshot);
        return filterType switch
        {
            UniquenessFilterType.Unique => source is { IsUnique: true },
            UniquenessFilterType.Generic => source is { IsUnique: false },
            _ => true
        };
    }

    private Func<VM_SummaryMugshot, bool>? BuildGroupPredicate(string? selectedGroup)
    {
        if (string.IsNullOrWhiteSpace(selectedGroup) || selectedGroup == AllFavoritesGroup)
        {
            return null;
        }
        return mugshot =>
        {
            var groups = GetFavoriteGroups(mugshot.TargetNpcFormKey, mugshot.ModDisplayName);
            return groups != null && groups.Contains(selectedGroup);
        };
    }

    /// <summary>What the source NPC's record says, or null when no record can be read. The NPCs menu
    /// has it for NPCs in the load order; the others are read from the favorite's own mod, whose
    /// plugin doesn't have to be enabled.</summary>
    private NpcDisplayData? GetSourceData(VM_SummaryMugshot mugshot)
    {
        _sourceNpcMap ??= _npcsViewModel.AllNpcs
            .GroupBy(n => n.NpcFormKey)
            .ToDictionary(g => g.Key, g => g.First());
        if (_sourceNpcMap.TryGetValue(mugshot.SourceNpcFormKey, out var vm) &&
            vm.NpcData is { IsInLoadOrder: true } loaded) return loaded;

        var key = (mugshot.SourceNpcFormKey, mugshot.ModDisplayName);
        if (_modSourceData.TryGetValue(key, out var cached)) return cached;

        NpcDisplayData? fromMod = null;
        try
        {
            if (mugshot.AssociatedModSetting is { } mod &&
                _recordHandler.TryGetRecordFromMods(mugshot.SourceNpcFormKey.ToLink<INpcGetter>(),
                    mod.CorrespondingModKeys, mod.CorrespondingFolderPaths.ToHashSet(),
                    RecordHandler.RecordLookupFallBack.None, out var record, reverseOrder: true) &&
                record is INpcGetter npc)
            {
                fromMod = NpcDisplayData.FromGetter(npc) with { IsInLoadOrder = false };
            }
        }
        catch (Exception ex) // A damaged or locked plugin must not close the app.
        {
            Debug.WriteLine($"Favorites filter could not read {key}: {ExceptionLogger.GetExceptionStack(ex)}");
        }
        return _modSourceData[key] = fromMod;
    }

    // Matches a favorite by its source NPC's race Name or EditorID. A trailing '~'
    // means exact match (e.g. "NordRace~" excludes "NordRaceVampire"). Mirrors the
    // NPCs menu's Race filter (Auxilliary.ParseRaceSearchTerm / RaceMatches).
    private Func<VM_SummaryMugshot, bool>? BuildRacePredicate(string? searchText)
    {
        if (string.IsNullOrWhiteSpace(searchText)) return null;
        var (term, exact) = Auxilliary.ParseRaceSearchTerm(searchText);
        if (string.IsNullOrEmpty(term)) return null;
        var raceInfoCache = new Dictionary<FormKey, (string? Name, string? EditorId)>();
        return mugshot =>
        {
            var raceKey = GetSourceData(mugshot)?.RaceFormKey;
            if (raceKey == null || raceKey.Value.IsNull) return false;
            var info = GetRaceInfo(raceKey.Value, raceInfoCache);
            return Auxilliary.RaceMatches(info.Name, info.EditorId, term, exact);
        };
    }

    private (string? Name, string? EditorId) GetRaceInfo(
        FormKey raceKey, Dictionary<FormKey, (string? Name, string? EditorId)> cache)
    {
        if (cache.TryGetValue(raceKey, out var cached)) return cached;
        (string? Name, string? EditorId) result = (null, null);
        if (_environmentStateProvider.LinkCache.TryResolve<IRaceGetter>(raceKey, out var race))
            result = (race.Name?.String, race.EditorID);
        cache[raceKey] = result;
        return result;
    }

    // --- Favorite group storage helpers (keyed per favorite: source NPC + mod) ---
    private FavoriteFaceGroupAssignment? FindFavoriteGroupRecord(FormKey npcFormKey, string modName) =>
        _settings.FavoriteFacesGroupAssignments.FirstOrDefault(a =>
            a.NpcFormKey.Equals(npcFormKey) && string.Equals(a.ModName, modName, StringComparison.Ordinal));

    private HashSet<string>? GetFavoriteGroups(FormKey npcFormKey, string modName) =>
        FindFavoriteGroupRecord(npcFormKey, modName)?.Groups;

    private HashSet<string> GetOrCreateFavoriteGroups(FormKey npcFormKey, string modName)
    {
        var record = FindFavoriteGroupRecord(npcFormKey, modName);
        if (record == null)
        {
            record = new FavoriteFaceGroupAssignment
            {
                NpcFormKey = npcFormKey,
                ModName = modName,
                Groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            };
            _settings.FavoriteFacesGroupAssignments.Add(record);
        }
        return record.Groups;
    }

    // --- Favorite group commands ---
    private void AddCurrentFavoriteToGroup()
    {
        if (SelectedMugshot == null || string.IsNullOrWhiteSpace(SelectedFavoriteGroupName)) return;
        var groupName = SelectedFavoriteGroupName.Trim();
        var groups = GetOrCreateFavoriteGroups(SelectedMugshot.TargetNpcFormKey, SelectedMugshot.ModDisplayName);
        if (groups.Add(groupName))
        {
            UpdateAvailableFavoriteGroups();
            ApplyFilters();
        }
    }

    private void RemoveCurrentFavoriteFromGroup()
    {
        if (SelectedMugshot == null || string.IsNullOrWhiteSpace(SelectedFavoriteGroupName)) return;
        var groupName = SelectedFavoriteGroupName.Trim();
        var record = FindFavoriteGroupRecord(SelectedMugshot.TargetNpcFormKey, SelectedMugshot.ModDisplayName);
        if (record != null && record.Groups.Remove(groupName))
        {
            if (record.Groups.Count == 0) _settings.FavoriteFacesGroupAssignments.Remove(record);
            UpdateAvailableFavoriteGroups();
            ApplyFilters();
        }
    }

    private void AddAllVisibleFavoritesToGroup()
    {
        if (FilteredFavoriteMugshots.Count == 0 || string.IsNullOrWhiteSpace(SelectedFavoriteGroupName)) return;
        var groupName = SelectedFavoriteGroupName.Trim();
        if (!ScrollableMessageBox.Confirm(
                L.F("Favorites.ConfirmAddVisible.Message", FilteredFavoriteMugshots.Count, groupName),
                L.T("Favorites.ConfirmAddVisible.Title")))
        {
            return;
        }

        bool changed = false;
        foreach (var mugshot in FilteredFavoriteMugshots)
        {
            var groups = GetOrCreateFavoriteGroups(mugshot.TargetNpcFormKey, mugshot.ModDisplayName);
            if (groups.Add(groupName)) changed = true;
        }
        if (changed) UpdateAvailableFavoriteGroups();
        ApplyFilters();
    }

    private void RemoveAllVisibleFavoritesFromGroup()
    {
        if (FilteredFavoriteMugshots.Count == 0 || string.IsNullOrWhiteSpace(SelectedFavoriteGroupName)) return;
        var groupName = SelectedFavoriteGroupName.Trim();
        if (!ScrollableMessageBox.Confirm(
                L.F("Favorites.ConfirmRemoveVisible.Message", FilteredFavoriteMugshots.Count, groupName),
                L.T("Favorites.ConfirmRemoveVisible.Title")))
        {
            return;
        }

        bool changed = false;
        // Snapshot first: removing now-empty records mutates the settings list.
        foreach (var mugshot in FilteredFavoriteMugshots.ToList())
        {
            var record = FindFavoriteGroupRecord(mugshot.TargetNpcFormKey, mugshot.ModDisplayName);
            if (record != null && record.Groups.Remove(groupName))
            {
                changed = true;
                if (record.Groups.Count == 0) _settings.FavoriteFacesGroupAssignments.Remove(record);
            }
        }
        if (changed) UpdateAvailableFavoriteGroups();
        ApplyFilters();
    }

    private void UpdateAvailableFavoriteGroups()
    {
        var distinctGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assignment in _settings.FavoriteFacesGroupAssignments)
        {
            foreach (var groupName in assignment.Groups)
            {
                if (!string.IsNullOrWhiteSpace(groupName)) distinctGroups.Add(groupName.Trim());
            }
        }

        var sortedGroups = distinctGroups.OrderBy(g => g).ToList();
        string? currentSelection = SelectedFavoriteGroupName;
        bool selectionStillExists = false;
        AvailableFavoriteGroups.Clear();
        AvailableFavoriteGroups.Add(AllFavoritesGroup);
        foreach (var group in sortedGroups)
        {
            AvailableFavoriteGroups.Add(group);
            if (group.Equals(currentSelection, StringComparison.OrdinalIgnoreCase)) selectionStillExists = true;
        }

        SelectedFavoriteGroupName = selectionStillExists ? currentSelection! : string.Empty;
    }

    // --- Batch actions: favorite (or un-favorite) every appearance a mod provides ---

    /// <summary>
    /// Prompts for a mod, then adds or removes all of its appearances in one step. The picker is
    /// rebuilt on every invocation so its per-mod counts reflect the favorites as they stand now.
    /// </summary>
    private void RunBatchModFavoriteAction(FavoriteBatchAction action)
    {
        var selectorVm = new VM_FavoriteBatchModSelector(
            action, _modsViewModel.AllModSettings, _settings.FavoriteFaces);

        if (selectorVm.AvailableMods.Count == 0)
        {
            // An empty dropdown would leave the user with nothing to do and no explanation.
            ScrollableMessageBox.ShowWarning(
                action == FavoriteBatchAction.Add
                    ? L.T("Favorites.NothingToDo.NoMods")
                    : L.T("Favorites.NothingToDo.NoFavorites"),
                L.T("Favorites.NothingToDo.Title"));
            selectorVm.Dispose();
            return;
        }

        var selectorView = new FavoriteBatchModSelectorWindow { DataContext = selectorVm, ViewModel = selectorVm };
        // Own the dialog by whichever window is active (normally this Favorites window, which
        // may itself be modal), falling back to the main window.
        selectorView.Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                             ?? Application.Current?.MainWindow;
        selectorView.ShowDialog();

        bool confirmed = selectorVm.Confirmed;
        var chosenMod = selectorVm.SelectedMod;
        selectorVm.Dispose();
        if (!confirmed || chosenMod == null) return;

        if (action == FavoriteBatchAction.Add)
        {
            AddAllFavoritesFromMod(chosenMod.ModName);
        }
        else
        {
            RemoveAllFavoritesFromMod(chosenMod.ModName);
        }
    }

    private void AddAllFavoritesFromMod(string modName)
    {
        var modSetting = _modsViewModel.AllModSettings.FirstOrDefault(m =>
            m.DisplayName.Equals(modName, StringComparison.OrdinalIgnoreCase));
        if (modSetting == null) return;

        // Key each favorite off the mod's own DisplayName, exactly as the mugshot tiles'
        // favorite toggle does, so a batch-added entry is indistinguishable from a manual one.
        int added = 0;
        foreach (var npcFormKey in modSetting.NpcFormKeysToDisplayName.Keys)
        {
            if (_settings.FavoriteFaces.Add((npcFormKey, modSetting.DisplayName))) added++;
        }

        if (added > 0)
        {
            ReloadAfterBatchChange();
            NotifyFavoritesChanged(); // other open Favorites windows
        }

        int alreadyPresent = modSetting.NpcFormKeysToDisplayName.Count - added;
        ScrollableMessageBox.Show(
            L.F("Favorites.BatchAdded.Message", added, modSetting.DisplayName) +
            (alreadyPresent > 0 ? Environment.NewLine + L.F("Favorites.BatchAdded.AlreadyFavorited", alreadyPresent) : string.Empty),
            L.T("Favorites.BatchAdded.Title"));
    }

    private void RemoveAllFavoritesFromMod(string modName)
    {
        var toRemove = _settings.FavoriteFaces
            .Where(f => string.Equals(f.ModName, modName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (toRemove.Count == 0)
        {
            ScrollableMessageBox.ShowWarning(L.F("Favorites.NothingToRemove.Message", modName), L.T("Favorites.NothingToRemove.Title"));
            return;
        }

        if (!ScrollableMessageBox.Confirm(
                L.F("Favorites.ConfirmRemoveFromMod.Message", toRemove.Count, modName),
                L.T("Favorites.ConfirmRemoveFromMod.Title")))
        {
            return;
        }

        foreach (var favorite in toRemove)
        {
            _settings.FavoriteFaces.Remove(favorite);
            // Drop group memberships alongside the favorite, as removing a single favorite
            // does, so no orphaned assignment lingers in settings.
            var groupRecord = FindFavoriteGroupRecord(favorite.NpcFormKey, favorite.ModName);
            if (groupRecord != null) _settings.FavoriteFacesGroupAssignments.Remove(groupRecord);
        }

        UpdateAvailableFavoriteGroups();
        ReloadAfterBatchChange();
        NotifyFavoritesChanged(); // other open Favorites windows
    }

    /// <summary>Rebuilds the mugshot list after a batch change, dropping the now-stale selection.</summary>
    private void ReloadAfterBatchChange()
    {
        SelectedMugshot = null;
        if (!IsZoomLocked) HasUserManuallyZoomed = false;
        _ = LoadFavoritesAsync();
    }

    private async Task LoadFavoritesAsync()
    {
        // Cancel any previous load and create a new token source for this load operation
        _imageLoadCts?.Cancel();
        _imageLoadCts = new CancellationTokenSource();
        var token = _imageLoadCts.Token;
        _loadingFavorites = true;
        
        try
        {
            await Task.Run(() =>
            {
                var npcViewModelMap = _npcsViewModel.AllNpcs.ToDictionary(npc => npc.NpcFormKey);
                var favorites = new List<VM_SummaryMugshot>();

                foreach (var (sourceNpcKey, modName) in _settings.FavoriteFaces.OrderBy(f => f.ModName)
                             .ThenBy(f => f.NpcFormKey.ToString()))
                {
                    favorites.Add(BuildFavoriteTile(sourceNpcKey, modName, npcViewModelMap));
                }
                // Superseded: dispose the tiles so their queued decodes are skipped.
                if (token.IsCancellationRequested) { foreach (var f in favorites) f.Dispose(); return; }

                // Switch to UI thread to update collection
                RxApp.MainThreadScheduler.Schedule(() =>
                {
                    if (token.IsCancellationRequested) { foreach (var f in favorites) f.Dispose(); return; }
                    // One Reset: CollectionChanged runs ApplyFilters once for the whole list.
                    var replaced = FavoriteMugshots.ToList();
                    FavoriteMugshots.ReplaceAll(favorites);
                    foreach (var old in replaced) old.Dispose();
                    _loadingFavorites = false;
                    _refreshImageSizesSubject.OnNext(Unit.Default);
                    WatchTileSizes();
                    // Favorites toggled elsewhere while this list was being built.
                    SyncWithSettings();

                    // Load the real images of this load's own list (SyncWithSettings loads its own).
                    Task.Run(async () =>
                    {
                        foreach (var vm in favorites)
                        {
                            if (token.IsCancellationRequested) break;
                            await vm.LoadRealImageAsync(token);
                        }
                    }, token);
                });
            });
        }
        catch (Exception ex)
        {
            // Otherwise a failed load would leave live updates off for good.
            Debug.WriteLine($"VM_FavoriteFaces.LoadFavoritesAsync failed: {ex}");
            if (!token.IsCancellationRequested)
            {
                _loadingFavorites = false;
                SyncWithSettings();
            }
        }
    }

    private VM_SummaryMugshot BuildFavoriteTile(FormKey sourceNpcKey, string modName,
        IReadOnlyDictionary<FormKey, VM_NpcsMenuSelection> npcViewModelMap)
    {
        string placeholderPath = Path.Combine(AppContext.BaseDirectory, @"Resources\No Mugshot.png");
        string sourceNpcName = npcViewModelMap.TryGetValue(sourceNpcKey, out var sNpc)
            ? sNpc.DisplayName
            : sourceNpcKey.ToString();
        string imagePath = _npcsViewModel.GetMugshotPathForNpc(modName, sourceNpcKey) ?? placeholderPath;
        bool hasMugshot = !imagePath.Equals(placeholderPath, StringComparison.OrdinalIgnoreCase);

        var modSetting = _modsViewModel.AllModSettings.FirstOrDefault(m =>
            m.DisplayName.Equals(modName, StringComparison.OrdinalIgnoreCase));
        bool hasNoData = (modSetting == null ||
                          (!modSetting.CorrespondingFolderPaths.Any() && !modSetting.IsAutoGenerated));

        return _favoriteMugshotFactory(
            imagePath, sourceNpcKey, sourceNpcKey, sourceNpcName, modName, sourceNpcName,
            false, false, false, "", hasNoData, "",
            hasMugshot, modSetting);
    }

    /// <summary>Tiles decode a few at a time, mostly after the first fit: fit again as they land.</summary>
    private void WatchTileSizes()
    {
        _tileSizeWatch.Disposable = FavoriteMugshots.ToList()
            .Select(f => f.WhenAnyValue(x => x.IsInitialImageLoaded).Where(loaded => loaded))
            .Merge()
            .Throttle(TimeSpan.FromMilliseconds(300))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => _refreshImageSizesSubject.OnNext(Unit.Default));
    }

    /// <summary>Adds and drops tiles to match Settings.FavoriteFaces after a change made elsewhere,
    /// keeping the other tiles.</summary>
    private void SyncWithSettings()
    {
        if (_loadingFavorites) return; // the load ends with a sync of its own

        var shown = FavoriteMugshots.Select(m => (m.TargetNpcFormKey, m.ModDisplayName)).ToHashSet();
        var gone = FavoriteMugshots
            .Where(m => !_settings.FavoriteFaces.Contains((m.TargetNpcFormKey, m.ModDisplayName)))
            .ToList();
        var added = _settings.FavoriteFaces.Where(f => !shown.Contains(f)).ToList();
        if (gone.Count == 0 && added.Count == 0) return;

        if (SelectedMugshot != null && gone.Contains(SelectedMugshot)) SelectedMugshot = null;

        var npcViewModelMap = _npcsViewModel.AllNpcs.ToDictionary(npc => npc.NpcFormKey);
        var newTiles = added.Select(f => BuildFavoriteTile(f.NpcFormKey, f.ModName, npcViewModelMap)).ToList();
        if (gone.Count + newTiles.Count >= 5)
        {
            // A batch change: one Reset. It rebuilds every tile (about 1 s at 1,500 favorites),
            // so a few changes go in one at a time instead.
            var goneSet = gone.ToHashSet();
            var merged = FavoriteMugshots.Where(m => !goneSet.Contains(m)).Concat(newTiles).ToList();
            merged.Sort(CompareFavoriteOrder);
            FavoriteMugshots.ReplaceAll(merged);
        }
        else
        {
            foreach (var tile in gone) FavoriteMugshots.Remove(tile);
            foreach (var tile in newTiles)
            {
                int index = 0;
                while (index < FavoriteMugshots.Count && CompareFavoriteOrder(FavoriteMugshots[index], tile) <= 0) index++;
                FavoriteMugshots.Insert(index, tile);
            }
        }
        foreach (var tile in gone) tile.Dispose();

        if (newTiles.Count > 0)
        {
            var token = _imageLoadCts?.Token ?? CancellationToken.None;
            Task.Run(async () =>
            {
                foreach (var tile in newTiles)
                {
                    if (token.IsCancellationRequested) break;
                    await tile.LoadRealImageAsync(token);
                }
            }, token);
        }

        WatchTileSizes();
        if (!IsZoomLocked) HasUserManuallyZoomed = false;
        _refreshImageSizesSubject.OnNext(Unit.Default);
    }

    // The order LoadFavoritesAsync lists favorites in: mod name, then FormKey text.
    private static int CompareFavoriteOrder(VM_SummaryMugshot a, VM_SummaryMugshot b)
    {
        int byMod = Comparer<string>.Default.Compare(a.ModDisplayName, b.ModDisplayName);
        return byMod != 0
            ? byMod
            : Comparer<string>.Default.Compare(a.TargetNpcFormKey.ToString(), b.TargetNpcFormKey.ToString());
    }

    private void ApplyFavorite()
    {
        if (SelectedMugshot == null) return;
        if (CurrentTargetNpc == null)
        {
            ScrollableMessageBox.ShowWarning(L.T("Favorites.NoNpcSelected.Apply"), L.T("Favorites.NoNpcSelected.Title"));
            return;
        }
        _npcsViewModel.AddGuestAppearance(CurrentTargetNpc.NpcFormKey, SelectedMugshot.ModDisplayName,
            SelectedMugshot.TargetNpcFormKey, SelectedMugshot.SourceNpcDisplayName);
        _consistencyProvider.SetSelectedMod(CurrentTargetNpc.NpcFormKey, SelectedMugshot.ModDisplayName,
            SelectedMugshot.TargetNpcFormKey);
    
        if (IsApplyMode)
        {
            RequestClose?.Invoke();
        }
    }

    private void MakeFavoriteAvailable()
    {
        if (SelectedMugshot == null) return;
        if (CurrentTargetNpc == null)
        {
            ScrollableMessageBox.ShowWarning(L.T("Favorites.NoNpcSelected.MakeAvailable"), L.T("Favorites.NoNpcSelected.Title"));
            return;
        }

        // An NPC can't be shared with itself, and it doesn't need to be: this face is already
        // one of its own appearance options. Say so rather than silently doing nothing (the
        // guard in AddGuestAppearance would otherwise drop the request without feedback).
        if (CurrentTargetNpc.NpcFormKey.Equals(SelectedMugshot.TargetNpcFormKey))
        {
            ScrollableMessageBox.ShowWarning(
                L.F("Favorites.SameNpc.Message", CurrentTargetNpc.DisplayName),
                L.T("Favorites.SameNpc.Title"));
            return;
        }

        _npcsViewModel.AddGuestAppearance(CurrentTargetNpc.NpcFormKey, SelectedMugshot.ModDisplayName,
            SelectedMugshot.TargetNpcFormKey, SelectedMugshot.SourceNpcDisplayName);
    
        if (IsApplyMode)
        {
            RequestClose?.Invoke();
        }
    }

    private void ShareFavoriteWithNpc()
    {
        if (SelectedMugshot == null) return;

        // The face's own source NPC is excluded from the picker: sharing an NPC with itself
        // produces an entry that can never be unshared (see VM_NpcSelectionBar.AddGuestAppearance).
        var selectorVm = new VM_NpcShareTargetSelector(_npcsViewModel.AllNpcs, SelectedMugshot.TargetNpcFormKey);
        var selectorView = new NpcShareTargetSelectorView
            { DataContext = selectorVm, Owner = Application.Current.MainWindow };
        selectorView.ShowDialog();

        var result = selectorVm.ReturnStatus;

        if ((result == ShareReturn.ShareAndSelect || result == ShareReturn.Share) && selectorVm.SelectedNpc != null)
        {
            var targetNpcKey = selectorVm.SelectedNpc.NpcFormKey;
            _npcsViewModel.AddGuestAppearance(targetNpcKey, SelectedMugshot.ModDisplayName,
                SelectedMugshot.TargetNpcFormKey, SelectedMugshot.SourceNpcDisplayName);
            if (result == ShareReturn.ShareAndSelect)
            {
                _consistencyProvider.SetSelectedMod(targetNpcKey, SelectedMugshot.ModDisplayName,
                    SelectedMugshot.TargetNpcFormKey);
            }
        }
    }

    private void RemoveSelectedFavorite()
    {
        if (SelectedMugshot == null) return;

        // Create the tuple that represents the favorite in the settings
        var favoriteTuple = (SelectedMugshot.TargetNpcFormKey, SelectedMugshot.ModDisplayName);

        // Remove the favorite from the persistent settings
        _settings.FavoriteFaces.Remove(favoriteTuple);

        // Drop any group memberships for this favorite so no orphaned assignment
        // lingers in settings, and refresh the group combos if the removal emptied
        // a group entirely.
        var groupRecord = FindFavoriteGroupRecord(favoriteTuple.Item1, favoriteTuple.Item2);
        if (groupRecord != null)
        {
            _settings.FavoriteFacesGroupAssignments.Remove(groupRecord);
            UpdateAvailableFavoriteGroups();
        }

        // Remove the favorite from the collection currently displayed in the UI
        FavoriteMugshots.Remove(SelectedMugshot);
        NotifyFavoritesChanged(); // other open Favorites windows

        // Clear the selection
        SelectedMugshot = null;

        // If zoom isn't locked, trigger a refresh to repack the remaining images.
        if (!IsZoomLocked)
        {
            HasUserManuallyZoomed = false;
            _refreshImageSizesSubject.OnNext(Unit.Default);
        }
    }

    public void Dispose()
    {
        _imageLoadCts?.Cancel(); // Cancel any running image loads when the window closes
        _tileSizeWatch.Dispose();
        // So their queued decodes are skipped.
        foreach (var tile in FavoriteMugshots) tile.Dispose();
        _disposables.Dispose();
    }
}