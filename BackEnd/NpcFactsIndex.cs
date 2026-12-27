using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>What the plugins say about one NPC. Only facts, no judgement of how much it matters.</summary>
public readonly record struct NpcFacts(
    bool IsEssential,
    bool IsProtected,
    bool InFollowerFaction,
    bool IsPlaced,
    bool InLeveledList,
    bool InQuest,
    bool IsQuestTarget,
    bool CreatedByQuest);

/// <summary>
/// <see cref="NpcFacts"/> of every NPC in the load order, read from the winning records in the
/// background on first use and dropped when the environment changes.
///
/// <para>Quests name NPCs through aliases. An alias that the game fills while it runs (by
/// conditions, from an event, by a script) names nobody in the plugin, so those NPCs are not found.</para>
/// </summary>
public sealed class NpcFactsIndex : IDisposable
{
    public enum BuildStatus { NotStarted, Building, Ready, Failed }

    private static readonly ModKey SkyrimEsm = ModKey.FromFileName("Skyrim.esm");
    internal static readonly FormKey PotentialFollowerFaction = new(SkyrimEsm, 0x05C84D);
    private static readonly HashSet<FormKey> FollowerFactions =
    [
        PotentialFollowerFaction,
        new(SkyrimEsm, 0x05C84E), // CurrentFollowerFaction
        new(SkyrimEsm, 0x0BCC9A), // PotentialHireling
    ];

    private readonly EnvironmentStateProvider _env;
    private readonly EventLogger? _logger;
    private readonly IDisposable _envSub;

    private readonly object _gate = new();
    private readonly Subject<Unit> _statusChanged = new();
    private IReadOnlyDictionary<FormKey, NpcFacts>? _facts;
    private CancellationTokenSource? _building; // Also identifies the build: a replaced one never publishes.
    private bool _failed; // Kept until the environment changes, so that a failing scan isn't repeated on every filter run.
    private bool _disposed;

    public NpcFactsIndex(EnvironmentStateProvider env, EventLogger? logger)
    {
        _env = env;
        _logger = logger;
        _envSub = _env.OnEnvironmentUpdated.Subscribe(_ =>
        {
            Reset();
            _statusChanged.OnNext(Unit.Default);
        });
    }

    /// <summary>Fires after <see cref="Status"/> changed, on whichever thread changed it.</summary>
    public IObservable<Unit> StatusChanged => _statusChanged.AsObservable();

    public BuildStatus Status
    {
        get
        {
            lock (_gate)
                return _facts != null ? BuildStatus.Ready
                    : _building != null ? BuildStatus.Building
                    : _failed ? BuildStatus.Failed
                    : BuildStatus.NotStarted;
        }
    }

    internal Task? CurrentBuildTask { get; private set; }

    /// <summary>The facts, or null when they aren't there (see <see cref="Status"/>). Starts the scan if needed.</summary>
    public IReadOnlyDictionary<FormKey, NpcFacts>? GetFactsOrStart()
    {
        lock (_gate)
        {
            if (_facts != null || _building != null || _failed || _disposed) return _facts;
            if (_env.LoadOrder is not { } loadOrder ||
                _env.Status != EnvironmentStateProvider.EnvironmentStatus.Valid) return null;

            var cts = _building = new CancellationTokenSource();
            CurrentBuildTask = Task.Run(() => Build(loadOrder, cts));
        }

        _statusChanged.OnNext(Unit.Default);
        return null;
    }

    public void Dispose()
    {
        _envSub.Dispose();
        lock (_gate) _disposed = true;
        Reset();
    }

    private void Reset()
    {
        lock (_gate)
        {
            _building?.Cancel();
            _building = null;
            _facts = null;
            _failed = false;
        }
    }

    private void Build(ILoadOrderGetter<IModListingGetter<ISkyrimModGetter>> loadOrder, CancellationTokenSource cts)
    {
        IReadOnlyDictionary<FormKey, NpcFacts>? facts = null;
        var sw = Stopwatch.StartNew();
        try
        {
            facts = Scan(loadOrder, cts.Token);
            Log("INFO", $"Read {facts.Count} NPC(s) in {sw.ElapsedMilliseconds} ms.");
        }
        catch (Exception ex)
        {
            // An environment update disposes the plugins under a running scan; only a failure
            // of the current scan is worth reporting.
            if (!cts.IsCancellationRequested)
                Log("WARN", $"Scan failed: {ExceptionLogger.GetExceptionStack(ex)}");
        }

        lock (_gate)
        {
            if (_building != cts) return;
            _building = null;
            _facts = facts;
            _failed = facts == null;
        }
        _statusChanged.OnNext(Unit.Default);
    }

    private Dictionary<FormKey, NpcFacts> Scan(
        ILoadOrderGetter<IModListingGetter<ISkyrimModGetter>> loadOrder, CancellationToken ct)
    {
        var mods = loadOrder.PriorityOrder
            .Where(l => l.Enabled && l.Mod != null).Select(l => l.Mod!).ToList();

        var npcByRef = CollectPlacedNpcs(mods, ct);
        var placed = npcByRef.Values.ToHashSet();

        var inLeveledList = new HashSet<FormKey>();
        ForEachWinner(mods, "LeveledNpcs", mod => mod.LeveledNpcs, list =>
        {
            foreach (var entry in list.Entries ?? [])
                if (entry.Data != null) inLeveledList.Add(entry.Data.Reference.FormKey);
        }, ct);

        var quests = ScanQuests(mods, npcByRef, ct);

        var facts = new Dictionary<FormKey, NpcFacts>();
        ForEachWinner(mods, "NPCs", mod => mod.Npcs, npc =>
        {
            var fk = npc.FormKey;
            var flags = npc.Configuration.Flags;
            facts[fk] = new NpcFacts(
                IsEssential: flags.HasFlag(NpcConfiguration.Flag.Essential),
                IsProtected: flags.HasFlag(NpcConfiguration.Flag.Protected),
                InFollowerFaction: npc.Factions.Any(f => FollowerFactions.Contains(f.Faction.FormKey)),
                IsPlaced: placed.Contains(fk),
                InLeveledList: inLeveledList.Contains(fk),
                InQuest: quests.Named.Contains(fk),
                IsQuestTarget: quests.Targets.Contains(fk),
                CreatedByQuest: quests.Created.Contains(fk));
        }, ct);
        return facts;
    }

