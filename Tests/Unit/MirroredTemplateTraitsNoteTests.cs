using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// The note the verbose "Templated NPCs" list adds to an NPC whose own race, sex or voice differs
/// from its template's (bench item N11, owner's ruling 2026-11-27: "reword it"). It is
/// information: once the entry stops the NPC taking its traits from the template, the NPC's own
/// values are in force. The note must say which ones, and must not read as a defect.
/// </summary>
public class MirroredTemplateTraitsNoteTests
{
    private static readonly ModKey Mod = ModKey.FromNameAndExtension("NoteTest.esp");
    private static readonly FormKey NordRace = FormKey.Factory("013746:Skyrim.esm");
    private static readonly FormKey ImperialRace = FormKey.Factory("013744:Skyrim.esm");
    private static readonly FormKey MaleVoice = FormKey.Factory("013AD2:Skyrim.esm");
    private static readonly FormKey FemaleVoice = FormKey.Factory("013ADD:Skyrim.esm");

    private static Npc NewNpc(uint id, FormKey race, bool female, FormKey voice)
    {
        var npc = new Npc(new FormKey(Mod, id), SkyrimRelease.SkyrimSE);
        npc.Race.SetTo(race);
        npc.Voice.SetTo(voice);
        if (female) npc.Configuration.Flags |= NpcConfiguration.Flag.Female;
        return npc;
    }

    [Fact]
    public void SameTraits_NoNote()
    {
        var template = NewNpc(0x800, NordRace, false, MaleVoice);
        var npc = NewNpc(0x801, NordRace, false, MaleVoice);
        Patcher.DescribeOwnTraitsInForce(npc, template).Should().BeEmpty();
        Patcher.DescribeOwnTraitsInForce(npc, null).Should().BeEmpty("without the template record nothing is compared");
    }

    [Fact]
    public void OneTraitDiffers_SaysWhichOwnValueIsInForce()
    {
        var template = NewNpc(0x800, NordRace, false, MaleVoice);
        var npc = NewNpc(0x801, NordRace, false, FemaleVoice);
        Patcher.DescribeOwnTraitsInForce(npc, template)
            .Should().Be(" [uses its own voice, which differs from the template's]");
    }

    [Fact]
    public void SeveralTraitsDiffer_ListsThemInOrder()
    {
        var template = NewNpc(0x800, NordRace, false, MaleVoice);
        var npc = NewNpc(0x801, ImperialRace, false, FemaleVoice);
        Patcher.DescribeOwnTraitsInForce(npc, template)
            .Should().Be(" [uses its own race and voice, which differ from the template's]");

        var all = NewNpc(0x802, ImperialRace, true, FemaleVoice);
        Patcher.DescribeOwnTraitsInForce(all, template)
            .Should().Be(" [uses its own race, sex and voice, which differ from the template's]");
    }

    [Fact]
    public void Note_DoesNotReadAsADefect()
    {
        var template = NewNpc(0x800, NordRace, false, MaleVoice);
        var npc = NewNpc(0x801, ImperialRace, true, FemaleVoice);
        var note = Patcher.DescribeOwnTraitsInForce(npc, template);
        note.Should().NotContain("record's race, sex or voice differs",
            "the old wording read as a mismatch to be fixed");
        note.Should().StartWith(" [uses its own ");
    }
}
