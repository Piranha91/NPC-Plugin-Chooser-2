using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace NPC_Plugin_Chooser_2.View_Models;

public enum AppTab
{
    Npcs,
    Mods,
    ModIssues,
    Summary,
    Settings,
    Run,
    Validate
}

public readonly record struct NavigationPlace(AppTab Tab, FormKey? Npc = null, string? Mod = null)
{
    public FormKey? Npc { get; init; } = Npc is { IsNull: false } ? Npc : null;
    public string? Mod { get; init; } = string.IsNullOrEmpty(Mod) ? null : Mod;

    public bool HasSelection => NormalizedNpc.HasValue || NormalizedMod != null;

    private FormKey? NormalizedNpc => Npc is { IsNull: false } ? Npc : null;
    private string? NormalizedMod => string.IsNullOrEmpty(Mod) ? null : Mod;

    public bool Equals(NavigationPlace other) =>
        Tab == other.Tab &&
        Nullable.Equals(NormalizedNpc, other.NormalizedNpc) &&
        string.Equals(NormalizedMod, other.NormalizedMod, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Tab);
        hash.Add(NormalizedNpc);
        if (NormalizedMod != null)
        {
            hash.Add(NormalizedMod, StringComparer.OrdinalIgnoreCase);
        }
        return hash.ToHashCode();
    }
}

public class VM_NavigationHistory : ReactiveObject, IDisposable
{
    public const int DefaultMaxEntries = 200;

    private readonly int _maxEntries;
    private readonly List<NavigationPlace> _entries = new();
    private readonly BehaviorSubject<int> _stateVersion = new(0);
    private readonly CompositeDisposable _disposables = new();

    private int _index = -1;
    private int _version;

    private bool _hasPending;
    private NavigationPlace _pendingTarget;
    private NavigationPlace? _pendingShownInTargetTab;

    private Func<NavigationPlace, bool>? _opener;
    private Func<NavigationPlace, bool>? _canOpen;
    private Func<AppTab, NavigationPlace>? _shownInTab;
    private bool _isOpening;

    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> ForwardCommand { get; }

    [ObservableAsProperty] public bool CanGoBack { get; }
    [ObservableAsProperty] public bool CanGoForward { get; }

    public NavigationPlace? Current => _index >= 0 && _index < _entries.Count ? _entries[_index] : null;
    public int CurrentIndex => _index;
    public int Count => _entries.Count;
    public IReadOnlyList<NavigationPlace> Entries => _entries;

    public VM_NavigationHistory() : this(DefaultMaxEntries)
    {
    }

    internal VM_NavigationHistory(int maxEntries)
    {
        if (maxEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Maximum history entries must be at least 1.");
        }

        _maxEntries = maxEntries;

        var canGoBack = _stateVersion
            .Select(_ => _index > 0)
            .DistinctUntilChanged();
        var canGoForward = _stateVersion
            .Select(_ => _index >= 0 && _index < _entries.Count - 1)
            .DistinctUntilChanged();

        canGoBack.ToPropertyEx(this, x => x.CanGoBack).DisposeWith(_disposables);
        canGoForward.ToPropertyEx(this, x => x.CanGoForward).DisposeWith(_disposables);

        BackCommand = ReactiveCommand.Create(() => Navigate(-1), canGoBack).DisposeWith(_disposables);
        ForwardCommand = ReactiveCommand.Create(() => Navigate(+1), canGoForward).DisposeWith(_disposables);
        BackCommand.ThrownExceptions.Subscribe(ex => Debug.WriteLine($"Error BackCommand: {ExceptionLogger.GetExceptionStack(ex)}")).DisposeWith(_disposables);
        ForwardCommand.ThrownExceptions.Subscribe(ex => Debug.WriteLine($"Error ForwardCommand: {ExceptionLogger.GetExceptionStack(ex)}")).DisposeWith(_disposables);
    }

    public void SetOpener(
        Func<NavigationPlace, bool> opener,
        Func<NavigationPlace, bool>? canOpen = null,
        Func<AppTab, NavigationPlace>? shownInTab = null)
    {
        _opener = opener;
        _canOpen = canOpen;
        _shownInTab = shownInTab;
    }

    public void Observe(NavigationPlace place)
    {
        if (_hasPending)
        {
            if (place.Equals(_pendingTarget))
            {
                ClearPending();
                return;
            }

            if (place.Tab == _pendingTarget.Tab &&
                (!place.HasSelection ||
                 (_pendingShownInTargetTab.HasValue && place.Equals(_pendingShownInTargetTab.Value))))
            {
                return;
            }

            // A different choice while a jump is pending ends pending and is recorded normally.
            ClearPending();
        }

        Record(place);
    }

