using System.Collections.ObjectModel;
using System.IO;
using System.Reactive;
using System.Reactive.Linq;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd.SetupValidation;
using NPC_Plugin_Chooser_2.Models;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace NPC_Plugin_Chooser_2.View_Models.SetupWizard;

/// <summary>
/// One wizard page. Findings gate Next: any Error blocks it, any Warning needs the "I understand"
/// tick. Each page's view is a DataTemplate keyed on its type in SetupWizardWindow.xaml.
/// </summary>
public abstract class WizardStep : ReactiveObject
{
    private int _validationVersion;
    private string _acknowledgedWarnings = string.Empty;

    protected WizardStep(VM_SetupWizard wizard)
    {
        Wizard = wizard;
        this.WhenAnyValue(x => x.IsValidating, x => x.HasErrors, x => x.HasWarnings, x => x.WarningsAcknowledged,
                (validating, errors, warnings, acknowledged) => !validating && !errors && (!warnings || acknowledged))
            .ToPropertyEx(this, x => x.CanProceed);
    }

    public VM_SetupWizard Wizard { get; }
    public abstract string Title { get; }
    public abstract string Explanation { get; }
    public virtual bool IsApplicable => true;

    public ObservableCollection<SetupFinding> Findings { get; } = new();
    [Reactive] public bool IsValidating { get; private set; }
    [Reactive] public bool HasErrors { get; private set; }
    [Reactive] public bool HasWarnings { get; private set; }
    [Reactive] public bool WarningsAcknowledged { get; set; }
    [ObservableAsProperty] public bool CanProceed { get; }

    public async Task RevalidateAsync()
    {
        int version = ++_validationVersion;
        IsValidating = true;
        List<SetupFinding> findings;
        try
        {
            findings = await ValidateAsync();
        }
        catch (Exception ex)
        {
            findings = new() { SetupFinding.Error(L.F("Wizard.Page.ValidationFailed", ex.Message)) };
        }
        if (version != _validationVersion) return; // a newer edit superseded this run

        Findings.Clear();
        foreach (var finding in findings.OrderByDescending(f => f.Severity)) Findings.Add(finding);
        HasErrors = findings.Any(f => f.Severity == SetupSeverity.Error);

        // An acknowledgement covers the warnings the user actually read, not whatever replaces them.
        string warnings = string.Join("\n", findings.Where(f => f.Severity == SetupSeverity.Warning).Select(f => f.Message));
        if (warnings != _acknowledgedWarnings) WarningsAcknowledged = false;
        _acknowledgedWarnings = warnings;
        HasWarnings = warnings.Length > 0;
        IsValidating = false;
    }

    protected abstract Task<List<SetupFinding>> ValidateAsync();

    protected static Task<List<SetupFinding>> Done(List<SetupFinding> findings) => Task.FromResult(findings);
}

public sealed class ModManagerStep : WizardStep
{
    public ModManagerStep(VM_SetupWizard wizard) : base(wizard) { }
    public override string Title => L.T("Wizard.ModManager.Title");
    public override string Explanation =>
        L.T("Wizard.ModManager.Explanation");

    protected override Task<List<SetupFinding>> ValidateAsync() => Done(Wizard.ModManager switch
    {
        SetupModManager.MO2 => new() { SetupFinding.Info(L.T("Wizard.ModManager.Mo2Hint")) },
        SetupModManager.Vortex => new() { SetupFinding.Info(L.T("Wizard.ModManager.VortexHint")) },
        _ => new() { SetupFinding.Warning(L.T("Wizard.ModManager.OtherWarning")) },
    });
}

public sealed class InstallLocationStep : WizardStep
{
    private readonly bool _runningUnderMo2 = SetupValidators.IsRunningUnderMo2();

    public InstallLocationStep(VM_SetupWizard wizard) : base(wizard) { }
    public override string Title => L.T("Wizard.InstallLocation.Title");
    public override string Explanation =>
        L.F("Wizard.InstallLocation.Explanation", AppContext.BaseDirectory);

    protected override Task<List<SetupFinding>> ValidateAsync() => Done(SetupValidators.InstallLocation(
        AppContext.BaseDirectory, Wizard.EffectiveDataFolder, Wizard.ModsFolder, Wizard.ModManager, _runningUnderMo2));
}

