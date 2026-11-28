using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Cache.Internals.Implementations;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// The override search of Include and Include As New: which records of other plugins the selected
/// mod edits within reach of the NPC being patched.
///
/// <para><b>The rule</b> (the user's ruling of 2026-11-27, candidate 1 of the N7 proposal). There is
/// no depth and nothing for the user to set.</para>
/// <list type="number">
/// <item><b>The mod's own list</b>, read once per mod and batch: every record in the mod's plugins
/// whose FormKey belongs to another plugin. Whether the mod carries a record is answered from it,
/// with no lookup.</item>
/// <item>The search starts at the ticked <b>Override Roots</b> fields of the NPC.</item>
/// <item>A linked record is opened when the mod carries it (an override in its list, or one of its
/// own new records), whatever its type, in the mod's version; or when the link is a declared
/// appearance link (<see cref="AppearanceRecordTypeCatalog"/>), in the version of the plugin that
/// defines it, and then only when something can be followed out of it (a texture set, a color or a
/// form list the mod does not carry is never looked up). A record that is not the mod's is looked up
/// only as the record types that link may lead to, so no index of keywords, sounds, quests or placed
/// references is ever built.</item>
/// <item><b>An NPC met on the way</b> (a template, an actor in a leveled list) is entered only
/// through such a declared link, followed through the ticked root fields only, and its own record is
/// never collected, patched, copied or bridged (the user's ruling D-a, option B). The NPC being
/// patched keeps or receives the Traits flag and the template link through the appearance copy, not
/// through override handling.</item>
/// <item><b>Each record is opened once</b>, so the result does not depend on the order the links are
/// met in.</item>
/// <item>A fixed ceiling of <see cref="DefaultOverrideSearchCeiling"/> records opened per NPC stops a
/// search shaped unlike anything measured (the largest measured opened 718); it is reported in
/// <see cref="LastOverrideSearch"/> and the patcher logs it. Not a setting.</item>
/// </list>
/// <para>Measured on the bench load order (N7): the same overrides as the old search at its default
/// depth for every NPC of ten mods except 46 records on High Poly NPC Overhaul (36 records of other
/// NPCs reached through a template's quests, 10 hair colors reached through an armor's "race it is
/// made for"), which the user accepted (D-b); in 0.04 s and 8 to 23 MB per NPC instead of up to 3 s
/// and 1.2 GB.</para>
/// </summary>
public partial class RecordHandler
{
    /// <summary>Records opened for one NPC before the search stops (the user's ruling D-c).</summary>
    public const int DefaultOverrideSearchCeiling = 50_000;

    /// <summary>The ceiling in force. Only tests lower it.</summary>
    internal int OverrideSearchCeiling { get; set; } = DefaultOverrideSearchCeiling;

    /// <param name="RecordsOpened">Records opened by the last search (one NPC).</param>
    /// <param name="StoppedAtCeiling">True when it stopped at <see cref="OverrideSearchCeiling"/>.</param>
    public readonly record struct OverrideSearchReport(int RecordsOpened, bool StoppedAtCeiling);

    /// <summary>What the last <see cref="DeepGetOverriddenDependencyRecords"/> or
    /// <see cref="DuplicateInOverrideRecordsFromLinks"/> call did. NPCs are patched one at a time.</summary>
    public OverrideSearchReport LastOverrideSearch { get; private set; }

    // ── The mod's own list ────────────────────────────────────────────────────────────────

    // Key: the mod's plugins in order. Cleared with the batch (ResetMapping) and with the caches.
    private readonly ConcurrentDictionary<string, IReadOnlySet<FormKey>> _modOverrideLists = new();

    private void ClearModOverrideLists() => _modOverrideLists.Clear();

