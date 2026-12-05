using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// <see cref="OverrideNeedDetector"/>: which appearance mods need their non-NPC overrides carried into
/// the output. Each race case mirrors an arm of the in-game race perturbation run of 2026-11-28
/// (bench-fixtures\RacePerturb\README.md; arm ids in the test names), each armature case the ArmaRace
/// fixture (verified in game 2026-11-24).
///
/// Pure: <c>Base.esm</c> plays the live load order (the resolvers read only it), <c>App.esp</c> is the
/// appearance mod that overrides Base's records.
/// </summary>
public class OverrideNeedDetectorTests
{
    private readonly SkyrimMod _base = MutagenFixtures.NewMod("Base.esm");
    private readonly SkyrimMod _app = MutagenFixtures.NewMod("App.esp");

    private OverrideNeedDetector.LiveResolvers Live() => new()
    {
        Race = fk => _base.Races.FirstOrDefault(r => r.FormKey == fk),
        HeadPart = fk => _base.HeadParts.FirstOrDefault(r => r.FormKey == fk),
        Armor = fk => _base.Armors.FirstOrDefault(r => r.FormKey == fk),
        ArmorAddon = fk => _base.ArmorAddons.FirstOrDefault(r => r.FormKey == fk),
        Outfit = fk => _base.Outfits.FirstOrDefault(r => r.FormKey == fk),
    };

    private List<OverrideNeedFinding> Scan() => OverrideNeedDetector.Scan(new[] { _app }, Live());

    private HeadPart Part(string edid, HeadPart.TypeEnum type, HeadPart.Flag flags = HeadPart.Flag.Male | HeadPart.Flag.Playable,
        SkyrimMod? mod = null)
    {
        var hp = MutagenFixtures.NewHeadPart(mod ?? _base, edid, type);
        hp.Flags = flags;
        return hp;
    }

    private static void SetMaleDefaults(Race race, params IHeadPartGetter[] parts)
    {
        var hd = new HeadData();
        for (int i = 0; i < parts.Length; i++)
        {
            var r = new HeadPartReference { Number = i };
            r.Head.SetTo(parts[i].FormKey);
            hd.HeadParts.Add(r);
        }
        race.HeadData = new GenderedItem<HeadData?>(hd, null);
    }

    /// <summary>A FaceGen race in Base with a male default head, and an App NPC on it.</summary>
    private (Race BaseRace, HeadPart Head, Npc Npc) Setup()
    {
        var head = Part("MaleHeadNord", HeadPart.TypeEnum.Face);
        var race = MutagenFixtures.NewRace(_base, "NordRace");
        race.Flags = Race.Flag.Playable | Race.Flag.FaceGenHead;
        SetMaleDefaults(race, head);
        var npc = MutagenFixtures.NewNpc(_app, "Christer", "Christer", race: race);
        return (race, head, npc);
    }

    private Race OverrideRace(Race baseRace) => _app.Races.GetOrAddAsOverride(baseRace);

    [Fact]
    public void P04_LiveDefaultHeadDiffersFromTheModsRace_IsADarkFaceFinding()
    {
        var (race, _, _) = Setup();
        var modHead = Part("MaleHeadNordHPH", HeadPart.TypeEnum.Face);   // the mod's race uses its own head
        SetMaleDefaults(OverrideRace(race), modHead);

        var f = Scan().Should().ContainSingle().Subject;
        f.Kind.Should().Be(OverrideNeedKind.RaceHeadDefaults);
        f.RecordFormKey.Should().Be(race.FormKey);
        f.Detail.Should().Contain("MaleHeadNord").And.Contain("MaleHeadNordHPH");
    }

    [Fact]
    public void ModDoesNotOverrideTheRace_NoFinding()
    {
        Setup();   // the race lives only in Base: Include could not change anything
        Scan().Should().BeEmpty();
    }

