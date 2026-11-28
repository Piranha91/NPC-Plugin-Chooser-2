using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// The decisions behind item N15's three pieces of UI, free of WPF: (a) the "are you sure" when
/// Include Outfit is turned on for an NPC with a runtime-distributed outfit, (b) the selected
/// mugshot's hatched border, (c) the pre-run window's grouping and buttons.
/// </summary>
public class RuntimeOutfitWigUiRulesTests
{
    private static readonly FormKey Auri = MutagenFixtures.Fk("000D62:018Auri.esp");
    private static readonly FormKey Lydia = MutagenFixtures.Fk("0A2C94:Skyrim.esm");
    private static readonly FormKey Wig = MutagenFixtures.Fk("08C10B:018Auri.esp");
    private static readonly FormKey Druid = MutagenFixtures.Fk("000801:DX Druid Auri.esp");

    internal static RuntimeOutfitWigRisk AuriRisk(bool lossPredicted = true, FormKey? npc = null) => new(
        npc ?? Auri, new[] { (Wig, "FoxGloveAuriWig") }, ForwardedByNpc2: false,
        "SPID: DX Druid Auri_DISTR.ini (line 3)", Druid, "DXDruidAuriOutfit", lossPredicted);

    // ------------------------------------------------------------------------------------------
    // (a) Include Outfit
    // ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false, null, OutfitOverride.Yes, true)]
    [InlineData(false, OutfitOverride.No, OutfitOverride.Yes, true)]
    [InlineData(true, OutfitOverride.No, OutfitOverride.UseModSetting, true)]
    [InlineData(true, null, OutfitOverride.Yes, false)]          // already on through the mod
    [InlineData(false, null, OutfitOverride.UseModSetting, false)]
    [InlineData(false, OutfitOverride.Yes, OutfitOverride.No, false)]
    public void TurnsOn_OnlyWhenIncludeOutfitWasOffAndWillBeOn(bool modIncludes, OutfitOverride? before,
        OutfitOverride after, bool expected)
    {
        IncludeOutfitRuntimeCheck.TurnsOn(modIncludes, before, after).Should().Be(expected);
    }

    [Fact]
    public void Question_IsAskedOnlyWithARuntimeDistributor_AndNamesIt()
    {
        IncludeOutfitRuntimeCheck.BuildQuestion("Auri", RuntimeOutfitContest.None).Should().BeNull();

        var question = IncludeOutfitRuntimeCheck.BuildQuestion("Auri", new RuntimeOutfitContest
        {
            Spid = true, SpidDetail = "DX Druid Auri_DISTR.ini (line 3)",
        });
        question.Should().Be(
            "Auri gets its outfit at runtime from SPID (DX Druid Auri_DISTR.ini (line 3)). Such a file replaces " +
            "the whole outfit in game, so the outfit 'Include Outfit' carries over, together with any wig or " +
            "antlers in it, may never be worn.\n\nBefore each run NPC2 lists the NPCs whose wig would be lost this " +
            "way and offers to move it to the skin or convert it to head parts.\n\nInclude the outfit for this NPC anyway?");
    }

    // ------------------------------------------------------------------------------------------
    // (b) The mugshot border
    // ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, RuntimeOutfitWigChoice.KeepInOutfit, true)]
    [InlineData(true, RuntimeOutfitWigChoice.ForwardToSkin, false)]
    [InlineData(true, RuntimeOutfitWigChoice.ConvertToHeadParts, false)]
    [InlineData(false, null, false)]
    public void MugshotIsHatched_WhileTheRiskExistsAndIsNotAnsweredAway(bool risk, RuntimeOutfitWigChoice? stored, bool hatched)
    {
        NpcSelectionIndicatorRules.RuntimeOutfitWigRiskIsOpen(risk, stored).Should().Be(hatched);
    }

    [Fact]
    public void MugshotNote_NamesTheWigTheFileAndTheOutfit()
    {
        NpcSelectionIndicatorRules.RuntimeOutfitWigNoteText(AuriRisk(), null).Should().Be(
            "Outfit distributor: Wig 'FoxGloveAuriWig' is carried in the mod's outfit. SPID: DX Druid Auri_DISTR.ini " +
            "(line 3) gives outfit 'DXDruidAuriOutfit'. It replaces the NPC's whole outfit in game, so the wig " +
            "would be lost. NPC2 asks what to do before the next run.");
        NpcSelectionIndicatorRules.RuntimeOutfitWigNoteText(AuriRisk(lossPredicted: false), RuntimeOutfitWigChoice.KeepInOutfit)
            .Should().Contain("SPID currently leaves this NPC's outfit alone")
            .And.EndWith("You chose to keep the wig in the outfit for this NPC. Clear the remembered wig choices in " +
                         "Settings to choose again.");
    }

    // ------------------------------------------------------------------------------------------
    // (c) The window's grouping (the view model and its buttons: WigHeadgearConflictUiTests)
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void Grouping_PutsTheSameCaseTogether_LargestFirst()
    {
        var other = AuriRisk() with { Distributor = "SkyPatcher: OtherMod.ini (line 1)" };
        var grouping = RuntimeOutfitWigGrouping.From(new[]
        {
            new RuntimeOutfitWigCase(Auri, "Auri", "FoxGlove Auri", other),
            new RuntimeOutfitWigCase(Lydia, "Lydia", "Pride of Skyrim", AuriRisk(npc: Lydia)),
            new RuntimeOutfitWigCase(Wig, "Someone", "Pride of Skyrim", AuriRisk(npc: Wig)),
        });

        grouping.TotalsText.Should().Be("3 NPCs in 2 groups");
        grouping.Groups[0].CountText.Should().Be("2 NPCs");
        grouping.Groups[0].Description.Should().StartWith("Wig 'FoxGloveAuriWig' is carried in the mod's outfit. SPID: ");
        grouping.Groups[1].Description.Should().Contain("SkyPatcher: OtherMod.ini (line 1) gives outfit");
        grouping.Rows.Should().HaveCount(5);
        grouping.NpcFormKeys.Should().Equal(Auri, Lydia, Wig);
    }
}
