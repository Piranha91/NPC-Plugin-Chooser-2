using System.IO;
using System.Text;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Harness;

public class NpcIssueReportTests
{
    private static readonly FormKey Target = FormKey.Factory("000123:Target.esp");
    private static readonly FormKey Donor = FormKey.Factory("000456:Donor.esp");

    private static Settings Choices() => new()
    {
        SelectedAppearanceMods = new()
        {
            [Target] = ("Chosen appearance", Donor),
            [FormKey.Factory("000789:Unrelated.esp")] = ("Unrelated selection", Donor)
        }
    };

    private static EnvironmentStateProvider EnvironmentAt(string path)
    {
        var env = new EnvironmentStateProvider();
        env.SetEnvironmentTarget(SkyrimRelease.SkyrimSE, path, "NPC");
        return env;
    }

    [Fact]
    public void Generate_ValidatesOnlyTheClickedTarget_NotTheSharedDonorOrOtherSelections()
    {
        using var temp = new TempDir();
        var settings = Choices();
        var env = EnvironmentAt(temp.Path);
        int calls = 0;
        var reporter = new NpcIssueReport(settings, env, null!, (keys, progress, ct, outputWide) =>
        {
            calls++;
            keys.Should().Equal(Target);
            outputWide.Should().BeFalse();
            return new ValidationRunResult { NpcsChecked = 1, DiagnosticLog = "NPC-specific trace" };
        });

        var report = reporter.Generate(Target, "Target NPC", false, null, CancellationToken.None);

        calls.Should().Be(1);
        report.Text.Should().Contain("Chosen appearance").And.Contain(Donor.ToString())
            .And.Contain("shared appearance: True").And.Contain("NPC-specific trace")
            .And.Contain("NPCs checked: 1").And.NotContain("Unrelated selection");
        report.Recommendations.Should().BeEmpty();
        settings.SelectedAppearanceMods.Count.Should().Be(2);
    }

    [Fact]
    public void Generate_NoSelectionStillExportsContext_WithoutInventingValidationSuccess()
    {
        using var temp = new TempDir();
        var reporter = new NpcIssueReport(new Settings(), EnvironmentAt(temp.Path), null!,
            (_, _, _, _) => throw new InvalidOperationException("Must not validate a missing selection"));

        var report = reporter.Generate(Target, "Unselected NPC", false, null, CancellationToken.None);

        report.Text.Should().Contain("<no selection>").And.Contain("BLOCKED / NOT COMPLETED")
            .And.Contain("No appearance is selected");
        report.Recommendations.Should().BeEmpty();
    }

    [Fact]
    public void Generate_ValidatorFailurePreservesContextAndExceptionInFileOnly()
    {
        using var temp = new TempDir();
        var reporter = new NpcIssueReport(Choices(), EnvironmentAt(temp.Path), null!,
            (_, _, _, _) => throw new IOException("Failure evidence"));

        var report = reporter.Generate(Target, "NPC", false, null, CancellationToken.None);

        report.Text.Should().Contain("Chosen appearance").And.Contain("Failure evidence")
            .And.Contain("BLOCKED / NOT COMPLETED");
        report.Recommendations.Should().BeEmpty();
    }

