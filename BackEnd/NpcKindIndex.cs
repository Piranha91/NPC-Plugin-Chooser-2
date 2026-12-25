using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Strings;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Lazily builds and caches <see cref="NpcKind"/> classifications for the active load order
/// on a background thread upon first use. Invalidated on
/// <see cref="EnvironmentStateProvider.OnEnvironmentUpdated"/>; superseded results are never published.
/// </summary>
public sealed class NpcKindIndex : IDisposable
{
    private const int PlacedScanParallelism = 4;

    private readonly EnvironmentStateProvider _env;
    private readonly Settings? _settings;
    private readonly EventLogger? _logger;
    private readonly string _resourcesDir;
    private readonly IDisposable _envSub;

    private readonly object _gate = new();
    private readonly Subject<Unit> _stateChanged = new();

    private long _generation;
    private IReadOnlyDictionary<FormKey, NpcKind>? _kinds;
    private bool _isBuilding;
    private bool _disposed;
    private CancellationTokenSource? _cts;
    private Task? _buildTask;

    public NpcKindIndex(EnvironmentStateProvider env, Settings settings, EventLogger logger)
        : this(env, resourcesDirectory: null, settings, logger) { }

    internal NpcKindIndex(
        EnvironmentStateProvider env,
        string? resourcesDirectory = null,
        Settings? settings = null,
        EventLogger? logger = null)
    {
        _env = env;
        _settings = settings;
        _logger = logger;
        _resourcesDir = resourcesDirectory ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources");
        _envSub = _env.OnEnvironmentUpdated.Subscribe(_ => Reset(disposing: false));
    }

    /// <summary>Fires whenever <see cref="IsBuilding"/> or <see cref="IsReady"/> changes.</summary>
    public IObservable<Unit> StateChanged => _stateChanged.AsObservable();

    public bool IsReady { get { lock (_gate) return _kinds != null; } }
    public bool IsBuilding { get { lock (_gate) return _isBuilding; } }
    internal Task? CurrentBuildTask { get { lock (_gate) return _buildTask; } }

    public bool TryGetKinds(out IReadOnlyDictionary<FormKey, NpcKind>? kinds)
    {
        lock (_gate)
        {
            if (_kinds != null) { kinds = _kinds; return true; }
        }

        EnsureStarted();

        lock (_gate)
        {
            kinds = _kinds;
            return kinds != null;
        }
    }

    public void EnsureStarted()
    {
        bool started = false;
        lock (_gate)
        {
            if (_disposed || _kinds != null || _isBuilding) return;
            var lo = _env.LoadOrder;
            if (lo == null || _env.Status != EnvironmentStateProvider.EnvironmentStatus.Valid) return;

            long gen = _generation;
            var cts = new CancellationTokenSource();
            var ct = cts.Token;
            _cts = cts;
            _isBuilding = true;
            started = true;
            _buildTask = Task.Run(() => BuildAndPublish(gen, lo, ct));
        }

        if (started) NotifyStateChanged();
    }

    public void Dispose()
    {
        Reset(disposing: true);
        _envSub.Dispose();
    }

