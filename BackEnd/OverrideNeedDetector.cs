using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Aspects;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Finds an appearance mod's NPCs that only look right when the mod's NON-NPC overrides are carried
/// into the output — the cases where the per-mod Record Override Handling Mode must be Include or
/// Include As New rather than Ignore. Runs at mod analysis time (cache miss or new mod), from the
/// mod's own plugins and the live load order; no FaceGen file is read.
///
/// <para><b>Under Ignore</b>, records the mod DEFINES reach the output and records it OVERRIDES do
/// not: the game sees the load-order winner. Each check compares "the mod's view" (the mod's version
/// of every record it carries) with that "live view".</para>
///
/// <para><b>Race checks</b> come from the in-game race perturbation run of 2026-11-28 (27 single-field
/// NordRace clones on one FaceGen NPC; bench-fixtures\RacePerturb\README.md). Only two race changes
/// showed: a race-default head part the NPC depends on renamed or swapped (dark face, even with the
/// same mesh file), and the FaceGen Head flag off (no head drawn). Tint masks and presets, texture
/// lists, morphs, clamps, MorphRace, the head-part list flags and removing defaults had no visible
/// effect, so they are not checked. A default "depends on" means: the race's default for the NPC's
/// sex, of a slot the NPC does not fill with its own part (Misc and Scars always count), with a
/// model, not on an OverlayHeadPartList race (docs/DarkFaceTriggerInvestigation-2026-08.md). Only a
/// default the LIVE race adds over the mod's version breaks the bake; one it removes leaves an extra
/// baked shape, which the engine tolerates.</para>
///
/// <para><b>Armature check</b> (skin WNAM and outfit pieces): the engine draws an armor through its
/// first ArmorAddon whose Race/AdditionalRaces names the actor's race or a race up its ArmorRace
/// chain (<see cref="Auxilliary.ArmaNamesRaceInChain"/>). A piece that has such an armature in the
/// mod's view and none in the live view vanishes (ArmaRace fixture, verified in game 2026-11-24).</para>
/// </summary>
public static class OverrideNeedDetector
{
    /// <summary>Stamped on each scanned mod. Every startup rescans the mods stamped with an older version
    /// (UpdateHandler.RescanStaleOverrideNeeds), so a rule change that must reach existing mods needs only a
    /// bump here.</summary>
    /// <remarks>2: resource-only plugins' overrides count as the mod's (patches for RS Children were missed).
    /// Stale mods are rescanned at startup by UpdateHandler.RescanStaleOverrideNeeds.</remarks>
    public const int ScanVersion = 2;

    private static readonly HashSet<HeadPart.TypeEnum> SingularSlots = new()
    {
        HeadPart.TypeEnum.Face, HeadPart.TypeEnum.Eyes, HeadPart.TypeEnum.Hair,
        HeadPart.TypeEnum.FacialHair, HeadPart.TypeEnum.Eyebrows,
    };

    public sealed class LiveResolvers
    {
        public Func<FormKey, IRaceGetter?> Race { get; init; } = _ => null;
        public Func<FormKey, IHeadPartGetter?> HeadPart { get; init; } = _ => null;
        public Func<FormKey, IArmorGetter?> Armor { get; init; } = _ => null;
        public Func<FormKey, IArmorAddonGetter?> ArmorAddon { get; init; } = _ => null;
        public Func<FormKey, IOutfitGetter?> Outfit { get; init; } = _ => null;
    }