    /// <summary>Every record in the mod's plugins whose FormKey belongs to another plugin, read from
    /// the same plugin instances the mod's link caches wrap.</summary>
    private IReadOnlySet<FormKey> GetModOverrideList(List<ModKey> modKeys, HashSet<string>? fallBackModFolderNames)
    {
        var key = string.Join("|", modKeys);
        return _modOverrideLists.GetOrAdd(key, _ =>
        {
            var own = modKeys.ToHashSet();
            var list = new HashSet<FormKey>();
            foreach (var modKey in modKeys)
            {
                ISkyrimModGetter? plugin = null;
                if (!_modLinkCachePlugins.TryGetValue(modKey, out plugin) && _pluginProvider != null)
                {
                    _pluginProvider.TryGetPlugin(modKey, fallBackModFolderNames, out plugin);
                }
                if (plugin == null) continue;
                foreach (var record in plugin.EnumerateMajorRecords())
                {
                    if (!own.Contains(record.FormKey.ModKey)) list.Add(record.FormKey);
                }
            }
            return list;
        });
    }

    // ── Which links lead where (no plugin is read) ────────────────────────────────────────

    private static readonly IReadOnlySet<Type> NoTypes = new HashSet<Type>();

    /// <summary>The record types something is followed out of: an NPC (its ticked root fields) and
    /// every type whose row in the declared table follows at least one member.</summary>
    private static readonly HashSet<Type> OpenableTypes = AppearanceRecordTypeCatalog.All
        .Where(row => row.MembersComeFromNpcRootFieldCatalog || row.Members.Any(m => m.IsFollowed))
        .Select(row => row.GetterType)
        .ToHashSet();

    private static readonly ConcurrentDictionary<Type, IReadOnlySet<Type>> RowTargets = new();

    /// <summary>The record types a record of this type links to through declared appearance links;
    /// empty for a type with no row (terminal). An NPC's are the resolved root set, handled apart.</summary>
    private static IReadOnlySet<Type> DeclaredTargetsOf(Type getterType) =>
        RowTargets.GetOrAdd(getterType, t =>
        {
            var row = AppearanceRecordTypeCatalog.Find(t);
            return row == null ? NoTypes : row.Members.SelectMany(m => m.Follows).ToHashSet();
        });

    private static readonly ConcurrentDictionary<Type, IReadOnlySet<Type>> RaceItIsForTargets = new();

    /// <summary>The record types a row's "race the piece is made for" members point at (an armor's
    /// and an armature's race lists). Include As New does not bridge a piece on account of a copy of
    /// such a race: the race does not change how the piece looks, and the pass before the save points
    /// every armature back at the original race anyway (<see cref="KeepPrivateRaceCopiesWearable"/>).</summary>
    private static IReadOnlySet<Type> RaceItIsForTargetsOf(Type getterType) =>
        RaceItIsForTargets.GetOrAdd(getterType, t =>
        {
            var row = AppearanceRecordTypeCatalog.Find(t);
            return row == null
                ? NoTypes
                : row.Members.Where(m => !m.IsFollowed && m.Reason == AppearanceRecordTypeCatalog.RaceItIsFor)
                    .SelectMany(m => AppearanceRecordTypeCatalog.LinkTargetsOfMember(row.ClassType, m.Name))
                    .ToHashSet();
        });

    private static readonly ConditionalWeakTable<IReadOnlySet<Type>, ConcurrentDictionary<Type, Type[]>> CandidateCache = new();
    private static readonly ConditionalWeakTable<IReadOnlySet<Type>, ConcurrentDictionary<Type, Type[]>> OpenableCache = new();

    private static readonly Lazy<Dictionary<Type, Type>> GetterOfClass = new(() =>
        AppearanceRecordTypeCatalog.AllRecordTypes.ToDictionary(x => x.ClassType, x => x.GetterType));

    /// <summary>A link made from a record object (<c>outfit.ToLink()</c>) declares the record's
    /// class; the record types here are getter interfaces. Maps the one to the other.</summary>
    private static Type AsGetterType(Type linkType) =>
        !linkType.IsInterface && GetterOfClass.Value.TryGetValue(linkType, out var getter) ? getter : linkType;

