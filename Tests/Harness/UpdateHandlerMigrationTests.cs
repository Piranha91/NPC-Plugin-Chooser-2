using System.Windows.Media;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

/// <summary>
/// <see cref="UpdateHandler"/> per-version DATA migration steps. Only the steps that
/// mutate a <see cref="Settings"/> WITHOUT showing a dialog or needing DI services are
/// exercised here: <c>UpdateTo2_1_7_Initial</c>, <c>UpdateTo2_2_1_Initial</c> (both
/// SubsurfaceStrength tweaks), <c>UpdateTo2_0_7_Initial</c> (Portrait Creator defaults
/// reset, reachable dialog-free while <c>UsePortraitCreatorFallback == false</c>),
/// <c>RemoveSelfSharedAppearances_Initial</c> (the 2.2.3 self-share repair), and the
/// new-user early return of <c>InitialCheckForUpdatesAndPatch</c> /
/// <c>FinalCheckForUpdatesAndPatch</c>. The private steps are reached via
/// <see cref="Reflect"/>. No live Skyrim install or clock is touched.
///
/// NOTE: UpdateTo2_0_4_Initial not covered: it unconditionally calls
///   ScrollableMessageBox.Show (a WPF dialog), so it can't run headless.
/// NOTE: All *_Final steps + MaybeMoveLegacyMugshotFiles_Initial not covered: they
///   require VM_Mods / VM_NpcSelectionBar / PluginProvider / EnvironmentStateProvider
///   (a live load order) and/or show dialogs — those belong to the integration wave.
///   Exception: the version GATE around <c>UpdateTo2_2_2_Final</c> is exercised below via
///   null-service probes.
/// </summary>
public class UpdateHandlerMigrationTests
{
    // No renderer cache folders: the real ones next to the test host hold the integration
    // tests' extractions, and the 2.2.6 step would offer (on a UI thread) to delete them.
    private static UpdateHandler Make(Settings s) => new(s, Array.Empty<string>());

    // ---- UpdateTo2_1_7_Initial : SubsurfaceStrength 2.0f -> 0.1f ----------------------

    [Fact]
    public void UpdateTo2_1_7_Initial_PriorDefault_RevertsToPointOne()
    {
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = 2.0f;

        Reflect.InvokeVoid(Make(s), "UpdateTo2_1_7_Initial");

        s.InternalMugshot.SubsurfaceStrength.Should().Be(0.1f);
    }

    [Theory]
    [InlineData(1.5f)]
    [InlineData(0.5f)]
    [InlineData(0.0f)]
    [InlineData(1.0f)]
    [InlineData(2.0001f)]
    [InlineData(1.9999f)]
    public void UpdateTo2_1_7_Initial_TunedValue_LeftUntouched(float tuned)
    {
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = tuned;

        Reflect.InvokeVoid(Make(s), "UpdateTo2_1_7_Initial");

        // Strict equality — the migration's "untouched" signal is literal 2.0f only.
        s.InternalMugshot.SubsurfaceStrength.Should().Be(tuned);
    }

    [Fact]
    public void UpdateTo2_1_7_Initial_IsIdempotent()
    {
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = 2.0f;
        var handler = Make(s);

        Reflect.InvokeVoid(handler, "UpdateTo2_1_7_Initial");
        Reflect.InvokeVoid(handler, "UpdateTo2_1_7_Initial");

        // After the first run the value is 0.1, which no longer matches 2.0f, so the
        // second run is a no-op (it does NOT cascade into the 2.2.1 step).
        s.InternalMugshot.SubsurfaceStrength.Should().Be(0.1f);
    }

    [Fact]
    public void UpdateTo2_1_7_Initial_TouchesOnlySubsurfaceStrength()
    {
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = 2.0f;
        // Sample a few unrelated InternalMugshot fields to prove they're left alone.
        s.InternalMugshot.EnableToneMapping = true;
        s.InternalMugshot.Exposure = 1.0f;
        s.InternalMugshot.BloomIntensity = 0.7f;

        Reflect.InvokeVoid(Make(s), "UpdateTo2_1_7_Initial");

        s.InternalMugshot.EnableToneMapping.Should().BeTrue();
        s.InternalMugshot.Exposure.Should().Be(1.0f);
        s.InternalMugshot.BloomIntensity.Should().Be(0.7f);
    }

    // ---- UpdateTo2_2_1_Initial : SubsurfaceStrength 0.1f -> 1.0f ----------------------