    /// <param name="pluginsInOrder">The mod's plugins, lowest priority first (a later plugin's
    /// version of a record wins inside the mod).</param>
    /// <param name="resourcePlugins">The mod's resource-only plugins. Their NPCs are not scanned (they belong
    /// to another mod entry), but every other record they carry is part of the mod's view, ranked below
    /// <paramref name="pluginsInOrder"/>: the patcher's Include / Include As New search reads all of the mod's
    /// plugins, resource-only ones included, so their overrides are what Include would deliver. A patch for
    /// RS Children lists RSkyrimChildren.esm as resource-only, and the child races its NPCs were baked
    /// against are overridden there, not in the patch. The head parts matter too: an NPC's own parts often
    /// live there (Chooey's Choice keeps every head part in ChooeysChoiceRequirements.esp), and a part that
    /// does not resolve leaves its slot looking empty.</param>
    public static List<OverrideNeedFinding> Scan(IEnumerable<ISkyrimModGetter> pluginsInOrder, LiveResolvers live,
        IEnumerable<ISkyrimModGetter>? resourcePlugins = null)
    {
        var plugins = pluginsInOrder.ToList();
        // Resource-only plugins first, so the scanned plugins win (a patch ranks above the mod it patches).
        var all = (resourcePlugins ?? Enumerable.Empty<ISkyrimModGetter>()).Concat(plugins).ToList();
        var own = new HashSet<ModKey>(all.Select(p => p.ModKey));
        var races = Index(all.SelectMany(p => p.Races));
        var headParts = Index(all.SelectMany(p => p.HeadParts));
        var armors = Index(all.SelectMany(p => p.Armors));
        var armas = Index(all.SelectMany(p => p.ArmorAddons));
        var outfits = Index(all.SelectMany(p => p.Outfits));
        var npcs = Index(plugins.SelectMany(p => p.Npcs));

        bool Overrides(FormKey fk, IReadOnlyDictionary<FormKey, ISkyrimMajorRecordGetter> map) =>
            !own.Contains(fk.ModKey) && map.ContainsKey(fk);
        // The mod's view: its own version of anything it carries, the live winner otherwise.
        T? ModView<T>(FormKey fk, IReadOnlyDictionary<FormKey, ISkyrimMajorRecordGetter> map, Func<FormKey, T?> liveFn)
            where T : class => map.TryGetValue(fk, out var r) ? r as T : liveFn(fk);
        // What the game sees under Ignore: records the mod defines travel, overrides do not.
        T? IgnoreView<T>(FormKey fk, IReadOnlyDictionary<FormKey, ISkyrimMajorRecordGetter> map, Func<FormKey, T?> liveFn)
            where T : class => own.Contains(fk.ModKey) && map.TryGetValue(fk, out var r) ? r as T : liveFn(fk);
        IHeadPartGetter? Part(FormKey fk) => ModView(fk, headParts, live.HeadPart);

        var findings = new List<OverrideNeedFinding>();
        foreach (var npc in npcs.Values.OfType<INpcGetter>())
        {
            // A Traits-templated NPC wears its template's face and race; its own fields don't render.
            if (!npc.Template.IsNull && npc.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Traits))
                continue;
            if (npc.Race.IsNull) continue;
            var raceFk = npc.Race.FormKey;
            string npcLabel = Label(npc);

            var modRace = ModView(raceFk, races, live.Race);
            var gameRace = IgnoreView(raceFk, races, live.Race);
            if (modRace == null || gameRace == null) continue;

            if (Overrides(raceFk, races))
            {
                if (modRace.Flags.HasFlag(Race.Flag.FaceGenHead) && !gameRace.Flags.HasFlag(Race.Flag.FaceGenHead))
                {
                    findings.Add(new OverrideNeedFinding
                    {
                        Kind = OverrideNeedKind.RaceFaceGenHeadFlag, NpcFormKey = npc.FormKey, NpcLabel = npcLabel,
                        RecordFormKey = raceFk, RecordLabel = Label(modRace),
                        Detail = $"the load order's version of race {Label(modRace)} lacks the FaceGen Head flag the mod's version has",
                    });
                }

                var modExpected = DependedDefaults(modRace, npc, Part);
                var gameExpected = DependedDefaults(gameRace, npc, Part);
                var added = gameExpected.Where(g => !modExpected.Any(m => SamePart(m, g))).ToList();
                if (added.Count > 0)
                {
                    findings.Add(new OverrideNeedFinding
                    {
                        Kind = OverrideNeedKind.RaceHeadDefaults, NpcFormKey = npc.FormKey, NpcLabel = npcLabel,
                        RecordFormKey = raceFk, RecordLabel = Label(modRace),
                        Detail = $"race {Label(modRace)}: the load order's default head part(s) " +
                                 string.Join(", ", added.Select(a => a.Name)) +
                                 " replace the mod's " +
                                 (modExpected.Count == 0 ? "(none)" : string.Join(", ", modExpected.Select(m => m.Name))),
                    });
                }
            }

            // ---- armatures: skin, then outfit pieces -------------------------------------
            var modChain = Auxilliary.GetArmorRaceChain(modRace, l => ModView(l.FormKey, races, live.Race));
            var gameChain = Auxilliary.GetArmorRaceChain(gameRace, l => IgnoreView(l.FormKey, races, live.Race));
            var pieces = new List<(FormKey Armor, string Role)>();
            if (!npc.WornArmor.IsNull) pieces.Add((npc.WornArmor.FormKey, "skin"));
            else if (!modRace.Skin.IsNull) pieces.Add((modRace.Skin.FormKey, "skin"));
            if (!npc.DefaultOutfit.IsNull &&
                ModView(npc.DefaultOutfit.FormKey, outfits, live.Outfit) is { } outfit && outfit.Items != null)
            {
                foreach (var item in outfit.Items)
                    if (!item.IsNull && ModView(item.FormKey, armors, live.Armor) != null)
                        pieces.Add((item.FormKey, "outfit"));
            }

            foreach (var (armorFk, role) in pieces.Distinct())
            {
                var modArmor = ModView(armorFk, armors, live.Armor);
                var gameArmor = IgnoreView(armorFk, armors, live.Armor);
                if (modArmor == null || modArmor.Armature.Count == 0) continue;

                bool modDraws = modArmor.Armature.Any(a =>
                    ModView(a.FormKey, armas, live.ArmorAddon) is { } arma &&
                    Auxilliary.ArmaNamesRaceInChain(arma, raceFk, modChain));
                bool gameDraws = gameArmor != null && gameArmor.Armature.Any(a =>
                    IgnoreView(a.FormKey, armas, live.ArmorAddon) is { } arma &&
                    Auxilliary.ArmaNamesRaceInChain(arma, raceFk, gameChain));
                bool dependsOnOverride = Overrides(armorFk, armors) || Overrides(raceFk, races) ||
                                         modArmor.Armature.Any(a => Overrides(a.FormKey, armas));
                if (modDraws && !gameDraws && dependsOnOverride)
                {
                    findings.Add(new OverrideNeedFinding
                    {
                        Kind = OverrideNeedKind.ArmatureRace, NpcFormKey = npc.FormKey, NpcLabel = npcLabel,
                        RecordFormKey = armorFk, RecordLabel = Label(modArmor),
                        Detail = $"{role} {Label(modArmor)} has no armature for race {Label(modRace)} " +
                                 "without the mod's overrides, so it will not be drawn",
                    });
                }
            }
        }
        return findings;
    }

    /// <summary>The race's default head parts the engine expects baked into this NPC's FaceGen mesh.</summary>
    internal static List<(FormKey Key, string Name)> DependedDefaults(IRaceGetter race, INpcGetter npc,
        Func<FormKey, IHeadPartGetter?> resolvePart)
    {
        var result = new List<(FormKey, string)>();
        if (race.Flags.HasFlag(Race.Flag.OverlayHeadPartList)) return result;
        bool female = Auxilliary.IsFemale(npc);
        var headData = female ? race.HeadData?.Female : race.HeadData?.Male;
        if (headData?.HeadParts == null) return result;

        var occupied = new HashSet<HeadPart.TypeEnum>();
        foreach (var own in npc.HeadParts)
            if (resolvePart(own.FormKey) is { Type: { } t } && SingularSlots.Contains(t)) occupied.Add(t);

        foreach (var def in headData.HeadParts)
        {
            if (def.Head.IsNull) continue;
            var part = resolvePart(def.Head.FormKey);
            if (part == null)
            {
                result.Add((def.Head.FormKey, def.Head.FormKey.ToString()));   // unknown: count it by key
                continue;
            }
            var sexFlag = female ? HeadPart.Flag.Female : HeadPart.Flag.Male;
            var otherFlag = female ? HeadPart.Flag.Male : HeadPart.Flag.Female;
            if (!part.Flags.HasFlag(sexFlag) && part.Flags.HasFlag(otherFlag)) continue;   // wrong-sex part is dropped
            if (part.Type is { } type && SingularSlots.Contains(type) && occupied.Contains(type)) continue;
            if (string.IsNullOrEmpty(part.Model?.File?.ToString())) continue;  // modelless parts never count
            result.Add((part.FormKey, part.EditorID ?? part.FormKey.ToString()));
        }
        return result;
    }

    /// <summary>Order-independent identity of a set of findings: a mod whose user chose "leave as
    /// Ignore" is asked again only when this changes.</summary>
    public static string Signature(IEnumerable<OverrideNeedFinding> findings) =>
        string.Join(";", findings
            .Select(f => $"{(int)f.Kind}|{f.NpcFormKey}|{f.RecordFormKey}")
            .Distinct()
            .OrderBy(s => s, StringComparer.Ordinal));

    // The engine reconciles head parts by name: a different record with the same EditorID is the same part.
    private static bool SamePart((FormKey Key, string Name) a, (FormKey Key, string Name) b) =>
        a.Key == b.Key || string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<FormKey, ISkyrimMajorRecordGetter> Index(IEnumerable<ISkyrimMajorRecordGetter> records)
    {
        var map = new Dictionary<FormKey, ISkyrimMajorRecordGetter>();
        foreach (var r in records) map[r.FormKey] = r;    // later plugin wins
        return map;
    }

    private static string Label(ISkyrimMajorRecordGetter r) =>
        r is ITranslatedNamedGetter { Name.String: { Length: > 0 } name } && !string.IsNullOrEmpty(r.EditorID)
            ? $"'{name}' ({r.EditorID})"
            : $"'{r.EditorID ?? r.FormKey.ToString()}'";
}
