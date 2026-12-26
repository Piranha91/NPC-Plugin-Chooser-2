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
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// The <see cref="NpcKind"/> of every NPC in the load order, built in the background on first use
/// and dropped when the environment changes.
/// </summary>
public sealed class NpcKindIndex : IDisposable
{
    private readonly EnvironmentStateProvider _env;
    private readonly Settings? _settings;
    private readonly EventLogger? _logger;
    private readonly string _resourcesDir;
    private readonly IDisposable _envSub;

    private readonly object _gate = new();
    private readonly Subject<Unit> _stateChanged = new();
    private IReadOnlyDictionary<FormKey, NpcKind>? _kinds;
    private CancellationTokenSource? _building; // Also identifies the build: a replaced one never publishes.
    private bool _disposed;

    public NpcKindIndex(EnvironmentStateProvider env, Settings settings, EventLogger logger)
        : this(env, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources"), settings, logger) { }

    internal NpcKindIndex(
        EnvironmentStateProvider env, string resourcesDirectory, Settings? settings = null, EventLogger? logger = null)
    {
        _env = env;
        _settings = settings;
        _logger = logger;
        _resourcesDir = resourcesDirectory;
        _envSub = _env.OnEnvironmentUpdated.Subscribe(_ =>
        {
            Reset();
            _stateChanged.OnNext(Unit.Default);
        });
    }

    /// <summary>Fires whenever <see cref="IsBuilding"/> or <see cref="IsReady"/> may have changed.</summary>
    public IObservable<Unit> StateChanged => _stateChanged.AsObservable();

    public bool IsReady { get { lock (_gate) return _kinds != null; } }
    public bool IsBuilding { get { lock (_gate) return _building != null; } }
    internal Task? CurrentBuildTask { get; private set; }

    /// <summary>The kinds, or null while they are being built. Starts the build if needed.</summary>
    public IReadOnlyDictionary<FormKey, NpcKind>? GetKindsOrStart()
    {
        lock (_gate)
        {
            if (_kinds != null || _building != null || _disposed) return _kinds;
            if (_env.LoadOrder is not { } loadOrder ||
                _env.Status != EnvironmentStateProvider.EnvironmentStatus.Valid) return null;

            var cts = _building = new CancellationTokenSource();
            CurrentBuildTask = Task.Run(() => Build(loadOrder, cts));
        }

        _stateChanged.OnNext(Unit.Default);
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
            _kinds = null;
        }
    }

    private void Build(ILoadOrderGetter<IModListingGetter<ISkyrimModGetter>> loadOrder, CancellationTokenSource cts)
    {
        IReadOnlyDictionary<FormKey, NpcKind>? kinds = null;
        var sw = Stopwatch.StartNew();
        try
        {
            kinds = Scan(loadOrder, cts.Token);
            Log("INFO", $"Classified {kinds.Count} NPC(s) in {sw.ElapsedMilliseconds} ms.");
        }
        catch (Exception ex)
        {
            // An environment update disposes the plugins under a running scan; only a failure
            // of the current build is worth reporting.
            if (!cts.IsCancellationRequested)
                Log("WARN", $"Failed to build NPC kind index: {ExceptionLogger.GetExceptionStack(ex)}");
        }

        lock (_gate)
        {
            if (_building != cts) return;
            _building = null;
            _kinds = kinds;
        }
        _stateChanged.OnNext(Unit.Default);
    }