    [Fact]
    public void UpdateTo2_2_1_Initial_PriorDefault_BumpsToOne()
    {
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = 0.1f;

        Reflect.InvokeVoid(Make(s), "UpdateTo2_2_1_Initial");

        s.InternalMugshot.SubsurfaceStrength.Should().Be(1.0f);
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(1.5f)]
    [InlineData(2.0f)]
    [InlineData(0.0f)]
    [InlineData(0.2f)]
    [InlineData(0.09999f)]
    public void UpdateTo2_2_1_Initial_TunedValue_LeftUntouched(float tuned)
    {
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = tuned;

        Reflect.InvokeVoid(Make(s), "UpdateTo2_2_1_Initial");

        s.InternalMugshot.SubsurfaceStrength.Should().Be(tuned);
    }

    [Fact]
    public void UpdateTo2_2_1_Initial_IsIdempotent()
    {
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = 0.1f;
        var handler = Make(s);

        Reflect.InvokeVoid(handler, "UpdateTo2_2_1_Initial");
        Reflect.InvokeVoid(handler, "UpdateTo2_2_1_Initial");

        s.InternalMugshot.SubsurfaceStrength.Should().Be(1.0f);
    }

    // ---- Chaining the two SSS migrations: 2.0 -> 0.1 -> 1.0 --------------------------

    [Fact]
    public void Chained_2_1_7_Then_2_2_1_FromPrior2_0_LandsAtOne()
    {
        // A user jumping across both versions runs 2.1.7 (2.0 -> 0.1) and THEN 2.2.1
        // (0.1 -> 1.0) in order, ending at 1.0.
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = 2.0f;
        var handler = Make(s);

        Reflect.InvokeVoid(handler, "UpdateTo2_1_7_Initial");
        s.InternalMugshot.SubsurfaceStrength.Should().Be(0.1f);

        Reflect.InvokeVoid(handler, "UpdateTo2_2_1_Initial");
        s.InternalMugshot.SubsurfaceStrength.Should().Be(1.0f);
    }

    [Fact]
    public void Chained_OrderMatters_2_2_1_BeforeNothing_NoOpFrom2_0()
    {
        // Running 2.2.1 alone on a value of 2.0 (i.e. a user who somehow only triggers
        // the later step) is a no-op: 2.0 != 0.1.
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = 2.0f;

        Reflect.InvokeVoid(Make(s), "UpdateTo2_2_1_Initial");

        s.InternalMugshot.SubsurfaceStrength.Should().Be(2.0f);
    }

    // ---- UpdateTo2_0_7_Initial : Portrait Creator defaults reset ---------------------
    // Dialog-free path: with UsePortraitCreatorFallback == false (the Settings default),
    // shouldReset stays true and no ScrollableMessageBox.Confirm is shown.

    [Fact]
    public void UpdateTo2_0_7_Initial_ResetsCoreFields()
    {
        var s = new Settings();
        s.UsePortraitCreatorFallback.Should().BeFalse("the dialog-free path requires this default");

        // Pre-set fields to non-default values to prove the migration overwrites them.
        s.MugshotBackgroundColor = Colors.Black;
        s.VerticalFOV = 99f;
        s.HeadBottomOffset = 0.42f;
        s.CamYaw = 12.5f;
        s.SelectedCameraMode = PortraitCameraMode.Fixed;
        s.EnableNormalMapHack = false;

        Reflect.InvokeVoid(Make(s), "UpdateTo2_0_7_Initial");

        s.MugshotBackgroundColor.Should().Be(Color.FromRgb(58, 61, 64));
        s.VerticalFOV.Should().Be(25f);
        s.HeadBottomOffset.Should().Be(-0.05f);
        s.CamYaw.Should().Be(90.0f);
        s.SelectedCameraMode.Should().Be(PortraitCameraMode.Portrait);
        s.EnableNormalMapHack.Should().BeTrue();
    }

    [Fact]
    public void UpdateTo2_0_7_Initial_ResetsRemainingCameraAndOffsetFields()
    {
        var s = new Settings();
        s.HeadTopOffset = 9f;
        s.CamPitch = 9f;
        s.CamRoll = 9f;
        s.CamX = 9f;
        s.CamY = 9f;
        s.CamZ = 9f;

        Reflect.InvokeVoid(Make(s), "UpdateTo2_0_7_Initial");

        s.HeadTopOffset.Should().Be(0.0f);
        s.CamPitch.Should().Be(2.0f);
        s.CamRoll.Should().Be(0.0f);
        s.CamX.Should().Be(0.0f);
        s.CamY.Should().Be(0.0f);
        s.CamZ.Should().Be(0.0f);
    }

