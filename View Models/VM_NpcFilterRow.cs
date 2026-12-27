using System;
using System.Collections.Generic;
using System.Linq;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Views;
using ReactiveUI;

namespace NPC_Plugin_Chooser_2.View_Models;

/// <summary>An entry of a filter row's first dropdown: a field, or a saved filter used as one condition.</summary>
public sealed class NpcFilterKind
{
    private static readonly IReadOnlyDictionary<NpcSearchType, NpcFilterKind> ByType =
        Enum.GetValues<NpcSearchType>().ToDictionary(t => t, t => new NpcFilterKind(t));

    private string? _name;

    private NpcFilterKind(NpcSearchType type) => Type = type;

    /// <param name="node">Stored without its "not", which belongs to the row.</param>
    public NpcFilterKind(string name, NpcFilterNode node, bool isSaved)
    {
        _name = name;
        Node = node with { Not = false };
        IsSaved = isSaved;
    }

    public static IReadOnlyList<NpcFilterKind> Fields { get; } = Enum.GetValues<NpcSearchType>().Select(For).ToList();
    public static NpcFilterKind For(NpcSearchType type) => ByType[type];

    /// <summary>Null for a kind that brings its own conditions (<see cref="Node"/>).</summary>
    public NpcSearchType? Type { get; }
    public NpcFilterNode? Node { get; private set; }

    /// <summary>One of the Combinations in the NPCFilters folder, as opposed to a part of one
    /// that was loaded into the rows.</summary>
    public bool IsSaved { get; private set; }
    public bool IsCombination => Node != null;

    /// <summary>
    /// The entries for the Combinations now in the folder. An entry of the same name is kept and
    /// updated instead of replaced: rows hold on to it, and a ComboBox whose selected object is
    /// swapped for another one in the same step shows an empty box. An entry whose Combination
    /// is gone keeps its conditions for the rows that use it, but is no longer offered.
    /// </summary>
    public static IReadOnlyList<NpcFilterKind> Refresh(
        IReadOnlyList<NpcFilterKind> current, IEnumerable<NpcFilterCombination> combinations)
    {
        var known = current.Where(k => k.IsSaved).ToDictionary(k => k.Label, StringComparer.OrdinalIgnoreCase);
        var refreshed = new List<NpcFilterKind>(Fields);
        foreach (var combination in combinations)
        {
            var node = combination.Query with { Name = combination.Name };
            if (known.Remove(combination.Name, out var kind)) (kind._name, kind.Node) = (combination.Name, node);
            else kind = new NpcFilterKind(combination.Name, node, isSaved: true);
            refreshed.Add(kind);
        }
        foreach (var removed in known.Values) removed.IsSaved = false;
        return refreshed;
    }

    public string Label => Type is { } type ? EnumDescriptionConverter.GetEnumDescription(type) : _name!;
    public override string ToString() => Label;
}

/// <summary>
/// One filter row above the NPC list. <see cref="ToNode"/> is what it filters by.
///
/// <para>The dropdowns bind to lists that change (the values follow the field; Combinations and
/// groups come and go). A WPF ComboBox whose list is replaced writes null to the selected value,
/// reads it back in the middle of that, and ends up showing an empty box. So the lists change
/// only through <see cref="RaiseList"/>, which deselects first, and the setters of
/// <see cref="Kind"/>, <see cref="Option"/> and <see cref="Group"/> ignore null.</para>
/// </summary>
public sealed class VM_NpcFilterRow : ReactiveObject
{
    public const string AllNpcsGroup = "All NPCs";

    private readonly Func<NpcSearchType, Func<IEnumerable<string?>>?> _suggestionsFor;
    private readonly NpcSearchType _defaultType;
    // What each field was last set to, so that switching fields and back keeps it.
    private readonly Dictionary<NpcSearchType, Enum> _optionByType = new();

    private IReadOnlyList<NpcFilterKind> _sharedKinds = NpcFilterKind.Fields;
    private IReadOnlyList<string> _sharedGroups = [];
    private NpcFilterKind _kind;
    private NpcFilterKind? _ownKind; // Part of a loaded Combination, or a deleted one still in use here.
    private bool _isReplacingList;
    private FilterInversionType _inversion;
    private string _searchText = string.Empty;
    private string? _group;

    public VM_NpcFilterRow(NpcSearchType type, Func<NpcSearchType, Func<IEnumerable<string?>>?> suggestionsFor)
    {
        _defaultType = type;
        _suggestionsFor = suggestionsFor;
        _kind = NpcFilterKind.For(type);
    }

    /// <summary>Raised when the row may filter differently.</summary>
    public event Action? Changed;

    public NpcSearchType? Type => _kind.Type;