    private Dictionary<FormKey, NpcKind> Scan(
        ILoadOrderGetter<IModListingGetter<ISkyrimModGetter>> loadOrder, CancellationToken ct)
    {
        var mods = loadOrder.PriorityOrder
            .Where(l => l.Enabled && l.Mod != null).Select(l => l.Mod!).ToList();

        var (placedRefs, placedCount) = CollectPlacedNpcs(mods, ct);

        var inLeveledList = new HashSet<FormKey>();
        ForEachWinner(mods, "LeveledNpcs", mod => mod.LeveledNpcs, list =>
        {
            foreach (var entry in list.Entries ?? [])
                if (entry.Data != null) inLeveledList.Add(entry.Data.Reference.FormKey);
        }, ct);

        var usedByQuest = new HashSet<FormKey>();
        var createdByQuest = new HashSet<FormKey>();
        ForEachWinner(mods, "Quests", mod => mod.Quests, quest =>
        {
            foreach (var alias in quest.Aliases)
            {
                usedByQuest.Add(alias.UniqueActor.FormKey);
                if (placedRefs.TryGetValue(alias.ForcedReference.FormKey, out var npc)) usedByQuest.Add(npc);
                if (alias.CreateReferenceToObject is { } created)
                {
                    usedByQuest.Add(created.Object.FormKey);
                    createdByQuest.Add(created.Object.FormKey);
                }
            }
        }, ct);

        var facts = new Dictionary<FormKey, NpcKindFacts>();
        var usedAsTemplate = new HashSet<FormKey>();
        ForEachWinner(mods, "NPCs", mod => mod.Npcs, npc =>
        {
            var fk = npc.FormKey;
            var flags = npc.Configuration.Flags;
            bool hasTemplate = Auxilliary.IsValidTemplatedNpc(npc);
            if (hasTemplate) usedAsTemplate.Add(npc.Template.FormKey);

            facts[fk] = new NpcKindFacts(
                Name: Auxilliary.TryGetName(npc, _settings?.LocalizationLanguage,
                    _settings?.FixGarbledText ?? false, out var name) ? name : null,
                Race: npc.Race.FormKey,
                IsFemale: flags.HasFlag(NpcConfiguration.Flag.Female),
                VoiceType: npc.Voice.FormKey,
                IsUnique: flags.HasFlag(NpcConfiguration.Flag.Unique),
                IsEssential: flags.HasFlag(NpcConfiguration.Flag.Essential),
                IsProtected: flags.HasFlag(NpcConfiguration.Flag.Protected),
                HasTraitsTemplate: hasTemplate,
                InFollowerFaction: npc.Factions.Any(f => NpcKindClassifier.IsFollowerFaction(f.Faction.FormKey)),
                PlacedRefCount: placedCount.GetValueOrDefault(fk),
                InLeveledList: inLeveledList.Contains(fk),
                UsedByQuest: usedByQuest.Contains(fk),
                CreatedByQuest: createdByQuest.Contains(fk),
                UsedAsTraitsTemplate: false);
        }, ct);

        foreach (var fk in usedAsTemplate)
            if (facts.TryGetValue(fk, out var template))
                facts[fk] = template with { UsedAsTraitsTemplate = true };

        return NpcKindClassifier.Classify(
            facts, NpcKindClassifier.LoadGlossary(_resourcesDir, message => Log("WARN", message)));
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

    /// <summary>Winning placed references with their NPC, and how often each NPC is placed.
    /// Cells are by far the largest part of a plugin, so plugins are read in parallel.</summary>
    private (Dictionary<FormKey, FormKey> NpcByRef, Dictionary<FormKey, int> CountByNpc) CollectPlacedNpcs(
        List<ISkyrimModGetter> mods, CancellationToken ct)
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
        var countByNpc = new Dictionary<FormKey, int>();
        foreach (var (reference, npc, isDeleted) in perMod.SelectMany(p => p))
        {
            if (!seen.Add(reference) || isDeleted) continue;
            npcByRef[reference] = npc;
            countByNpc[npc] = countByNpc.GetValueOrDefault(npc) + 1;
        }
        return (npcByRef, countByNpc);
    }

    /// <summary>One unreadable plugin costs its own records, not the whole index.</summary>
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
        Debug.WriteLine($"[NpcKindIndex] {message}");
        _logger?.Log($"[NpcKindIndex] {message}", level);
    }
}
