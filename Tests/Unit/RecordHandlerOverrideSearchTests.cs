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
/// The override search of Include and Include As New ("from the mod's own list", no depth). From
/// the ticked Override Roots a linked record is opened when the mod carries it (any type), or when
/// the link is a declared appearance link (<see cref="AppearanceRecordTypeCatalog"/>). Each record
/// is opened once. An NPC met on the way is followed through its root fields only and its own record
/// is never collected, copied or bridged. A fixed ceiling stops a search that opens too many records.
///
/// <para>In-memory Mutagen mods with seeded link caches, as in <see cref="RecordHandlerBridgeParentTests"/>:
/// no game install, no disk. Base.esm stands for the load order; Appearance.esp is the selected mod
/// and is not in it.</para>
/// </summary>
public class RecordHandlerOverrideSearchTests
{
    private static readonly ModKey BaseKey = ModKey.FromFileName("Base.esm");
    private static readonly ModKey ModKeyEsp = ModKey.FromFileName("Appearance.esp");
    private static readonly ModKey OutputKey = ModKey.FromFileName("NPC.esp");

    private static readonly IReadOnlySet<NpcRootField> Roots = NpcRootFieldCatalog.Defaults;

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

        var caches = Reflect.GetField<
            System.Collections.Concurrent.ConcurrentDictionary<
                ModKey, ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>>>(handler, "_modLinkCaches");
        caches[BaseKey] = new ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>(baseMod, new LinkCachePreferences());
        caches[ModKeyEsp] = new ImmutableModLinkCache<ISkyrimMod, ISkyrimModGetter>(appearanceMod, new LinkCachePreferences());
        // The plugin behind each cache: the mod's own list is read from it.
        var plugins = Reflect.GetField<
            System.Collections.Concurrent.ConcurrentDictionary<ModKey, ISkyrimModGetter>>(handler, "_modLinkCachePlugins");
        plugins[BaseKey] = baseMod;
        plugins[ModKeyEsp] = appearanceMod;