    /// <summary>The allowed record types a link of declared type <paramref name="linkType"/> can lead to.</summary>
    private static Type[] Candidates(Type linkType, IReadOnlySet<Type> allowed) =>
        CandidateCache.GetValue(allowed, _ => new ConcurrentDictionary<Type, Type[]>())
            .GetOrAdd(linkType, lt =>
            {
                var declared = AsGetterType(lt);
                return allowed.Where(t => declared.IsAssignableFrom(t)).ToArray();
            });

    /// <summary>Whether a link's declared type can lead to one of <paramref name="types"/>.</summary>
    private static bool IsLinkTo(IFormLinkGetter link, IReadOnlySet<Type> types)
    {
        if (types.Count == 0) return false;
        var declared = AsGetterType(link.Type);
        return types.Any(t => declared.IsAssignableFrom(t));
    }

    /// <summary>Of <see cref="Candidates"/>, the ones worth a lookup when the mod does not carry the
    /// record: those something can be followed out of.</summary>
    private static Type[] OpenableCandidates(Type linkType, IReadOnlySet<Type> allowed) =>
        OpenableCache.GetValue(allowed, _ => new ConcurrentDictionary<Type, Type[]>())
            .GetOrAdd(linkType, lt => Candidates(lt, allowed).Where(OpenableTypes.Contains).ToArray());

    // ── One search ────────────────────────────────────────────────────────────────────────

    private sealed class OverrideWalk
    {
        public required List<ModKey> ModKeys { get; init; }
        public required HashSet<ModKey> OwnKeys { get; init; }
        public required IReadOnlySet<FormKey> ModList { get; init; }
        public required IReadOnlySet<NpcRootField> RootFields { get; init; }
        /// <summary>Record types the ticked root fields lead to, along the declared table.</summary>
        public required IReadOnlySet<Type> NpcAllowed { get; init; }
        /// <summary>Shared by the NPCs of one batch: a record one of them opened is not opened again.</summary>
        public required HashSet<FormKey> Searched { get; init; }
        public required IReadOnlySet<Type>? AppearanceTypes { get; init; }
        public required int Ceiling { get; init; }
        public required CancellationToken Ct { get; init; }
        public List<RecordProvenanceDiag.Node>? Provenance { get; init; }

        public int Opened;
        public bool CeilingHit;
        /// <summary>A record looked up as these types and not found: not looked up the same way
        /// again, but still open to a link that may lead to its real type.</summary>
        public readonly HashSet<(FormKey, Type[])> Unresolved = new();

        public bool IsListed(FormKey formKey) => ModList.Contains(formKey) || OwnKeys.Contains(formKey.ModKey);
    }

    private OverrideWalk StartWalk(List<ModKey> modKeys, IReadOnlySet<NpcRootField> rootFields,
        HashSet<FormKey> searchedFormKeys, HashSet<string>? fallBackModFolderNames, CancellationToken ct,
        IReadOnlySet<Type>? appearanceTypes) =>
        new()
        {
            ModKeys = modKeys,
            OwnKeys = modKeys.ToHashSet(),
            ModList = GetModOverrideList(modKeys, fallBackModFolderNames),
            RootFields = rootFields,
            NpcAllowed = AppearanceRecordTypeCatalog.Resolve(rootFields),
            Searched = searchedFormKeys,
            AppearanceTypes = appearanceTypes,
            Ceiling = OverrideSearchCeiling,
            Ct = ct,
            Provenance = RecordProvenanceDiag.IsEnabled ? new List<RecordProvenanceDiag.Node>() : null,
        };

    private void FinishWalk(OverrideWalk walk)
    {
        LastOverrideSearch = new OverrideSearchReport(walk.Opened, walk.CeilingHit);
        if (walk.CeilingHit && NpcDiagnosticLogger.IsActive)
            NpcDiagnosticLogger.Log($"  Override search stopped at the ceiling of {walk.Ceiling} records opened.");
    }

