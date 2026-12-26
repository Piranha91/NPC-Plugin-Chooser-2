using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reactive;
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

/// <summary>A tab, with the NPC or mod chosen in it.</summary>
public readonly record struct NavigationPlace(AppTab Tab, FormKey? Npc = null, string? Mod = null)
{
    public bool HasSelection => Npc != null || Mod != null;
}

/// <summary>
/// The window-wide Back/Forward history. <see cref="VM_MainWindow"/> reports every place the user
/// sees and opens places again. Jumps switch the tab first and select their target a moment later,
/// so they are announced with <see cref="BeginJump"/>; otherwise the halfway view would be recorded.
/// </summary>
public class VM_NavigationHistory : ReactiveObject
{
    public const int MaxEntries = 200;

    private readonly List<NavigationPlace> _entries = new();
    private int _index = -1;

    /// <summary>The jump on its way, and what its tab showed before it.</summary>
    private (NavigationPlace Target, NavigationPlace ShownBefore)? _pending;
    private bool _isOpening;

    private Func<NavigationPlace, bool> _canOpen = _ => false;
    private Func<NavigationPlace, bool> _open = _ => false;
    private Func<AppTab, NavigationPlace> _shownIn = tab => new NavigationPlace(tab);

    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> ForwardCommand { get; }
    [Reactive] public bool CanGoBack { get; private set; }
    [Reactive] public bool CanGoForward { get; private set; }

    internal IReadOnlyList<NavigationPlace> Entries => _entries;
    internal int CurrentIndex => _index;

    public VM_NavigationHistory()
    {
        BackCommand = ReactiveCommand.Create(() => Navigate(-1), this.WhenAnyValue(x => x.CanGoBack));
        ForwardCommand = ReactiveCommand.Create(() => Navigate(+1), this.WhenAnyValue(x => x.CanGoForward));
        BackCommand.ThrownExceptions.Subscribe(ex => Debug.WriteLine($"Error BackCommand: {ExceptionLogger.GetExceptionStack(ex)}"));
        ForwardCommand.ThrownExceptions.Subscribe(ex => Debug.WriteLine($"Error ForwardCommand: {ExceptionLogger.GetExceptionStack(ex)}"));
    }

    /// <param name="canOpen">False while the place's tab is locked; its entry is kept.</param>
    /// <param name="open">Returns false when the NPC or mod is gone; its entry is dropped.</param>
    /// <param name="shownIn">What a tab shows, or would show if it were opened.</param>
    public void Connect(
        Func<NavigationPlace, bool> canOpen, Func<NavigationPlace, bool> open, Func<AppTab, NavigationPlace> shownIn)
    {
        _canOpen = canOpen;
        _open = open;
        _shownIn = shownIn;
    }

    /// <summary>Records what the window shows now.</summary>
    public void Observe(NavigationPlace place)
    {
        if (_pending is { } jump)
        {
            bool stillOnItsWay = place.Tab == jump.Target.Tab && place != jump.Target &&
                                 (!place.HasSelection || place == jump.ShownBefore);
            if (stillOnItsWay) return;
            _pending = null;
        }
        Record(place);
    }

    /// <summary>Call before switching tabs for a jump that selects its target later.</summary>
    public void BeginJump(NavigationPlace target)
    {
        if (_isOpening) return; // Back/Forward itself; Navigate has already announced it.
        var shown = _shownIn(target.Tab);
        if (IsCurrent(target) && shown == target) return;
        Record(target);
        _pending = (target, shown);
    }

    /// <summary>Lets a delayed jump check that the user hasn't moved on in the meantime.</summary>
    public bool IsCurrent(NavigationPlace place) => _index >= 0 && _entries[_index] == place;

    private void Record(NavigationPlace place)
    {
        if (IsCurrent(place)) return;
        _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);

        // A tab opened with nothing chosen gives way to the first choice made in it.
        if (_index >= 0 && place.HasSelection && _entries[_index] == new NavigationPlace(place.Tab))
            _entries.RemoveAt(_index--);
        if (!IsCurrent(place)) _entries.Add(place);
        if (_entries.Count > MaxEntries) _entries.RemoveAt(0);

        _index = _entries.Count - 1;
        UpdateCommands();
    }

    private void Navigate(int step)
    {
        while (_index + step >= 0 && _index + step < _entries.Count && _canOpen(_entries[_index + step]))
        {
            int from = _index;
            _index += step;
            var place = _entries[_index];
            _pending = (place, _shownIn(place.Tab));
            _isOpening = true;
            bool opened;
            try { opened = _open(place); }
            finally { _isOpening = false; }
            if (opened) break;

            // Gone: drop the entry, and one of its neighbours if they are now the same place twice.
            _pending = null;
            int gone = _index;
            _entries.RemoveAt(gone);
            _index = step < 0 ? from - 1 : from;
            if (gone > 0 && gone < _entries.Count && _entries[gone - 1] == _entries[gone])
            {
                _entries.RemoveAt(gone);
                if (_index >= gone) _index--;
            }
        }
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        CanGoBack = _index > 0;
        CanGoForward = _index < _entries.Count - 1;
    }
}