        return new Fixture { Handler = handler, BaseMod = baseMod, AppearanceMod = appearanceMod, OutputMod = outputMod };
    }

    private static List<IMajorRecordGetter> Collect(Fixture fx, params IFormLinkGetter[] roots) =>
        fx.Handler.CollectOverridesFromRoots(roots, Roots, new List<ModKey> { ModKeyEsp }, new HashSet<FormKey>(),
                CancellationToken.None, appearanceTypes: null)
            .Select(c => c.Record).ToList();

    private static HashSet<IMajorRecord> Duplicate(Fixture fx, params IFormLinkGetter[] roots)
    {
        var exceptions = new List<string>();
        var patchNpc = fx.OutputMod.Npcs.AddNew();
        var merged = fx.Handler.DuplicateOverridesFromRoots(roots, Roots, patchNpc, new List<ModKey> { ModKeyEsp },
            ref exceptions, new HashSet<FormKey>(), CancellationToken.None, appearanceTypes: null);
        fx.OutputMod.Npcs.Remove(patchNpc.FormKey);
        exceptions.Should().BeEmpty();
        return merged;
    }

    private static ArmorAddon NewArmature(SkyrimMod mod, string editorId)
    {
        var a = mod.ArmorAddons.AddNew();
        a.EditorID = editorId;
        return a;
    }

    private static Armor NewArmor(SkyrimMod mod, string editorId, params ArmorAddon[] armatures)
    {
        var a = mod.Armors.AddNew();
        a.EditorID = editorId;
        foreach (var arma in armatures) a.Armature.Add(arma.FormKey.ToLink<IArmorAddonGetter>());
        return a;
    }

    private static Outfit NewOutfit(SkyrimMod mod, string editorId, params Armor[] items)
    {
        var o = mod.Outfits.AddNew();
        o.EditorID = editorId;
        o.Items ??= new();
        foreach (var item in items) o.Items.Add(item);
        return o;
    }

    private static HeadPart NewHeadPart(SkyrimMod mod, string editorId)
    {
        var hp = mod.HeadParts.AddNew();
        hp.EditorID = editorId;
        return hp;
    }

    /// <summary>Base.esm: Outfit -> Armor -> ArmorAddon. The mod overrides only the armature, three
    /// links from the NPC (the fixture's Orgnar helmet).</summary>
    private static (Outfit Outfit, Armor Armor, ArmorAddon Armature) ThreeLinkChain(Fixture fx)
    {
        var armature = NewArmature(fx.BaseMod, "BaseArmature");
        var armor = NewArmor(fx.BaseMod, "BaseArmor", armature);
        var outfit = NewOutfit(fx.BaseMod, "BaseOutfit", armor);
        fx.AppearanceMod.ArmorAddons.GetOrAddAsOverride(armature).EditorID = "ModArmature";
        return (outfit, armor, armature);
    }

    // ── No depth ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Include_AnArmatureThreeLinksAway_IsFound()
    {
        var fx = Build();
        var (outfit, _, armature) = ThreeLinkChain(fx);

        Collect(fx, outfit.ToLink()).Select(r => r.FormKey).Should().Equal(new[] { armature.FormKey },
            "outfit -> armor -> armature are declared appearance links; no depth cuts them off");
    }

    [Fact]
    public void IncludeAsNew_AnArmatureThreeLinksAway_IsCopied_AndTheWayToItIsBridged()
    {
        var fx = Build();
        var (outfit, _, _) = ThreeLinkChain(fx);

        Duplicate(fx, outfit.ToLink());

        var arma = fx.OutputMod.ArmorAddons.Should().ContainSingle().Subject;
        arma.EditorID.Should().StartWith("ModArmature", "the mod's version is copied");
        var armor = fx.OutputMod.Armors.Should().ContainSingle("the armor bridges the outfit to the copy").Subject;
        armor.Armature.Select(l => l.FormKey).Should().Equal(new[] { arma.FormKey });
        var outfitCopy = fx.OutputMod.Outfits.Should().ContainSingle().Subject;
        outfitCopy.Items!.Select(l => l.FormKey).Should().Equal(new[] { armor.FormKey });
    }

    [Fact]
    public void Include_ARecordFirstReachedFarAway_IsStillSearchedFully()
    {
        // Outfit A (the load order's) -> Armor -> Armature (the mod's). Outfit B, which the mod
        // overrides, also holds the Armor. Today's search enters the Armor from A at its depth limit,
        // marks it searched and never enters it again from B, so the armature is lost to the order.
        var fx = Build();
        var (outfitA, armor, armature) = ThreeLinkChain(fx);
        var outfitB = NewOutfit(fx.BaseMod, "BaseOutfitB", armor);
        fx.AppearanceMod.Outfits.GetOrAddAsOverride(outfitB).EditorID = "ModOutfitB";

        Collect(fx, outfitA.ToLink(), outfitB.ToLink()).Select(r => r.FormKey)
            .Should().BeEquivalentTo(new[] { outfitB.FormKey, armature.FormKey });
    }

    [Fact]
    public void Include_ACycleOfTheModsRecords_Ends()
    {
        var fx = Build();
        var a = fx.BaseMod.FormLists.AddNew();
        var b = fx.BaseMod.FormLists.AddNew();
        a.Items.Add(b);
        b.Items.Add(a);
        fx.AppearanceMod.FormLists.GetOrAddAsOverride(a);
        fx.AppearanceMod.FormLists.GetOrAddAsOverride(b);

        Collect(fx, a.ToLink()).Select(r => r.FormKey).Should().BeEquivalentTo(new[] { a.FormKey, b.FormKey });
    }

    // ── Links the search does not follow (the user's ruling D-b) ─────────────────────────

    [Fact]
    public void Include_AnArmorsRaceLink_IsNotFollowedIntoARaceTheModDoesNotCarry()
    {
        // The mod's armor names the race it is made for; that race (the load order's) has a skin the
        // mod also edits. "The race a piece is for" is not an appearance link, and the mod does not
        // carry the race, so the race is not opened and its skin is not reached through it.
        var fx = Build();
        var otherSkin = NewArmor(fx.BaseMod, "OtherRaceSkin");
        var race = fx.BaseMod.Races.AddNew();
        race.EditorID = "OtherRace";
        race.Skin.SetTo(otherSkin);
        var armor = NewArmor(fx.BaseMod, "BodyArmor");
        armor.Race.SetTo(race);
        fx.AppearanceMod.Armors.GetOrAddAsOverride(armor);
        fx.AppearanceMod.Armors.GetOrAddAsOverride(otherSkin);

        Collect(fx, armor.ToLink()).Select(r => r.FormKey).Should().Equal(new[] { armor.FormKey });
    }

    // ── An NPC met on the way (the user's ruling D-a, option B) ──────────────────────────

    /// <summary>Base.esm: a template NPC with a head part and a package. The mod overrides the head
    /// part and the package, and, when <paramref name="modCarriesTemplate"/>, the template too.</summary>
    private static (Npc Template, HeadPart HeadPart, Package Package) TemplateWithHeadPartAndPackage(
        Fixture fx, bool modCarriesTemplate)
    {
        var hp = NewHeadPart(fx.BaseMod, "TemplateHead");
        var package = fx.BaseMod.Packages.AddNew();
        package.EditorID = "TemplatePackage";
        var template = fx.BaseMod.Npcs.AddNew();
        template.EditorID = "Template";
        template.HeadParts.Add(hp.FormKey);
        template.Packages.Add(package.FormKey.ToLink<IPackageGetter>());

        fx.AppearanceMod.HeadParts.GetOrAddAsOverride(hp).EditorID = "ModTemplateHead";
        fx.AppearanceMod.Packages.GetOrAddAsOverride(package);
        if (modCarriesTemplate) fx.AppearanceMod.Npcs.GetOrAddAsOverride(template).EditorID = "ModTemplate";
        return (template, hp, package);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Include_ATemplateNpc_IsFollowedThroughItsRootFieldsOnly_AndNeverCollected(bool modCarriesTemplate)
    {
        var fx = Build();
        var (template, hp, _) = TemplateWithHeadPartAndPackage(fx, modCarriesTemplate);

        Collect(fx, template.ToLink()).Select(r => r.FormKey).Should().Equal(new[] { hp.FormKey },
            "the head part behind the template is found; the template's package is not a root field, and " +
            "the template's own record is never collected");
    }

    [Fact]
    public void IncludeAsNew_ATemplateNpc_IsNeverCopiedOrBridged_ButWhatIsBehindItIsCopied()
    {
        var fx = Build();
        var (template, _, _) = TemplateWithHeadPartAndPackage(fx, modCarriesTemplate: true);

        Duplicate(fx, template.ToLink());

        fx.OutputMod.Npcs.Should().BeEmpty("no NPC is copied: a copy has no face");
        fx.OutputMod.HeadParts.Should().ContainSingle().Which.EditorID.Should().StartWith("ModTemplateHead");
        fx.OutputMod.Packages.Should().BeEmpty("the template's package is not a root field");
    }

    [Fact]
    public void Include_ALeveledListTemplate_TheActorsInItAreWalkedThrough_NotCollected()
    {
        var fx = Build();
        var hp = NewHeadPart(fx.BaseMod, "BanditHead");
        var bandit = fx.BaseMod.Npcs.AddNew();
        bandit.EditorID = "Bandit";
        bandit.HeadParts.Add(hp.FormKey);
        var list = fx.BaseMod.LeveledNpcs.AddNew();
        list.EditorID = "BanditList";
        list.Entries = new ExtendedList<LeveledNpcEntry>
        {
            new LeveledNpcEntry
            {
                Data = new LeveledNpcEntryData { Reference = bandit.ToLink<INpcSpawnGetter>(), Level = 1, Count = 1 },
            },
        };
        fx.AppearanceMod.Npcs.GetOrAddAsOverride(bandit).EditorID = "ModBandit";
        fx.AppearanceMod.HeadParts.GetOrAddAsOverride(hp).EditorID = "ModBanditHead";

        Collect(fx, list.ToLink()).Select(r => r.FormKey).Should().Equal(new[] { hp.FormKey });
    }

    // ── The ceiling (the user's ruling D-c) ───────────────────────────────────────────────

    [Fact]
    public void TheCeiling_Is50000RecordsPerNpc()
    {
        RecordHandler.DefaultOverrideSearchCeiling.Should().Be(50_000);
    }

    [Fact]
    public void TheCeiling_StopsTheSearch_AndTheReportSaysSo()
    {
        var fx = Build();
        var lists = Enumerable.Range(0, 20).Select(_ => fx.BaseMod.FormLists.AddNew()).ToList();
        for (int i = 0; i < lists.Count - 1; i++) lists[i].Items.Add(lists[i + 1]);
        foreach (var l in lists) fx.AppearanceMod.FormLists.GetOrAddAsOverride(l);
        fx.Handler.OverrideSearchCeiling = 5;

        var collected = Collect(fx, lists[0].ToLink());

        collected.Should().HaveCount(5);
        fx.Handler.LastOverrideSearch.StoppedAtCeiling.Should().BeTrue();
        fx.Handler.LastOverrideSearch.RecordsOpened.Should().Be(5);
    }

    [Fact]
    public void BelowTheCeiling_TheReportCountsTheRecordsOpened()
    {
        var fx = Build();
        var (outfit, _, _) = ThreeLinkChain(fx);

        Collect(fx, outfit.ToLink());

        fx.Handler.LastOverrideSearch.StoppedAtCeiling.Should().BeFalse();
        fx.Handler.LastOverrideSearch.RecordsOpened.Should().Be(3, "the outfit, the armor and the armature");
    }

    // ── Every link of a record is acted on (N13) ──────────────────────────────────────────

    [Fact]
    public void IncludeAsNew_ALinkThatAlreadyHasACopy_DoesNotStopTheWalkOfTheRecordsLaterLinks()
    {
        // The load order's outfit holds two armors. The FIRST already has a copy (as an earlier NPC
        // of the batch would have left it); the mod overrides the SECOND.
        var fx = Build();
        var alreadyCopied = NewArmor(fx.BaseMod, "AlreadyCopied");
        var overridden = NewArmor(fx.BaseMod, "OverriddenLater");
        var outfit = NewOutfit(fx.BaseMod, "TwoArmorOutfit", alreadyCopied, overridden);
        fx.AppearanceMod.Armors.GetOrAddAsOverride(overridden).EditorID = "ModOverriddenLater";

        var earlierCopy = fx.OutputMod.Armors.AddNew();
        earlierCopy.EditorID = "EarlierCopy";
        fx.Handler.SeedDuplicateMapping(alreadyCopied.FormKey, earlierCopy.FormKey);

        Duplicate(fx, outfit.ToLink());

        var copy = fx.OutputMod.Armors.Should().ContainSingle(a => a.EditorID!.StartsWith("ModOverriddenLater"),
            "the walk must visit the link after the one that already had a copy").Subject;
        var outfitCopy = fx.OutputMod.Outfits.Should().ContainSingle().Subject;
        outfitCopy.Items!.Select(l => l.FormKey).Should().Equal(new[] { earlierCopy.FormKey, copy.FormKey },
            "the bridged outfit points at the earlier copy and at the new one");
    }

    [Fact]
    public void IncludeAsNew_AnArmatureNamingACopiedRace_IsNotBridgedOnItsAccount()
    {
        // The mod edits the race (as High Poly NPC Overhaul edits every playable race's hair colors);
        // the NPC's load-order outfit holds an armor whose armature names that race as the one it is
        // made for. The race is copied (it is a root), but the armature, its armor and the outfit
        // are not bridged for it: the race it is for does not change how the piece looks.
        var fx = Build();
        var race = fx.BaseMod.Races.AddNew();
        race.EditorID = "NordRace";
        fx.AppearanceMod.Races.GetOrAddAsOverride(race).EditorID = "ModNordRace";
        var armature = NewArmature(fx.BaseMod, "BaseArmature");
        armature.Race.SetTo(race);
        var armor = NewArmor(fx.BaseMod, "BaseArmor", armature);
        var outfit = NewOutfit(fx.BaseMod, "BaseOutfit", armor);

        Duplicate(fx, race.ToLink(), outfit.ToLink());

        fx.OutputMod.Races.Should().ContainSingle().Which.EditorID.Should().StartWith("ModNordRace");
        fx.OutputMod.ArmorAddons.Should().BeEmpty();
        fx.OutputMod.Armors.Should().BeEmpty();
        fx.OutputMod.Outfits.Should().BeEmpty();
    }

    // ── A record of the mod's own that the walk bridges (arm A2, UBE's custom races) ─────────

    /// <summary>
    /// Base.esm: a head part whose valid-races list is a form list. The mod overrides the head part
    /// and the form list, and adds its OWN race to the list (a record of Appearance.esp, which is not
    /// in the load order). The race's skin is an armor the mod also overrides, so the walk copies the
    /// skin and bridges the race. As in arm A2 (UBE_AllRace.esp, 00UBE_CustomRace01), the race's armor
    /// race is null, or (<paramref name="armorRaceIsItself"/>) names the race itself.
    /// </summary>
    private static Race ModsOwnRaceBehindAFormList(Fixture fx, bool armorRaceIsItself, out HeadPart headPart)
    {
        var skin = NewArmor(fx.BaseMod, "BaseSkin");
        var formList = fx.BaseMod.FormLists.AddNew();
        formList.EditorID = "HeadPartsAllRaces";
        headPart = NewHeadPart(fx.BaseMod, "Hair");
        headPart.ValidRaces.SetTo(formList);

        var customRace = fx.AppearanceMod.Races.AddNew();
        customRace.EditorID = "CustomRace01";
        customRace.Skin.SetTo(skin);
        if (armorRaceIsItself) customRace.ArmorRace.SetTo(customRace);

        fx.AppearanceMod.Armors.GetOrAddAsOverride(skin).EditorID = "ModSkin";
        fx.AppearanceMod.HeadParts.GetOrAddAsOverride(headPart).EditorID = "ModHair";
        fx.AppearanceMod.FormLists.GetOrAddAsOverride(formList).Items.Add(customRace);
        return customRace;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncludeAsNew_ABridgedRecordOfTheModsOwn_EndsWithEveryLinkInsideTheOutputOrTheLoadOrder(
        bool armorRaceIsItself)
    {
        var fx = Build();
        var customRace = ModsOwnRaceBehindAFormList(fx, armorRaceIsItself, out var headPart);

        Duplicate(fx, headPart.ToLink());

        // The trace for arm A2: after the walk's own remap the copy's armor race is still inside the
        // output (null, or the copy itself). The link to the original is written by the pass below.
        var raceCopy = fx.OutputMod.Races.Should().ContainSingle("the mod's race is brought along").Subject;
        (raceCopy.ArmorRace.IsNull || raceCopy.ArmorRace.FormKey == raceCopy.FormKey).Should().BeTrue(
            "RemapLinks has already pointed a self-link at the copy");

        // The pass that runs before the save for every Include As New race copy.
        fx.Handler.KeepPrivateRaceCopiesWearable(fx.OutputMod);

        var dangling = fx.OutputMod.EnumerateMajorRecords()
            .SelectMany(r => r.EnumerateFormLinks().Select(l => (Record: r, Link: l)))
            .Where(x => !x.Link.IsNull && x.Link.FormKey.ModKey != OutputKey && x.Link.FormKey.ModKey != BaseKey)
            .Select(x => $"{x.Record.Registration.Name} {x.Record.EditorID} -> {x.Link.FormKey}")
            .ToList();
        dangling.Should().BeEmpty("Appearance.esp is not in the load order; nothing may point into it");

        if (armorRaceIsItself)
        {
            raceCopy.ArmorRace.FormKey.Should().Be(raceCopy.FormKey, "a race that names itself names its copy");
        }
        else
        {
            raceCopy.ArmorRace.IsNull.Should().BeTrue("the mod's race had no armor race and its copy has none");
        }
        customRace.FormKey.ModKey.Should().Be(ModKeyEsp);
    }
}