    /// <summary>The link cache of the plugin a FormKey belongs to, read from the load order (built on
    /// first use). Null when that plugin is not in the load order.</summary>
    private ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>? OriginCache(ModKey modKey)
    {
        lock (GetModLinkCacheLock(modKey))
        {
            if (!_modLinkCaches.ContainsKey(modKey))
            {
                var listing = _environmentStateProvider?.LoadOrder?.TryGetValue(modKey);
                if (listing != null && listing.Mod != null)
                {
                    _modLinkCachePlugins[listing.ModKey] = listing.Mod;
                    _modLinkCacheSourcePaths[listing.ModKey] = NormalizePath(
                        Path.Combine(_environmentStateProvider!.DataFolderPath, modKey.ToString()));
                    _modLinkCaches[listing.ModKey] = new ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>(
                        listing.Mod, new LinkCachePreferences());
                }
            }
        }
        return _modLinkCaches.TryGetValue(modKey, out var cache) ? cache : null;
    }

    /// <summary>Whether a plugin is in the load order the output is written against.</summary>
    private bool IsInLoadOrder(ModKey modKey) =>
        _environmentStateProvider?.LoadOrder?.TryGetValue(modKey) != null;

    /// <summary>
    /// Opens the record a link points at, by the rule in the class summary. False when the link is
    /// not followed, the record was already opened, it cannot be found, it is an NPC reached through
    /// a link that is not a declared one, or the ceiling is reached.
    /// <paramref name="carriedIn"/> is the mod plugin whose version was opened, when the mod carries it.
    /// </summary>
    private bool TryOpen(OverrideWalk walk, IFormLinkGetter link, IReadOnlySet<Type> allowed,
        out IMajorRecordGetter record, out ModKey? carriedIn)
    {
        record = null!;
        carriedIn = null;
        var formKey = link.FormKey;
        bool listed = walk.IsListed(formKey);
        if (!listed && OpenableCandidates(link.Type, allowed).Length == 0) return false;
        if (walk.Searched.Contains(formKey)) return false;
        if (walk.Opened >= walk.Ceiling)
        {
            walk.CeilingHit = true;
            return false;
        }

        IMajorRecordGetter? found = null;
        if (listed)
        {
            // The mod's plugins are small; the link's own declared type will do.
            foreach (var modKey in walk.ModKeys)
            {
                if (_modLinkCaches.TryGetValue(modKey, out var scopedCache) && scopedCache != null &&
                    scopedCache.TryResolve(link, out found) && found != null)
                {
                    carriedIn = modKey;
                    break;
                }
                found = null;
            }
        }

        if (found == null)
        {
            var types = OpenableCandidates(link.Type, allowed);
            if (types.Length == 0 || walk.Unresolved.Contains((formKey, types))) return false;
            ILinkCache? origin = OriginCache(formKey.ModKey);
            if (origin != null)
            {
                foreach (var type in types)
                {
                    if (origin.TryResolve(formKey, type, out found) && found != null) break;
                    found = null;
                }
            }
            if (found == null)
            {
                walk.Unresolved.Add((formKey, types));
                return false;
            }
        }

        // An NPC is entered through a declared link only (a template, a leveled list), never merely
        // because the mod carries it: an appearance mod may carry every NPC of the game.
        if (found is INpcGetter && Candidates(link.Type, allowed).Length == 0) return false;

        walk.Searched.Add(formKey);
        walk.Opened++;
        record = found;
        return true;
    }

    /// <summary>The links followed out of an opened record and the types they may lead to. An NPC:
    /// its ticked root fields. A record the mod carries: every link (a chain of the mod's own edits
    /// is followed through any type). Any other record: every link, of which only the declared
    /// appearance links can lead to a record the mod does not carry.</summary>
    private static bool TryGetFollowedLinks(OverrideWalk walk, IMajorRecordGetter record, bool carried,
        out IFormLinkGetter[] links, out IReadOnlySet<Type> allowed)
    {
        if (record is INpcGetter npc)
        {
            links = NpcRootFieldCatalog.GetRootLinks(npc, walk.RootFields).ToArray();
            allowed = walk.NpcAllowed;
            return links.Length > 0;
        }

        allowed = DeclaredTargetsOf(record.Registration.GetterType);
        if (allowed.Count == 0 && !carried)
        {
            links = Array.Empty<IFormLinkGetter>();
            return false;
        }
        links = record.EnumerateFormLinks().Where(l => !l.IsNull).Distinct().ToArray();
        return links.Length > 0;
    }

