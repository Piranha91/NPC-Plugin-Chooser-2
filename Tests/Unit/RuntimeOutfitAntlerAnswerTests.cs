using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Mutagen.Bethesda;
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
/// The 3D preview's This NPC antler remedy (<see cref="RuntimeOutfitAntlerChoice"/>) on
/// <see cref="OutfitDisplayResolver"/>: when the stored answer changes the antler mode of one NPC.
/// Same seam as <see cref="RuntimeOutfitWigRiskTests"/>: an in-memory load order and a temp data
/// folder with a real SPID line. The case from the in-game check of 2026-11-30: Auri's FoxGlove
/// antlers are an item of her mod's outfit, and the SPID add-on "DX Druid Auri" gives her the
/// Druid outfit, which has none.
/// </summary>
public class RuntimeOutfitAntlerAnswerTests : IDisposable
{
    private const string PluginName = "AuriAntler.esp";
    private const string SpidIniName = "DX Druid Auri_DISTR.ini";

    private readonly TempDir _temp = new("outfitantleranswer");
    private readonly string _dataFolder;
    private readonly FormKey _npc;
    private readonly FormKey _druidOutfit;
    private readonly FormKey _druidOutfitWithAntlers;
    private readonly Settings _settings;
    private readonly OutfitDisplayResolver _resolver;
    private readonly ModSetting _mod;

    public RuntimeOutfitAntlerAnswerTests()
    {
        _dataFolder = Directory.CreateDirectory(Path.Combine(_temp.Path, "Data")).FullName;

        var mod = MutagenFixtures.NewMod(PluginName);
        var antlers = mod.Armors.AddNew();
        antlers.EditorID = "FoxGlove_Antlers";
        var dress = mod.Armors.AddNew();
        dress.EditorID = "AuriDress";
        var druid = mod.Armors.AddNew();
        druid.EditorID = "DruidCuirass";

        var ownOutfit = mod.Outfits.AddNew();
        ownOutfit.EditorID = "AuriOutfit";
        ownOutfit.Items = new Noggog.ExtendedList<IFormLinkGetter<IOutfitTargetGetter>>
        {
            antlers.FormKey.ToLink<IOutfitTargetGetter>(), dress.FormKey.ToLink<IOutfitTargetGetter>(),
        };
        var druidOutfit = mod.Outfits.AddNew();
        druidOutfit.EditorID = "DruidOutfit";
        druidOutfit.Items = new Noggog.ExtendedList<IFormLinkGetter<IOutfitTargetGetter>>
        {
            druid.FormKey.ToLink<IOutfitTargetGetter>(),
        };
        var druidWithAntlers = mod.Outfits.AddNew();
        druidWithAntlers.EditorID = "DruidOutfitWithAntlers";
        druidWithAntlers.Items = new Noggog.ExtendedList<IFormLinkGetter<IOutfitTargetGetter>>
        {
            druid.FormKey.ToLink<IOutfitTargetGetter>(), antlers.FormKey.ToLink<IOutfitTargetGetter>(),
        };

        var npc = MutagenFixtures.NewNpc(mod, "Auri");
        npc.DefaultOutfit.SetTo(ownOutfit);

        _npc = npc.FormKey;
        _druidOutfit = druidOutfit.FormKey;
        _druidOutfitWithAntlers = druidWithAntlers.FormKey;

        var lo = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
        lo.Add(new ModListing<ISkyrimModGetter>(mod, enabled: true));
        var env = new EnvironmentStateProvider(null);
        env.UseInMemoryLoadOrderForTest(lo);
        Reflect.SetField(env, "DataFolderPath", new Noggog.DirectoryPath(_dataFolder));

        _settings = new Settings
        {
            PatchingMode = PatchingMode.CreateAndPatch,
            DefaultAntlerHandlingMode = AntlerHandlingMode.None,
        };
        _mod = new ModSetting { DisplayName = "FoxGlove Auri", IncludeOutfits = true };
        _mod.DetectedAntlerArmors.Add(antlers.FormKey);
        _settings.ModSettings = new List<ModSetting> { _mod };
        _settings.SelectedAppearanceMods = new() { [_npc] = (_mod.DisplayName, _npc) };

        _resolver = new OutfitDisplayResolver(_settings, env, null!);
    }

