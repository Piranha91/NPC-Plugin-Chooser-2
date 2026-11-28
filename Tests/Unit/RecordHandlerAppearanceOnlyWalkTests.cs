using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Cache.Internals.Implementations;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// The override search of <see cref="RecordHandler"/> under the per-mod "Appearance records
/// only" option: the search opens what it always opens and only what it COLLECTS narrows.
///
/// <para>Under Include As New a collected record needs every record between it and the NPC copied
/// too (a bridge), or nothing points at the copy. When one of those records is an override the
/// option left out, the bridge is a copy of the LOAD ORDER's version of it, as for any record the
/// mod does not carry, and never the mod's version: the mod's edit to that record is exactly what
/// the option leaves out.</para>
///
/// <para>The type set is passed in directly, so these tests choose a small one (Armor alone) and
/// do not depend on what the catalog resolves to. In-memory Mutagen mods and link caches seeded
/// via Reflect, as in <see cref="RecordHandlerBridgeParentTests"/>; no game install, no disk.</para>
/// </summary>
public class RecordHandlerAppearanceOnlyWalkTests
{
    private static readonly ModKey BaseKey = ModKey.FromFileName("Base.esm");
    private static readonly ModKey ModKeyEsp = ModKey.FromFileName("Appearance.esp");
    private static readonly ModKey OutputKey = ModKey.FromFileName("NPC.esp");

    /// <summary>Armor is the only "appearance" type in these tests; Outfit and LeveledItem are not.</summary>
    private static readonly IReadOnlySet<Type> ArmorOnly = new HashSet<Type> { typeof(IArmorGetter) };

    private sealed class Fixture
    {
        public required RecordHandler Handler { get; init; }
        public required SkyrimMod BaseMod { get; init; }
        public required SkyrimMod AppearanceMod { get; init; }
        public required SkyrimMod OutputMod { get; init; }
    }

    private static Fixture Build()
    {
        var baseMod = new SkyrimMod(BaseKey, SkyrimRelease.SkyrimSE);
        var appearanceMod = new SkyrimMod(ModKeyEsp, SkyrimRelease.SkyrimSE);
        var outputMod = new SkyrimMod(OutputKey, SkyrimRelease.SkyrimSE);

        var env = Reflect.Uninitialized<EnvironmentStateProvider>();
        Reflect.SetField(env, "OutputMod", outputMod);

        var handler = new RecordHandler(env, null!, new Settings());

        // Seeding both caches keeps the parent-record lookup off the LoadOrder (and therefore off
        // the uninitialised env): it only consults LoadOrder when the ModKey is absent here.
        var caches = Reflect.GetField<
            System.Collections.Concurrent.ConcurrentDictionary<
                ModKey, ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>>>(handler, "_modLinkCaches");
        caches[BaseKey] = new ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>(
            baseMod, new LinkCachePreferences());
        caches[ModKeyEsp] = new ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>(
            appearanceMod, new LinkCachePreferences());
        // The plugin behind each cache: the override search reads the mod's own list from it.
        var plugins = Reflect.GetField<
            System.Collections.Concurrent.ConcurrentDictionary<ModKey, ISkyrimModGetter>>(handler, "_modLinkCachePlugins");
        plugins[BaseKey] = baseMod;
        plugins[ModKeyEsp] = appearanceMod;

        return new Fixture
        {
            Handler = handler, BaseMod = baseMod,
            AppearanceMod = appearanceMod, OutputMod = outputMod,
        };
    }

    /// <summary>Searches from one root link the way DuplicateInOverrideRecordsFromLinks does
    /// (Include As New) and returns the records it copied.</summary>
    private static HashSet<IMajorRecord> Duplicate(Fixture fx, IFormLinkGetter root, IReadOnlySet<Type>? appearanceTypes)
    {
        var exceptions = new List<string>();
        var rootRecord = new Npc(fx.OutputMod.GetNextFormKey(), SkyrimRelease.SkyrimSE);
        return fx.Handler.DuplicateOverridesFromRoots(new[] { root }, NpcRootFieldCatalog.Defaults, rootRecord,
            new List<ModKey> { ModKeyEsp }, ref exceptions, new HashSet<FormKey>(), CancellationToken.None,
            appearanceTypes);
    }

    /// <summary>Searches from one root link the way DeepGetOverriddenDependencyRecords does (Include).</summary>
    private static List<IMajorRecordGetter> Collect(Fixture fx, IFormLinkGetter root, IReadOnlySet<Type>? appearanceTypes) =>
        fx.Handler.CollectOverridesFromRoots(new[] { root }, NpcRootFieldCatalog.Defaults,
                new List<ModKey> { ModKeyEsp }, new HashSet<FormKey>(), CancellationToken.None, appearanceTypes)
            .Select(c => c.Record).ToList();

    private static LeveledItem NewLeveledItem(SkyrimMod mod, string editorId, params Armor[] armors)
    {
        var list = mod.LeveledItems.AddNew();
        list.EditorID = editorId;
        list.Entries = new ExtendedList<LeveledItemEntry>();
        foreach (var armor in armors)
        {
            list.Entries.Add(new LeveledItemEntry
            {
                Data = new LeveledItemEntryData { Reference = armor.ToLink<IItemGetter>(), Level = 1, Count = 1 },
            });
        }
        return list;
    }

