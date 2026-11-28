using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
/// Item N15 (owner's ruling 2026-11-27) and the per-NPC wig mode with stored answers (N6 gaps a
/// and c), on <see cref="OutfitDisplayResolver"/>, against an in-memory load order and a temp data
/// folder with real SPID / SkyPatcher config lines (the same seam
/// <see cref="OutfitDistributorInstallGateTests"/> uses).
///
/// <para>The case from the bench: Auri, whose wig is an item of her mod's own outfit carried over
/// by Include Outfit, with the SPID add-on "DX Druid Auri" installed; the Druid outfit replaced
/// hers and she wore no wig. NPC2 gave no warning.</para>
/// </summary>
public class RuntimeOutfitWigRiskTests : IDisposable
{
    private const string PluginName = "AuriRisk.esp";
    private const string SpidIniName = "DX Druid Auri_DISTR.ini";
    private const string SkyIniName = "OtherMod.ini";

    private readonly TempDir _temp = new("outfitwigrisk");
    private readonly string _dataFolder;
    private readonly FormKey _npc;
    private readonly FormKey _wig;
    private readonly FormKey _ownOutfit;
    private readonly FormKey _druidOutfit;
    private readonly FormKey _druidOutfitWithWig;
    private readonly Settings _settings;
    private readonly OutfitDisplayResolver _resolver;
    private readonly ModSetting _mod;

    public RuntimeOutfitWigRiskTests()
    {
        _dataFolder = Directory.CreateDirectory(Path.Combine(_temp.Path, "Data")).FullName;

        var mod = MutagenFixtures.NewMod(PluginName);
        var wig = mod.Armors.AddNew();
        wig.EditorID = "AuriWig";
        var dress = mod.Armors.AddNew();
        dress.EditorID = "AuriDress";
        var druid = mod.Armors.AddNew();
        druid.EditorID = "DruidCuirass";

        var ownOutfit = mod.Outfits.AddNew();
        ownOutfit.EditorID = "AuriOutfit";
        ownOutfit.Items = new Noggog.ExtendedList<IFormLinkGetter<IOutfitTargetGetter>>
        {
            wig.FormKey.ToLink<IOutfitTargetGetter>(), dress.FormKey.ToLink<IOutfitTargetGetter>(),
        };
        var druidOutfit = mod.Outfits.AddNew();
        druidOutfit.EditorID = "DruidOutfit";
        druidOutfit.Items = new Noggog.ExtendedList<IFormLinkGetter<IOutfitTargetGetter>>
        {
            druid.FormKey.ToLink<IOutfitTargetGetter>(),
        };
        var druidWithWig = mod.Outfits.AddNew();
        druidWithWig.EditorID = "DruidOutfitWithWig";
        druidWithWig.Items = new Noggog.ExtendedList<IFormLinkGetter<IOutfitTargetGetter>>
        {
            druid.FormKey.ToLink<IOutfitTargetGetter>(), wig.FormKey.ToLink<IOutfitTargetGetter>(),
        };

        var npc = MutagenFixtures.NewNpc(mod, "Auri");
        npc.DefaultOutfit.SetTo(ownOutfit);

        _npc = npc.FormKey;
        _wig = wig.FormKey;
        _ownOutfit = ownOutfit.FormKey;
        _druidOutfit = druidOutfit.FormKey;
        _druidOutfitWithWig = druidWithWig.FormKey;

        var lo = new LoadOrder<IModListingGetter<ISkyrimModGetter>>();
        lo.Add(new ModListing<ISkyrimModGetter>(mod, enabled: true));
        var env = new EnvironmentStateProvider(null);
        env.UseInMemoryLoadOrderForTest(lo);
        Reflect.SetField(env, "DataFolderPath", new Noggog.DirectoryPath(_dataFolder));

        _settings = new Settings
        {
            PatchingMode = PatchingMode.CreateAndPatch,
            DefaultWigHandlingMode = WigHandlingMode.None,
            PublishForwardedOutfitsToDistributors = true,
        };

        // No plugin keys: the donor is the record the load order has (the resolver's fallback),
        // which keeps the RecordHandler out of it.
        _mod = new ModSetting { DisplayName = "FoxGlove Auri", IncludeOutfits = true };
        _mod.DetectedWigArmors.Add(_wig);
        _mod.NpcWigSources[_npc] = new List<NpcWigSource>
        {
            new() { Kind = NpcWigSourceKind.Outfit, RecordFormKey = _wig, EditorId = "AuriWig" },
        };
        _settings.ModSettings = new List<ModSetting> { _mod };
        _settings.SelectedAppearanceMods = new() { [_npc] = (_mod.DisplayName, _npc) };

        _resolver = new OutfitDisplayResolver(_settings, env, null!);
    }