    public void Dispose() => _temp.Dispose();

    private void InstallSpid(FormKey outfit)
    {
        var dll = Path.Combine(_dataFolder, OutfitDisplayResolver.SpidDllRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
        File.WriteAllText(dll, string.Empty);
        File.WriteAllText(Path.Combine(_dataFolder, SpidIniName),
            $"Outfit = 0x{outfit.ID:X}~{PluginName}|NONE|0x{_npc.ID:X}~{PluginName}");
        _resolver.InvalidateCaches();
    }

    private AntlerHandlingMode Mode() => _resolver.GetEffectiveAntlerModeForNpc(_npc, _npc, _mod);

    [Fact]
    public void TheDruidOutfit_DropsTheAntlers()
    {
        _resolver.FindRuntimeOutfitAntlerLoss(_npc, _npc, _mod).AnyDropped.Should().BeFalse("no SPID line yet");
        InstallSpid(_druidOutfit);
        _resolver.FindRuntimeOutfitAntlerLoss(_npc, _npc, _mod).AnyDropped.Should().BeTrue();
    }

    [Theory]
    [InlineData(RuntimeOutfitAntlerChoice.ConvertToHeadParts, AntlerHandlingMode.ConvertToHeadParts)]
    [InlineData(RuntimeOutfitAntlerChoice.ForwardToSkin, AntlerHandlingMode.ForwardToSkin)]
    [InlineData(RuntimeOutfitAntlerChoice.KeepInOutfit, AntlerHandlingMode.None)]
    public void AStoredAnswer_SetsThisNpcsMode_WhileTheLossExists(RuntimeOutfitAntlerChoice answer,
        AntlerHandlingMode expected)
    {
        InstallSpid(_druidOutfit);
        Mode().Should().Be(AntlerHandlingMode.None, "no answer stored yet");

        _settings.SetRuntimeOutfitAntlerChoice(_npc, answer);
        Mode().Should().Be(expected);
    }

    [Fact]
    public void WithoutTheLoss_TheAnswerIsIgnored()
    {
        _settings.SetRuntimeOutfitAntlerChoice(_npc, RuntimeOutfitAntlerChoice.ConvertToHeadParts);
        Mode().Should().Be(AntlerHandlingMode.None, "no SPID line replaces the outfit");

        InstallSpid(_druidOutfitWithAntlers);
        Mode().Should().Be(AntlerHandlingMode.None, "the distributed outfit carries the antlers itself");
        _resolver.GetAppliedRuntimeOutfitAntlerChoice(_npc, _npc, _mod).Should().BeNull();
    }

    [Fact]
    public void TheModsOwnMode_WinsOverTheAnswer()
    {
        InstallSpid(_druidOutfit);
        _settings.SetRuntimeOutfitAntlerChoice(_npc, RuntimeOutfitAntlerChoice.ConvertToHeadParts);
        _mod.ModAntlerHandlingMode = AntlerHandlingMode.ForwardToOutfit;
        Mode().Should().Be(AntlerHandlingMode.ForwardToOutfit, "the answer refines Leave As Is only");
    }

    [Fact]
    public void PlainCreateOutput_CannotHandleAntlers_SoTheAnswerIsIgnored()
    {
        InstallSpid(_druidOutfit);
        _settings.SetRuntimeOutfitAntlerChoice(_npc, RuntimeOutfitAntlerChoice.ConvertToHeadParts);
        _settings.PatchingMode = PatchingMode.Create;
        Mode().Should().Be(AntlerHandlingMode.None);
    }
}