    [Fact]
    public void UpdateTo2_0_7_Initial_SetsNonEmptyDefaultLightingJson()
    {
        var s = new Settings();
        s.DefaultLightingJsonString = string.Empty;

        Reflect.InvokeVoid(Make(s), "UpdateTo2_0_7_Initial");

        s.DefaultLightingJsonString.Should().NotBeNullOrWhiteSpace();
        // The reset writes a lights array; sanity-check a couple of structural tokens.
        s.DefaultLightingJsonString.Should().Contain("\"lights\"");
        s.DefaultLightingJsonString.Should().Contain("ambient");
        s.DefaultLightingJsonString.Should().Contain("directional");
    }

    [Fact]
    public void UpdateTo2_0_7_Initial_DoesNotTouchSubsurfaceStrength()
    {
        // The 2.0.7 reset is orthogonal to the later SSS migrations.
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = 1.23f;

        Reflect.InvokeVoid(Make(s), "UpdateTo2_0_7_Initial");

        s.InternalMugshot.SubsurfaceStrength.Should().Be(1.23f);
    }

    // ---- RemoveSelfSharedAppearances_Initial : 2.2.3 self-share repair ----------------
    // Pre-2.2.3 the share picker allowed the appearance's own source NPC as the target,
    // persisting a guest entry whose donor == target. Such a tile is not flagged
    // IsGuestAppearance, so "Unshare from this NPC" never appears and the entry is permanent.

    private static readonly FormKey NpcA = MutagenFixtures.Fk("000801:Skyrim.esm");
    private static readonly FormKey NpcB = MutagenFixtures.Fk("000802:Skyrim.esm");
    private const string ShareMod = "Chooey's Replacer";

    private static void AddGuest(
        Dictionary<FormKey, HashSet<(string ModName, FormKey NpcFormKey, string NpcDisplayName)>> map,
        FormKey target, string modName, FormKey donor, string display)
    {
        if (!map.TryGetValue(target, out var set))
        {
            set = new HashSet<(string, FormKey, string)>();
            map[target] = set;
        }
        set.Add((modName, donor, display));
    }

    private static void RemoveSelfShares(Settings s) =>
        Reflect.InvokeVoid(Make(s), "RemoveSelfSharedAppearances_Initial");

    [Fact]
    public void SelfShareRepair_RemovesEntry_AndDropsEmptiedTarget()
    {
        var s = new Settings();
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcA, "Lydia");

        RemoveSelfShares(s);