    /// <summary>Base.esm: Outfit -> LeveledItem -> Armor. The mod overrides the LeveledItem
    /// (renaming it, so its version can be told from the load order's) and the Armor.</summary>
    private static (Outfit Outfit, LeveledItem List, Armor Armor) OutfitAboveListAboveArmor(Fixture fx)
    {
        var armor = fx.BaseMod.Armors.AddNew();
        armor.EditorID = "BaseArmor";
        var list = NewLeveledItem(fx.BaseMod, "BaseList", armor);
        var outfit = fx.BaseMod.Outfits.AddNew();
        outfit.EditorID = "BaseOutfit";
        outfit.Items ??= new(); // null by default on a fresh Outfit
        outfit.Items.Add(list.ToLink<IOutfitTargetGetter>());

        fx.AppearanceMod.Armors.GetOrAddAsOverride(armor).EditorID = "ModArmor";
        fx.AppearanceMod.LeveledItems.GetOrAddAsOverride(list).EditorID = "ModList";
        return (outfit, list, armor);
    }

    // ── Include As New ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void LeftOutOverride_IsWalkedThrough_AndBridgedWithTheLoadOrdersVersion()
    {
        var fx = Build();
        var (outfit, _, _) = OutfitAboveListAboveArmor(fx);

        var merged = Duplicate(fx, outfit.ToLink(), ArmorOnly);

        fx.OutputMod.Armors.Should().ContainSingle("the Armor override is below the list and must still be found")
            .Which.EditorID.Should().StartWith("ModArmor", "an appearance override is copied in the mod's version");
        fx.OutputMod.LeveledItems.Should().ContainSingle("the list bridges the way to the Armor copy")
            .Which.EditorID.Should().StartWith("BaseList",
                "the option left the mod's list out, so the bridge is the load order's list, not the mod's");
        fx.OutputMod.Outfits.Should().HaveCount(1, "and so does everything above it");
        merged.Should().HaveCount(3);
    }

    [Fact]
    public void OptionOff_TheSameWalk_CopiesTheModsVersionOfEveryOverride()
    {
        var fx = Build();
        var (outfit, _, _) = OutfitAboveListAboveArmor(fx);

        var merged = Duplicate(fx, outfit.ToLink(), appearanceTypes: null);

        fx.OutputMod.Armors.Should().ContainSingle().Which.EditorID.Should().StartWith("ModArmor");
        fx.OutputMod.LeveledItems.Should().ContainSingle().Which.EditorID.Should().StartWith("ModList",
            "with the option off every override is copied in the mod's version");
        fx.OutputMod.Outfits.Should().HaveCount(1);
        merged.Should().HaveCount(3);
    }

    [Fact]
    public void LeftOutOverride_WithNothingCollectedBelowIt_MintsNothing()
    {
        var fx = Build();
        var armor = fx.BaseMod.Armors.AddNew();
        var outfit = fx.BaseMod.Outfits.AddNew();
        outfit.Items ??= new();
        outfit.Items.Add(armor);
        fx.AppearanceMod.Outfits.GetOrAddAsOverride(outfit).EditorID = "ModOutfit";

        var merged = Duplicate(fx, outfit.ToLink(), ArmorOnly);

        fx.OutputMod.Outfits.Should().BeEmpty("an Outfit is not in the set, and nothing below it was copied");
        fx.OutputMod.Armors.Should().BeEmpty();
        merged.Should().BeEmpty();
    }

    [Fact]
    public void LeftOutOverride_WhoseLoadOrderVersionDoesNotPointAtTheCopy_IsNotBridged()
    {
        var fx = Build();

        // The load order's Outfit holds only armorA. The MOD's Outfit also holds armorB, and the
        // mod overrides armorB: the copy of armorB is reached only through the mod's edit to the
        // Outfit, which the option leaves out. A copy of the load order's Outfit would point at
        // nothing that was copied, so none is made.
        var armorA = fx.BaseMod.Armors.AddNew();
        var armorB = fx.BaseMod.Armors.AddNew();
        var outfit = fx.BaseMod.Outfits.AddNew();
        outfit.Items ??= new();
        outfit.Items.Add(armorA);

        fx.AppearanceMod.Armors.GetOrAddAsOverride(armorB);
        var modOutfit = fx.AppearanceMod.Outfits.GetOrAddAsOverride(outfit);
        modOutfit.Items!.Add(armorB);

        var merged = Duplicate(fx, outfit.ToLink(), ArmorOnly);

        fx.OutputMod.Armors.Should().HaveCount(1, "the search went through the mod's Outfit and found the Armor override");
        fx.OutputMod.Outfits.Should().BeEmpty("the load order's Outfit does not point at the copied Armor");
        merged.Should().HaveCount(1);
    }

    // ── Include ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Collect_OptionOn_ReturnsOnlyOverridesOfTheGivenTypes_ButWalksThroughTheOthers()
    {
        var fx = Build();
        var (outfit, _, armor) = OutfitAboveListAboveArmor(fx);

        var collected = Collect(fx, outfit.ToLink(), ArmorOnly);

        collected.Select(r => r.FormKey).Should().Equal(new[] { armor.FormKey },
            "the list override is walked through and not collected; the Armor below it is collected");
    }

    [Fact]
    public void Collect_OptionOff_ReturnsEveryOverride()
    {
        var fx = Build();
        var (outfit, list, armor) = OutfitAboveListAboveArmor(fx);

        var collected = Collect(fx, outfit.ToLink(), appearanceTypes: null);

        collected.Select(r => r.FormKey).Should().BeEquivalentTo(new[] { list.FormKey, armor.FormKey });
    }
}