    public void Dispose() => _temp.Dispose();

    private static void Write(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
    }

    private void InstallSpid(FormKey outfit)
    {
        Write(Path.Combine(_dataFolder, OutfitDisplayResolver.SpidDllRelativePath), string.Empty);
        Write(Path.Combine(_dataFolder, SpidIniName),
            $"Outfit = 0x{outfit.ID:X}~{PluginName}|NONE|0x{_npc.ID:X}~{PluginName}");
        _resolver.InvalidateCaches();
    }

    private void InstallSkyPatcher(FormKey outfit)
    {
        Write(Path.Combine(_dataFolder, OutfitDisplayResolver.SkyPatcherDllRelativePath), string.Empty);
        Write(Path.Combine(_dataFolder, "SKSE", "Plugins", "SkyPatcher", "npc", SkyIniName),
            $"filterByNpcs={PluginName}|{_npc.ID:X}:outfitDefault={PluginName}|{_druidOutfit.ID:X}");
        _resolver.InvalidateCaches();
    }

    private RuntimeOutfitWigRisk? Risk() => _resolver.FindRuntimeOutfitWigRisk(_npc, _npc, _mod);

    // ------------------------------------------------------------------------------------------
    // The risk
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void TheAuriCase_SpidOutfitReplacesTheOutfitCarriedWig()
    {
        InstallSpid(_druidOutfit);

        var risk = Risk();

        risk.Should().NotBeNull("her wig rides her mod's outfit, which the SPID outfit replaces");
        risk!.WigPieces.Select(p => p.FormKey).Should().Equal(_wig);
        risk.WigPieces[0].Label.Should().Be("AuriWig");
        risk.ForwardedByNpc2.Should().BeFalse("the wig is the mod's own outfit item");
        risk.Distributor.Should().StartWith("SPID: ").And.Contain(SpidIniName);
        risk.DistributedOutfit.Should().Be(_druidOutfit);
        risk.DistributedOutfitLabel.Should().Be("DruidOutfit");
        risk.LossPredicted.Should().BeTrue("with plugin output SPID's outfit is the one worn");
        risk.Describe().Should().Be(
            $"wig 'AuriWig' (carried in the mod's outfit): SPID: {SpidIniName} (line 1) gives outfit 'DruidOutfit', " +
            "which replaces the whole outfit, so the wig is lost");
    }

    [Fact]
    public void NoDistributor_NoRisk() => Risk().Should().BeNull();

    [Fact]
    public void IncludeOutfitOff_TheModsOutfitDoesNotReachTheNpc_NoRisk()
    {
        InstallSpid(_druidOutfit);
        _mod.IncludeOutfits = false;
        Risk().Should().BeNull("without Include Outfit the mod's outfit, and its wig, never reaches the NPC");

        _settings.NpcOutfitOverrides[_npc] = OutfitOverride.Yes;
        Risk().Should().NotBeNull("the per-NPC override turns it on for this NPC");
    }

    [Fact]
    public void DistributedOutfitHoldsTheWigToo_NoRisk()
    {
        InstallSpid(_druidOutfitWithWig);
        Risk().Should().BeNull();
    }

    [Fact]
    public void ConvertOrSkinMode_TheWigDoesNotRideTheOutfit_NoRisk()
    {
        InstallSpid(_druidOutfit);
        _mod.ModWigHandlingMode = WigHandlingMode.ConvertToHeadParts;
        Risk().Should().BeNull();
    }

    [Fact]
    public void ForwardToOutfit_RepublishedByNpc2_NoRisk_ButWithPublishingOff_TheRiskIsBack()
    {
        InstallSpid(_druidOutfit);
        _mod.ModWigHandlingMode = WigHandlingMode.ForwardToOutfit;

        Risk().Should().BeNull("NPC2 republishes the forwarded outfit through its own SPID file, sorted first");

        _settings.PublishForwardedOutfitsToDistributors = false;
        var risk = Risk();
        risk.Should().NotBeNull();
        risk!.ForwardedByNpc2.Should().BeTrue();
    }

    [Fact]
    public void ForwardToSkin_WithoutASkinRecord_FallsBackToTheOutfit_AndCounts()
    {
        InstallSpid(_druidOutfit);
        _mod.ModWigHandlingMode = WigHandlingMode.ForwardToSkin;
        _settings.PublishForwardedOutfitsToDistributors = false;

        var risk = Risk();
        risk.Should().NotBeNull("the NPC has no skin record, so the wig goes to the outfit");
        risk!.ForwardedByNpc2.Should().BeTrue();
    }