    public NpcFilterKind Kind
    {
        get => _isReplacingList ? null! : _kind;
        set
        {
            if (value == null || ReferenceEquals(value, _kind)) return;
            _kind = value;
            if (!Kinds.Contains(value))
            {
                _ownKind = value;
                RaiseList(nameof(Kinds), nameof(Kind));
            }
            // Text typed for a name means nothing to a field that shows other controls.
            if (!UsesText) SearchText = string.Empty;
            if (Type != NpcSearchType.Group) _group = null;
            RaiseKindChanged();
            Changed?.Invoke();
        }
    }

    public FilterInversionType Inversion
    {
        get => _inversion;
        set
        {
            if (_inversion == value) return;
            this.RaiseAndSetIfChanged(ref _inversion, value);
            Changed?.Invoke();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            value ??= string.Empty;
            if (_searchText == value) return;
            this.RaiseAndSetIfChanged(ref _searchText, value);
            Changed?.Invoke();
        }
    }

    public Enum? Option
    {
        get => _isReplacingList ? null : Type is { } type
            ? _optionByType.TryGetValue(type, out var option) ? option : NpcFilterFields.DefaultOption(type)
            : null;
        set
        {
            // The ComboBox can still hand over a value of the previous field.
            if (value == null || Type is not { } type || !NpcFilterFields.Options(type).Contains(value) ||
                value.Equals(Option)) return;
            _optionByType[type] = value;
            this.RaisePropertyChanged();
            Changed?.Invoke();
        }
    }

    public string? Group
    {
        get => _isReplacingList ? null : _group;
        set
        {
            if (value == null || value == _group) return;
            _group = value;
            // Picked from the list, or loaded from a Combination and perhaps not in it.
            if (_sharedGroups.Contains(value)) this.RaisePropertyChanged();
            else RaiseList(nameof(Groups), nameof(Group));
            Changed?.Invoke();
        }
    }

    // ---- what the row shows ----

    /// <summary>The shared entries, plus the row's own if it has one.</summary>
    public IReadOnlyList<NpcFilterKind> Kinds =>
        _ownKind == null ? _sharedKinds : [.. _sharedKinds, _ownKind];

    public IReadOnlyList<Enum> Options => Type is { } type ? NpcFilterFields.Options(type) : [];

    /// <summary>Includes the selected group when nobody is in it here: a Combination from someone
    /// else can name a group this user doesn't have.</summary>
    public IReadOnlyList<string> Groups =>
        _group == null || _sharedGroups.Contains(_group) ? _sharedGroups : [.. _sharedGroups, _group];

    public string? OptionTooltip => Type switch
    {
        NpcSearchType.SelectionState => L.T("Npcs.Search.SelectionStateTooltip"),
        NpcSearchType.ShareStatus => L.T("Npcs.Search.ShareStatusTooltip"),
        NpcSearchType.Uniqueness => L.T("Npcs.Search.UniquenessTooltip"),
        NpcSearchType.Gender => L.T("Npcs.Search.GenderTooltip"),
        NpcSearchType.Template => L.T("Npcs.Search.TemplateTooltip"),
        NpcSearchType.Protection => L.T("Npcs.Search.ProtectionTooltip"),
        NpcSearchType.QuestRole => L.T("Npcs.Search.QuestRoleTooltip"),
        NpcSearchType.Placement => L.T("Npcs.Search.PlacementTooltip"),
        NpcSearchType.Follower => L.T("Npcs.Search.FollowerTooltip"),
        _ => null
    };

    public Func<IEnumerable<string?>>? Suggestions => Type is { } type ? _suggestionsFor(type) : null;

    public bool ShowsOptions => Type is { } type && NpcFilterFields.HasOptions(type);
    public bool ShowsGroups => Type == NpcSearchType.Group;
    public bool ShowsRaces => Type == NpcSearchType.Race;
    public bool ShowsTextBox => UsesText && !ShowsRaces && Suggestions == null;
    public bool ShowsSummary => _kind.IsCombination;
    public string? Summary => _kind.Node is { } node ? NpcFilterText.Describe(node) : null;

    private bool UsesText => Type is { } type && type != NpcSearchType.Group && !NpcFilterFields.HasOptions(type);

    private void RaiseKindChanged()
    {
        this.RaisePropertyChanged(nameof(Kind));
        RaiseList(nameof(Options), nameof(Option));
        this.RaisePropertyChanged(nameof(Group));
        foreach (var property in new[]
                 {
                     nameof(Type), nameof(OptionTooltip), nameof(Suggestions), nameof(ShowsOptions), nameof(ShowsGroups),
                     nameof(ShowsRaces), nameof(ShowsTextBox), nameof(ShowsSummary), nameof(Summary)
                 })
            this.RaisePropertyChanged(property);
    }

    /// <summary>Announces a replaced list in three steps, each complete for the ComboBox: nothing
    /// selected, the new list, the selected value.</summary>
    private void RaiseList(string list, string selectedValue)
    {
        _isReplacingList = true;
        try
        {
            this.RaisePropertyChanged(selectedValue);
            this.RaisePropertyChanged(list);
        }
        finally
        {
            _isReplacingList = false;
        }
        this.RaisePropertyChanged(selectedValue);
    }