public sealed class GameVersionStep : WizardStep
{
    private Dictionary<SkyrimRelease, string?>? _detected;

    public GameVersionStep(VM_SetupWizard wizard) : base(wizard) { }
    public override string Title => L.T("Wizard.GameVersion.Title");
    public override string Explanation =>
        L.T("Wizard.GameVersion.Explanation");

    [Reactive] public string DetectedInstallsText { get; private set; } = L.T("Wizard.GameVersion.LookingForInstalls");

    protected override async Task<List<SetupFinding>> ValidateAsync()
    {
        _detected ??= await Task.Run(() =>
            Wizard.SkyrimReleases.ToDictionary(r => r, EnvironmentProbe.FindDefaultGameFolder));
        var found = _detected.Where(kv => kv.Value != null).ToList();
        DetectedInstallsText = found.Count == 0
            ? L.T("Wizard.GameVersion.NoInstallsFound")
            : L.T("Wizard.GameVersion.InstallsFound") + "\n" + string.Join("\n", found.Select(kv => $"  {kv.Key}: {kv.Value}"));

        // A custom Data path already chosen says more about the real install than the default location.
        string? gameFolder = !string.IsNullOrWhiteSpace(Wizard.SkyrimGamePath)
            ? Path.GetDirectoryName(Wizard.SkyrimGamePath.TrimEnd('\\', '/'))
            : _detected.GetValueOrDefault(Wizard.SkyrimRelease);
        return SetupValidators.GameVersion(Wizard.SkyrimRelease, gameFolder);
    }
}

public sealed class GameDataStep : WizardStep
{
    private (SkyrimRelease, string)? _probedFor;

    public GameDataStep(VM_SetupWizard wizard) : base(wizard)
    {
        PortableGameDataFolders = SetupValidators.FindPortableGameDataFolders(AppContext.BaseDirectory);
        UseFolderCommand = ReactiveCommand.Create<string>(folder => Wizard.SkyrimGamePath = folder);
    }

    public ReactiveCommand<string, Unit> UseFolderCommand { get; }

    public override string Title => L.T("Wizard.GameData.Title");
    public override string Explanation =>
        L.T("Wizard.GameData.Explanation");

    public IReadOnlyList<string> PortableGameDataFolders { get; }
    public bool HasPortableGameDataFolders => PortableGameDataFolders.Count > 0;

    protected override async Task<List<SetupFinding>> ValidateAsync()
    {
        var findings = SetupValidators.DataFolderPath(Wizard.SkyrimGamePath);
        if (findings.Any(f => f.Severity == SetupSeverity.Error))
        {
            Wizard.LastProbe = null;
            _probedFor = null;
            return findings;
        }

        var key = (Wizard.SkyrimRelease, Wizard.SkyrimGamePath ?? string.Empty);
        if (_probedFor != key || Wizard.LastProbe == null)
        {
            var release = Wizard.SkyrimRelease;
            var path = Wizard.SkyrimGamePath;
            Wizard.LastProbe = await Task.Run(() => EnvironmentProbe.Run(release, path));
            _probedFor = key;
        }
        findings.AddRange(Wizard.LastProbe.Findings);

        if (string.IsNullOrWhiteSpace(Wizard.SkyrimGamePath) && PortableGameDataFolders.Count > 0)
        {
            findings.Add(SetupFinding.Warning(
                L.T("Wizard.GameData.PortableCopyFound")));
        }
        return findings;
    }
}

public sealed class ModsFolderStep : WizardStep
{
    public ModsFolderStep(VM_SetupWizard wizard) : base(wizard) { }
    public override string Title => L.T("Wizard.ModsFolder.Title");
    public override string Explanation =>
        L.T("Wizard.ModsFolder.Explanation");

    protected override Task<List<SetupFinding>> ValidateAsync() =>
        Done(SetupValidators.ModsFolder(Wizard.ModsFolder, Wizard.EffectiveDataFolder, Wizard.ModManager));
}

public sealed class ModlistFilterStep : WizardStep
{
    public ModlistFilterStep(VM_SetupWizard wizard) : base(wizard)
    {
        UseModlistCommand = ReactiveCommand.Create<string>(path =>
        {
            Wizard.MO2ModlistPath = path;
            Wizard.FilterByActiveModsMO2 = true;
        });
    }

