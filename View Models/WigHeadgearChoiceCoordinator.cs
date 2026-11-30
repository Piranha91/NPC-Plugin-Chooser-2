using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.View_Models;

/// <summary>
/// The one place the UI stores, forgets and counts the user's per-NPC wig answers, so that the
/// views that care (the run, the Settings button, the NPC list, the mugshot tiles) agree and hear
/// about each other's changes. Settings is a plain model and raises nothing. Two kinds of answer
/// are kept, each in its own Settings dictionary:
/// <list type="bullet">
/// <item>the wig-and-headgear answers (<see cref="Settings.WigHeadgearConflictChoices"/>,
/// <see cref="WigHeadgearChoice"/>);</item>
/// <item>the runtime-outfit wig answers (<see cref="Settings.RuntimeOutfitWigChoices"/>,
/// <see cref="RuntimeOutfitWigChoice"/>, bench item N15).</item>
/// </list>
///
/// <para><b>Answers for one run only.</b> The patcher reads answers from Settings and nowhere
/// else, so an answer the user did not ask to have remembered is still written there for the
/// run, and taken out again when the run ends (<see cref="ApplyForRun(IEnumerable{FormKey}, WigHeadgearChoice, bool)"/>).
/// While it is there it is not a remembered answer: it is left out of
/// <see cref="RememberedCount"/> and <see cref="ClearRemembered"/> does not touch it.</para>
///
/// <para><b>Stale answers</b> (N6 gap c). An answer applies only while its conflict exists; the
/// pre-run scan names the remembered answers whose conflict is gone
/// (<c>WigForwarder.FindStaleWigAnswers</c>) and <see cref="ForgetStale"/> removes them, so the
/// count the Settings button shows is the one the last run checked.</para>
///
/// <para>What this cannot do: Settings is saved on a timer as well as at exit, so if the process
/// is killed in the middle of a run a run-only answer can have reached Settings.json. A normal
/// end of the run, by success, failure or cancel, removes it.</para>
/// </summary>
public sealed class WigHeadgearChoiceCoordinator
{
    private readonly Settings _settings;
    private readonly object _gate = new();
    private readonly Store<WigHeadgearChoice> _headgear;
    private readonly Store<RuntimeOutfitWigChoice> _runtimeOutfit;
    private readonly Store<RuntimeOutfitAntlerChoice> _runtimeOutfitAntler;
    private readonly Subject<Unit> _changed = new();
    private int _activeRuns;

    public WigHeadgearChoiceCoordinator(Settings settings)
    {
        _settings = settings;
        _headgear = new Store<WigHeadgearChoice>(
            () => _settings.WigHeadgearConflictChoices?.Keys,
            _settings.GetWigHeadgearChoice,
            _settings.SetWigHeadgearChoice,
            keys => _settings.RemoveWigHeadgearChoices(keys));
        _runtimeOutfit = new Store<RuntimeOutfitWigChoice>(
            () => _settings.RuntimeOutfitWigChoices?.Keys,
            _settings.GetRuntimeOutfitWigChoice,
            _settings.SetRuntimeOutfitWigChoice,
            keys => _settings.RemoveRuntimeOutfitWigChoices(keys));
        // The antler remedy is only ever stored from the 3D preview, one NPC at a time and always
        // remembered; it shares this store's stale cleanup and the Settings "Clear" button.
        _runtimeOutfitAntler = new Store<RuntimeOutfitAntlerChoice>(
            () => _settings.RuntimeOutfitAntlerChoices?.Keys,
            _settings.GetRuntimeOutfitAntlerChoice,
            (keys, choice) => { foreach (var key in keys) _settings.SetRuntimeOutfitAntlerChoice(key, choice); },
            keys => _settings.RemoveRuntimeOutfitAntlerChoices(keys));
    }

    /// <summary>Fires after answers were stored or removed, and when a run starts or ends. May
    /// fire on any thread; UI subscribers observe on the main thread.</summary>
    public IObservable<Unit> Changed => _changed.AsObservable();

    /// <summary>How many remembered answers there are, of both kinds (answers held for a run in
    /// progress are not remembered ones). An NPC with an answer of each kind counts twice.</summary>
    public int RememberedCount
    {
        get
        {
            lock (_gate)
                return _headgear.RememberedKeys().Count + _runtimeOutfit.RememberedKeys().Count +
                       _runtimeOutfitAntler.RememberedKeys().Count;
        }
    }

    /// <summary>True between <see cref="BeginRun"/> and the disposal of what it returned. The
    /// patcher reads the answers on its own threads during a run, so nothing else may change
    /// them then.</summary>
    public bool IsRunActive
    {
        get { lock (_gate) return _activeRuns > 0; }
    }

    /// <summary>Marks a patch run as in progress until the returned handle is disposed.</summary>
    public IDisposable BeginRun()
    {
        lock (_gate) _activeRuns++;
        _changed.OnNext(Unit.Default);
        return new Releaser(() =>
        {
            lock (_gate) _activeRuns--;
            _changed.OnNext(Unit.Default);
        });
    }

    /// <summary>
    /// Stores the wig-and-headgear <paramref name="choice"/> for every NPC in
    /// <paramref name="targetNpcFormKeys"/>. With <paramref name="remember"/> the answers stay (and
    /// persist with the settings) and the returned handle does nothing. Without it they are this
    /// run's only: disposing the handle removes them again, which the caller must do however the
    /// run ends.
    ///
    /// <para>An NPC that already has an answer keeps being a remembered NPC even when a run-only
    /// answer is written over it; its earlier answer is put back when the run ends. (The scan
    /// only lists NPCs with no answer, so this is a safeguard, not a path the window takes.)</para>
    /// </summary>
    public IDisposable ApplyForRun(IEnumerable<FormKey> targetNpcFormKeys, WigHeadgearChoice choice, bool remember) =>
        Apply(_headgear, targetNpcFormKeys, choice, remember);

