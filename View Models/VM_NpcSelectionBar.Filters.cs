using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Windows;
using Mutagen.Bethesda.Plugins;
using Noggog;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Views;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace NPC_Plugin_Chooser_2.View_Models;

// The filter rows above the NPC list, the Combinations saved from them, and how a filter is
// turned into a test for an NPC. Rows, saved Combinations and the groups inside them all go
// through BuildPredicate, so a saved filter finds exactly what its rows found.
public partial class VM_NpcSelectionBar
{
    private readonly NpcFactsIndex _npcFactsIndex;
    private readonly NpcFilterStore _npcFilterStore;
    private readonly Subject<Unit> _filterRowsChanged = new();
    private bool _isInitializingNpcs;
    private string? _loadedCombinationName;

    public ObservableCollection<VM_NpcFilterRow> FilterRows { get; } = new();
    public ReactiveCommand<Unit, Unit> AddFilterRowCommand { get; private set; } = null!;
    public ReactiveCommand<VM_NpcFilterRow, Unit> RemoveFilterRowCommand { get; private set; } = null!;
    [Reactive] public bool CanRemoveFilterRow { get; private set; }

    /// <summary>Why the list isn't following a filter that reads the plugins; empty when it is.</summary>
    [Reactive] public string PluginScanStatus { get; private set; } = string.Empty;

    /// <summary>"2 filter files were skipped", with the reasons in <see cref="CombinationProblemDetails"/>.</summary>
    [Reactive] public string CombinationProblems { get; private set; } = string.Empty;
    [Reactive] public string CombinationProblemDetails { get; private set; } = string.Empty;

    public IReadOnlyList<NpcFilterCombination> Combinations => _npcFilterStore.Combinations;
    public bool CanSaveCombination => FilterRows.Any(r => r.ToNode() != null);

    // Replaced by tests, which can't answer a window.
    internal Func<string, string?> AskForCombinationName { get; set; } = CombinationNameWindow.Ask;
    internal Func<string, string, bool> ConfirmCombinationAction { get; set; } =
        (message, title) => ScrollableMessageBox.Confirm(message, title);