    public ReactiveCommand<string, Unit> UseModlistCommand { get; }
    public override bool IsApplicable => Wizard.ModManager != SetupModManager.Other;
    public override string Title => L.T("Wizard.ModlistFilter.Title");
    public override string Explanation =>
        L.T("Wizard.ModlistFilter.Explanation");

    [Reactive] public IReadOnlyList<string> ProfileModlists { get; private set; } = Array.Empty<string>();
    [Reactive] public bool HasProfileModlists { get; private set; }

    protected override Task<List<SetupFinding>> ValidateAsync()
    {
        ProfileModlists = SetupValidators.FindMo2ProfileModlists(Wizard.ModsFolder);
        HasProfileModlists = ProfileModlists.Count > 0;
        if (!Wizard.FilterByActiveModsMO2)
        {
            return Done(new() { SetupFinding.Info(L.T("Wizard.ModlistFilter.Off")) });
        }
        return Done(SetupValidators.ModlistFilter(Wizard.MO2ModlistPath, Wizard.ModsFolder));
    }
}

public sealed record MugshotLink(string Name, string Url, string Note);

public sealed class MugshotSourcesStep : WizardStep
{
    public MugshotSourcesStep(VM_SetupWizard wizard) : base(wizard) { }
    public override string Title => L.T("Wizard.MugshotSources.Title");
    public override string Explanation =>
        L.T("Wizard.MugshotSources.Explanation");

    /// <summary>The curated packs the README FAQ and the Nexus description recommend.</summary>
    public IReadOnlyList<MugshotLink> CuratedSources { get; } = new[]
    {
        new MugshotLink("Natural Lighting Mugshots", "https://www.nexusmods.com/skyrimspecialedition/mods/97595", L.T("Wizard.MugshotSources.AuthorsFavorite")),
        new MugshotLink("EasyNPC Mugshot Collection", "https://www.nexusmods.com/skyrimspecialedition/mods/99546", ""),
        new MugshotLink("Modpocalypse mugshots", "https://www.nexusmods.com/skyrimspecialedition/mods/103837", ""),
    };

    protected override Task<List<SetupFinding>> ValidateAsync()
    {
        if (!Wizard.UseCuratedMugshots && !Wizard.UseFaceFinder && !Wizard.UseAutoGeneration && !Wizard.UseLiveTiles)
        {
            return Done(new() { SetupFinding.Error(L.T("Wizard.MugshotSources.NoneChosen")) });
        }
        var findings = new List<SetupFinding>();
        if (Wizard.UseCuratedMugshots)
        {
            findings.Add(SetupFinding.Info(L.T("Wizard.MugshotSources.CuratedHint")));
        }
        if (Wizard.UseFaceFinder)
        {
            findings.Add(SetupFinding.Info(L.T("Wizard.MugshotSources.FaceFinderHint")));
        }
        if (Wizard.UseAutoGeneration || Wizard.UseLiveTiles)
        {
            findings.Add(SetupFinding.Info(L.T("Wizard.MugshotSources.AutoGenHint")));
        }
        return Done(findings);
    }
}

public sealed class MugshotsFolderStep : WizardStep
{
    public MugshotsFolderStep(VM_SetupWizard wizard) : base(wizard) { }
    public override bool IsApplicable => Wizard.UseCuratedMugshots;
    public override string Title => L.T("Wizard.MugshotsFolder.Title");
    public override string Explanation =>
        L.T("Wizard.MugshotsFolder.Explanation");

    protected override Task<List<SetupFinding>> ValidateAsync() =>
        Done(SetupValidators.MugshotsFolder(Wizard.MugshotsFolder, Wizard.ModsFolder));
}

public sealed class FaceFinderStep : WizardStep
{
    public FaceFinderStep(VM_SetupWizard wizard) : base(wizard) { }
    public override bool IsApplicable => Wizard.UseFaceFinder;
    public override string Title => "FaceFinder";
    public override string Explanation =>
        L.T("Wizard.FaceFinder.Explanation");