    [Fact]
    public void P08_DefaultForASlotTheNpcFillsItself_DoesNotCount()
    {
        var (race, head, npc) = Setup();
        var ownEyes = Part("MaleEyesDarkBlue", HeadPart.TypeEnum.Eyes);
        npc.HeadParts.Add(ownEyes.FormKey.ToLink<IHeadPartGetter>());
        var liveEyes = Part("MaleEyesLightBlue", HeadPart.TypeEnum.Eyes);
        var modEyes = Part("MaleEyesBrown", HeadPart.TypeEnum.Eyes);
        SetMaleDefaults(race, head, liveEyes);
        SetMaleDefaults(OverrideRace(race), head, modEyes);

        Scan().Should().BeEmpty();
    }

    /// <summary>Sa'chil - Chooey's Choice (in game 2026-11-29): the NPC's own head and eyes live in the mod's
    /// resource-only plugin. Those parts must still fill their slots, so only the mouth default counts.</summary>
    [Fact]
    public void NpcPartsFromAResourceOnlyPlugin_FillTheirSlots()
    {
        var (race, head, npc) = Setup();
        var resource = MutagenFixtures.NewMod("AppRequirements.esp");
        npc.HeadParts.Add(Part("CCMaleHead", HeadPart.TypeEnum.Face, mod: resource).FormKey.ToLink<IHeadPartGetter>());
        npc.HeadParts.Add(Part("CCMaleEyes", HeadPart.TypeEnum.Eyes, mod: resource).FormKey.ToLink<IHeadPartGetter>());
        var liveEyes = Part("KhajiitEyes", HeadPart.TypeEnum.Eyes);
        var liveMouth = Part("KhajiitMouth", HeadPart.TypeEnum.Misc);
        SetMaleDefaults(race, head, liveEyes, liveMouth);
        var modHead = Part("MaleHeadBreton", HeadPart.TypeEnum.Face);
        var modEyes = Part("MaleEyesBrown", HeadPart.TypeEnum.Eyes);
        var modMouth = Part("MaleMouthHumanoidDefault", HeadPart.TypeEnum.Misc);
        SetMaleDefaults(OverrideRace(race), modHead, modEyes, modMouth);

        var withResource = OverrideNeedDetector.Scan(new[] { _app }, Live(), new[] { resource });
        var f = withResource.Should().ContainSingle().Subject;
        f.Kind.Should().Be(OverrideNeedKind.RaceHeadDefaults);
        f.Detail.Should().Contain("KhajiitMouth").And.NotContain("KhajiitEyes").And.NotContain("MaleHeadNord");

        // Without the resource plugin the NPC's parts do not resolve, every slot looks empty and the
        // head and eyes defaults are wrongly listed too (what the popup showed before this fix).
        Scan().Should().ContainSingle().Which.Detail.Should().Contain("KhajiitEyes");
    }

    /// <summary>A patch for RS Children (in the app 2026-12-05): the patch's NPCs were baked against the child
    /// races that RSkyrimChildren.esm overrides, and the patch entry lists that master as resource-only. The
    /// Include search reads it, so its race overrides are the mod's; its own NPCs belong to its own entry.</summary>
    [Fact]
    public void RaceOverriddenInAResourceOnlyMaster_FlagsThePatchsNpcsOnly()
    {
        var (race, _, npc) = Setup();
        var master = MutagenFixtures.NewMod("RSkyrimChildren.esm");
        SetMaleDefaults(master.Races.GetOrAddAsOverride(race), Part("RSMaleHeadChild", HeadPart.TypeEnum.Face));
        MutagenFixtures.NewNpc(master, "MasterKid", "MasterKid", race: race);   // the master's own NPC

        var f = OverrideNeedDetector.Scan(new[] { _app }, Live(), new[] { master }).Should().ContainSingle().Subject;
        f.Kind.Should().Be(OverrideNeedKind.RaceHeadDefaults);
        f.NpcFormKey.Should().Be(npc.FormKey);
        f.Detail.Should().Contain("MaleHeadNord").And.Contain("RSMaleHeadChild");

        Scan().Should().BeEmpty();   // without the master the patch looks like it edits nothing
    }