    private void InitFilters()
    {
        AddFilterRowCommand = ReactiveCommand.Create(() => { AddFilterRow(NpcSearchType.Name); })
            .DisposeWith(_disposables);
        RemoveFilterRowCommand = ReactiveCommand.Create<VM_NpcFilterRow>(RemoveFilterRow).DisposeWith(_disposables);

        foreach (var type in new[] { NpcSearchType.Name, NpcSearchType.InAppearanceMod, NpcSearchType.Group })
            AddFilterRow(type);
        ReloadCombinations();

        _npcFactsIndex.StatusChanged
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                UpdatePluginScanStatus();
                // While the list is being rebuilt it must not be read; the rebuild ends with a filter run.
                if (!_isInitializingNpcs && FiltersNeedPluginScan() &&
                    _npcFactsIndex.Status != NpcFactsIndex.BuildStatus.Building)
                    ApplyFilter(false);
            })
            .DisposeWith(_disposables);
    }

    // ---- rows ----

    private VM_NpcFilterRow AddFilterRow(NpcSearchType type)
    {
        var row = new VM_NpcFilterRow(type, GetSearchOptions);
        row.SetSharedKinds(_filterKinds);
        row.SetSharedGroups(AvailableNpcGroups.ToList());
        row.Changed += OnFilterRowChanged;
        FilterRows.Add(row);
        CanRemoveFilterRow = FilterRows.Count > 1;
        return row;
    }

    private void RemoveFilterRow(VM_NpcFilterRow row)
    {
        if (FilterRows.Count <= 1 || !FilterRows.Remove(row)) return;
        row.Changed -= OnFilterRowChanged;
        CanRemoveFilterRow = FilterRows.Count > 1;
        OnFilterRowChanged();
    }

    private void OnFilterRowChanged() => _filterRowsChanged.OnNext(Unit.Default);

    /// <summary>
    /// Ctrl+Shift+C, and jumping to an NPC the filters hide. Resets the filter values, leaving the
    /// rows, their fields and the AND/OR choice in place (see <see cref="VM_NpcFilterRow.Clear"/>
    /// for the fields that can't stay, and <see cref="ISearchFilterHost.ClearSearchFilters"/>
    /// for what is deliberately left alone).
    ///
    /// The rows feed the throttled filter pipeline, so the whole reset coalesces into a single
    /// <see cref="ApplyFilter"/> pass.
    /// </summary>
    public void ClearSearchFilters()
    {
        foreach (var row in FilterRows) row.Clear();
        _loadedCombinationName = null;
    }

    private bool AreAnyFiltersActive() => FilterRows.Any(r =>
        r.ToNode() is { } node &&
        node is not NpcFilterCondition
        {
            Not: false, Field: NpcSearchType.Gender or NpcSearchType.Uniqueness, Value: nameof(GenderFilterType.Any)
        });

    // ---- Combinations ----

    private IReadOnlyList<NpcFilterKind> _filterKinds = NpcFilterKind.Fields;

    public void ReloadCombinations()
    {
        _npcFilterStore.Reload();
        ShowCombinations();
    }

    private void ShowCombinations()
    {
        _filterKinds = NpcFilterKind.Refresh(_filterKinds, Combinations);
        foreach (var row in FilterRows) row.SetSharedKinds(_filterKinds);

        var problems = _npcFilterStore.Problems;
        CombinationProblems = problems.Count == 0 ? string.Empty : L.F("Npcs.Combinations.Skipped", problems.Count);
        CombinationProblemDetails = string.Join("\n", problems);
        foreach (var problem in problems) _eventLogger.Log($"Skipped NPC filter file {problem}", "WARN");
    }

    /// <summary>Saves the active rows. A saved Combination among them is copied into the new file,
    /// so that the file works by itself on another computer.</summary>
    public void SaveCombination()
    {
        var conditions = FilterRows.Select(r => r.ToNode()).OfType<NpcFilterNode>().ToList();
        if (conditions.Count == 0) return;

        var name = AskForCombinationName(_loadedCombinationName ?? string.Empty)?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        if (_npcFilterStore.Find(name) != null &&
            !ConfirmCombinationAction(L.F("Npcs.Combinations.ConfirmReplace.Message", name),
                L.T("Npcs.Combinations.ConfirmReplace.Title"))) return;

        if (TryChangeCombinations(() => _npcFilterStore.Save(name, new NpcFilterGroup(CurrentSearchLogic, conditions))))
            _loadedCombinationName = name;
    }

    /// <summary>Puts the conditions of a saved Combination into the rows, replacing what is there.</summary>
    public void LoadCombination(NpcFilterCombination combination)
    {
        foreach (var row in FilterRows) row.Changed -= OnFilterRowChanged;
        FilterRows.Clear();
        foreach (var condition in combination.Query.Conditions) AddFilterRow(NpcSearchType.Name).Load(condition);
        CurrentSearchLogic = combination.Query.Match;
        _loadedCombinationName = combination.Name;
        OnFilterRowChanged();
    }

    public void DeleteCombination(NpcFilterCombination combination)
    {
        if (!ConfirmCombinationAction(
                L.F("Npcs.Combinations.ConfirmDelete.Message", combination.Name, Path.GetFileName(combination.FilePath)),
                L.T("Npcs.Combinations.ConfirmDelete.Title"))) return;
        TryChangeCombinations(() => _npcFilterStore.Delete(combination));
    }

    public void OpenCombinationsFolder() => TryChangeCombinations(() =>
    {
        Directory.CreateDirectory(_npcFilterStore.Directory);
        Process.Start(new ProcessStartInfo(_npcFilterStore.Directory) { UseShellExecute = true });
    });

    private bool TryChangeCombinations(Action change)
    {
        try
        {
            change();
            ShowCombinations();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       System.ComponentModel.Win32Exception)
        {
            ScrollableMessageBox.ShowError(L.F("Npcs.Combinations.FileError.Message", ex.Message),
                L.T("Npcs.Combinations.FileError.Title"));
            return false;
        }
    }

    // ---- from a filter to a test ----

    private bool FiltersNeedPluginScan() =>
        FilterRows.Any(r => r.ToNode() is { } node && NpcFilterFields.NeedsPluginScan(node));

    private void UpdatePluginScanStatus() =>
        PluginScanStatus = !FiltersNeedPluginScan() ? string.Empty : _npcFactsIndex.Status switch
        {
            NpcFactsIndex.BuildStatus.Ready => string.Empty,
            NpcFactsIndex.BuildStatus.Building => L.T("Npcs.Search.ScanningPlugins"),
            _ => L.T("Npcs.Search.PluginScanFailed")
        };

    /// <summary>What the tests of one filter run share, each part prepared only if a condition asks for it.</summary>
    private sealed class FilterPass(VM_NpcSelectionBar bar)
    {
        private (HashSet<FormKey> All, HashSet<FormKey> Selected)? _shareSources;

        // Null when they couldn't be read; then no NPC matches a condition that needs them.
        public IReadOnlyDictionary<FormKey, NpcFacts>? Facts { get; init; }

        // Cheap: there are only a few dozen distinct races, so each resolves once per run.
        public Dictionary<FormKey, (string? Name, string? EditorId)> Races { get; } = new();

        public (HashSet<FormKey> All, HashSet<FormKey> Selected) ShareSources => _shareSources ??= FindShareSources();

        private (HashSet<FormKey> All, HashSet<FormKey> Selected) FindShareSources()
        {
            var all = new HashSet<FormKey>();
            var selected = new HashSet<FormKey>();
            foreach (var (targetNpc, guests) in bar._settings.GuestAppearances)
            {
                foreach (var (modName, sourceNpc, _) in guests)
                {
                    all.Add(sourceNpc);
                    if (bar._consistencyProvider.IsModSelected(targetNpc, modName, sourceNpc)) selected.Add(sourceNpc);
                }
            }
            return (all, selected);
        }
    }

    /// <summary>
    /// The test for the rows together, or null when none of them filters. Returns false when the
    /// list has to stay as it is, because a row needs the plugin scan and that is still running:
    /// leaving the row out meanwhile would show everybody, and "Add All Visible" acts on what is shown.
    /// </summary>
    private bool TryBuildRowFilter(bool initializing, out Func<VM_NpcsMenuSelection, bool>? filter)
    {
        filter = null;
        var nodes = FilterRows.Select(r => r.ToNode()).OfType<NpcFilterNode>().ToList();

        IReadOnlyDictionary<FormKey, NpcFacts>? facts = null;
        if (nodes.Any(NpcFilterFields.NeedsPluginScan))
        {
            facts = _npcFactsIndex.GetFactsOrStart();
            UpdatePluginScanStatus();
            if (facts == null && _npcFactsIndex.Status is NpcFactsIndex.BuildStatus.Building or NpcFactsIndex.BuildStatus.Ready)
            {
                // Ready: it finished between the two lines above, and its filter run is on the way.
                // A list that is being filled has nothing to keep; it shows the other rows' result.
                if (!initializing) return false;
                nodes.RemoveAll(NpcFilterFields.NeedsPluginScan);
            }
        }
        else if (!string.IsNullOrEmpty(PluginScanStatus)) PluginScanStatus = string.Empty;

        if (nodes.Count > 0)
            filter = BuildPredicate(new NpcFilterGroup(CurrentSearchLogic, nodes), new FilterPass(this) { Facts = facts });
        return true;
    }

    /// <summary>
    /// The test for one part of a filter, or null when that part filters nothing.
    ///
    /// Note that the Gender/Uniqueness "Any" options are real always-true criteria, not absent
    /// ones, so "Not Any" correctly matches nothing. ShareStatus's "Any" is not a wildcard: it
    /// means "involved in sharing at all", so "Not Any" there selects the NPCs with no sharing.
    /// </summary>
    private Func<VM_NpcsMenuSelection, bool>? BuildPredicate(NpcFilterNode node, FilterPass pass)
    {
        Func<VM_NpcsMenuSelection, bool>? test;
        switch (node)
        {
            case NpcFilterCondition condition:
                test = BuildConditionPredicate(condition, pass);
                break;
            case NpcFilterList list:
                var npcs = list.Npcs.ToHashSet();
                var plugins = list.Plugins.ToHashSet();
                test = npc => npcs.Contains(npc.NpcFormKey) || plugins.Contains(npc.NpcFormKey.ModKey);
                break;
            case NpcFilterGroup group:
                var tests = group.Conditions.Select(c => BuildPredicate(c, pass))
                    .OfType<Func<VM_NpcsMenuSelection, bool>>().ToArray();
                test = tests.Length == 0 ? null
                    : group.Match == SearchLogic.AND ? npc => tests.All(t => t(npc))
                    : npc => tests.Any(t => t(npc));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(node));
        }

        if (test == null || !node.Not) return test;
        var positive = test;
        return npc => !positive(npc);
    }

    private Func<VM_NpcsMenuSelection, bool>? BuildConditionPredicate(NpcFilterCondition condition, FilterPass pass)
    {
        switch (NpcFilterFields.ParseOption(condition.Field, condition.Value))
        {
            case SelectionStateFilterType state: return npc => CheckSelectionState(npc, state);
            case ShareStatusFilterType share:
                var (all, selected) = pass.ShareSources;
                return npc => CheckShareStatus(npc, share, all, selected);
            case UniquenessFilterType uniqueness: return npc => CheckUniqueness(npc, uniqueness);
            case GenderFilterType gender: return npc => CheckGender(npc, gender);
            case TemplateFilterType template: return npc => CheckTemplate(npc, template);
            case { } fact:
                // An NPC that no plugin in the load order has (mugshot only) has no facts, so it
                // matches none of the values, not even "None found".
                return npc => pass.Facts != null && pass.Facts.TryGetValue(npc.NpcFormKey, out var facts) &&
                              CheckFact(facts, fact);
        }

        return condition.Field == NpcSearchType.Group
            ? BuildGroupPredicate(condition.Value)
            : BuildTextPredicate(condition.Field, condition.Value, pass.Races);
    }

    internal static bool CheckFact(NpcFacts facts, Enum value) => value switch
    {
        // The game lets Essential win when a record has both flags.
        ProtectionFilterType.Essential => facts.IsEssential,
        ProtectionFilterType.Protected => facts.IsProtected && !facts.IsEssential,
        ProtectionFilterType.Neither => !facts.IsProtected && !facts.IsEssential,
        QuestRoleFilterType.ObjectiveTarget => facts.IsQuestTarget,
        QuestRoleFilterType.InQuest => facts.InQuest,
        QuestRoleFilterType.None => !facts.InQuest,
        PlacementFilterType.Placed => facts.IsPlaced,
        PlacementFilterType.LeveledList => facts.InLeveledList,
        PlacementFilterType.CreatedByQuest => facts.CreatedByQuest,
        PlacementFilterType.NoneFound => !facts.IsPlaced && !facts.InLeveledList && !facts.CreatedByQuest,
        FollowerFilterType.Follower => facts.InFollowerFaction,
        FollowerFilterType.NotFollower => !facts.InFollowerFaction,
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };
}