    /// <summary>The same for a runtime-outfit wig answer (<see cref="RuntimeOutfitWigChoice"/>).</summary>
    public IDisposable ApplyForRun(IEnumerable<FormKey> targetNpcFormKeys, RuntimeOutfitWigChoice choice, bool remember) =>
        Apply(_runtimeOutfit, targetNpcFormKeys, choice, remember);

    /// <summary>Remembers the 3D preview's This NPC antler remedy for one NPC. Returns false,
    /// having changed nothing, while a run is in progress (the patcher is reading the answers).</summary>
    public bool RememberRuntimeOutfitAntler(FormKey targetNpcFormKey, RuntimeOutfitAntlerChoice choice)
    {
        lock (_gate)
        {
            if (_activeRuns > 0) return false;
            _settings.SetRuntimeOutfitAntlerChoice(targetNpcFormKey, choice);
        }
        _changed.OnNext(Unit.Default);
        return true;
    }

    /// <summary>Forgets the This NPC antler remedy of one NPC; false while a run is in progress.</summary>
    public bool ForgetRuntimeOutfitAntler(FormKey targetNpcFormKey)
    {
        lock (_gate)
        {
            if (_activeRuns > 0) return false;
            _settings.RemoveRuntimeOutfitAntlerChoices(new[] { targetNpcFormKey });
        }
        _changed.OnNext(Unit.Default);
        return true;
    }

    /// <summary>
    /// Forgets the remembered answers named stale (their conflict is gone). Answers held for the
    /// run in progress are never touched; nor is anything else. Returns how many were removed.
    /// May be called during a run (the pre-run scan does, before the patcher starts reading).
    /// </summary>
    public int ForgetStale(IEnumerable<FormKey> staleHeadgear, IEnumerable<FormKey> staleRuntimeOutfit,
        IEnumerable<FormKey>? staleRuntimeOutfitAntler = null)
    {
        int removed;
        lock (_gate)
        {
            removed = _headgear.RemoveRemembered(staleHeadgear) + _runtimeOutfit.RemoveRemembered(staleRuntimeOutfit) +
                      _runtimeOutfitAntler.RemoveRemembered(staleRuntimeOutfitAntler ?? Array.Empty<FormKey>());
        }
        if (removed > 0) _changed.OnNext(Unit.Default);
        return removed;
    }

    /// <summary>
    /// Forgets every remembered answer, of both kinds. Returns false, having changed nothing,
    /// while a run is in progress. Answers held for a run are never touched here.
    /// </summary>
    public bool ClearRemembered()
    {
        lock (_gate)
        {
            if (_activeRuns > 0) return false;
            _headgear.RemoveRemembered(_headgear.RememberedKeys());
            _runtimeOutfit.RemoveRemembered(_runtimeOutfit.RememberedKeys());
            _runtimeOutfitAntler.RemoveRemembered(_runtimeOutfitAntler.RememberedKeys());
        }
        _changed.OnNext(Unit.Default);
        return true;
    }

    private IDisposable Apply<T>(Store<T> store, IEnumerable<FormKey> targetNpcFormKeys, T choice, bool remember)
        where T : struct
    {
        var keys = targetNpcFormKeys.Distinct().ToList();

        if (remember)
        {
            lock (_gate)
            {
                foreach (var key in keys) store.RunOnly.Remove(key);
                store.Set(keys, choice);
            }
            _changed.OnNext(Unit.Default);
            return new Releaser(() => { });
        }

        var added = new List<FormKey>();
        var replaced = new Dictionary<FormKey, T>();
        lock (_gate)
        {
            foreach (var key in keys)
            {
                var earlier = store.Get(key);
                if (earlier is { } remembered && !store.RunOnly.Contains(key))
                {
                    replaced[key] = remembered;
                }
                else
                {
                    added.Add(key);
                    store.RunOnly.Add(key);
                }
            }
            store.Set(keys, choice);
        }
        _changed.OnNext(Unit.Default);

        return new Releaser(() =>
        {
            lock (_gate)
            {
                store.Remove(added);
                foreach (var key in added) store.RunOnly.Remove(key);
                foreach (var (key, earlier) in replaced)
                {
                    store.Set(new[] { key }, earlier);
                }
            }
            _changed.OnNext(Unit.Default);
        });
    }

    /// <summary>One kind of answer: its Settings dictionary, reached through Settings' own methods,
    /// and the keys currently held for a run only. Used under the coordinator's lock.</summary>
    private sealed class Store<T> where T : struct
    {
        private readonly Func<IEnumerable<FormKey>?> _keys;
        public Func<FormKey, T?> Get { get; }
        public Action<IEnumerable<FormKey>, T> Set { get; }
        public Func<IEnumerable<FormKey>, int> Remove { get; }
        public HashSet<FormKey> RunOnly { get; } = new();

        public Store(Func<IEnumerable<FormKey>?> keys, Func<FormKey, T?> get, Action<IEnumerable<FormKey>, T> set,
            Func<IEnumerable<FormKey>, int> remove)
        {
            _keys = keys;
            Get = get;
            Set = set;
            Remove = remove;
        }

        public List<FormKey> RememberedKeys() =>
            _keys()?.Where(k => !RunOnly.Contains(k)).ToList() ?? new List<FormKey>();

        public int RemoveRemembered(IEnumerable<FormKey> keys) =>
            Remove(keys.Where(k => !RunOnly.Contains(k)).ToList());
    }

    private sealed class Releaser : IDisposable
    {
        private Action? _release;
        public Releaser(Action release) => _release = release;
        public void Dispose() => System.Threading.Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