    protected override Task<List<SetupFinding>> ValidateAsync()
    {
        string folder = string.IsNullOrWhiteSpace(Wizard.FaceFinderMugshotsFolder)
            ? Settings.GetDefaultFaceFinderMugshotsFolder()
            : Wizard.FaceFinderMugshotsFolder;
        var findings = SetupValidators.WritableFolder(folder, L.T("Wizard.FaceFinder.CacheFolderNoun"));
        findings.Add(Wizard.FaceFinderTestResult switch
        {
            null => SetupFinding.Info(L.T("Wizard.FaceFinder.NotTested")),
            > 0 => SetupFinding.Info(L.F("Wizard.FaceFinder.Connected", Wizard.FaceFinderTestResult)),
            _ => SetupFinding.Warning(L.T("Wizard.FaceFinder.Unreachable")),
        });
        return Done(findings);
    }
}

public sealed class AutoGenerationStep : WizardStep
{
    public AutoGenerationStep(VM_SetupWizard wizard) : base(wizard) { }
    public override bool IsApplicable => Wizard.UseAutoGeneration || Wizard.UseLiveTiles;
    public override string Title => L.T("Wizard.AutoGen.Title");
    public override string Explanation =>
        L.T("Wizard.AutoGen.Explanation");

    protected override Task<List<SetupFinding>> ValidateAsync()
    {
        string folder = string.IsNullOrWhiteSpace(Wizard.AutogenMugshotsFolder)
            ? Settings.GetDefaultAutogenMugshotsFolder()
            : Wizard.AutogenMugshotsFolder;
        var findings = SetupValidators.WritableFolder(folder, L.T("Wizard.AutoGen.MugshotFolderNoun"));
        if (Wizard.ModsFolder?.Any(c => c > 127) == true)
        {
            findings.Add(SetupFinding.Warning(L.T("Wizard.AutoGen.NonEnglishModsPath")));
        }
        if (Wizard.Renderer == MugshotRenderer.LegacyPortraitCreator &&
            !File.Exists(Path.Combine(AppContext.BaseDirectory, "NPC Portrait Creator", "NPCPortraitCreator.exe")))
        {
            findings.Add(SetupFinding.Error(L.T("Wizard.AutoGen.LegacyMissing")));
        }
        return Done(findings);
    }
}

public sealed class OutputDirectoryStep : WizardStep
{
    public OutputDirectoryStep(VM_SetupWizard wizard) : base(wizard) { }
    public override string Title => L.T("Wizard.OutputDirectory.Title");
    public override string Explanation =>
        L.T("Wizard.OutputDirectory.Explanation");

    protected override Task<List<SetupFinding>> ValidateAsync() => Done(SetupValidators.OutputDirectory(
        Wizard.OutputDirectory, Wizard.ModsFolder, Wizard.EffectiveDataFolder, Wizard.ModManager));
}

public sealed class OutputPluginNameStep : WizardStep
{
    public OutputPluginNameStep(VM_SetupWizard wizard) : base(wizard) { }
    public override string Title => L.T("Wizard.OutputPluginName.Title");
    public override string Explanation => L.T("Wizard.OutputPluginName.Explanation");

    protected override Task<List<SetupFinding>> ValidateAsync() =>
        Done(SetupValidators.OutputPluginName(Wizard.OutputPluginName, Wizard.LastProbe?.ActivePluginFileNames.ToList()));
}

public sealed class PatchingModeStep : WizardStep
{
    public PatchingModeStep(VM_SetupWizard wizard) : base(wizard) { }
    public override string Title => L.T("Wizard.PatchingMode.Title");
    public override string Explanation =>
        L.T("Wizard.PatchingMode.Explanation");

    protected override Task<List<SetupFinding>> ValidateAsync()
    {
        var findings = new List<SetupFinding>
        {
            SetupFinding.Info(L.T("Wizard.PatchingMode.DisabledModsTip")),
        };
        if (Wizard.PatchingMode == PatchingMode.Create)
        {
            findings.Add(SetupFinding.Info(L.T("Wizard.PatchingMode.CreateHint")));
        }
        return Done(findings);
    }
}

public sealed class OutputBackendStep : WizardStep
{
    public OutputBackendStep(VM_SetupWizard wizard) : base(wizard) { }
    public override string Title => L.T("Wizard.OutputBackend.Title");
    public override string Explanation =>
        L.T("Wizard.OutputBackend.Explanation");

