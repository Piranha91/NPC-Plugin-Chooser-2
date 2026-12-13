using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Order;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// SPID and SkyPatcher form keys come from the plugin header (light plugins use 12-bit IDs),
/// without the untyped lookup that indexes every record.
/// </summary>
public class OutfitFilterFormKeyTests
{
    private readonly OutfitDisplayResolver _resolver;
    private readonly SkyrimMod _light = MutagenFixtures.NewMod("Light.esp");
    private readonly SkyrimMod _full = MutagenFixtures.NewMod("Full.esp");

    public OutfitFilterFormKeyTests()
    {
        _light.ModHeader.Flags |= SkyrimModHeader.HeaderFlag.Small;
        var lo = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
        lo.Add(new ModListing<ISkyrimModGetter>(_light, enabled: true));
        lo.Add(new ModListing<ISkyrimModGetter>(_full, enabled: true));
        var env = new EnvironmentStateProvider(null);
        env.UseInMemoryLoadOrderForTest(lo);
        _resolver = new OutfitDisplayResolver(new Settings(), env, null!);
    }

    private FormKey? Key(string plugin, uint localId) =>
        Reflect.Invoke<FormKey?>(_resolver, "ResolveModLocalId", plugin, localId);

    [Fact]
    public void LightPlugin_UsesTheTwelveBitId()
    {
        Key("Light.esp", 0x00A801).Should().Be(new FormKey(_light.ModKey, 0x801));
    }

    [Fact]
    public void FullPlugin_UsesTheWholeLocalId()
    {
        Key("Full.esp", 0x00A801).Should().Be(new FormKey(_full.ModKey, 0x00A801));
    }

    [Fact]
    public void PluginNotInTheLoadOrder_ResolvesToNothing()
    {
        Key("Missing.esp", 0x801).Should().BeNull();
    }

    [Fact]
    public void FormOfAnUnsupportedType_IsMarkedUnsupported_AndAMissingPluginIsNot()
    {
        var unsupported = Reflect.Invoke<ResolvedFilterForm>(_resolver, "ClassifyForm", new FormKey(_full.ModKey, 0x123456), 0);
        unsupported!.Type.Should().Be(SpidFilterFormType.Unsupported);
        Reflect.Invoke<ResolvedFilterForm>(_resolver, "ClassifyForm", new FormKey(ModKey.FromFileName("Missing.esp"), 0x801), 0)
            .Should().BeNull();
    }
}
