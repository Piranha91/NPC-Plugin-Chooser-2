using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Locks the effective-mode resolution matrix shared by the patcher
/// (<see cref="Settings.GetEffectiveWigMode"/>) and the renderer/staleness
/// side (<see cref="Settings.GetEffectiveRenderWigMode"/>): active in
/// Create-and-Patch record mode and in SkyPatcher mode (either PatchingMode),
/// inert in plain Create record mode or without detections; per-mod override
/// beats the global default; the harness-only render override forces the
/// depicted mode when (and only when) the mod has detections.
/// </summary>
public class WigHandlingModeResolutionTests
{
    private static readonly FormKey WigKey = MutagenFixtures.Fk("000808:FoxGloveAuri.esp");
    private static readonly FormKey AntlerKey = MutagenFixtures.Fk("000A0C:FoxGloveAuri.esp");

    private static ModSetting ModWithWig(WigHandlingMode? perMod = null) => new()
    {
        DisplayName = "FoxGlove",
        DetectedWigArmors = { WigKey },
        ModWigHandlingMode = perMod,
    };

    private static ModSetting ModWithAntler(AntlerHandlingMode? perMod = null) => new()
    {
        DisplayName = "FoxGlove",
        DetectedAntlerArmors = { AntlerKey },
        ModAntlerHandlingMode = perMod,
    };

    private static Settings NewSettings(PatchingMode mode, bool skyPatcher = false,
        WigHandlingMode globalDefault = WigHandlingMode.ForwardToSkin,
        AntlerHandlingMode antlerDefault = AntlerHandlingMode.ForwardToSkin) => new()
    {
        PatchingMode = mode,
        OutputBackend = skyPatcher ? OutputBackend.SkyPatcher : OutputBackend.ESP,
        DefaultWigHandlingMode = globalDefault,
        DefaultAntlerHandlingMode = antlerDefault,
    };

    [Fact]
    public void NoDetections_IsAlwaysNone()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        var mod = new ModSetting { DisplayName = "Plain" };