    protected override Task<List<SetupFinding>> ValidateAsync()
    {
        var findings = new List<SetupFinding>();
        switch (Wizard.OutputBackend)
        {
            case OutputBackend.SkyPatcher:
                findings.Add(SetupFinding.Warning(L.T("Wizard.OutputBackend.SkyPatcherWarning")));
                break;
            case OutputBackend.Recast:
                findings.Add(SetupFinding.Warning(
                    L.T("Wizard.OutputBackend.RecastWarning")));
                break;
            default:
                findings.Add(SetupFinding.Info(L.T("Wizard.OutputBackend.EspInfo")));
                break;
        }
        return Done(findings);
    }
}

public sealed class SummaryStep : WizardStep
{
    public SummaryStep(VM_SetupWizard wizard) : base(wizard) { }
    public override string Title => L.T("Wizard.Summary.Title");
    public override string Explanation =>
        L.T("Wizard.Summary.Explanation");

    [Reactive] public IReadOnlyList<KeyValuePair<string, string>> Rows { get; private set; } =
        Array.Empty<KeyValuePair<string, string>>();

    protected override Task<List<SetupFinding>> ValidateAsync()
    {
        var d = Wizard.ToDraft();
        var sources = new List<string>();
        if (d.UseCuratedMugshots) sources.Add(L.T("Wizard.Summary.Source.Downloaded"));
        if (d.UseFaceFinder) sources.Add("FaceFinder");
        if (d.UseAutoGeneration) sources.Add(L.T("Wizard.Summary.Source.AutoGenerated"));
        if (d.UseLiveTiles) sources.Add(L.T("Wizard.Summary.Source.LiveTiles"));

        var rows = new List<KeyValuePair<string, string>>
        {
            new(L.T("Wizard.Summary.Row.SkyrimVersion"), d.SkyrimRelease.ToString()),
            new(L.T("Wizard.Summary.Row.GameDataFolder"), string.IsNullOrEmpty(d.SkyrimGamePath) ? L.F("Wizard.Summary.AutoDataFolder", Wizard.LastProbe?.DataFolderPath) : d.SkyrimGamePath),
            new(L.T("Wizard.Summary.Row.ModsFolder"), d.ModsFolder),
            new(L.T("Wizard.Summary.Row.ActiveModsFilter"), d.FilterByActiveModsMO2 ? d.MO2ModlistPath : L.T("Wizard.Summary.FilterOff")),
            new(L.T("Wizard.Summary.Row.MugshotSources"), string.Join(", ", sources)),
        };
        if (d.UseCuratedMugshots) rows.Add(new(L.T("Wizard.Summary.Row.MugshotsFolder"), d.MugshotsFolder));
        if (d.UseAutoGeneration || d.UseLiveTiles) rows.Add(new(L.T("Wizard.Summary.Row.Renderer"), d.Renderer.ToString()));
        rows.Add(new(L.T("Wizard.Summary.Row.OutputFolder"), SetupValidators.ResolveOutputDirectory(d.OutputDirectory, d.ModsFolder) ?? d.OutputDirectory));
        rows.Add(new(L.T("Wizard.Summary.Row.OutputPlugin"), d.OutputPluginName + ".esp"));
        rows.Add(new(L.T("Wizard.Summary.Row.PatchingMode"), d.PatchingMode.ToString()));
        rows.Add(new(L.T("Wizard.Summary.Row.OutputType"), d.OutputBackend == OutputBackend.Recast ? L.F("Wizard.Summary.RecastWithMode", d.RecastMode) : d.OutputBackend.ToString()));
        Rows = rows;

        var findings = new List<SetupFinding>();
        bool modsFolderChanges = !string.IsNullOrWhiteSpace(Wizard.AppliedModsFolder) &&
                                 !SetupValidators.PathsEqual(Wizard.AppliedModsFolder, d.ModsFolder);
        if (modsFolderChanges && Wizard.ExistingModCount > 0)
        {
            findings.Add(SetupFinding.Warning(
                L.F("Wizard.Summary.ModsFolderChanges", Wizard.ExistingModCount)));
        }
        if (string.IsNullOrWhiteSpace(Wizard.AppliedModsFolder) || modsFolderChanges)
        {
            findings.Add(SetupFinding.Info(L.T("Wizard.Summary.WillScan")));
        }
        return Done(findings);
    }
}