    [Fact]
    public void PatchsOwnRaceOverride_WinsOverTheResourceOnlyMasters()
    {
        var (race, head, _) = Setup();
        var master = MutagenFixtures.NewMod("RSkyrimChildren.esm");
        SetMaleDefaults(master.Races.GetOrAddAsOverride(race), Part("RSMaleHeadChild", HeadPart.TypeEnum.Face));
        SetMaleDefaults(OverrideRace(race), head);   // the patch puts the live default back

        OverrideNeedDetector.Scan(new[] { _app }, Live(), new[] { master }).Should().BeEmpty();
    }

    [Fact]
    public void P06_LiveRaceDropsADefault_IsTolerated()
    {
        var (race, head, _) = Setup();
        var mouth = Part("MaleMouthHumanoidDefault", HeadPart.TypeEnum.Misc);
        SetMaleDefaults(OverrideRace(race), head, mouth);    // the bake has a mouth the live race does not ask for

        Scan().Should().BeEmpty();
    }

    [Fact]
    public void LiveRaceAddsAMiscDefault_CountsEvenWhenTheNpcHasAMiscPart()
    {
        var (race, head, npc) = Setup();
        npc.HeadParts.Add(Part("HairLineOwn", HeadPart.TypeEnum.Misc).FormKey.ToLink<IHeadPartGetter>());
        var mouth = Part("MaleMouthHumanoidDefault", HeadPart.TypeEnum.Misc);
        SetMaleDefaults(race, head, mouth);
        SetMaleDefaults(OverrideRace(race), head);

        Scan().Should().ContainSingle().Which.Kind.Should().Be(OverrideNeedKind.RaceHeadDefaults);
    }

    [Fact]
    public void P07_WrongSexDefault_DoesNotCount()
    {
        var (race, head, _) = Setup();
        var femaleMouth = Part("FemaleMouthOrc", HeadPart.TypeEnum.Misc, HeadPart.Flag.Female);
        SetMaleDefaults(race, head, femaleMouth);
        SetMaleDefaults(OverrideRace(race), head);

        Scan().Should().BeEmpty();
    }

    [Fact]
    public void SameEditorIdUnderAnotherFormKey_IsTheSamePart()
    {
        var (race, _, _) = Setup();
        var copy = Part("MaleHeadNord", HeadPart.TypeEnum.Face, mod: _app);   // the engine matches by name
        SetMaleDefaults(OverrideRace(race), copy);

        Scan().Should().BeEmpty();
    }

    [Fact]
    public void ModelessDefault_DoesNotCount()
    {
        var (race, head, _) = Setup();
        var placeholder = MutagenFixtures.NewHeadPart(_base, "NoScar", HeadPart.TypeEnum.Scars, modeless: true);
        placeholder.Flags = HeadPart.Flag.Male;
        SetMaleDefaults(race, head, placeholder);
        SetMaleDefaults(OverrideRace(race), head);

        Scan().Should().BeEmpty();
    }

    [Fact]
    public void P02_OverlayHeadPartListRace_DefaultsDoNotParticipate()
    {
        var (race, _, _) = Setup();
        race.Flags |= Race.Flag.OverlayHeadPartList;
        var over = OverrideRace(race);
        SetMaleDefaults(over, Part("MaleHeadVampire", HeadPart.TypeEnum.Face));

        Scan().Should().BeEmpty();
    }

    [Fact]
    public void P01_LiveRaceLacksFaceGenHead_IsAMissingHeadFinding()
    {
        var (race, _, _) = Setup();
        race.Flags &= ~Race.Flag.FaceGenHead;
        OverrideRace(race).Flags |= Race.Flag.FaceGenHead;

        Scan().Should().ContainSingle().Which.Kind.Should().Be(OverrideNeedKind.RaceFaceGenHeadFlag);
    }

    [Fact]
    public void P10_TintOnlyRaceEdit_NoFinding()
    {
        var (race, _, _) = Setup();
        var over = OverrideRace(race);
        over.HeadData!.Male!.TintMasks.Add(new TintAssets { Index = 201 });
        over.FacegenMainClamp = 1;

        Scan().Should().BeEmpty();
    }

