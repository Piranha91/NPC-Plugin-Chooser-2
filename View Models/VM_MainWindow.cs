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
    private readonly VM_NavigationHistory _navigationHistory;
    
    private readonly CompositeDisposable _disposables = new();

    public VM_NavigationHistory Navigation => _navigationHistory;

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
        _navigationHistory = navigationHistory;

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

        _navigationHistory.SetOpener(
            OpenPlace,
            canOpen: CanOpenPlace,
            shownInTab: CurrentPlaceInTab);

        Observable.CombineLatest(
                this.WhenAnyValue(x => x.CurrentViewModel),
                _npcsViewModel.WhenAnyValue(x => x.SelectedNpc),
                _modsViewModel.WhenAnyValue(x => x.SelectedModForMugshots),
                BuildCurrentPlace)
            .Where(place => place.HasValue)
            .Select(place => place!.Value)
            .DistinctUntilChanged()
            .Subscribe(place => _navigationHistory.Observe(place))
            .DisposeWith(_disposables);
    }

    public void SelectTab(AppTab tab)
    {
        if (tab != AppTab.Settings && !AreOtherTabsEnabled)
        {
            return;
        }

        if (tab != AppTab.Npcs && IsNpcsTabSelected) IsNpcsTabSelected = false;
        if (tab != AppTab.Mods && IsModsTabSelected) IsModsTabSelected = false;
        if (tab != AppTab.ModIssues && IsModIssuesTabSelected) IsModIssuesTabSelected = false;
        if (tab != AppTab.Summary && IsSummaryTabSelected) IsSummaryTabSelected = false;
        if (tab != AppTab.Settings && IsSettingsTabSelected) IsSettingsTabSelected = false;
        if (tab != AppTab.Run && IsRunTabSelected) IsRunTabSelected = false;
        if (tab != AppTab.Validate && IsValidateTabSelected) IsValidateTabSelected = false;

        switch (tab)
        {
            case AppTab.Npcs: IsNpcsTabSelected = true; break;
            case AppTab.Mods: IsModsTabSelected = true; break;
            case AppTab.ModIssues: IsModIssuesTabSelected = true; break;
            case AppTab.Summary: IsSummaryTabSelected = true; break;
            case AppTab.Settings: IsSettingsTabSelected = true; break;
            case AppTab.Run: IsRunTabSelected = true; break;
            case AppTab.Validate: IsValidateTabSelected = true; break;
        }
    }

    private bool CanOpenPlace(NavigationPlace place) =>
        AreOtherTabsEnabled || place.Tab == AppTab.Settings;

    private NavigationPlace CurrentPlaceInTab(AppTab tab) => tab switch
    {
        AppTab.Npcs => new NavigationPlace(AppTab.Npcs, Npc: _npcsViewModel.SelectedNpc?.NpcFormKey),
        AppTab.Mods => new NavigationPlace(AppTab.Mods, Mod: _modsViewModel.SelectedModForMugshots?.DisplayName),
        _ => new NavigationPlace(tab)
    };

    private NavigationPlace? BuildCurrentPlace(
        ReactiveObject? currentViewModel,
        VM_NpcsMenuSelection? selectedNpc,
        VM_ModSetting? selectedMod)
    {
        if (currentViewModel == null) return null;

        if (ReferenceEquals(currentViewModel, _npcsViewModel))
        {
            if (selectedNpc == null || selectedNpc.NpcFormKey.IsNull) return null;
            return new NavigationPlace(AppTab.Npcs, Npc: selectedNpc.NpcFormKey);
        }

        if (ReferenceEquals(currentViewModel, _modsViewModel))
        {
            return new NavigationPlace(AppTab.Mods, Mod: selectedMod?.DisplayName);
        }

        if (ReferenceEquals(currentViewModel, _modIssuesViewModel)) return new NavigationPlace(AppTab.ModIssues);
        if (ReferenceEquals(currentViewModel, _summaryViewModel)) return new NavigationPlace(AppTab.Summary);
        if (ReferenceEquals(currentViewModel, _settingsViewModel)) return new NavigationPlace(AppTab.Settings);
        if (ReferenceEquals(currentViewModel, _runViewModel)) return new NavigationPlace(AppTab.Run);
        if (ReferenceEquals(currentViewModel, _validateViewModel)) return new NavigationPlace(AppTab.Validate);

        return null;
    }

    private bool OpenPlace(NavigationPlace place)
    {
        if (!CanOpenPlace(place))
        {
            return false;
        }

        switch (place.Tab)
        {
            case AppTab.Npcs:
                if (place.Npc is { IsNull: false } npcKey)
                {
                    if (!_npcsViewModel.AllNpcs.Any(n => n.NpcFormKey.Equals(npcKey)))
                    {
                        return false;
                    }

                    _npcsViewModel.JumpToNpc(npcKey);
                }

                SelectTab(AppTab.Npcs);
                return true;

            case AppTab.Mods:
                if (!string.IsNullOrEmpty(place.Mod))
                {
                    var modSetting = _modsViewModel.AllModSettings.FirstOrDefault(m =>
                        m.DisplayName.Equals(place.Mod, StringComparison.OrdinalIgnoreCase));
                    if (modSetting == null)
                    {
                        return false;
                    }

                    if (ReferenceEquals(_modsViewModel.SelectedModForMugshots, modSetting))
                    {
                        SelectTab(AppTab.Mods);
                    }
                    else
                    {
                        _modsViewModel.NavigateToMod(modSetting);
                    }
                }
                else
                {
                    SelectTab(AppTab.Mods);
                }

                return true;

            case AppTab.ModIssues:
            case AppTab.Summary:
            case AppTab.Settings:
            case AppTab.Run:
            case AppTab.Validate:
                SelectTab(place.Tab);
                return true;

            default:
                return false;
        }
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