    [Fact]
    public void AnotherModsSkyPatcherLine_HasTheSameEffect_WithPluginOutput()
    {
        // SkyPatcher npc.cpp: outfitDefault sets the NPC record's default outfit at data load,
        // so it replaces whatever outfit NPC2 wrote to the record.
        InstallSkyPatcher(_druidOutfit);

        var risk = Risk();
        risk.Should().NotBeNull();
        risk!.Distributor.Should().StartWith("SkyPatcher: ").And.Contain(SkyIniName);
        risk.LossPredicted.Should().BeTrue();
    }

    [Fact]
    public void SkyPatcherOutput_SpidLineStillCounts()
    {
        _settings.OutputBackend = OutputBackend.SkyPatcher;
        InstallSpid(_druidOutfit);

        Risk().Should().NotBeNull(
            "SPID 7.3.3 may stand aside under NPC2's SkyPatcher line, which NPC2 cannot rely on");
    }

    // ------------------------------------------------------------------------------------------
    // The per-NPC wig mode with stored answers (N6 a/c, N15 c)
    // ------------------------------------------------------------------------------------------

    [Fact]
    public void RuntimeOutfitAnswer_AppliesWhileTheRiskExists_AndIsIgnoredOnceItIsGone()
    {
        _settings.SetRuntimeOutfitWigChoice(new[] { _npc }, RuntimeOutfitWigChoice.ForwardToSkin);

        _resolver.GetEffectiveWigModeForNpc(_npc, _npc, _mod).Should().Be(WigHandlingMode.None,
            "no distributor names the NPC, so the answer has nothing to answer");

        InstallSpid(_druidOutfit);
        _resolver.GetEffectiveWigModeForNpc(_npc, _npc, _mod).Should().Be(WigHandlingMode.ForwardToSkin);

        _settings.SetRuntimeOutfitWigChoice(new[] { _npc }, RuntimeOutfitWigChoice.ConvertToHeadParts);
        _resolver.GetEffectiveWigModeForNpc(_npc, _npc, _mod).Should().Be(WigHandlingMode.ConvertToHeadParts);

        _settings.SetRuntimeOutfitWigChoice(new[] { _npc }, RuntimeOutfitWigChoice.KeepInOutfit);
        _resolver.GetEffectiveWigModeForNpc(_npc, _npc, _mod).Should().Be(WigHandlingMode.None);
    }

    [Fact]
    public void HeadgearConvertAnswer_AppliesOnlyWhileTheProbeSeesTheConflict()
    {
        _mod.ModWigHandlingMode = WigHandlingMode.ForwardToOutfit;
        _settings.SetWigHeadgearChoice(new[] { _npc }, WigHeadgearChoice.ConvertToHeadParts);

        bool conflict = true;
        _resolver.HeadgearConflictProbe = (_, _, _) => conflict;
        _resolver.GetEffectiveWigModeForNpc(_npc, _npc, _mod).Should().Be(WigHandlingMode.ConvertToHeadParts);

        conflict = false;
        _resolver.GetEffectiveWigModeForNpc(_npc, _npc, _mod).Should().Be(WigHandlingMode.ForwardToOutfit,
            "a stale answer is ignored (N6 gap c)");

        _resolver.HeadgearConflictProbe = null;
        _resolver.GetEffectiveWigModeForNpc(_npc, _npc, _mod).Should().Be(WigHandlingMode.ForwardToOutfit,
            "without the records' word an answer is not acted on");
    }

    [Fact]
    public void RenderMode_IsTheNpcsMode_ButTheHarnessOverrideStillWins()
    {
        _mod.ModWigHandlingMode = WigHandlingMode.ForwardToOutfit;
        _settings.SetWigHeadgearChoice(new[] { _npc }, WigHeadgearChoice.ConvertToHeadParts);
        _resolver.HeadgearConflictProbe = (_, _, _) => true;

        _resolver.GetEffectiveRenderWigModeForNpc(_npc, _npc, _mod).Should().Be(WigHandlingMode.ConvertToHeadParts);
        _settings.GetEffectiveRenderWigMode(_mod).Should().Be(WigHandlingMode.ForwardToOutfit,
            "the mod-level render mode is what the previews used until 2.2.7");

        _settings.InternalMugshot.WigModeOverride = WigHandlingMode.ForwardToSkin;
        _resolver.GetEffectiveRenderWigModeForNpc(_npc, _npc, _mod).Should().Be(WigHandlingMode.ForwardToSkin);
    }
}
