using System.Collections.Generic;
using FluentAssertions;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

/// <summary>
/// <c>NpcMeshResolver.PopulateTxstSlots</c>: which renderer (NIF-order) slot each TextureSet
/// field ends up in. Field values below are the ones Skyrim.esm and Dawnguard.esm author.
/// </summary>
public class NpcMeshResolverTextureSlotTests
{
    private static Dictionary<int, string> Slots(TextureSet txst)
    {
        var slots = new Dictionary<int, string>();
        Reflect.InvokeStatic<NpcMeshResolver, object>("PopulateTxstSlots", txst, slots);
        return slots;
    }

    private static TextureSet NewTxst() => MutagenFixtures.NewMod("Skins").TextureSets.AddNew();

    [Fact]
    public void BodySkin_SubsurfaceMapGoesToTheSkinSlot()
    {
        // SkinBodyFemaleKhajiit: the _sk map is in TX03, TX02 is empty.
        var txst = NewTxst();
        txst.Diffuse = @"Actors\Character\KhajiitFemale\FemaleBody.dds";
        txst.GlowOrDetailMap = @"Actors\Character\Female\FemaleBody_1_sk.dds";

        var slots = Slots(txst);

        slots[2].Should().BeEquivalentTo(@"textures\Actors\Character\Female\FemaleBody_1_sk.dds");
        slots.Should().NotContainKey(3);
    }

    [Fact]
    public void HeadSkin_KeepsSubsurfaceAndDetailMapsApart()
    {
        // SkinHeadFemaleArgonianOld: TX03 = _sk, TX04 = detail map.
        var txst = NewTxst();
        txst.GlowOrDetailMap = @"Actors\Character\Female\FemaleHead_sk.dds";
        txst.Height = @"Actors\Character\ArgonianFemale\ArgonianFemaleHeadOld.dds";

        var slots = Slots(txst);

        slots[2].Should().EndWith("FemaleHead_sk.dds");
        slots[3].Should().EndWith("ArgonianFemaleHeadOld.dds");
    }

    [Fact]
    public void EnvironmentMaskAndGlowMap_EachReachTheirOwnSlot()
    {
        // DLC1SeranaHumanEyes, the only TXST in the official plugins that fills both fields.
        var txst = NewTxst();
        txst.EnvironmentMaskOrSubsurfaceTint = @"Actors\Character\Eyes\EyeEnvironmentMask_M.dds";
        txst.GlowOrDetailMap = "black.dds";

        var slots = Slots(txst);

        slots[2].Should().BeEquivalentTo(@"textures\black.dds");
        slots[5].Should().EndWith("EyeEnvironmentMask_M.dds");
    }
}