    // ── Include: collect the overrides ────────────────────────────────────────────────────

    /// <summary>
    /// The search for Include, from explicit root links (the NPC's ticked root fields, as
    /// <see cref="NpcRootFieldCatalog.GetRootLinks"/> lists them). The mod's link caches must be
    /// primed. <paramref name="appearanceTypes"/> is the mod's "Appearance records only" option:
    /// when given, the search opens exactly what it opens without it, and only overrides of those
    /// record types are collected.
    /// </summary>
    internal HashSet<IModContext<ISkyrimMod, ISkyrimModGetter, IMajorRecord, IMajorRecordGetter>>
        CollectOverridesFromRoots(IReadOnlyCollection<IFormLinkGetter> rootLinks,
            IReadOnlySet<NpcRootField> rootFields, List<ModKey> relevantContextKeys,
            HashSet<FormKey> searchedFormKeys, CancellationToken ct, IReadOnlySet<Type>? appearanceTypes,
            HashSet<string>? fallBackModFolderNames = null)
    {
        var walk = StartWalk(relevantContextKeys, rootFields, searchedFormKeys, fallBackModFolderNames, ct,
            appearanceTypes);
        var collected = new HashSet<IModContext<ISkyrimMod, ISkyrimModGetter, IMajorRecord, IMajorRecordGetter>>();
        foreach (var link in rootLinks)
        {
            ct.ThrowIfCancellationRequested();
            if (link.IsNull) continue;
            CollectVisit(walk, link, walk.NpcAllowed, collected);
        }
        FinishWalk(walk);
        return collected;
    }

    private void CollectVisit(OverrideWalk walk, IFormLinkGetter link, IReadOnlySet<Type> allowed,
        HashSet<IModContext<ISkyrimMod, ISkyrimModGetter, IMajorRecord, IMajorRecordGetter>> collected)
    {
        walk.Ct.ThrowIfCancellationRequested();
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            ContinueOnFreshStack(() =>
            {
                CollectVisit(walk, link, allowed, collected);
                return true;
            });
            return;
        }

        if (!TryOpen(walk, link, allowed, out var record, out var carriedIn)) return;

        if (carriedIn is { } modKey && !walk.OwnKeys.Contains(link.FormKey.ModKey) && record is not INpcGetter &&
            (walk.AppearanceTypes == null || AppearanceRecordTypeCatalog.Contains(walk.AppearanceTypes, record)))
        {
            var context = _modLinkCaches[modKey].ResolveContext(link);
            collected.Add(context);
            RecordProvenanceDiag.RecordOverrideDiscoveryChain(link.FormKey, record.EditorID, walk.Provenance);
        }
        else if (record is INpcGetter && NpcDiagnosticLogger.IsActive)
        {
            NpcDiagnosticLogger.Log($"  NPC walked through, not collected: {link.FormKey} EditorID='{record.EditorID}'.");
        }