        settings.GetEffectiveWigMode(mod).Should().Be(WigHandlingMode.None);
        settings.GetEffectiveWigMode(null).Should().Be(WigHandlingMode.None);
        settings.GetEffectiveRenderWigMode(mod).Should().Be(WigHandlingMode.None);
    }

    [Fact]
    public void PlainCreateRecordMode_IsInert()
    {
        NewSettings(PatchingMode.Create).GetEffectiveWigMode(ModWithWig())
            .Should().Be(WigHandlingMode.None);
    }

    [Fact]
    public void CreateAndPatch_UsesGlobalDefault_WhenPerModIsNull()
    {
        NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit)
            .GetEffectiveWigMode(ModWithWig())
            .Should().Be(WigHandlingMode.ForwardToOutfit);
    }

    [Fact]
    public void PerModOverride_BeatsGlobalDefault()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToSkin);

        settings.GetEffectiveWigMode(ModWithWig(WigHandlingMode.None)).Should().Be(WigHandlingMode.None);
        settings.GetEffectiveWigMode(ModWithWig(WigHandlingMode.ForwardToOutfit))
            .Should().Be(WigHandlingMode.ForwardToOutfit);
    }

    [Fact]
    public void SkyPatcherMode_ActivatesInEitherPatchingMode()
    {
        NewSettings(PatchingMode.Create, skyPatcher: true).GetEffectiveWigMode(ModWithWig())
            .Should().Be(WigHandlingMode.ForwardToSkin);
        NewSettings(PatchingMode.CreateAndPatch, skyPatcher: true).GetEffectiveWigMode(ModWithWig())
            .Should().Be(WigHandlingMode.ForwardToSkin);
    }

    [Fact]
    public void RenderOverride_ForcesDepictedMode_OnlyWithDetections()
    {
        var settings = NewSettings(PatchingMode.Create); // patch-side inert
        settings.InternalMugshot.WigModeOverride = WigHandlingMode.ForwardToSkin;

        settings.GetEffectiveRenderWigMode(ModWithWig()).Should().Be(WigHandlingMode.ForwardToSkin,
            "the harness override wins regardless of the output-mode gate");
        settings.GetEffectiveWigMode(ModWithWig()).Should().Be(WigHandlingMode.None,
            "the override must never leak into the patcher");
        settings.GetEffectiveRenderWigMode(new ModSetting { DisplayName = "Plain" })
            .Should().Be(WigHandlingMode.None, "detection is still required");
    }

    [Fact]
    public void RenderMode_MatchesPatchMode_WhenNoOverride()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);
        settings.GetEffectiveRenderWigMode(ModWithWig())
            .Should().Be(settings.GetEffectiveWigMode(ModWithWig()));
    }

    [Fact]
    public void ModSetting_DetectionFlags_ReflectTheirOwnSets()
    {
        new ModSetting().HasWigArmors.Should().BeFalse();
        new ModSetting().HasAntlers.Should().BeFalse();

        new ModSetting { DetectedWigArmors = { WigKey } }.HasWigArmors.Should().BeTrue();
        new ModSetting { DetectedWigArmors = { WigKey } }.HasAntlers.Should().BeFalse();

        // Antlers count from any of the three sources.
        new ModSetting { DetectedAntlerArmors = { AntlerKey } }.HasAntlers.Should().BeTrue();
        new ModSetting { DetectedAntlerArmatures = { AntlerKey } }.HasAntlers.Should().BeTrue();
        new ModSetting { DetectedAntlerHeadParts = { AntlerKey } }.HasAntlers.Should().BeTrue();
        new ModSetting { DetectedAntlerArmors = { AntlerKey } }.HasWigArmors.Should().BeFalse();
    }

    // ── Antler mode resolution (mirrors the wig matrix; independent gating) ──

    [Fact]
    public void Antler_NoDetections_IsAlwaysNone()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        settings.GetEffectiveAntlerMode(new ModSetting { DisplayName = "Plain" })
            .Should().Be(AntlerHandlingMode.None);
        settings.GetEffectiveAntlerMode(null).Should().Be(AntlerHandlingMode.None);
        // A wig-only mod resolves to no antler handling, and vice versa.
        settings.GetEffectiveAntlerMode(ModWithWig()).Should().Be(AntlerHandlingMode.None);
        settings.GetEffectiveWigMode(ModWithAntler()).Should().Be(WigHandlingMode.None);
    }

    [Fact]
    public void Antler_PlainCreateRecordMode_IsInert()
    {
        NewSettings(PatchingMode.Create).GetEffectiveAntlerMode(ModWithAntler())
            .Should().Be(AntlerHandlingMode.None);
    }

    [Fact]
    public void Antler_CreateAndPatch_UsesGlobalDefault_WhenPerModIsNull()
    {
        NewSettings(PatchingMode.CreateAndPatch, antlerDefault: AntlerHandlingMode.Remove)
            .GetEffectiveAntlerMode(ModWithAntler())
            .Should().Be(AntlerHandlingMode.Remove);
    }

    [Fact]
    public void Antler_PerModOverride_BeatsGlobalDefault()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch, antlerDefault: AntlerHandlingMode.ForwardToSkin);
        settings.GetEffectiveAntlerMode(ModWithAntler(AntlerHandlingMode.Remove)).Should().Be(AntlerHandlingMode.Remove);
        settings.GetEffectiveAntlerMode(ModWithAntler(AntlerHandlingMode.None)).Should().Be(AntlerHandlingMode.None);
    }

    [Fact]
    public void Antler_DefaultsToForwardToSkin_PreservingPreSplitBehavior()
    {
        NewSettings(PatchingMode.CreateAndPatch).GetEffectiveAntlerMode(ModWithAntler())
            .Should().Be(AntlerHandlingMode.ForwardToSkin);
    }

    [Fact]
    public void Antler_RenderOverride_ForcesDepictedMode_OnlyWithDetections()
    {
        var settings = NewSettings(PatchingMode.Create); // patch-side inert
        settings.InternalMugshot.AntlerModeOverride = AntlerHandlingMode.Remove;

        settings.GetEffectiveRenderAntlerMode(ModWithAntler()).Should().Be(AntlerHandlingMode.Remove,
            "the harness override wins regardless of the output-mode gate");
        settings.GetEffectiveAntlerMode(ModWithAntler()).Should().Be(AntlerHandlingMode.None,
            "the override must never leak into the patcher");
        settings.GetEffectiveRenderAntlerMode(new ModSetting { DisplayName = "Plain" })
            .Should().Be(AntlerHandlingMode.None, "detection is still required");
    }

    [Fact]
    public void WigOrAntlerHandlingActive_TrueWhenEitherClassActs()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        settings.WigOrAntlerHandlingActive(ModWithWig()).Should().BeTrue();
        settings.WigOrAntlerHandlingActive(ModWithAntler()).Should().BeTrue();
        settings.WigOrAntlerHandlingActive(new ModSetting { DisplayName = "Plain" }).Should().BeFalse();

        // A mod with an antler set to None (and no wig) is inert.
        settings.WigOrAntlerHandlingActive(ModWithAntler(AntlerHandlingMode.None)).Should().BeFalse();

        // Plain Create record mode: inert even with detections.
        NewSettings(PatchingMode.Create).WigOrAntlerHandlingActive(ModWithAntler()).Should().BeFalse();
    }

    // ── Manually-designated antler head parts (the "Set Antler Head Parts" selector) ──

    private static readonly FormKey NpcA = MutagenFixtures.Fk("000D62:018Auri.esp");
    private static readonly FormKey NpcB = MutagenFixtures.Fk("000E71:018Auri.esp");

    [Fact]
    public void ManualDesignation_ActivatesHandling_AndResolvesMode_ForAScanUndetectedMod()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        var mod = new ModSetting { DisplayName = "FoxGlove" }; // no keyword detection at all

        settings.ModHasAntlers(mod).Should().BeFalse();
        settings.GetEffectiveAntlerMode(mod).Should().Be(AntlerHandlingMode.None);

        // The user designates head part "Antler01" on NpcA in FoxGlove.
        settings.AddManualAntlerHeadPart("Antler01", "FoxGlove", NpcA);

        settings.ModHasAntlers(mod).Should().BeTrue("a designation made in the mod counts as having antlers");
        settings.GetEffectiveAntlerMode(mod).Should().Be(AntlerHandlingMode.ForwardToSkin,
            "manual-only mod resolves to the global default until a per-mod mode is set");

        // IsAntlerHeadPart matches the designated EditorID (eligibility; removal still needs Remove).
        settings.IsAntlerHeadPart(mod, MutagenFixtures.Fk("000111:M.esp"), "Antler01", NpcA).Should().BeTrue();
        settings.IsAntlerHeadPart(mod, MutagenFixtures.Fk("000111:M.esp"), "NotAnAntler", NpcA).Should().BeFalse();

        mod.ModAntlerHandlingMode = AntlerHandlingMode.Remove;
        settings.GetEffectiveAntlerMode(mod).Should().Be(AntlerHandlingMode.Remove);
    }

    [Fact]
    public void IsAntlerHeadPart_UnionsDetected_AndManual()
    {
        var detected = MutagenFixtures.Fk("000111:M.esp");
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        var mod = new ModSetting { DisplayName = "M", DetectedAntlerHeadParts = { detected } };
        settings.AddManualAntlerHeadPart("ManualAntler", "M", NpcA);

        settings.IsAntlerHeadPart(mod, detected, "AnyEid", NpcA).Should().BeTrue("keyword-detected by FormKey");
        settings.IsAntlerHeadPart(mod, MutagenFixtures.Fk("000999:M.esp"), "ManualAntler", NpcA)
            .Should().BeTrue("manually designated by EditorID");
    }

    [Fact]
    public void BlockScope_AllNpcs_BlocksTheEditorIdEverywhere()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        settings.ManualAntlerBlockScope = AntlerBlockScope.AllNpcs;
        settings.AddManualAntlerHeadPart("Antler01", "FoxGlove", NpcA);

        settings.IsManualAntlerHeadPart("Antler01", "FoxGlove", NpcA).Should().BeTrue();
        settings.IsManualAntlerHeadPart("Antler01", "OtherMod", NpcB).Should().BeTrue("All NPCs = any mod, any NPC");
        settings.IsManualAntlerHeadPart("antler01", "OtherMod", NpcB).Should().BeTrue("EditorID match is case-insensitive");
    }

    [Fact]
    public void BlockScope_SameMod_BlocksOnlyWithinTheDesignatingMod()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        settings.ManualAntlerBlockScope = AntlerBlockScope.SameMod;
        settings.AddManualAntlerHeadPart("Antler01", "FoxGlove", NpcA);

        settings.IsManualAntlerHeadPart("Antler01", "FoxGlove", NpcB).Should().BeTrue("same mod, any NPC");
        settings.IsManualAntlerHeadPart("Antler01", "OtherMod", NpcA).Should().BeFalse("different mod");
    }

    [Fact]
    public void BlockScope_SpecificNpc_BlocksOnlyOnTheDesignatedNpc()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        settings.ManualAntlerBlockScope = AntlerBlockScope.SpecificNpc;
        settings.AddManualAntlerHeadPart("Antler01", "FoxGlove", NpcA);

        settings.IsManualAntlerHeadPart("Antler01", "OtherMod", NpcA).Should().BeTrue("same NPC, regardless of source mod");
        settings.IsManualAntlerHeadPart("Antler01", "FoxGlove", NpcB).Should().BeFalse("different NPC");
    }

    [Fact]
    public void RemoveManualAntlerHeadPart_DropsOnlyThatSource()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        settings.ManualAntlerBlockScope = AntlerBlockScope.SpecificNpc;
        settings.AddManualAntlerHeadPart("Antler01", "FoxGlove", NpcA);
        settings.AddManualAntlerHeadPart("Antler01", "FoxGlove", NpcB);

        settings.RemoveManualAntlerHeadPart("Antler01", "FoxGlove", NpcA);

        settings.IsManualAntlerHeadPart("Antler01", "FoxGlove", NpcA).Should().BeFalse("its source was removed");
        settings.IsManualAntlerHeadPart("Antler01", "FoxGlove", NpcB).Should().BeTrue("the other NPC's source survives");

        settings.RemoveManualAntlerHeadPart("Antler01", "FoxGlove", NpcB);
        settings.ManualAntlerHeadParts.Should().BeEmpty("the entry is dropped when its last source is gone");
    }

    // ── Skin-carried (WNAM) wig armatures: gating + IsWigArmature matrix ──

    private static readonly FormKey ArmaKey = MutagenFixtures.Fk("000B10:HPNO.esp");

    private static ModSetting ModWithWigArmature() => new()
    {
        DisplayName = "HPNO",
        DetectedWigArmatures = { ArmaKey },
    };

    [Fact]
    public void WnamOnlyMod_ActivatesWigHandling()
    {
        // The coarse gate must fold DetectedWigArmatures — a mod with only
        // skin-carried wigs (no outfit wig ARMOs) still gets a wig mode.
        var settings = NewSettings(PatchingMode.CreateAndPatch,
            globalDefault: WigHandlingMode.ConvertToHeadParts);

        settings.GetEffectiveWigMode(ModWithWigArmature())
            .Should().Be(WigHandlingMode.ConvertToHeadParts);
        settings.GetEffectiveRenderWigMode(ModWithWigArmature())
            .Should().Be(WigHandlingMode.ConvertToHeadParts);
    }

    [Fact]
    public void ManualPositiveDesignationOnly_ActivatesWigHandling()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        var mod = new ModSetting { DisplayName = "HPNO" }; // no scan detections

        settings.ModHasWigs(mod).Should().BeFalse();
        settings.GetEffectiveWigMode(mod).Should().Be(WigHandlingMode.None);

        settings.AddManualWigArmature("0Sky205Addon", "HPNO", NpcA, isWig: true);

        settings.ModHasWigs(mod).Should().BeTrue("a positive designation made in the mod counts");
        settings.GetEffectiveWigMode(mod).Should().Be(WigHandlingMode.ForwardToSkin,
            "manual-only mod resolves to the global default until a per-mod mode is set");
    }

    [Fact]
    public void NegativeDesignation_DoesNotDeactivateTheCoarseGate_ButVetoesTheArma()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        var mod = ModWithWigArmature();

        settings.IsWigArmature(mod, ArmaKey, "0Sky205Addon", NpcA).Should().BeTrue("scan-detected");

        settings.AddManualWigArmature("0Sky205Addon", "HPNO", NpcA, isWig: false);

        settings.IsWigArmature(mod, ArmaKey, "0Sky205Addon", NpcA)
            .Should().BeFalse("the veto suppresses the detection");
        settings.ModHasWigs(mod).Should().BeTrue(
            "the coarse gate stays open (the detection set is unchanged; only eligibility is refined)");
    }

    [Fact]
    public void IsWigArmature_PositivePromotion_WinsOverNoDetection()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        var mod = new ModSetting { DisplayName = "HPNO" };

        settings.IsWigArmature(mod, ArmaKey, "0Sky205Addon", NpcA).Should().BeFalse();
        settings.AddManualWigArmature("0Sky205Addon", "HPNO", NpcA, isWig: true);
        settings.IsWigArmature(mod, ArmaKey, "0Sky205Addon", NpcA).Should().BeTrue();
    }

    [Fact]
    public void AddManualWigArmature_SwitchingDirection_RemovesTheOppositeEntry()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);

        settings.AddManualWigArmature("0Sky205Addon", "HPNO", NpcA, isWig: false);
        settings.ManualNonWigArmatures.Should().ContainSingle();

        settings.AddManualWigArmature("0Sky205Addon", "HPNO", NpcA, isWig: true);

        settings.ManualWigArmatures.Should().ContainSingle();
        settings.ManualNonWigArmatures.Should().BeEmpty(
            "a designation is a single checkbox — never both directions at once");
    }

    [Fact]
    public void WigScope_Matrix_AppliesToBothDirections()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        settings.AddManualWigArmature("Addon01", "HPNO", NpcA, isWig: true);
        settings.AddManualWigArmature("Veto01", "HPNO", NpcA, isWig: false);

        settings.ManualWigBlockScope = AntlerBlockScope.AllNpcs;
        settings.IsManualWigArmature("Addon01", "OtherMod", NpcB).Should().BeTrue();
        settings.IsManualNonWigArmature("Veto01", "OtherMod", NpcB).Should().BeTrue();
        settings.IsManualWigArmature("addon01", "OtherMod", NpcB).Should().BeTrue("case-insensitive");

        settings.ManualWigBlockScope = AntlerBlockScope.SameMod;
        settings.IsManualWigArmature("Addon01", "HPNO", NpcB).Should().BeTrue("same mod, any NPC");
        settings.IsManualWigArmature("Addon01", "OtherMod", NpcA).Should().BeFalse("different mod");
        settings.IsManualNonWigArmature("Veto01", "OtherMod", NpcA).Should().BeFalse();

        settings.ManualWigBlockScope = AntlerBlockScope.SpecificNpc;
        settings.IsManualWigArmature("Addon01", "OtherMod", NpcA).Should().BeTrue("same NPC, any mod");
        settings.IsManualWigArmature("Addon01", "HPNO", NpcB).Should().BeFalse("different NPC");
    }

    [Fact]
    public void RemoveManualWigArmature_DropsOnlyThatSource_AndDirection()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch);
        settings.ManualWigBlockScope = AntlerBlockScope.SpecificNpc;
        settings.AddManualWigArmature("Addon01", "HPNO", NpcA, isWig: true);
        settings.AddManualWigArmature("Addon01", "HPNO", NpcB, isWig: true);

        settings.RemoveManualWigArmature("Addon01", "HPNO", NpcA, isWig: true);

        settings.IsManualWigArmature("Addon01", "HPNO", NpcA).Should().BeFalse();
        settings.IsManualWigArmature("Addon01", "HPNO", NpcB).Should().BeTrue();

        settings.RemoveManualWigArmature("Addon01", "HPNO", NpcB, isWig: true);
        settings.ManualWigArmatures.Should().BeEmpty("the entry is dropped when its last source is gone");
    }

    // --- Converted-wig hair tint (Settings.GetEffectiveWigHairTintMode) ---
    // Same override-beats-default shape as the handling modes, but deliberately
    // NOT gated on the output mode: it is only ever read by the wig→HeadPart
    // converter, which already runs behind GetEffectiveWigMode.

    [Fact]
    public void WigHairTint_DefaultsToAuto()
    {
        new Settings().DefaultWigHairTintMode.Should().Be(WigHairTintMode.Auto);
        new Settings().GetEffectiveWigHairTintMode(ModWithWig()).Should().Be(WigHairTintMode.Auto);
    }

    [Fact]
    public void WigHairTint_UsesGlobalDefault_WhenPerModIsNull()
    {
        var settings = new Settings { DefaultWigHairTintMode = WigHairTintMode.Always };

        settings.GetEffectiveWigHairTintMode(ModWithWig()).Should().Be(WigHairTintMode.Always);
    }

    [Fact]
    public void WigHairTint_PerModOverrideBeatsGlobalDefault()
    {
        var settings = new Settings { DefaultWigHairTintMode = WigHairTintMode.Always };
        var mod = ModWithWig();
        mod.ModWigHairTintMode = WigHairTintMode.Never;

        settings.GetEffectiveWigHairTintMode(mod).Should().Be(WigHairTintMode.Never);
    }

    [Fact]
    public void WigHairTint_FallsBackToTheGlobalDefault_WithoutAMod()
    {
        // A mod with no wigs (or none at all) can't carry a meaningful override,
        // so the global default answers — never None, since there is no
        // "inactive" state for a color choice.
        var settings = new Settings { DefaultWigHairTintMode = WigHairTintMode.Never };

        settings.GetEffectiveWigHairTintMode(null).Should().Be(WigHairTintMode.Never);
        settings.GetEffectiveWigHairTintMode(new ModSetting { DisplayName = "Plain" })
            .Should().Be(WigHairTintMode.Never);
    }

    // Per-NPC override (Settings.NpcWigHairTintModes), keyed by the NPC being patched.
    // Precedence: the NPC, then its mod, then the global default.

    private static readonly FormKey TintNpc = MutagenFixtures.Fk("01B13F:Skyrim.esm");
    private static readonly FormKey OtherTintNpc = MutagenFixtures.Fk("01B140:Skyrim.esm");

    [Fact]
    public void WigHairTint_NpcOverride_BeatsTheModAndTheGlobalDefault()
    {
        var settings = new Settings { DefaultWigHairTintMode = WigHairTintMode.Always };
        var mod = ModWithWig();
        mod.ModWigHairTintMode = WigHairTintMode.Never;
        settings.SetNpcWigHairTintMode(new[] { TintNpc }, WigHairTintMode.Auto);

        settings.GetEffectiveWigHairTintMode(mod, TintNpc).Should().Be(WigHairTintMode.Auto);
        settings.GetEffectiveWigHairTintMode(mod, OtherTintNpc).Should().Be(WigHairTintMode.Never,
            "an NPC with no override of its own follows its mod");
        settings.GetEffectiveWigHairTintMode(mod).Should().Be(WigHairTintMode.Never,
            "the mod-level answer does not move when one NPC is overridden");
    }

    [Fact]
    public void WigHairTint_NpcWithoutOverride_FollowsTheMod_ThenTheGlobalDefault()
    {
        var settings = new Settings { DefaultWigHairTintMode = WigHairTintMode.Always };
        var mod = ModWithWig();

        settings.GetEffectiveWigHairTintMode(mod, TintNpc).Should().Be(WigHairTintMode.Always, "global default");

        mod.ModWigHairTintMode = WigHairTintMode.Never;
        settings.GetEffectiveWigHairTintMode(mod, TintNpc).Should().Be(WigHairTintMode.Never, "the mod's mode");
    }

    [Fact]
    public void WigHairTint_NpcOverride_AppliesWithoutAMod()
    {
        // The mod-level answer is gated on wig detection; an NPC override was set on purpose for
        // that NPC and is not.
        var settings = new Settings { DefaultWigHairTintMode = WigHairTintMode.Auto };
        settings.SetNpcWigHairTintMode(new[] { TintNpc }, WigHairTintMode.Never);

        settings.GetEffectiveWigHairTintMode(null, TintNpc).Should().Be(WigHairTintMode.Never);
        settings.GetEffectiveWigHairTintMode(new ModSetting { DisplayName = "Plain" }, TintNpc)
            .Should().Be(WigHairTintMode.Never);
    }

    [Fact]
    public void WigHairTint_NpcOverrides_CanBeStoredForManyNpcs_Removed_AndCleared()
    {
        var settings = new Settings { DefaultWigHairTintMode = WigHairTintMode.Auto };
        var mod = ModWithWig();

        settings.SetNpcWigHairTintMode(new[] { TintNpc, OtherTintNpc }, WigHairTintMode.Always);
        settings.NpcWigHairTintModes.Should().HaveCount(2);
        settings.SetNpcWigHairTintMode(new[] { TintNpc }, WigHairTintMode.Never);
        settings.GetNpcWigHairTintMode(TintNpc).Should().Be(WigHairTintMode.Never, "a later choice replaces the earlier one");
        settings.GetNpcWigHairTintMode(OtherTintNpc).Should().Be(WigHairTintMode.Always);

        // Setting null is "follow the mod again".
        settings.SetNpcWigHairTintMode(new[] { TintNpc }, null);
        settings.GetNpcWigHairTintMode(TintNpc).Should().BeNull();
        settings.GetEffectiveWigHairTintMode(mod, TintNpc).Should().Be(WigHairTintMode.Auto);
        settings.NpcWigHairTintModes.Should().ContainSingle();

        settings.RemoveNpcWigHairTintModes(new[] { OtherTintNpc, MutagenFixtures.Fk("000007:Skyrim.esm") })
            .Should().Be(1);
        settings.GetNpcWigHairTintMode(OtherTintNpc).Should().BeNull();

        settings.SetNpcWigHairTintMode(new[] { TintNpc, OtherTintNpc }, WigHairTintMode.Always);
        settings.ClearNpcWigHairTintModes();
        settings.NpcWigHairTintModes.Should().BeEmpty();
        settings.GetEffectiveWigHairTintMode(mod, TintNpc).Should().Be(WigHairTintMode.Auto);
    }

    [Fact]
    public void ModSetting_HasWigSources_ReflectsEitherWigSet()
    {
        new ModSetting().HasWigSources.Should().BeFalse();
        new ModSetting { DetectedWigArmors = { WigKey } }.HasWigSources.Should().BeTrue();
        new ModSetting { DetectedWigArmatures = { ArmaKey } }.HasWigSources.Should().BeTrue();
        new ModSetting { DetectedWigArmatures = { ArmaKey } }.HasWigArmors
            .Should().BeFalse("HasWigArmors stays outfit-ARMO-only for its existing consumers");
    }

    // ── Per-NPC refinement: ForwardToOutfit → ConvertToHeadParts on an inert outfit field ──
    //
    // Whole vanilla NPC classes (generic Enc*/Treas*/Lvl* actors) take their whole inventory,
    // outfit included, from an Inventory template, so a forwarded outfit could never reach them.
    // The patcher converts the wig to head parts for those instead. The output validator read the
    // MOD-level mode and therefore did not know, and reported all 1,621 such conversions on the
    // measuring run as "HeadParts: extra [NPC2Wig_...]" appearance mismatches.

    private static Npc TemplatedNpc(SkyrimMod mod, NpcConfiguration.TemplateFlag flags)
    {
        var template = MutagenFixtures.NewNpc(mod, "Template");
        var npc = MutagenFixtures.NewNpc(mod, "Generic");
        npc.Configuration.TemplateFlags = flags;
        npc.Template.SetTo(template.FormKey);
        return npc;
    }

    [Fact]
    public void ForwardToOutfit_InventoryTemplatedNpc_ResolvesToConvertToHeadParts()
    {
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = TemplatedNpc(mod, NpcConfiguration.TemplateFlag.Inventory);
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);

        settings.GetEffectiveWigModeForNpc(ModWithWig(), npc)
            .Should().Be(WigHandlingMode.ConvertToHeadParts,
                "a wig written into an outfit field the engine never reads would silently do nothing");
    }

    [Fact]
    public void ForwardToOutfit_UntemplatedNpc_StaysForwardToOutfit()
    {
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = MutagenFixtures.NewNpc(mod, "Named");
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);

        settings.GetEffectiveWigModeForNpc(ModWithWig(), npc).Should().Be(WigHandlingMode.ForwardToOutfit);
    }

    [Fact]
    public void InventoryFlagWithoutATemplate_IsNotInert()
    {
        // The flag alone changes nothing — the engine needs somewhere to take the inventory FROM.
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = MutagenFixtures.NewNpc(mod, "Orphan");
        npc.Configuration.TemplateFlags = NpcConfiguration.TemplateFlag.Inventory;
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);

        settings.OutfitFieldIsInert(npc).Should().BeFalse();
        settings.GetEffectiveWigModeForNpc(ModWithWig(), npc).Should().Be(WigHandlingMode.ForwardToOutfit);
    }

    [Fact]
    public void OtherTemplateFlags_DoNotMakeTheOutfitInert()
    {
        // Traits is the flag this app usually reasons about; it says nothing about inventory.
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = TemplatedNpc(mod, NpcConfiguration.TemplateFlag.Traits | NpcConfiguration.TemplateFlag.Stats);
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);

        settings.OutfitFieldIsInert(npc).Should().BeFalse();
    }

    [Fact]
    public void SkyPatcherMode_IsNeverInert()
    {
        // There the outfit is applied at runtime by directive, which bypasses record-level
        // template resolution entirely — so there is nothing to route around.
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = TemplatedNpc(mod, NpcConfiguration.TemplateFlag.Inventory);
        var settings = NewSettings(PatchingMode.CreateAndPatch, skyPatcher: true,
            globalDefault: WigHandlingMode.ForwardToOutfit);

        settings.OutfitFieldIsInert(npc).Should().BeFalse();
        settings.GetEffectiveWigModeForNpc(ModWithWig(), npc).Should().Be(WigHandlingMode.ForwardToOutfit);
    }

    [Fact]
    public void SkyPatcherMode_AnOutfitDirectiveReplacesWhatTheTemplateGives()
    {
        // The mirror image of the inert field: the same NPC, dressed by its template, DOES change
        // clothes when the outfit arrives by directive (a masked cultist appeared in plain robes on
        // the in-game bench, 2026-11-25). Wanted when Include Outfit is on; the user is told.
        var mod = MutagenFixtures.NewMod("Test.esp");
        var templated = TemplatedNpc(mod, NpcConfiguration.TemplateFlag.Inventory);
        var plain = MutagenFixtures.NewNpc(mod, "Plain");

        var skyPatcher = NewSettings(PatchingMode.CreateAndPatch, skyPatcher: true,
            globalDefault: WigHandlingMode.ForwardToOutfit);
        skyPatcher.OutfitDirectiveReplacesTemplatedInventory(templated).Should().BeTrue();
        skyPatcher.OutfitDirectiveReplacesTemplatedInventory(plain).Should().BeFalse("nothing templated to replace");
        skyPatcher.OutfitDirectiveReplacesTemplatedInventory(null).Should().BeFalse();

        var records = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);
        records.OutfitDirectiveReplacesTemplatedInventory(templated).Should()
            .BeFalse("in record mode the written outfit is never worn; that is the inert-outfit report");
    }

    [Theory]
    [InlineData(WigHandlingMode.ForwardToSkin)]
    [InlineData(WigHandlingMode.ConvertToHeadParts)]
    [InlineData(WigHandlingMode.None)]
    public void OtherModes_AreUnaffectedByAnInertOutfit(WigHandlingMode mode)
    {
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = TemplatedNpc(mod, NpcConfiguration.TemplateFlag.Inventory);
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: mode);

        settings.GetEffectiveWigModeForNpc(ModWithWig(), npc)
            .Should().Be(settings.GetEffectiveWigMode(ModWithWig()),
                "the downgrade exists only to rescue ForwardToOutfit from a dead field");
    }

    [Fact]
    public void NullRecord_FallsBackToTheModLevelMode()
    {
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);

        settings.OutfitFieldIsInert(null).Should().BeFalse();
        settings.GetEffectiveWigModeForNpc(ModWithWig(), null).Should().Be(WigHandlingMode.ForwardToOutfit);
    }

    // ── Per-NPC refinement: the user's stored wig-and-headgear answer ──
    //
    // ForwardToOutfit adds the wig to the outfit the NPC wears; when that outfit already holds
    // headgear on the same slot the user is asked, per NPC, what should happen. "Convert to head
    // parts" changes the mode that applies to that one NPC, so it has to be visible to everything
    // that resolves the per-NPC mode. Keyed by the TARGET NPC, never the donor.

    private static readonly FormKey Target = MutagenFixtures.Fk("01B13F:Skyrim.esm");
    private static readonly FormKey OtherNpc = MutagenFixtures.Fk("01B140:Skyrim.esm");

    /// <summary>
    /// The per-NPC mode with the stored answer, as everything reads it since 2.2.7:
    /// <see cref="NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution.OutfitDisplayResolver.GetEffectiveWigModeForNpc"/>.
    /// (Until 2.2.7 these tests called a Settings overload that honoured the answer without asking
    /// the records whether its conflict still exists, N6 gap c.) The conflict test is the probe,
    /// here answering <paramref name="conflictExists"/>; no load order is needed.
    /// </summary>
    private static WigHandlingMode NpcMode(Settings settings, ModSetting mod, INpcGetter npc, FormKey target,
        bool conflictExists = true)
    {
        var resolver = new NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution.OutfitDisplayResolver(settings, null!, null!)
        {
            HeadgearConflictProbe = (t, _, _) => conflictExists && t == target,
        };
        return resolver.GetEffectiveWigModeForNpc(target, target, mod, npc);
    }

    [Fact]
    public void StoredConvertChoice_IsIgnoredOnceItsConflictIsGone()
    {
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = MutagenFixtures.NewNpc(mod, "Named");
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);
        settings.SetWigHeadgearChoice(new[] { Target }, WigHeadgearChoice.ConvertToHeadParts);

        NpcMode(settings, ModWithWig(), npc, Target, conflictExists: false)
            .Should().Be(WigHandlingMode.ForwardToOutfit, "an answer applies only while its conflict exists (N6 gap c)");
    }

    [Fact]
    public void StoredConvertChoice_AlsoAppliesUnderForwardToSkin_WhereTheWigFallsBackToTheOutfit()
    {
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = MutagenFixtures.NewNpc(mod, "Named");
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToSkin);
        settings.SetWigHeadgearChoice(new[] { Target }, WigHeadgearChoice.ConvertToHeadParts);

        NpcMode(settings, ModWithWig(), npc, Target).Should().Be(WigHandlingMode.ConvertToHeadParts,
            "N6 gap b: the conflict test finds the fallback conflict, and the answer applies to it");
        NpcMode(settings, ModWithWig(), npc, Target, conflictExists: false).Should().Be(WigHandlingMode.ForwardToSkin);
    }

    [Fact]
    public void StoredConvertChoice_TurnsForwardToOutfitIntoConvertToHeadParts_ForThatNpcOnly()
    {
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = MutagenFixtures.NewNpc(mod, "Named");
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);
        settings.SetWigHeadgearChoice(new[] { Target }, WigHeadgearChoice.ConvertToHeadParts);

        NpcMode(settings, ModWithWig(), npc, Target)
            .Should().Be(WigHandlingMode.ConvertToHeadParts);
        NpcMode(settings, ModWithWig(), npc, OtherNpc)
            .Should().Be(WigHandlingMode.ForwardToOutfit, "the answer is stored per NPC");
        settings.GetEffectiveWigModeForNpc(ModWithWig(), npc)
            .Should().Be(WigHandlingMode.ForwardToOutfit,
                "a caller that cannot name the target NPC still gets the mode without the answer");
    }

    [Fact]
    public void NoStoredChoice_LeavesTheModeAlone()
    {
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = MutagenFixtures.NewNpc(mod, "Named");
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);

        settings.GetWigHeadgearChoice(Target).Should().BeNull();
        NpcMode(settings, ModWithWig(), npc, Target).Should().Be(WigHandlingMode.ForwardToOutfit);
    }

    [Theory]
    [InlineData(WigHeadgearChoice.Forward)]
    [InlineData(WigHeadgearChoice.Omit)]
    public void StoredForwardOrOmitChoice_KeepsForwardToOutfit(WigHeadgearChoice choice)
    {
        // Both are still the ForwardToOutfit route (the wig comes off the skin either way); only
        // whether the wig is then added to the outfit differs, which is not a different mode.
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = MutagenFixtures.NewNpc(mod, "Named");
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);
        settings.SetWigHeadgearChoice(new[] { Target }, choice);

        settings.GetWigHeadgearChoice(Target).Should().Be(choice);
        NpcMode(settings, ModWithWig(), npc, Target).Should().Be(WigHandlingMode.ForwardToOutfit);
    }

    [Theory]
    // ForwardToSkin left this list in 2.2.7 (N6 gap b): see the test above.
    [InlineData(WigHandlingMode.ConvertToHeadParts)]
    [InlineData(WigHandlingMode.None)]
    public void StoredConvertChoice_DoesNothingUnlessAWigCanBeForwardedToTheOutfit(WigHandlingMode mode)
    {
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = MutagenFixtures.NewNpc(mod, "Named");
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: mode);
        settings.SetWigHeadgearChoice(new[] { Target }, WigHeadgearChoice.ConvertToHeadParts);

        NpcMode(settings, ModWithWig(), npc, Target).Should().Be(mode);
    }

    [Fact]
    public void StoredConvertChoice_IsInertInPlainCreateMode_AndForAModWithoutWigs()
    {
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = MutagenFixtures.NewNpc(mod, "Named");

        var plainCreate = NewSettings(PatchingMode.Create, globalDefault: WigHandlingMode.ForwardToOutfit);
        plainCreate.SetWigHeadgearChoice(new[] { Target }, WigHeadgearChoice.ConvertToHeadParts);
        NpcMode(plainCreate, ModWithWig(), npc, Target).Should().Be(WigHandlingMode.None);

        var active = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);
        active.SetWigHeadgearChoice(new[] { Target }, WigHeadgearChoice.ConvertToHeadParts);
        NpcMode(active, new ModSetting { DisplayName = "Plain" }, npc, Target)
            .Should().Be(WigHandlingMode.None);
    }

    [Fact]
    public void InertOutfitField_StillConverts_WhateverTheStoredChoice()
    {
        // An NPC dressed by its Inventory template never wears the forwarded outfit at all, so the
        // patcher converts before the headgear question can arise; a stale answer must not undo that.
        var mod = MutagenFixtures.NewMod("Test.esp");
        var npc = TemplatedNpc(mod, NpcConfiguration.TemplateFlag.Inventory);
        var settings = NewSettings(PatchingMode.CreateAndPatch, globalDefault: WigHandlingMode.ForwardToOutfit);
        settings.SetWigHeadgearChoice(new[] { Target }, WigHeadgearChoice.Omit);

        NpcMode(settings, ModWithWig(), npc, Target)
            .Should().Be(WigHandlingMode.ConvertToHeadParts);
    }

    [Fact]
    public void WigHeadgearChoices_CanBeStoredForManyNpcs_Removed_AndCleared()
    {
        var settings = new Settings();

        settings.SetWigHeadgearChoice(new[] { Target, OtherNpc }, WigHeadgearChoice.Omit);
        settings.WigHeadgearConflictChoices.Should().HaveCount(2);
        settings.SetWigHeadgearChoice(new[] { Target }, WigHeadgearChoice.Forward);
        settings.GetWigHeadgearChoice(Target).Should().Be(WigHeadgearChoice.Forward, "a later answer replaces the earlier one");
        settings.GetWigHeadgearChoice(OtherNpc).Should().Be(WigHeadgearChoice.Omit);

        settings.RemoveWigHeadgearChoices(new[] { Target, MutagenFixtures.Fk("000007:Skyrim.esm") }).Should().Be(1);
        settings.GetWigHeadgearChoice(Target).Should().BeNull();

        settings.ClearWigHeadgearChoices();
        settings.WigHeadgearConflictChoices.Should().BeEmpty();
    }
}
