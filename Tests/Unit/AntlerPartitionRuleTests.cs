using FluentAssertions;
using NPC_Plugin_Chooser_2.BackEnd;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// <see cref="AntlerPartitionRule"/>: the dismember partition a converted antler is baked with.
/// Cases taken from the corpus probe of 2026-11-29 (see the rule's remarks).
/// </summary>
public class AntlerPartitionRuleTests
{
    private const uint Hair = 1u << (31 - 30);
    private const uint Circlet = 1u << (42 - 30);
    private const uint Head = 1u;

    [Fact]
    public void CircletArmaWithItsOwnPartition_KeepsIt() =>
        // FoxGlove_Antlers: Circlet ArmorAddon, shapes partitioned 42.
        AntlerPartitionRule.Choose(new ushort[] { 42 }, Circlet).Should().Be(42);

    [Fact]
    public void CutVariant_MapsToItsSlot() =>
        // Vigilant minotaur horns: Circlet ArmorAddon, shapes partitioned 142.
        AntlerPartitionRule.Choose(new ushort[] { 142 }, Circlet).Should().Be(42);

    [Fact]
    public void HairArma_KeepsHair() =>
        // DAc0da wood wraith horn: Hair ArmorAddon, shapes partitioned 31.
        AntlerPartitionRule.Choose(new ushort[] { 31 }, Hair).Should().Be(31);

    [Fact]
    public void UnpartitionedMesh_FollowsTheArmaSlot()
    {
        // Glenmoril horn: no BSDismember at all.
        AntlerPartitionRule.Choose(System.Array.Empty<ushort>(), Circlet).Should().Be(42);
        AntlerPartitionRule.Choose(System.Array.Empty<ushort>(), Hair).Should().Be(31);
        AntlerPartitionRule.Choose(System.Array.Empty<ushort>(), 0).Should().Be(42);
    }

    [Fact]
    public void PartitionTheArmaDoesNotClaim_IsIgnored() =>
        // A stray body partition (32) in a Circlet antler mesh is not one of its slots.
        AntlerPartitionRule.Choose(new ushort[] { 32 }, Circlet).Should().Be(42);

    [Fact]
    public void HatOnHairAndCirclet_MovesTheAntlerToTheHead() =>
        // Dervenin: ClothesFarmHat02 claims Hair and Circlet; Children of the Green bakes 30.
        AntlerPartitionRule.Choose(new ushort[] { 42 }, Circlet, Hair | Circlet).Should().Be(30);

    [Fact]
    public void HatOnCircletOnly_MovesTheAntlerToHair() =>
        AntlerPartitionRule.Choose(new ushort[] { 42 }, Circlet, Circlet).Should().Be(31);

    [Fact]
    public void EverySlotTaken_KeepsTheFirstChoice() =>
        AntlerPartitionRule.Choose(new ushort[] { 42 }, Circlet, Head | Hair | Circlet).Should().Be(42);
}