    [Fact]
    public void Generate_CancellationDoesNotProducePartialSuccess()
    {
        using var temp = new TempDir();
        using var cts = new CancellationTokenSource();
        var reporter = new NpcIssueReport(Choices(), EnvironmentAt(temp.Path), null!,
            (_, _, _, _) => { cts.Cancel(); return new ValidationRunResult { NpcsChecked = 1 }; });

        Action generate = () => reporter.Generate(Target, "NPC", false, null, cts.Token);
        generate.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void RealValidator_BlockedEnvironmentRetainsTraceAndActionableAdvice()
    {
        using var temp = new TempDir();
        var env = EnvironmentAt(temp.Path);
        var settings = Choices();
        var outfitResolver = new OutfitDisplayResolver(settings, env, null!);
        var validator = new OutputValidator(env, settings, null!, null!, null!, outfitResolver);
        var reporter = new NpcIssueReport(settings, env, null!, validator, outfitResolver);

        var report = reporter.Generate(Target, "NPC", false, null, CancellationToken.None);

        report.Text.Should().Contain("NPCs requested: 1").And.Contain("BLOCKED:")
            .And.Contain("game environment is not valid");
        report.Recommendations.Should().ContainSingle().Which.Should().Contain("Settings page");
    }

    [Theory]
    [InlineData(OutfitOverride.UseModSetting, false, false)]
    [InlineData(OutfitOverride.UseModSetting, true, true)]
    [InlineData(OutfitOverride.Yes, false, true)]
    [InlineData(OutfitOverride.No, true, false)]
    public void SettingsReport_UsesNpcOverrideBeforeModSetting(OutfitOverride choice, bool modIncludes, bool expected)
    {
        var settings = new Settings();
        settings.NpcOutfitOverrides[Target] = choice;
        var log = new StringBuilder();
        NpcIssueReport.AppendSettings(log, settings, new ModSetting { IncludeOutfits = modIncludes }, Target);
        log.ToString().Should().Contain($"effective intent={expected}");
    }

    [Fact]
    public void SettingsReport_ResolvesModAndNpcHeadEditingOverrides()
    {
        var settings = new Settings
        {
            DefaultWigHandlingMode = WigHandlingMode.ForwardToSkin,
            DefaultAntlerHandlingMode = AntlerHandlingMode.None
        };
        settings.NpcWigHairTintModes[Target] = WigHairTintMode.Never;
        settings.RuntimeOutfitWigChoices[Target] = RuntimeOutfitWigChoice.ForwardToSkin;
        var mod = new ModSetting
        {
            ModWigHandlingMode = WigHandlingMode.ConvertToHeadParts,
            ModAntlerHandlingMode = AntlerHandlingMode.Remove,
            ModWigHairTintMode = WigHairTintMode.Always,
            DetectedWigArmatures = new() { Donor },
            DetectedAntlerHeadParts = new() { Donor }
        };
        var log = new StringBuilder();
        NpcIssueReport.AppendSettings(log, settings, mod, Target);
        log.ToString().Should().Contain("effective mod mode=ConvertToHeadParts")
            .And.Contain("effective=Remove").And.Contain("NPC=Never; effective=Never")
            .And.Contain("Runtime outfit wig choice: ForwardToSkin");
    }

    [Fact]
    public void OutfitReport_NamesBothCompetingDistributorsAndUncertainty()
    {
        var log = new StringBuilder();
        NpcIssueReport.AppendOutfit(log, new OutfitDisplayResult
        {
            Source = OutfitDisplaySource.Spid,
            OutfitFormKey = Donor,
            SourceDetail = "SPID config: clothes_DISTR.ini line 7",
            Contest = new RuntimeOutfitContest
            {
                Spid = true, SpidSourceFile = "clothes_DISTR.ini", SpidDetail = "line 7",
                SkyPatcher = true, SkyPatcherDetail = "outfit.ini line 3"
            },
            Approximations = new[] { "Runtime chance cannot be predicted" }
        });
        log.ToString().Should().Contain("source: Spid").And.Contain("SkyPatcher competing: True")
            .And.Contain("SPID competing: True").And.Contain("clothes_DISTR.ini")
            .And.Contain("outfit.ini line 3").And.Contain("Runtime chance cannot be predicted");
    }

    [Fact]
    public void Recommendations_OnlyExplicitAdviceIsShown_AndDuplicatesAreRemoved()
    {
        var result = new ValidationRunResult();
        result.Notes.Add("Diagnostic note");
        result.Issues.Add(new ValidationIssue { Severity = ValidationSeverity.Warning,
            Issue = "Diagnostic finding", Details = "Raw details", Recommendation = "Re-run the patcher." });
        result.Issues.Add(new ValidationIssue { Severity = ValidationSeverity.Error,
            Recommendation = " Re-run the patcher. " });
        result.Issues.Add(new ValidationIssue { Severity = ValidationSeverity.Info,
            Recommendation = "Not a fix for a problem" });
        result.Issues.Add(new ValidationIssue { Severity = ValidationSeverity.Error,
            Issue = "No supported remedy" });

        NpcIssueReport.GetRecommendations(result, false).Should().Equal("Re-run the patcher.");
        var log = new StringBuilder();
        NpcIssueReport.AppendValidation(log, result);
        log.ToString().Should().Contain("Diagnostic note").And.Contain("Diagnostic finding")
            .And.Contain("Raw details").And.Contain("No supported remedy");
    }

    [Fact]
    public void StaleSession_RecommendsRelaunchInsteadOfActingOnUnreliableFindings()
    {
        var result = new ValidationRunResult();
        result.Issues.Add(new ValidationIssue { Severity = ValidationSeverity.Error, Recommendation = "Change load order" });
        NpcIssueReport.GetRecommendations(result, true).Should().Equal(NpcIssueReport.RelaunchRecommendation);
    }

    [Fact]
    public void Filename_IsBoundedAndSafeForWindows()
    {
        var name = NpcIssueReport.SuggestFileName("NPC <bad>: \"name\" | " + new string('x', 200), Target);
        name.Should().EndWith("000123.txt");
        name.Length.Should().BeLessThan(130);
        name.IndexOfAny(Path.GetInvalidFileNameChars()).Should().Be(-1);
    }

    [Fact]
    public void FaceGenRecommendation_ReusesAdviceWithoutDiagnosticEvidence()
    {
        var analysis = new FaceGenConsistencyAnalyzer.Result { UnresolvedHeadParts = new[] { Donor } };
        var recommendations = analysis.BuildRecommendations();
        recommendations.Should().ContainSingle().Which.Should().Contain("Install and enable");
        analysis.BuildReason().Should().Contain(recommendations[0]);
        recommendations[0].Should().NotContain("The .esp asks");
        new FaceGenConsistencyAnalyzer.Result().BuildRecommendations().Should().BeEmpty();
    }
}
