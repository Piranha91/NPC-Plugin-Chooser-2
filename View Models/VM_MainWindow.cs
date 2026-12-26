using NPC_Plugin_Chooser_2.BackEnd; // Added for EnvironmentStateProvider
using NPC_Plugin_Chooser_2.Models; // Added for Settings
using NPC_Plugin_Chooser_2.Views; // Not strictly needed if using ViewModelViewHost
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using System;
using System.Collections.Specialized;
using System.Linq;
using System.Reactive.Linq;
using System.IO;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent; // Added for Directory.Exists

namespace NPC_Plugin_Chooser_2.View_Models;

public class VM_MainWindow : ReactiveObject, IDisposable
{
    // Injected ViewModels for the different tabs
    private readonly VM_NpcSelectionBar _npcsViewModel;
    private readonly VM_Mods _modsViewModel;
    private readonly VM_ModIssues _modIssuesViewModel;
    private readonly VM_Summary _summaryViewModel;
    private readonly VM_Settings _settingsViewModel;
    private readonly VM_Run _runViewModel;
    private readonly VM_Validate _validateViewModel;

    private readonly EnvironmentStateProvider _environmentStateProvider;
    private readonly Settings _settings;
    
    private readonly CompositeDisposable _disposables = new();

    public VM_NavigationHistory Navigation { get; }

    // Per-tab flags marking that the mugshot-source priority changed since
    // that view last loaded. Set when the user reorders the Settings priority
    // list; consumed (and cleared) when the user returns to NPCs/Mods/Summary
    // so the new ordering is applied without requiring a manual reselect.
    private bool _npcsNeedsMugshotPriorityRefresh;
    private bool _modsNeedsMugshotPriorityRefresh;
    private bool _summaryNeedsMugshotPriorityRefresh;

    // The currently displayed ViewModel in the content area
    [Reactive] public ReactiveObject? CurrentViewModel { get; private set; }

    // Properties to control which tab is selected (bound to RadioButtons)
    [Reactive] public bool IsNpcsTabSelected { get; set; } // Default tab
    [Reactive] public bool IsModsTabSelected { get; set; }
    [Reactive] public bool IsModIssuesTabSelected { get; set; }
    [Reactive] public bool IsSummaryTabSelected { get; set; }
    [Reactive] public bool IsSettingsTabSelected { get; set; }
    [Reactive] public bool IsRunTabSelected { get; set; }
    [Reactive] public bool IsValidateTabSelected { get; set; }
    [Reactive] public bool AreOtherTabsEnabled { get; private set; }
    [Reactive] public bool IsLoadingFolders { get; set; } = false;
    [Reactive] public string TabStyle { get; set; } = "Box";

    public VM_MainWindow(
        VM_NpcSelectionBar npcsViewModel,
        VM_Mods modsViewModel,
        VM_ModIssues modIssuesViewModel,
        VM_Summary summaryViewModel,
        VM_Settings settingsViewModel,
        VM_Run runViewModel,
        VM_Validate validateViewModel,
        EnvironmentStateProvider environmentStateProvider,
        Settings settings,
        VM_NavigationHistory navigationHistory)
    {
        _npcsViewModel = npcsViewModel;
        _modsViewModel = modsViewModel;
        _modIssuesViewModel = modIssuesViewModel;
        _summaryViewModel = summaryViewModel;
        _settingsViewModel = settingsViewModel;
        _runViewModel = runViewModel;
        _validateViewModel = validateViewModel;
        _environmentStateProvider = environmentStateProvider;
        _settings = settings;
        Navigation = navigationHistory;

        AreOtherTabsEnabled = false; // Default to false, InitializeApplicationState will set it.

        // Sync tab style from settings
        TabStyle = _settingsViewModel.SelectedTabStyle;
        _settingsViewModel.WhenAnyValue(x => x.SelectedTabStyle)
            .Subscribe(style => TabStyle = style)
            .DisposeWith(_disposables);

        // Reactive handling for conditions changing *after* initial setup
        Observable.CombineLatest(
                _environmentStateProvider.WhenAnyValue(x => x.Status),
                _settingsViewModel.WhenAnyValue(x => x.ModsFolder),
                this.WhenAnyValue(x => x.IsLoadingFolders), // <-- Observe the new property
                (status, _, isLoading) => // <-- Capture the new 'isLoading' value
                    status == EnvironmentStateProvider.EnvironmentStatus.Valid &&
                    !string.IsNullOrWhiteSpace(_settings.ModsFolder) &&
                    Directory.Exists(_settings.ModsFolder) &&
                    !isLoading // <-- Add this condition
            )
            .Skip(1)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(conditionsMet =>
            {
                // This logic remains the same, but now respects the loading flag
                AreOtherTabsEnabled = conditionsMet;
                if (!conditionsMet && CurrentViewModel != _settingsViewModel)
                {
                    CurrentViewModel = _settingsViewModel;
                    IsSettingsTabSelected = true;
                    IsNpcsTabSelected = false;
                    IsModsTabSelected = false;
                    IsModIssuesTabSelected = false;
                    IsSummaryTabSelected = false;
                    IsRunTabSelected = false;
                    IsValidateTabSelected = false;
                }
            }).DisposeWith(_disposables);

        // Any reorder of the Settings mugshot-source priority list marks all
        // three consuming tabs dirty. The flags are consumed on tab activation
        // below so the next visit picks up the new ordering without the user
        // needing to reselect anything. CollectionChanged fires on Move (which
        // is what gong-wpf-dragdrop emits), so a drag-reorder is enough.
        Observable.FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => _settingsViewModel.MugshotSourcePriority.CollectionChanged += h,
                h => _settingsViewModel.MugshotSourcePriority.CollectionChanged -= h)
            .Subscribe(_ =>
            {
                _npcsNeedsMugshotPriorityRefresh = true;
                _modsNeedsMugshotPriorityRefresh = true;
                _summaryNeedsMugshotPriorityRefresh = true;
            }).DisposeWith(_disposables);