        s.GuestAppearances.Should().NotContainKey(NpcA,
            "the self-share was the target's only entry, so the whole key should go");
    }

    [Fact]
    public void SelfShareRepair_KeepsRealSharesOnTheSameNpc()
    {
        var s = new Settings();
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcA, "Lydia");
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcB, "Amalee");

        RemoveSelfShares(s);

        s.GuestAppearances[NpcA].Should().ContainSingle()
            .Which.Should().Be((ShareMod, NpcB, "Amalee"));
    }

    [Fact]
    public void SelfShareRepair_SweepsRandomizedSubsetToo()
    {
        var s = new Settings();
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcA, "Lydia");
        AddGuest(s.RandomizedGuestAppearances, NpcA, ShareMod, NpcA, "Lydia");

        RemoveSelfShares(s);

        s.GuestAppearances.Should().NotContainKey(NpcA);
        s.RandomizedGuestAppearances.Should().NotContainKey(NpcA,
            "a randomizer-created self-share must not survive as untracked state");
    }

    [Fact]
    public void SelfShareRepair_DropsSkyPatcherTemplateFlag_WhenNpcNoLongerShared()
    {
        // The template flag hides a donor-only NPC from the NPC list while shares point at it.
        // A self-share would keep a real NPC hidden forever, so the flag must go with the entry.
        var s = new Settings();
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcA, "Lydia");
        s.CachedSkyPatcherTemplates.Add(NpcA);

        RemoveSelfShares(s);

        s.CachedSkyPatcherTemplates.Should().NotContain(NpcA);
    }

    [Fact]
    public void SelfShareRepair_KeepsSkyPatcherTemplateFlag_WhenNpcIsStillADonorElsewhere()
    {
        var s = new Settings();
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcA, "Lydia");
        AddGuest(s.GuestAppearances, NpcB, ShareMod, NpcA, "Lydia");
        s.CachedSkyPatcherTemplates.Add(NpcA);

        RemoveSelfShares(s);

        s.GuestAppearances.Should().NotContainKey(NpcA);
        s.CachedSkyPatcherTemplates.Should().Contain(NpcA,
            "NpcA is still the donor of a live share onto NpcB");
    }

    [Fact]
    public void SelfShareRepair_NoSelfShares_LeavesEverythingAlone()
    {
        var s = new Settings();
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcB, "Amalee");
        s.CachedSkyPatcherTemplates.Add(NpcB);

        RemoveSelfShares(s);

        s.GuestAppearances[NpcA].Should().ContainSingle()
            .Which.Should().Be((ShareMod, NpcB, "Amalee"));
        s.CachedSkyPatcherTemplates.Should().Contain(NpcB);
    }

    [Fact]
    public void SelfShareRepair_IsIdempotent()
    {
        var s = new Settings();
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcA, "Lydia");
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcB, "Amalee");

        RemoveSelfShares(s);
        RemoveSelfShares(s);

        s.GuestAppearances[NpcA].Should().ContainSingle();
    }

    [Fact]
    public async Task InitialCheck_From2_2_2_RunsSelfShareRepair()
    {
        // Version gate probe: 2.2.2 < 2.2.3 opens the block; every earlier gate is closed at
        // that version, so nothing else in the Initial pass runs (no dialogs, no DI).
        var s = new Settings { ProgramVersion = "2.2.2" };
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcA, "Lydia");

        await Make(s).InitialCheckForUpdatesAndPatch();

        s.GuestAppearances.Should().NotContainKey(NpcA);
    }

    [Fact]
    public async Task InitialCheck_From2_2_3_SkipsSelfShareRepair()
    {
        // A user already on 2.2.3+ can't have created a self-share, so the gate stays shut.
        var s = new Settings { ProgramVersion = "2.2.3" };
        AddGuest(s.GuestAppearances, NpcA, ShareMod, NpcA, "Lydia");

        await Make(s).InitialCheckForUpdatesAndPatch();

        s.GuestAppearances.Should().ContainKey(NpcA, "the 2.2.3 gate is closed at 2.2.3");
    }

    [Theory]
    [InlineData("2.2.7", true)]
    [InlineData("2.2.8", true)]
    [InlineData("2.2.9", false)]
    [InlineData("2.2.10", false)]
    [InlineData("", false)]
    public async Task InitialCheck_RetriesOnlyMissingMasterRejectionsOnUpgradeTo229(string version, bool retry)
    {
        var settings = new Settings { ProgramVersion = version };
        settings.CachedNonAppearanceMods["Elves"] = "Missing master";
        settings.CachedMissingMasterMods["Elves"] = new() { "Shared.esp" };
        settings.CachedNonAppearanceMods["Music"] = "No FaceGen files";
        settings.IgnoredMods.Add("Ignored");

        await Make(settings).InitialCheckForUpdatesAndPatch();

        settings.CachedNonAppearanceMods.ContainsKey("Elves").Should().Be(!retry);
        settings.CachedMissingMasterMods.ContainsKey("Elves").Should().Be(!retry);
        settings.CachedNonAppearanceMods.Should().ContainKey("Music");
        settings.IgnoredMods.Should().ContainSingle().Which.Should().Be("Ignored");
    }

    // ---- InitialCheckForUpdatesAndPatch : new-user early return ----------------------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task InitialCheck_EmptyOrWhitespaceProgramVersion_EarlyReturns_NoMutation(string version)
    {
        var s = new Settings { ProgramVersion = version };
        // Seed values the various migrations WOULD overwrite if they ran, to prove the
        // new-user fast path skips all of them (no dialogs, no DI).
        s.InternalMugshot.SubsurfaceStrength = 2.0f;
        s.VerticalFOV = 99f;

        // splashReporter is optional (defaults to null); empty version returns before any
        // version comparison or migration runs.
        await Make(s).InitialCheckForUpdatesAndPatch();

        s.InternalMugshot.SubsurfaceStrength.Should().Be(2.0f, "no migration ran for a new user");
        s.VerticalFOV.Should().Be(99f);
    }

    // ---- FinalCheckForUpdatesAndPatch : new-user early return ------------------------
    // Empty ProgramVersion returns at the top, before any of the (non-null typed) service
    // arguments are dereferenced, so passing null! is safe and exercises only the guard.

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task FinalCheck_EmptyOrWhitespaceProgramVersion_EarlyReturns_NoMutation(string version)
    {
        var s = new Settings { ProgramVersion = version };
        s.InternalMugshot.SubsurfaceStrength = 2.0f;

        await Make(s).FinalCheckForUpdatesAndPatch(
            npcsVm: null!,
            modsVm: null!,
            pluginProvider: null!,
            aux: null!,
            environmentStateProvider: null!,
            splashReporter: null);

        s.InternalMugshot.SubsurfaceStrength.Should().Be(2.0f);
    }

    // ---- FinalCheckForUpdatesAndPatch : 2.2.2 base-game-asset scan gate ---------------
    // UpdateTo2_2_2_Final itself needs a live VM_Mods (integration wave), but its GATE is
    // testable headless: with ProgramVersion >= 2.1.7 every earlier *_Final gate is closed,
    // so whether the null modsVm gets dereferenced tells us whether the 2.2.2 gate opened.

    [Fact]
    public async Task FinalCheck_From2_2_2_OrNewer_SkipsBaseGameScan()
    {
        var s = new Settings { ProgramVersion = "2.2.2" };

        // Gate closed by version (2.2.2 is not < 2.2.2): UpdateTo2_2_2_Final doesn't run. The stale
        // override-need rescan always runs and faults on the null modsVm, so check where.
        var fault = await Record.ExceptionAsync(() => Make(s).FinalCheckForUpdatesAndPatch(
            npcsVm: null!, modsVm: null!, pluginProvider: null!, aux: null!,
            environmentStateProvider: null!, splashReporter: null));

        (fault?.StackTrace ?? "").Should().NotContain("UpdateTo2_2_2_Final");
    }

    // ---- FinalCheckForUpdatesAndPatch : stale override-need rescan ----------------------
    // Not version-gated: it runs after the migrations and also when settings are already current,
    // so a ScanVersion bump reaches installs that are past the release that introduced the scan.
    // From 2.2.4 every earlier *_Final gate is closed, so a fault on the null modsVm can only come
    // from RescanStaleOverrideNeeds (the real scan belongs to the integration wave).

    [Theory]
    [InlineData("2.2.4")]
    [InlineData(App.ProgramVersion)]
    public async Task FinalCheck_RunsStaleOverrideNeedRescan(string version)
    {
        var s = new Settings { ProgramVersion = version };

        var act = () => Make(s).FinalCheckForUpdatesAndPatch(
            npcsVm: null!, modsVm: null!, pluginProvider: null!, aux: null!,
            environmentStateProvider: null!, splashReporter: null);

        (await act.Should().ThrowAsync<NullReferenceException>())
            .Which.StackTrace.Should().Contain("RescanStaleOverrideNeeds");
    }

    [Fact]
    public async Task FinalCheck_From2_2_1_OpensBaseGameScanGate()
    {
        var s = new Settings { ProgramVersion = "2.2.1" };

        // Gate-open probe: with the version below 2.2.2, UpdateTo2_2_2_Final immediately
        // enumerates modsVm.AllModSettings, so the null modsVm faulting proves the gate fired
        // (the real scan belongs to the integration wave).
        var act = () => Make(s).FinalCheckForUpdatesAndPatch(
            npcsVm: null!, modsVm: null!, pluginProvider: null!, aux: null!,
            environmentStateProvider: null!, splashReporter: null);

        await act.Should().ThrowAsync<NullReferenceException>();
    }

    // ---- MaterializeResourcePluginMergeToggles_Initial (2.2.3) ------------------------

    private static ModSetting MergeMod(string name, bool mergeIn, ModKey[] plugins,
        ModKey[]? resourceOnly = null, FormKey[]? npcs = null,
        Dictionary<ModKey, bool>? overrides = null) => new()
    {
        DisplayName = name,
        MergeInDependencyRecords = mergeIn,
        CorrespondingModKeys = plugins.ToList(),
        ResourceOnlyModKeys = new HashSet<ModKey>(resourceOnly ?? Array.Empty<ModKey>()),
        NpcFormKeys = new HashSet<FormKey>(npcs ?? Array.Empty<FormKey>()),
        PluginMergeInOverrides = overrides ?? new Dictionary<ModKey, bool>(),
    };

    private static readonly ModKey MergeNpcPlugin = ModKey.FromFileName("BanditWar.esp");
    private static readonly ModKey MergeResourcePlugin = ModKey.FromFileName("ProjectJaKhaJay.esp");
    private static readonly FormKey MergeNpcKey = FormKey.Factory("000801:BanditWar.esp");

    [Fact]
    public void MaterializeResourcePluginMergeToggles_StampsOnlyResourceOnlyPlugins()
    {
        var s = new Settings();
        s.ModSettings.Add(MergeMod("Lawless", mergeIn: false,
            new[] { MergeNpcPlugin, MergeResourcePlugin },
            resourceOnly: new[] { MergeResourcePlugin },
            npcs: new[] { MergeNpcKey }));

        Reflect.InvokeVoid(Make(s), "MaterializeResourcePluginMergeToggles_Initial");

        var overrides = s.ModSettings[0].PluginMergeInOverrides;
        overrides.Should().ContainKey(MergeResourcePlugin);
        overrides[MergeResourcePlugin].Should().BeTrue("an unclaimed resource plugin defaults to merging");
        // NPC plugins must stay unset so they keep following the mod's own toggle.
        overrides.Should().NotContainKey(MergeNpcPlugin);
    }

    [Fact]
    public void MaterializeResourcePluginMergeToggles_InheritsFromTheOwningModEntry()
    {
        var s = new Settings();
        s.ModSettings.Add(MergeMod("Lawless", mergeIn: false,
            new[] { MergeNpcPlugin, MergeResourcePlugin },
            resourceOnly: new[] { MergeResourcePlugin },
            npcs: new[] { MergeNpcKey }));
        // The resource plugin is its own mod entry elsewhere in the list, with merge OFF.
        s.ModSettings.Add(MergeMod("Project ja-Kha'jay", mergeIn: false,
            new[] { MergeResourcePlugin },
            npcs: new[] { FormKey.Factory("0008C4:ProjectJaKhaJay.esp") }));

        Reflect.InvokeVoid(Make(s), "MaterializeResourcePluginMergeToggles_Initial");

        s.ModSettings[0].PluginMergeInOverrides[MergeResourcePlugin].Should().BeFalse(
            "the owning mod entry says it stays in the load order");
    }

    [Fact]
    public void MaterializeResourcePluginMergeToggles_NeverOverwritesAnExistingChoice()
    {
        var s = new Settings();
        s.ModSettings.Add(MergeMod("Lawless", mergeIn: false,
            new[] { MergeNpcPlugin, MergeResourcePlugin },
            resourceOnly: new[] { MergeResourcePlugin },
            npcs: new[] { MergeNpcKey },
            overrides: new Dictionary<ModKey, bool> { [MergeResourcePlugin] = false }));

        Reflect.InvokeVoid(Make(s), "MaterializeResourcePluginMergeToggles_Initial");

        s.ModSettings[0].PluginMergeInOverrides[MergeResourcePlugin].Should().BeFalse();
    }

    [Fact]
    public void MaterializeResourcePluginMergeToggles_IsIdempotentAndSkipsModsWithNoResourcePlugins()
    {
        var s = new Settings();
        s.ModSettings.Add(MergeMod("Plain", mergeIn: true, new[] { MergeNpcPlugin }, npcs: new[] { MergeNpcKey }));

        var handler = Make(s);
        Reflect.InvokeVoid(handler, "MaterializeResourcePluginMergeToggles_Initial");
        Reflect.InvokeVoid(handler, "MaterializeResourcePluginMergeToggles_Initial");

        s.ModSettings[0].PluginMergeInOverrides.Should().BeEmpty();
    }

    [Fact]
    public void MaterializeResourcePluginMergeToggles_ToleratesEmptySettings()
    {
        var s = new Settings();

        Action act = () => Reflect.InvokeVoid(Make(s), "MaterializeResourcePluginMergeToggles_Initial");

        act.Should().NotThrow();
    }

    // ---- Constructor sanity ----------------------------------------------------------

    [Fact]
    public void Ctor_AcceptsSettings_AndDoesNotMutateThem()
    {
        var s = new Settings();
        s.InternalMugshot.SubsurfaceStrength = 0.1f;
        s.ProgramVersion = "2.0.0";

        var handler = Make(s);

        handler.Should().NotBeNull();
        // Construction alone runs no migration.
        s.InternalMugshot.SubsurfaceStrength.Should().Be(0.1f);
        s.ProgramVersion.Should().Be("2.0.0");
    }
}