    [Fact]
    public void TraitsTemplatedNpc_IsSkipped()
    {
        var (race, _, npc) = Setup();
        npc.Configuration.TemplateFlags |= NpcConfiguration.TemplateFlag.Traits;
        npc.Template.SetTo(MutagenFixtures.NewNpc(_base, "Template", race: race).FormKey);
        SetMaleDefaults(OverrideRace(race), Part("MaleHeadOther", HeadPart.TypeEnum.Face));

        Scan().Should().BeEmpty();
    }

    // ---- armatures (ArmaRace fixture) -------------------------------------------------------

    /// <summary>A Base helmet whose only armature names Nord, in a Base outfit; an App NPC on an
    /// App-defined clone race (ArmorRace = DefaultRace, so Nord-only armatures miss it).</summary>
    private (Race Nord, Race Clone, ArmorAddon Arma, Armor Helmet, Npc Npc) ArmaSetup()
    {
        var nord = MutagenFixtures.NewRace(_base, "NordRace");
        var defaultRace = MutagenFixtures.NewRace(_base, "DefaultRace");
        var arma = _base.ArmorAddons.AddNew();
        arma.EditorID = "HelmetAA_NordOnly";
        arma.Race.SetTo(nord);
        var helmet = _base.Armors.AddNew();
        helmet.EditorID = "N2B_IronHelmet";
        helmet.Armature.Add(arma.FormKey.ToLink<IArmorAddonGetter>());
        var outfit = _base.Outfits.AddNew();
        outfit.Items = new Noggog.ExtendedList<IFormLinkGetter<IOutfitTargetGetter>> { helmet.FormKey.ToLink<IOutfitTargetGetter>() };

        var clone = MutagenFixtures.NewRace(_app, "N2B_NordCloneRace");
        clone.ArmorRace.SetTo(defaultRace.FormKey);
        var npc = MutagenFixtures.NewNpc(_app, "Christer", "Christer", race: clone);
        npc.DefaultOutfit.SetTo(outfit);
        return (nord, clone, arma, helmet, npc);
    }

    [Fact]
    public void ArmatureOverrideAddsTheNpcsRace_PieceVanishesWithoutIt()
    {
        var (_, clone, arma, helmet, _) = ArmaSetup();
        var over = _app.ArmorAddons.GetOrAddAsOverride(arma);
        over.AdditionalRaces.Add(clone.FormKey.ToLink<IRaceGetter>());

        var f = Scan().Should().ContainSingle().Subject;
        f.Kind.Should().Be(OverrideNeedKind.ArmatureRace);
        f.RecordFormKey.Should().Be(helmet.FormKey);
    }

    [Fact]
    public void PieceThatNeverFitsTheRace_IsNotTheModsOverrideProblem()
    {
        ArmaSetup();   // no App override: the helmet misses the clone race in both views
        Scan().Should().BeEmpty();
    }

    [Fact]
    public void ArmatureOverrideThatTheLiveRecordAlreadyAllows_NoFinding()
    {
        var (_, clone, arma, _, _) = ArmaSetup();
        arma.AdditionalRaces.Add(clone.FormKey.ToLink<IRaceGetter>());      // live already fits
        _app.ArmorAddons.GetOrAddAsOverride(arma).EditorID = "Tweaked";

        Scan().Should().BeEmpty();
    }

    [Fact]
    public void Signature_IsOrderIndependent()
    {
        var a = new OverrideNeedFinding { Kind = OverrideNeedKind.RaceHeadDefaults, NpcFormKey = MutagenFixtures.Fk("000801:App.esp"), RecordFormKey = MutagenFixtures.Fk("000800:Base.esm") };
        var b = new OverrideNeedFinding { Kind = OverrideNeedKind.ArmatureRace, NpcFormKey = MutagenFixtures.Fk("000802:App.esp"), RecordFormKey = MutagenFixtures.Fk("000803:Base.esm") };

        OverrideNeedDetector.Signature(new[] { a, b }).Should().Be(OverrideNeedDetector.Signature(new[] { b, a }));
        OverrideNeedDetector.Signature(new[] { a }).Should().NotBe(OverrideNeedDetector.Signature(new[] { a, b }));
    }
}