        // Change CurrentViewModel based on which tab is selected
        this.WhenAnyValue(x => x.IsNpcsTabSelected)
            .Where(isSelected => isSelected && AreOtherTabsEnabled)
            .Subscribe(_ =>
            {
                if (CurrentViewModel != _npcsViewModel) CurrentViewModel = _npcsViewModel;
                // The list's "valid, with a note" indicators depend on settings edited on the
                // other tabs (Include Outfit, wig handling, output mode); bring them up to date.
                _npcsViewModel.RefreshSelectionIndicators();
                if (_npcsNeedsMugshotPriorityRefresh)
                {
                    _npcsNeedsMugshotPriorityRefresh = false;
                    _npcsViewModel.RefreshCurrentNpcAppearanceSources();
                }
            }).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.IsModsTabSelected)
            .Where(isSelected => isSelected && AreOtherTabsEnabled)
            .Subscribe(_ =>
            {
                if (CurrentViewModel != _modsViewModel) CurrentViewModel = _modsViewModel;
                if (_modsNeedsMugshotPriorityRefresh)
                {
                    _modsNeedsMugshotPriorityRefresh = false;
                    _modsViewModel.RefreshCurrentModMugshots();
                }
            }).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.IsModIssuesTabSelected)
            .Where(isSelected => isSelected && AreOtherTabsEnabled)
            .Subscribe(_ =>
            {
                if (CurrentViewModel != _modIssuesViewModel) CurrentViewModel = _modIssuesViewModel;
                // First visit loads the cached scan results from disk (no scan).
                _modIssuesViewModel.EnsureLoaded();
            }).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.IsSummaryTabSelected)
            .Where(isSelected => isSelected && AreOtherTabsEnabled)
            .Subscribe(_ =>
            {
                if (CurrentViewModel != _summaryViewModel) CurrentViewModel = _summaryViewModel;
                if (_summaryNeedsMugshotPriorityRefresh)
                {
                    _summaryNeedsMugshotPriorityRefresh = false;
                    _summaryViewModel.RefreshDisplay();
                }
            }).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.IsSettingsTabSelected)
            .Where(isSelected => isSelected)
            .Subscribe(_ =>
            {
                if (CurrentViewModel != _settingsViewModel) CurrentViewModel = _settingsViewModel;
            }).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.IsRunTabSelected)
            .Where(isSelected => isSelected && AreOtherTabsEnabled)
            .Subscribe(_ =>
            {
                if (CurrentViewModel != _runViewModel) CurrentViewModel = _runViewModel;
            }).DisposeWith(_disposables);

        this.WhenAnyValue(x => x.IsValidateTabSelected)
            .Where(isSelected => isSelected && AreOtherTabsEnabled)
            .Subscribe(_ =>
            {
                if (CurrentViewModel != _validateViewModel) CurrentViewModel = _validateViewModel;
            }).DisposeWith(_disposables);

        Navigation.Connect(
            canOpen: place => AreOtherTabsEnabled || place.Tab == AppTab.Settings,
            OpenPlace,
            PlaceIn);
        this.WhenAnyValue(x => x.CurrentViewModel, x => x._npcsViewModel.SelectedNpc, x => x._modsViewModel.SelectedModForMugshots,
                (current, _, _) => TabOf(current) is { } tab ? PlaceIn(tab) : (NavigationPlace?)null)
            // Rebuilding the NPC list clears its selection for a moment; that isn't a place to go back to.
            .Where(place => place is { } p && p != new NavigationPlace(AppTab.Npcs))
            .DistinctUntilChanged()
            .Subscribe(place => Navigation.Observe(place!.Value))
            .DisposeWith(_disposables);
    }

    public void SelectTab(AppTab tab)
    {
        IsNpcsTabSelected = tab == AppTab.Npcs;
        IsModsTabSelected = tab == AppTab.Mods;
        IsModIssuesTabSelected = tab == AppTab.ModIssues;
        IsSummaryTabSelected = tab == AppTab.Summary;
        IsSettingsTabSelected = tab == AppTab.Settings;
        IsRunTabSelected = tab == AppTab.Run;
        IsValidateTabSelected = tab == AppTab.Validate;
    }

    private AppTab? TabOf(ReactiveObject? viewModel) =>
        viewModel == _npcsViewModel ? AppTab.Npcs
        : viewModel == _modsViewModel ? AppTab.Mods
        : viewModel == _modIssuesViewModel ? AppTab.ModIssues
        : viewModel == _summaryViewModel ? AppTab.Summary
        : viewModel == _settingsViewModel ? AppTab.Settings
        : viewModel == _runViewModel ? AppTab.Run
        : viewModel == _validateViewModel ? AppTab.Validate
        : null;

    private NavigationPlace PlaceIn(AppTab tab) => tab switch
    {
        AppTab.Npcs => new NavigationPlace(tab, Npc: _npcsViewModel.SelectedNpc?.NpcFormKey),
        AppTab.Mods => new NavigationPlace(tab, Mod: _modsViewModel.SelectedModForMugshots?.DisplayName),
        _ => new NavigationPlace(tab)
    };

    private bool OpenPlace(NavigationPlace place)
    {
        if (place.Npc is { } npc)
        {
            if (_npcsViewModel.AllNpcs.All(n => n.NpcFormKey != npc)) return false;
            _npcsViewModel.JumpToNpc(npc);
        }
        else if (place.Mod != null && place != PlaceIn(AppTab.Mods))
        {
            var mod = _modsViewModel.AllModSettings.FirstOrDefault(m => m.DisplayName == place.Mod);
            if (mod == null) return false;
            _modsViewModel.NavigateToMod(mod);
        }
        SelectTab(place.Tab);
        return true;
    }

    public void InitializeApplicationState(bool isStartup)
    {
        bool gameEnvironmentCanBeCreated =
            _environmentStateProvider.Status == EnvironmentStateProvider.EnvironmentStatus.Valid;
        bool modsFolderIsValid =
            !string.IsNullOrWhiteSpace(_settings.ModsFolder) && Directory.Exists(_settings.ModsFolder);
        bool conditionsMet = gameEnvironmentCanBeCreated && modsFolderIsValid;

        AreOtherTabsEnabled = conditionsMet;

        if (conditionsMet)
        {
            if (isStartup)
            {
                CurrentViewModel = _npcsViewModel;
                IsNpcsTabSelected = true;
                IsModsTabSelected = false;
                IsModIssuesTabSelected = false;
                IsSummaryTabSelected = false;
                IsSettingsTabSelected = false;
                IsRunTabSelected = false;
                IsValidateTabSelected = false;
            }
            // If not startup and conditions are met:
            // - If current view is Settings, user can now navigate away.
            // - If current view is already another (valid) tab, stay there.
            // No automatic switch out of Settings if not startup.
        }
        else // Conditions NOT met
        {
            // Force to Settings view if not already there, or if startup.
            if (CurrentViewModel != _settingsViewModel || isStartup)
            {
                CurrentViewModel = _settingsViewModel;
                IsSettingsTabSelected = true;
            }

            // Ensure other tabs are deselected, regardless of startup state,
            // as conditions are not met.
            IsNpcsTabSelected = false;
            IsModsTabSelected = false;
            IsModIssuesTabSelected = false;
            IsSummaryTabSelected = false;
            IsRunTabSelected = false;
            IsValidateTabSelected = false;
        }
    }
    
    public void Dispose()
    {
        _disposables.Dispose();
    }
}