    private (HashSet<FormKey> Named, HashSet<FormKey> Targets, HashSet<FormKey> Created) ScanQuests(
        List<ISkyrimModGetter> mods, IReadOnlyDictionary<FormKey, FormKey> npcByRef, CancellationToken ct)
    {
        var npcByAlias = new Dictionary<(FormKey Quest, long Alias), FormKey>();
        var borrowed = new Dictionary<(FormKey Quest, long Alias), (FormKey Quest, long Alias)>();
        var targets = new HashSet<(FormKey Quest, long Alias)>();
        var created = new HashSet<FormKey>();

        ForEachWinner(mods, "Quests", mod => mod.Quests, quest =>
        {
            foreach (var alias in quest.Aliases)
            {
                var key = (quest.FormKey, (long)alias.ID);
                if (!alias.UniqueActor.IsNull)
                {
                    npcByAlias[key] = alias.UniqueActor.FormKey;
                }
                else if (npcByRef.TryGetValue(alias.ForcedReference.FormKey, out var npc))
                {
                    npcByAlias[key] = npc;
                }
                else if (alias.CreateReferenceToObject is { } creation)
                {
                    npcByAlias[key] = creation.Object.FormKey;
                    created.Add(creation.Object.FormKey);
                }
                else if (alias.External is { AliasID: { } externalAlias } external && !external.Quest.IsNull)
                {
                    borrowed[key] = (external.Quest.FormKey, externalAlias);
                }
            }

            foreach (var target in quest.Objectives.SelectMany(o => o.Targets))
                targets.Add((quest.FormKey, target.AliasID));
        }, ct);

        // An alias can take its NPC from an alias of another quest, which can do the same.
        foreach (var start in borrowed.Keys)
        {
            var visited = new HashSet<(FormKey, long)>();
            var at = start;
            while (visited.Add(at) && borrowed.TryGetValue(at, out var next)) at = next;
            if (npcByAlias.TryGetValue(at, out var npc)) npcByAlias[start] = npc;
        }

        return (npcByAlias.Values.ToHashSet(),
            targets.Where(npcByAlias.ContainsKey).Select(t => npcByAlias[t]).ToHashSet(),
            created);
    }

    /// <summary>Visits the winning, undeleted version of every record of one type.</summary>
    private void ForEachWinner<T>(
        List<ISkyrimModGetter> mods, string section, Func<ISkyrimModGetter, IEnumerable<T>> records,
        Action<T> visit, CancellationToken ct) where T : IMajorRecordGetter
    {
        var seen = new HashSet<FormKey>();
        foreach (var mod in mods)
        {
            ct.ThrowIfCancellationRequested();
            SkipIfBroken(mod, section, () =>
            {
                foreach (var record in records(mod))
                    if (seen.Add(record.FormKey) && !record.IsDeleted) visit(record);
            });
        }
    }

    /// <summary>The NPC of every winning placed reference. Cells are by far the largest part of a
    /// plugin, so plugins are read in parallel.</summary>
    private Dictionary<FormKey, FormKey> CollectPlacedNpcs(List<ISkyrimModGetter> mods, CancellationToken ct)
    {
        var perMod = mods.AsParallel().AsOrdered().WithDegreeOfParallelism(4).WithCancellation(ct).Select(mod =>
        {
            var placed = new List<(FormKey Ref, FormKey Npc, bool IsDeleted)>();
            void Collect(IEnumerable<ICellGetter> cells)
            {
                foreach (var cell in cells)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var p in cell.Persistent.Concat(cell.Temporary).OfType<IPlacedNpcGetter>())
                        placed.Add((p.FormKey, p.Base.FormKey, p.IsDeleted));
                }
            }

            SkipIfBroken(mod, "Cells", () => Collect(
                mod.Cells.Records.SelectMany(b => b.SubBlocks).SelectMany(s => s.Cells)));
            SkipIfBroken(mod, "Worldspaces", () =>
            {
                foreach (var world in mod.Worldspaces)
                {
                    if (world.TopCell != null) Collect([world.TopCell]);
                    Collect(world.SubCells.SelectMany(b => b.Items).SelectMany(s => s.Items));
                }
            });
            return placed;
        }).ToList();

        var seen = new HashSet<FormKey>();
        var npcByRef = new Dictionary<FormKey, FormKey>();
        foreach (var (reference, npc, isDeleted) in perMod.SelectMany(p => p))
            if (seen.Add(reference) && !isDeleted) npcByRef[reference] = npc;
        return npcByRef;
    }

    /// <summary>One unreadable plugin costs its own records, not the whole scan.</summary>
    private void SkipIfBroken(ISkyrimModGetter mod, string section, Action scan)
    {
        try { scan(); }
        catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
        {
            Log("WARN", $"Skipping {section} in '{mod.ModKey.FileName}': {ex.Message}");
        }
    }

    private void Log(string level, string message)
    {
        Debug.WriteLine($"[NpcFactsIndex] {message}");
        _logger?.Log($"[NpcFactsIndex] {message}", level);
    }
}