    /// <summary>
    /// Whether the history still points at this place. A jump that opens its target later asks
    /// this first, because another jump, Back/Forward or a new choice may have replaced it.
    /// </summary>
    public bool IsCurrent(NavigationPlace place) => Current is { } current && current.Equals(place);

    public void BeginJump(NavigationPlace target, NavigationPlace? shownInTargetTab = null)
    {
        if (_isOpening)
        {
            // An opener (e.g. VM_Mods.NavigateToMod) invoked during Back/Forward must not
            // truncate forward history; only refresh the pending target state.
            _hasPending = true;
            _pendingTarget = target;
            _pendingShownInTargetTab = shownInTargetTab;
            return;
        }

        if (_index >= 0 &&
            _entries[_index].Equals(target) &&
            shownInTargetTab.HasValue &&
            shownInTargetTab.Value.Equals(target))
        {
            return;
        }

        Record(target);
        _hasPending = true;
        _pendingTarget = target;
        _pendingShownInTargetTab = shownInTargetTab;
    }

    private void Record(NavigationPlace place)
    {
        if (_index >= 0 && _entries[_index].Equals(place))
        {
            return;
        }

        // Truncate any forward entries.
        if (_index < _entries.Count - 1)
        {
            _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);
        }

        // If the current entry is the same tab with nothing chosen, replace it.
        if (_index >= 0 &&
            _entries[_index].Tab == place.Tab &&
            !_entries[_index].HasSelection &&
            place.HasSelection)
        {
            if (_index > 0 && _entries[_index - 1].Equals(place))
            {
                _entries.RemoveAt(_index);
                _index--;
            }
            else
            {
                _entries[_index] = place;
            }

            NotifyChanged();
            return;
        }

        _entries.Add(place);
        _index = _entries.Count - 1;
        EnforceCap();
        NotifyChanged();
    }

    private void Navigate(int direction)
    {
        if (_opener == null || _index < 0 || _index >= _entries.Count)
        {
            return;
        }

        int anchorIndex = _index;
        bool modified = false;

        while (true)
        {
            int candidateIndex = anchorIndex + direction;
            if (candidateIndex < 0 || candidateIndex >= _entries.Count)
            {
                // No reachable entry remains in this direction; stay where we are.
                _index = anchorIndex;
                ClearPending();
                if (modified)
                {
                    NotifyChanged();
                }
                return;
            }

            var candidate = _entries[candidateIndex];
            if (_canOpen != null && !_canOpen(candidate))
            {
                // Blocked opener: do nothing and lose nothing.
                if (modified)
                {
                    _index = anchorIndex;
                    NotifyChanged();
                }
                return;
            }

            _index = candidateIndex;
            _hasPending = true;
            _pendingTarget = candidate;
            _pendingShownInTargetTab = _shownInTab?.Invoke(candidate.Tab);

            bool opened;
            _isOpening = true;
            try
            {
                opened = _opener(candidate);
            }
            finally
            {
                _isOpening = false;
            }

            if (opened)
            {
                NotifyChanged();
                return;
            }

            // Entry vanished: remove it, collapse any equal neighbours left behind, and try the next one.
            ClearPending();
            _entries.RemoveAt(candidateIndex);
            modified = true;

            if (candidateIndex < anchorIndex)
            {
                anchorIndex--;
            }

            if (candidateIndex > 0 &&
                candidateIndex < _entries.Count &&
                _entries[candidateIndex - 1].Equals(_entries[candidateIndex]))
            {
                _entries.RemoveAt(candidateIndex);
                if (candidateIndex <= anchorIndex)
                {
                    anchorIndex--;
                }
            }

            _index = anchorIndex;
        }
    }

    private void EnforceCap()
    {
        int overflow = _entries.Count - _maxEntries;
        if (overflow <= 0)
        {
            return;
        }

        _entries.RemoveRange(0, overflow);
        _index = _entries.Count == 0 ? -1 : Math.Max(0, _index - overflow);
    }

    private void ClearPending()
    {
        _hasPending = false;
        _pendingShownInTargetTab = null;
    }

    private void NotifyChanged()
    {
        _stateVersion.OnNext(++_version);
    }

    public void Dispose()
    {
        _disposables.Dispose();
        _stateVersion.Dispose();
    }
}