        if (!TryGetFollowedLinks(walk, record, carriedIn != null, out var subLinks, out var subAllowed)) return;
        walk.Provenance?.Add(new RecordProvenanceDiag.Node(link.FormKey, record.EditorID));
        foreach (var subLink in subLinks)
        {
            CollectVisit(walk, subLink, subAllowed, collected);
        }
        walk.Provenance?.RemoveAt(walk.Provenance.Count - 1);
    }

    // ── Include As New: copy the overrides, and bridge the way to them ────────────────────

    /// <summary>
    /// The search for Include As New, from explicit root links. The mod's link caches must be primed.
    /// Every override found is copied as a new record; every record between it and the NPC that is
    /// not itself copied is BRIDGED (copied too) so the NPC reaches the copy. Then the copies and
    /// <paramref name="rootRecord"/> are remapped onto each other. Records the copies point at in the
    /// mod's own plugins are not brought along here (the caller's merge-in does that).
    /// <para><paramref name="appearanceTypes"/>, the mod's "Appearance records only" option, when
    /// given: the search opens exactly what it opens without it; an override of another type is LEFT
    /// OUT (not copied), and bridged, when something below it was copied, from the LOAD ORDER's version,
    /// never the mod's: the mod's edit to it is exactly what the option leaves out. When the load
    /// order's version does not point at anything copied, there is nothing to bridge.</para>
    /// </summary>
    internal HashSet<IMajorRecord> DuplicateOverridesFromRoots(IReadOnlyCollection<IFormLinkGetter> rootLinks,
        IReadOnlySet<NpcRootField> rootFields, IMajorRecord rootRecord, List<ModKey> relevantContextKeys,
        ref List<string> exceptionStrings, HashSet<FormKey> searchedFormKeys, CancellationToken ct,
        IReadOnlySet<Type>? appearanceTypes, HashSet<string>? fallBackModFolderNames = null)
    {
        var walk = StartWalk(relevantContextKeys, rootFields, searchedFormKeys, fallBackModFolderNames, ct,
            appearanceTypes);
        var merged = new HashSet<IMajorRecord>();
        var remapped = new Dictionary<FormKey, FormKey>();
        var outputMod = _environmentStateProvider.OutputMod;
        foreach (var link in rootLinks)
        {
            ct.ThrowIfCancellationRequested();
            if (link.IsNull) continue;
            DuplicateVisit(walk, link, walk.NpcAllowed, outputMod, remapped, merged, ref exceptionStrings);
            NoteExistingCopy(link.FormKey, remapped);
        }

        foreach (var newRecord in merged.And(rootRecord).ToArray())
        {
            newRecord.RemapLinks(remapped);
        }
        FinishWalk(walk);
        return merged;
    }

    /// <summary>When the record already has a copy in the output (made earlier for this NPC or an
    /// earlier NPC of the batch, or seeded by the wig handling), registers it for the remap and says
    /// so. An identity entry (a record protected from duplication, the NPC being patched) is not a copy.</summary>
    private bool NoteExistingCopy(FormKey formKey, Dictionary<FormKey, FormKey> remapped)
    {
        if (!_currentDuplicateInMappings.TryGetValue(formKey, out var copy) || copy == formKey) return false;
        remapped.TryAdd(formKey, copy);
        return true;
    }

    /// <summary>Returns true when the record or something below it was copied, so that the record
    /// that links to it must be bridged.</summary>
    private bool DuplicateVisit(OverrideWalk walk, IFormLinkGetter link, IReadOnlySet<Type> allowed,
        ISkyrimMod outputMod, Dictionary<FormKey, FormKey> remapped, HashSet<IMajorRecord> merged,
        ref List<string> exceptionStrings)
    {
        walk.Ct.ThrowIfCancellationRequested();
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            // A ref parameter can't be captured, so the hop works on a local and copies it back.
            var hopExceptionStrings = exceptionStrings;
            bool hopResult = ContinueOnFreshStack(() =>
                DuplicateVisit(walk, link, allowed, outputMod, remapped, merged, ref hopExceptionStrings));
            exceptionStrings = hopExceptionStrings;
            return hopResult;
        }

        if (!TryOpen(walk, link, allowed, out var record, out var carriedIn)) return false;

        var formKey = link.FormKey;
        bool isOwn = walk.OwnKeys.Contains(formKey.ModKey);
        bool isNpc = record is INpcGetter;
        string? sourceEditorId = record.EditorID;
        bool mergeParent = false;
        bool copied = false;
        bool leftOut = false;

        if (isNpc)
        {
            // Walked through: never copied and never bridged. A copy of an NPC is a new actor with no
            // FaceGen of its own, and a Traits NPC whose template link was repointed at one rendered its
            // missing face, black, in game (N12: Captain Hargar -> a copy of High Poly NPC Overhaul's
            // Blackblood Marauder). The descent below still walks it, in the mod's version when the mod
            // carries it, so the records a flattened template hands over are still copied.
            if (NpcDiagnosticLogger.IsActive)
                NpcDiagnosticLogger.Log($"  NPC walked through, not copied: {formKey} EditorID='{record.EditorID}'.");
        }
        else if (carriedIn is { } modKey && !isOwn)
        {
            // An override the mod carries.
            if (_currentDuplicateInMappings.TryGetValue(formKey, out var existingCopy))
            {
                // Copied for an earlier NPC of the batch (its links were remapped then) or seeded by
                // the wig handling. An identity entry is a record protected from duplication.
                if (existingCopy == formKey) return false;
                remapped.TryAdd(formKey, existingCopy);
                return true;
            }

            if (walk.AppearanceTypes != null && !AppearanceRecordTypeCatalog.Contains(walk.AppearanceTypes, record))
            {
                // Left out: not copied, walked through in the mod's version.
                leftOut = true;
                if (NpcDiagnosticLogger.IsActive)
                    NpcDiagnosticLogger.Log($"  Override left out (appearance records only): {formKey} ({modKey}) [{record.Registration.Name}] EditorID='{record.EditorID}'.");
            }
            else
            {
                var modContext = _modLinkCaches[modKey].ResolveContext(link);
                var duplicate = modContext.DuplicateIntoAsNewRecord(outputMod);
                RecordMergedRecordOrigin(formKey, duplicate.FormKey, record.EditorID, privateCopyOfLoadOrderRecord: true);
                if (walk.Provenance != null)
                {
                    RecordProvenanceDiag.RecordMergedAsNew(formKey, record.EditorID, record.Registration.Name,
                        duplicate.FormKey, walk.Provenance);
                }
                duplicate.EditorID = (duplicate.EditorID ?? "NoEditorID") + "_" + modKey.FileName;
                _currentDuplicateInMappings.Add(formKey, duplicate.FormKey);
                remapped.Add(formKey, duplicate.FormKey);
                merged.Add(duplicate);
                mergeParent = true;
                copied = true;
                if (NpcDiagnosticLogger.IsActive)
                    NpcDiagnosticLogger.Log($"  Override merged: {formKey} ({modKey}) -> {duplicate.FormKey} [{duplicate.GetType().Name}] EditorID='{duplicate.EditorID}'.");
            }
        }

        // Every followed link is acted on (N13: this loop used to leave the record at its first link
        // that already had a copy, so an override behind a later link was never reached). A link to
        // a record that has a copy, made now or earlier, is remapped and asks for this record to be
        // bridged when it is a link the search follows: any link of a record the mod carries, a
        // declared appearance link, or a link to a record the mod carries (a load-order skin whose
        // enchantment the mod edits). Not a piece's "race it is for": every vanilla armature naming a
        // copied race would otherwise be bridged, for nothing.
        bool carried = carriedIn != null;
        if (TryGetFollowedLinks(walk, record, carried, out var subLinks, out var subAllowed))
        {
            var raceItIsFor = carried ? NoTypes : RaceItIsForTargetsOf(record.Registration.GetterType);
            walk.Provenance?.Add(new RecordProvenanceDiag.Node(formKey, sourceEditorId));
            foreach (var subLink in subLinks)
            {
                bool below = DuplicateVisit(walk, subLink, subAllowed, outputMod, remapped, merged, ref exceptionStrings);
                if (NoteExistingCopy(subLink.FormKey, remapped)) below = true;
                if (!below) continue;
                bool bridges = carried || isNpc || Candidates(subLink.Type, subAllowed).Length > 0 ||
                               (walk.IsListed(subLink.FormKey) && !IsLinkTo(subLink, raceItIsFor));
                if (bridges) mergeParent = true;
            }
            walk.Provenance?.RemoveAt(walk.Provenance.Count - 1);
        }

        // Copies made under an NPC stay registered for the remap (a flattened template's head parts
        // land on the patched NPC itself), but the NPC is not bridged and reports nothing upward.
        if (isNpc) return false;

        if (!mergeParent || copied || remapped.ContainsKey(formKey)) return mergeParent;

        // A BRIDGE: this record is not itself copied, but something below it was, and the NPC must
        // reach that copy through a private chain (the vanilla outfit above RS Children's armatures).
        // Registered in the batch-scoped map like a copy: the outfit-directive delivery looks the chain
        // HEAD up there, and a later NPC of the batch reuses it instead of minting another.
        IMajorRecordGetter bridgeSource = record;
        if (leftOut)
        {
            var loadOrderVersion = TryResolveInOriginPlugin(formKey, record.Registration.GetterType);
            string? problem = loadOrderVersion == null
                ? "the load order holds no version of it"
                : !loadOrderVersion.EnumerateFormLinks().Any(l => remapped.ContainsKey(l.FormKey))
                    // The copy below was reached through a link only the mod's version has.
                    ? "the load order's version points at none of the copied records"
                    : null;
            if (problem != null)
            {
                if (NpcDiagnosticLogger.IsActive)
                    NpcDiagnosticLogger.Log($"  Left-out override {formKey} " +
                        $"({Auxilliary.GetLogString(record, _settings.LocalizationLanguage)}) " +
                        $"is not bridged (appearance records only): {problem}.");
                return false;
            }
            bridgeSource = loadOrderVersion!;
            sourceEditorId = loadOrderVersion!.EditorID;
        }

        if (_currentDuplicateInMappings.TryGetValue(formKey, out var existingBridge))
        {
            remapped.TryAdd(formKey, existingBridge);
            return true;
        }

        if (Auxilliary.TryDuplicateGenericRecordAsNew(bridgeSource, outputMod, out var bridge, out string exceptionString))
        {
            // A bridge of one of the mod's OWN records stands in for an original only when that
            // original is in the load order. When the mod's plugin is not (it is merged in), the copy
            // is all the game sees: flagged as a stand-in, the race pass before the save gave UBE's
            // custom races their originals in UBE_AllRace.esp as armor race, and Mutagen refused to
            // write the plugin (arm A2, 2026-11-27).
            bool standsIn = !isOwn || IsInLoadOrder(formKey.ModKey);
            RecordMergedRecordOrigin(formKey, (FormKey)bridge!.FormKey, bridgeSource.EditorID,
                privateCopyOfLoadOrderRecord: standsIn);
            if (walk.Provenance != null)
            {
                RecordProvenanceDiag.RecordBridgeParent(formKey, sourceEditorId, bridgeSource.Registration.Name,
                    (FormKey)bridge.FormKey, walk.Provenance);
            }
            bridge.EditorID = (bridge.EditorID ?? "NoEditorID") + "_" + formKey.ModKey;
            _currentDuplicateInMappings.Add(formKey, (FormKey)bridge.FormKey);
            remapped.Add(formKey, (FormKey)bridge.FormKey);
            merged.Add(bridge);
            return true;
        }

        // The bridge cannot be built (a cell or a placed reference has no top-level group to copy
        // into), so nothing below it is deliverable: report that upward, or every ancestor gets
        // bridged for a chain that is already severed. Not an error, so not in exceptionStrings.
        if (NpcDiagnosticLogger.IsActive)
            NpcDiagnosticLogger.Log($"  Bridge parent {formKey} " +
                $"({Auxilliary.GetLogString(record, _settings.LocalizationLanguage)}) " +
                $"cannot be duplicated ({exceptionString}); its subtree is not " +
                "deliverable, so no ancestor is bridged for it.");
        return false;
    }

    /// <summary>The version of a record held by the plugin its FormKey belongs to, read from the
    /// load order, looked up as its own record type. Null when that plugin is not in the load order
    /// or holds no such record (an injected record).</summary>
    private IMajorRecordGetter? TryResolveInOriginPlugin(FormKey formKey, Type getterType)
    {
        ILinkCache? origin = OriginCache(formKey.ModKey);
        return origin != null && origin.TryResolve(formKey, getterType, out var original) ? original : null;
    }
}