    // ---- lists shared by all rows ----

    /// <summary>Takes over the reloaded list (see <see cref="NpcFilterKind.Refresh"/>).</summary>
    public void SetSharedKinds(IReadOnlyList<NpcFilterKind> kinds)
    {
        _sharedKinds = kinds;
        _ownKind = kinds.Contains(_kind) ? null : _kind;
        RaiseList(nameof(Kinds), nameof(Kind));
        if (!_kind.IsCombination) return;
        this.RaisePropertyChanged(nameof(Summary));
        Changed?.Invoke();
    }

    public void SetSharedGroups(IReadOnlyList<string> groups)
    {
        // Its last member just left, so the group is gone. One that was never here stays named.
        bool wasRemoved = _group != null && _sharedGroups.Contains(_group) && !groups.Contains(_group);
        _sharedGroups = groups;
        if (wasRemoved) _group = null;
        RaiseList(nameof(Groups), nameof(Group));
        if (wasRemoved) Changed?.Invoke();
    }

    // ---- filtering ----

    /// <summary>The row's condition, or null when it filters nothing (an empty box, no group
    /// chosen). "Not" doesn't change that: the inverse of no filter is still no filter.</summary>
    public NpcFilterNode? ToNode()
    {
        bool not = _inversion == FilterInversionType.IsNot;
        if (_kind.Node is { } node) return node with { Not = not };

        var type = _kind.Type!.Value;
        string? value = type == NpcSearchType.Group ? _group
            : NpcFilterFields.HasOptions(type) ? Option!.ToString()
            : _searchText;
        if (string.IsNullOrWhiteSpace(value) || (type == NpcSearchType.Group && value == AllNpcsGroup)) return null;
        return new NpcFilterCondition(type, value, not);
    }

    /// <summary>Sets the row to a condition of a loaded Combination.</summary>
    public void Load(NpcFilterNode node)
    {
        if (node is NpcFilterCondition condition)
        {
            Kind = NpcFilterKind.For(condition.Field);
            if (condition.Field == NpcSearchType.Group) Group = condition.Value;
            else if (NpcFilterFields.HasOptions(condition.Field))
                Option = NpcFilterFields.ParseOption(condition.Field, condition.Value);
            else SearchText = condition.Value;
        }
        else
        {
            var name = node is NpcFilterGroup group ? group.Name ?? L.T("Npcs.Combinations.UnnamedGroup")
                : L.T("Npcs.Combinations.NpcList");
            Kind = new NpcFilterKind(name, node, isSaved: false);
        }
        Inversion = node.Not ? FilterInversionType.IsNot : FilterInversionType.Is;
    }

    /// <summary>Resets the values, including those of fields the row isn't showing, which would
    /// otherwise come back into effect when the user reselects them. The field stays, unless
    /// each of its values filters something; then only the field's default switches the row off.</summary>
    public void Clear()
    {
        _optionByType.Clear();
        foreach (var type in Enum.GetValues<NpcSearchType>())
            if (NpcFilterFields.ClearedOption(type) is { } cleared) _optionByType[type] = cleared;
        _group = null;
        _searchText = string.Empty;
        _inversion = FilterInversionType.Is;
        if (Type is not { } current || !NpcFilterFields.CanBeCleared(current)) _kind = NpcFilterKind.For(_defaultType);

        this.RaisePropertyChanged(nameof(SearchText));
        this.RaisePropertyChanged(nameof(Inversion));
        _ownKind = null;
        RaiseList(nameof(Kinds), nameof(Kind));
        RaiseKindChanged();
        Changed?.Invoke();
    }
}

/// <summary>A filter in words, for the row and menu tooltips.</summary>
public static class NpcFilterText
{
    public static string Describe(NpcFilterNode node)
    {
        var text = node switch
        {
            NpcFilterCondition condition => $"{EnumDescriptionConverter.GetEnumDescription(condition.Field)}: " +
                (NpcFilterFields.ParseOption(condition.Field, condition.Value) is { } option
                    ? EnumDescriptionConverter.GetEnumDescription(option)
                    : condition.Value),
            NpcFilterList list => L.F("Npcs.Combinations.ListSummary", list.Npcs.Count, list.Plugins.Count),
            NpcFilterGroup group => string.Join(
                " " + (group.Match == SearchLogic.AND ? L.T("Npcs.Combinations.And") : L.T("Npcs.Combinations.Or")) + " ",
                group.Conditions.Select(c => c is NpcFilterGroup { Not: false, Conditions.Count: > 1 }
                    ? $"({Describe(c)})" : Describe(c))),
            _ => string.Empty
        };
        return node.Not ? $"{L.T("Npcs.Search.Not")} ({text})" : text;
    }
}
