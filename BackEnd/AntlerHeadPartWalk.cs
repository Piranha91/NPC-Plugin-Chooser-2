using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// The walk antler Remove makes through a head part's ExtraParts, shared by the patcher
/// (<see cref="WigForwarder"/>, which edits records) and the preview
/// (<c>NpcMeshResolver.CollectAntlerHiddenShapeNames</c>, which only hides shapes), so the two
/// cannot disagree about what goes.
///
/// <para>ExtraParts can nest: an extra part may have extra parts of its own, and the FaceGen
/// head bakes every one of them as a shape named after its EditorID. An extra part that is an
/// antler (the scan detected it, or the user designated it) goes with everything below it; an
/// extra part that is not is walked into, because an antler may hang further down. Each head part
/// is entered once (a cycle in the ExtraParts links ends there) and the walk stops at
/// <see cref="MaxDepth"/>.</para>
/// </summary>
public static class AntlerHeadPartWalk
{
    /// <summary>Deepest ExtraParts nesting followed. Real head parts nest one or two levels; the
    /// limit only guards against a pathological chain.</summary>
    public const int MaxDepth = 16;

    /// <summary>What has to change under one head part that stays.</summary>
    public sealed class KeptHeadPartPlan
    {
        public KeptHeadPartPlan(IHeadPartGetter record) => Record = record;

        /// <summary>The head part as the mod has it.</summary>
        public IHeadPartGetter Record { get; }

        /// <summary>ExtraParts links to drop from this record: the antlers directly below it.</summary>
        public HashSet<FormKey> RemovedExtraParts { get; } = new();

        /// <summary>ExtraParts that stay but have an antler somewhere below them, with what has
        /// to change under each: this record must link a copy of them instead.</summary>
        public Dictionary<FormKey, KeptHeadPartPlan> ChangedExtraParts { get; } = new();

        public bool IsEmpty => RemovedExtraParts.Count == 0 && ChangedExtraParts.Count == 0;
    }

    /// <summary>
    /// The shape names <paramref name="root"/> and every ExtraPart below it contribute, for which
    /// <paramref name="bearsShape"/> holds. Each head part once.
    /// </summary>
    public static List<string> CollectShapeNamesDeep(IHeadPartGetter root,
        Func<IFormLinkGetter<IHeadPartGetter>, IHeadPartGetter?> resolve, Func<IHeadPartGetter, bool> bearsShape)
    {
        var names = new List<string>();
        var visited = new HashSet<FormKey>();

        void Visit(IHeadPartGetter hp, int depth)
        {
            if (!visited.Add(hp.FormKey)) return;
            if (!string.IsNullOrEmpty(hp.EditorID) && bearsShape(hp)) names.Add(hp.EditorID!);
            if (depth >= MaxDepth || hp.ExtraParts == null) return;
            foreach (var link in hp.ExtraParts)
            {
                if (link == null || link.IsNull) continue;
                var extra = resolve(link);
                if (extra != null) Visit(extra, depth + 1);
            }
        }

        Visit(root, 0);
        return names;
    }

    /// <summary>
    /// For a head part that stays: which antler extra parts below it go, at any depth, and the
    /// shape names they take with them (added to <paramref name="shapeNames"/>). Null when nothing
    /// below it is an antler. An antler extra part is taken only when it, or something below it,
    /// has a shape (<paramref name="bearsShape"/>): a record edit with no shape to strip would put
    /// the record and the baked head out of step instead of into it.
    /// </summary>
    /// <param name="isAntler">Whether a head part is an antler for the NPC being patched.</param>
    public static KeptHeadPartPlan? PlanKeptHeadPart(IHeadPartGetter keptHeadPart,
        Func<IFormLinkGetter<IHeadPartGetter>, IHeadPartGetter?> resolve,
        Func<IHeadPartGetter, bool> isAntler, Func<IHeadPartGetter, bool> bearsShape,
        ISet<string> shapeNames)
    {
        var visited = new HashSet<FormKey>();

        KeptHeadPartPlan? Plan(IHeadPartGetter hp, int depth)
        {
            if (!visited.Add(hp.FormKey) || depth >= MaxDepth || hp.ExtraParts == null) return null;

            var plan = new KeptHeadPartPlan(hp);
            foreach (var link in hp.ExtraParts)
            {
                if (link == null || link.IsNull) continue;
                var extra = resolve(link);
                if (extra == null || visited.Contains(extra.FormKey)) continue;

                if (isAntler(extra))
                {
                    var names = CollectShapeNamesDeep(extra, resolve, bearsShape);
                    if (names.Count == 0) continue;
                    visited.Add(extra.FormKey);
                    plan.RemovedExtraParts.Add(extra.FormKey);
                    shapeNames.UnionWith(names);
                    continue;
                }

                var below = Plan(extra, depth + 1);
                if (below != null) plan.ChangedExtraParts[extra.FormKey] = below;
            }

            return plan.IsEmpty ? null : plan;
        }

        return Plan(keptHeadPart, 0);
    }
}