    private void Reset(bool disposing)
    {
        CancellationTokenSource? oldCts;
        bool notify = false;
        lock (_gate)
        {
            if (_disposed) return;
            if (disposing) _disposed = true;
            _generation++;
            notify = !disposing && (_kinds != null || _isBuilding);
            _kinds = null;
            _isBuilding = false;
            oldCts = _cts;
            _cts = null;
        }

        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
            oldCts.Dispose();
        }
        if (notify) NotifyStateChanged();
    }

    private void BuildAndPublish(
        long generation,
        ILoadOrderGetter<IModListingGetter<ISkyrimModGetter>> loadOrder,
        CancellationToken ct)
    {
        IReadOnlyDictionary<FormKey, NpcKind>? classified = null;
        var sw = Stopwatch.StartNew();
        try
        {
            classified = ScanAndClassify(loadOrder, ct);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (AggregateException ae) when (ae.Flatten().InnerExceptions.All(
            e => e is OperationCanceledException or ObjectDisposedException)) { }
        catch (Exception ex)
        {
            Log("WARN", $"Failed to build NPC kind index: {ExceptionLogger.GetExceptionStack(ex)}");
        }

        bool published = false;
        bool notify = false;
        lock (_gate)
        {
            if (!_disposed && _generation == generation)
            {
                if (classified != null)
                {
                    _kinds = classified;
                    published = true;
                }
                if (_isBuilding || published)
                {
                    _isBuilding = false;
                    notify = true;
                }
            }
        }

        if (published) Log("INFO", $"Classified {classified!.Count} NPC(s) in {sw.ElapsedMilliseconds} ms.");
        if (notify) NotifyStateChanged();
    }

    private Dictionary<FormKey, NpcKind> ScanAndClassify(
        ILoadOrderGetter<IModListingGetter<ISkyrimModGetter>> loadOrder, CancellationToken ct)
    {
        var mods = new List<(ModKey Key, ISkyrimModGetter Mod)>();
        foreach (var listing in loadOrder.PriorityOrder)
        {
            ct.ThrowIfCancellationRequested();
            if (listing.Enabled && listing.Mod != null)
                mods.Add((listing.ModKey, listing.Mod));
        }

        var factsByNpc = CollectWinningNpcs(
            mods, _settings?.LocalizationLanguage, _settings?.FixGarbledText ?? false,
            out var usedAsTemplate, ct);
        var inLeveledList = CollectLeveledNpcMembers(mods, ct);
        var (liveRefToBase, placedCountByNpc) = CollectPlacedNpcs(mods, ct);
        var (usedByQuest, createdByQuest) = CollectQuestNpcs(mods, liveRefToBase, ct);

        foreach (var fk in factsByNpc.Keys.ToList())
        {
            placedCountByNpc.TryGetValue(fk, out int placedCount);
            factsByNpc[fk] = factsByNpc[fk] with
            {
                PlacedRefCount = placedCount,
                InLeveledList = inLeveledList.Contains(fk),
                UsedByQuest = usedByQuest.Contains(fk),
                CreatedByQuest = createdByQuest.Contains(fk),
                UsedAsTraitsTemplate = usedAsTemplate.Contains(fk)
            };
        }

        ct.ThrowIfCancellationRequested();
        var glossary = NpcKindClassifier.LoadGlossaryFromDirectory(_resourcesDir, m => Log("WARN", m));
        return NpcKindClassifier.Classify(factsByNpc, glossary);
    }

    private Dictionary<FormKey, NpcKindFacts> CollectWinningNpcs(
        List<(ModKey Key, ISkyrimModGetter Mod)> mods,
        Language? language, bool fixGarbled,
        out HashSet<FormKey> usedAsTemplate, CancellationToken ct)
    {
        var seen = new HashSet<FormKey>();
        var result = new Dictionary<FormKey, NpcKindFacts>();
        var templates = new HashSet<FormKey>();

        foreach (var (key, mod) in mods)
        {
            ct.ThrowIfCancellationRequested();
            RunSection(key, "NPCs", () =>
            {
                foreach (var npc in mod.Npcs)
                {
                    var fk = npc.FormKey;
                    if (!seen.Add(fk) || npc.IsDeleted) continue;

                    bool hasTemplate = Auxilliary.IsValidTemplatedNpc(npc);
                    if (hasTemplate) templates.Add(npc.Template.FormKey);

                    var flags = npc.Configuration.Flags;
                    bool inFollower = false;
                    foreach (var rank in npc.Factions)
                    {
                        if (NpcKindClassifier.IsFollowerFaction(rank.Faction.FormKey))
                        {
                            inFollower = true;
                            break;
                        }
                    }

                    string? name = Auxilliary.TryGetName(npc, language, fixGarbled, out var resolved) ? resolved : null;

                    result[fk] = new NpcKindFacts(
                        Name: name,
                        Race: npc.Race.FormKey,
                        IsFemale: flags.HasFlag(NpcConfiguration.Flag.Female),
                        VoiceType: npc.Voice.IsNull ? FormKey.Null : npc.Voice.FormKey,
                        IsUnique: flags.HasFlag(NpcConfiguration.Flag.Unique),
                        IsEssential: flags.HasFlag(NpcConfiguration.Flag.Essential),
                        IsProtected: flags.HasFlag(NpcConfiguration.Flag.Protected),
                        HasTraitsTemplate: hasTemplate,
                        InFollowerFaction: inFollower,
                        PlacedRefCount: 0,
                        InLeveledList: false,
                        UsedByQuest: false,
                        CreatedByQuest: false,
                        UsedAsTraitsTemplate: false);
                }
            });
        }

        usedAsTemplate = templates;
        return result;
    }

    private HashSet<FormKey> CollectLeveledNpcMembers(
        List<(ModKey Key, ISkyrimModGetter Mod)> mods, CancellationToken ct)
    {
        var seen = new HashSet<FormKey>();
        var members = new HashSet<FormKey>();

        foreach (var (key, mod) in mods)
        {
            ct.ThrowIfCancellationRequested();
            RunSection(key, "LeveledNpcs", () =>
            {
                foreach (var lvln in mod.LeveledNpcs)
                {
                    if (!seen.Add(lvln.FormKey) || lvln.IsDeleted || lvln.Entries == null) continue;
                    foreach (var entry in lvln.Entries)
                    {
                        if (entry.Data is { } data && !data.Reference.IsNull)
                            members.Add(data.Reference.FormKey);
                    }
                }
            });
        }

        return members;
    }

    private (Dictionary<FormKey, FormKey> LiveRefToBase, Dictionary<FormKey, int> CountByNpc) CollectPlacedNpcs(
        List<(ModKey Key, ISkyrimModGetter Mod)> mods, CancellationToken ct)
    {
        var perPlugin = new Dictionary<FormKey, (FormKey BaseNpc, bool IsDeleted)>?[mods.Count];

        Parallel.For(0, mods.Count,
            new ParallelOptions { MaxDegreeOfParallelism = PlacedScanParallelism, CancellationToken = ct },
            i =>
            {
                var (key, mod) = mods[i];
                var dict = new Dictionary<FormKey, (FormKey BaseNpc, bool IsDeleted)>();

                RunSection(key, "Cells", () =>
                {
                    foreach (var block in mod.Cells.Records)
                    {
                        ct.ThrowIfCancellationRequested();
                        foreach (var subBlock in block.SubBlocks)
                            foreach (var cell in subBlock.Cells)
                                CollectPlacedInCell(cell, dict);
                    }
                });

                RunSection(key, "Worldspaces", () =>
                {
                    foreach (var ws in mod.Worldspaces)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (ws.TopCell != null) CollectPlacedInCell(ws.TopCell, dict);
                        foreach (var block in ws.SubCells)
                            foreach (var subBlock in block.Items)
                                foreach (var cell in subBlock.Items)
                                    CollectPlacedInCell(cell, dict);
                    }
                });

                if (dict.Count > 0) perPlugin[i] = dict;
            });

        var seenRefs = new HashSet<FormKey>();
        var liveRefToBase = new Dictionary<FormKey, FormKey>();
        var countByNpc = new Dictionary<FormKey, int>();

        for (int i = 0; i < perPlugin.Length; i++)
        {
            var dict = perPlugin[i];
            if (dict == null) continue;
            foreach (var (refFk, (baseFk, isDeleted)) in dict)
            {
                if (!seenRefs.Add(refFk) || isDeleted || baseFk.IsNull) continue;
                liveRefToBase[refFk] = baseFk;
                countByNpc[baseFk] = countByNpc.TryGetValue(baseFk, out int count) ? count + 1 : 1;
            }
        }

        return (liveRefToBase, countByNpc);
    }

    private static void CollectPlacedInCell(
        ICellGetter cell, Dictionary<FormKey, (FormKey BaseNpc, bool IsDeleted)> dict)
    {
        static void Scan(IReadOnlyList<IPlacedGetter> list, Dictionary<FormKey, (FormKey, bool)> target)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is not IPlacedNpcGetter p) continue;
                target[p.FormKey] = (p.Base.IsNull ? FormKey.Null : p.Base.FormKey, p.IsDeleted);
            }
        }
        Scan(cell.Persistent, dict);
        Scan(cell.Temporary, dict);
    }

    private (HashSet<FormKey> Used, HashSet<FormKey> Created) CollectQuestNpcs(
        List<(ModKey Key, ISkyrimModGetter Mod)> mods,
        Dictionary<FormKey, FormKey> liveRefToBase, CancellationToken ct)
    {
        var seen = new HashSet<FormKey>();
        var used = new HashSet<FormKey>();
        var created = new HashSet<FormKey>();

        foreach (var (key, mod) in mods)
        {
            ct.ThrowIfCancellationRequested();
            RunSection(key, "Quests", () =>
            {
                foreach (var quest in mod.Quests)
                {
                    if (!seen.Add(quest.FormKey) || quest.IsDeleted) continue;
                    foreach (var alias in quest.Aliases)
                    {
                        if (!alias.UniqueActor.IsNull)
                            used.Add(alias.UniqueActor.FormKey);

                        if (!alias.ForcedReference.IsNull &&
                            liveRefToBase.TryGetValue(alias.ForcedReference.FormKey, out var baseFk))
                        {
                            used.Add(baseFk);
                        }

                        if (alias.CreateReferenceToObject is { } createRef && !createRef.Object.IsNull)
                        {
                            var fk = createRef.Object.FormKey;
                            used.Add(fk);
                            created.Add(fk);
                        }
                    }
                }
            });
        }

        return (used, created);
    }

    private void RunSection(ModKey key, string section, Action scan)
    {
        try { scan(); }
        catch (OperationCanceledException) { throw; }
        catch (ObjectDisposedException) { throw; }
        catch (Exception ex) { Log("WARN", $"Skipping {section} in '{key.FileName}': {ex.Message}"); }
    }

    private void NotifyStateChanged()
    {
        lock (_gate) { if (_disposed) return; }
        try { _stateChanged.OnNext(Unit.Default); }
        catch (ObjectDisposedException) { }
    }

    private void Log(string level, string message)
    {
        Debug.WriteLine($"[NpcKindIndex] {message}");
        _logger?.Log($"[NpcKindIndex] {message}", level);
    }
}
