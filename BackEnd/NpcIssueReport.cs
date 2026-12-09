using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.BackEnd;

public sealed record NpcIssueReportResult(string Text, IReadOnlyList<string> Recommendations);

/// <summary>
/// Read-only support export. Uses current choices for intent and the normal output validator
/// for deployed evidence. No patching, settings persistence, or automatic repairs.
/// </summary>
public sealed class NpcIssueReport
{
    internal const string RelaunchRecommendation = "Close N.P.C.2, enable the generated output and its plugins in your mod manager, then relaunch N.P.C.2 through the mod manager and generate this report again.";
    private readonly Settings _settings;
    private readonly EnvironmentStateProvider _environment;
    private readonly RecordHandler _records;
    private readonly OutfitDisplayResolver? _outfitResolver;
    internal delegate ValidationRunResult ValidateOutput(IReadOnlyList<FormKey> npcs,
        IProgress<(int current, int total, string message)>? progress, CancellationToken ct, bool includeOutputWideChecks);
    private readonly ValidateOutput _validate;

    public NpcIssueReport(Settings settings, EnvironmentStateProvider environment,
        RecordHandler records, OutputValidator validator, OutfitDisplayResolver outfitResolver)
        : this(settings, environment, records, validator.Validate)
    {
        _outfitResolver = outfitResolver;
    }

    internal NpcIssueReport(Settings settings, EnvironmentStateProvider environment,
        RecordHandler records, ValidateOutput validate)
    {
        _settings = settings;
        _environment = environment;
        _records = records;
        _validate = validate;
    }

    /// <summary>Run off the UI thread while the modal progress window holds settings stable.</summary>
    public NpcIssueReportResult Generate(FormKey npcKey, string displayName, bool outputWrittenThisSession,
        IProgress<(int current, int total, string message)>? progress, CancellationToken ct)
    {
        var log = new StringBuilder();
        log.AppendLine("NPC Plugin Chooser 2 - NPC Issue Report");
        log.AppendLine($"Generated: {DateTimeOffset.Now:O}");
        log.AppendLine($"App version: {App.ProgramVersion}; saved settings version: {_settings.ProgramVersion}");
        log.AppendLine($"OS: {RuntimeInformation.OSDescription}; runtime: {RuntimeInformation.FrameworkDescription}; process: {RuntimeInformation.ProcessArchitecture}");
        log.AppendLine($"NPC: {displayName}");
        log.AppendLine($"Target FormKey: {npcKey}");
        log.AppendLine($"Output written this session: {outputWrittenThisSession}");
        if (outputWrittenThisSession)
            log.AppendLine("CAUTION: The current mod-manager file view may predate the latest output. Validation below may describe stale output.");

        bool selected = _settings.SelectedAppearanceMods.TryGetValue(npcKey, out var selection);
        var mod = selected ? _settings.ModSettings.FirstOrDefault(m =>
            string.Equals(m.DisplayName, selection.ModName, StringComparison.OrdinalIgnoreCase)) : null;
        FormKey donorKey = selected ? selection.NpcFormKey : npcKey;
        INpcGetter? target = null;
        INpcGetter? donor = null;
        // Keep config caches private, but use the same live headgear-conflict probe as the
        // patcher. Remembered answers apply only while their conflict still exists.
        var resolver = new OutfitDisplayResolver(_settings, _environment, _records)
        {
            HeadgearConflictProbe = _outfitResolver?.HeadgearConflictProbe
        };

        Section("Environment", L.T("Validate.IssueReport.Progress.Section.Environment"), () =>
        {
            log.AppendLine($"Environment status: {_environment.Status}");
            log.AppendLine($"Environment error: {_environment.EnvironmentBuilderError}");
            log.AppendLine($"Game release: {_settings.SkyrimRelease}; game path: {_settings.SkyrimGamePath}");
            log.AppendLine($"Data folder: {_environment.DataFolderPath}");
            log.AppendLine($"Mods folder: {_settings.ModsFolder}");
            log.AppendLine($"MO2 active-mod filtering: {_settings.FilterByActiveModsMO2}; modlist: {_settings.MO2ModlistPath}");
            log.AppendLine($"Load order file: {_environment.LoadOrderFilePath}");
            log.AppendLine($"Creation Club listings: {_environment.CreationClubListingsFilePath}");
            log.AppendLine($"Output directory setting: {_settings.OutputDirectory}; append timestamp: {_settings.AppendTimestampToOutputDirectory}");
            log.AppendLine($"Resolved output folder: {_environment.OutputModFolderPath}");
            log.AppendLine($"Output plugin: {_environment.OutputPluginFileName}");
            log.AppendLine("Runtime DLLs visible in Data (presence does not prove successful in-game loading):");
            foreach (var relative in new[] { OutfitDisplayResolver.SkyPatcherDllRelativePath,
                         OutfitDisplayResolver.SpidDllRelativePath, @"SKSE\Plugins\Recast.dll",
                         @"SKSE\Plugins\skee64.dll", @"SKSE\Plugins\skeeVR.dll" })
            {
                var path = Path.Combine(_environment.DataFolderPath.Path, relative);
                log.AppendLine($"  {relative}: {(File.Exists(path) ? "present; " + System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion : "not found")}");
            }
            log.AppendLine(new RaceMenuDetector(_environment).State.Describe());
        });

        Section("Appearance selection and output settings (current intent)", L.T("Validate.IssueReport.Progress.Section.Appearance"), () =>
        {
            log.AppendLine($"Selected appearance mod: {(selected ? selection.ModName : "<no selection>")}");
            log.AppendLine($"Selected mod configured: {mod != null}");
            log.AppendLine($"Appearance donor FormKey: {donorKey}; shared appearance: {donorKey != npcKey}");
            AppendSettings(log, _settings, mod, npcKey);
            if (mod == null) return;
            log.AppendLine($"Source plugins (configured order): {string.Join(", ", mod.CorrespondingModKeys)}");
            log.AppendLine($"Resource-only plugins: {string.Join(", ", mod.ResourceOnlyModKeys)}");
            log.AppendLine($"Pinned donor plugin: {(mod.NpcPluginDisambiguation.TryGetValue(donorKey, out var pin) ? pin.ToString() : "automatic")}");
            foreach (var folder in mod.CorrespondingFolderPaths)
                log.AppendLine($"Mod folder: {folder}; exists: {Directory.Exists(folder)}");
            log.AppendLine($"FaceGen-only entry: {mod.IsFaceGenOnlyEntry}; FaceGen-only donor: {mod.FaceGenOnlyNpcFormKeys.Contains(donorKey)}");
            log.AppendLine($"Copy assets: {mod.CopyAssets}; overwrite base-game assets: {mod.OverwriteBaseGameAssets}");
            log.AppendLine($"Merge dependencies: {mod.MergeInDependencyRecords}; injected records: {mod.HandleInjectedRecords}");
            log.AppendLine($"Record override handling: {mod.ModRecordOverrideHandlingMode ?? _settings.DefaultRecordOverrideHandlingMode}; include all overrides: {mod.IncludeAllOverrides}; appearance only: {mod.AppearanceOverridesOnly}");
            log.AppendLine($"Override roots: {string.Join(", ", NpcRootFieldCatalog.Resolve(mod, _settings).OrderBy(x => x))}");
            foreach (var choice in mod.PluginMergeInOverrides.OrderBy(x => x.Key.ToString()))
                log.AppendLine($"Plugin merge override: {choice.Key} = {choice.Value}");
            foreach (var source in _settings.GetEffectiveNpcWigSources(mod, donorKey))
                log.AppendLine($"Detected effective donor wig: {source.Kind}; {source.RecordFormKey}; {source.EditorId}");
            log.AppendLine($"Detected antler armors: {string.Join(", ", mod.DetectedAntlerArmors)}");
            log.AppendLine($"Detected antler armatures: {string.Join(", ", mod.DetectedAntlerArmatures)}");
            log.AppendLine($"Detected antler head parts: {string.Join(", ", mod.DetectedAntlerHeadParts)}");
        });

        Section("NPC records in the patching environment (output trimmed)", L.T("Validate.IssueReport.Progress.Section.NpcRecords"), () =>
        {
            var cache = _environment.LinkCache;
            if (cache == null) { log.AppendLine("No link cache available."); return; }
            target = cache.TryResolve<INpcGetter>(npcKey, out var found) ? found : null;
            foreach (var context in cache.ResolveAllContexts<INpc, INpcGetter>(npcKey))
                log.AppendLine($"Record provider (winner first): {context.ModKey}");
            AppendNpc(log, "Target winner", target);
            if (mod != null)
                donor = _records.ResolveNpcPreferringMod(donorKey, mod,
                    new HashSet<string>(mod.CorrespondingFolderPaths, StringComparer.OrdinalIgnoreCase),
                    mod.FaceGenOnlyNpcFormKeys.Contains(donorKey));
            AppendNpc(log, "Selected donor", donor);
            var writtenRecord = _settings.PatchingMode == PatchingMode.CreateAndPatch ? target : donor;
            log.AppendLine($"Effective NPC wig mode (settings/record prediction): {resolver.GetEffectiveWigModeForNpc(npcKey, donorKey, mod, writtenRecord)}");
            log.AppendLine("Wig prediction includes remembered headgear and runtime-outfit choices only while their conflicts exist; bake safety fallbacks are decided during patching.");
            log.AppendLine($"Written outfit field inert: {_settings.OutfitFieldIsInert(writtenRecord)}");
        });

        Section("Outfit delivery prediction (current settings and visible runtime configs)", L.T("Validate.IssueReport.Progress.Section.Outfit"), () =>
        {
            AppendOutfit(log, resolver.ResolveForDisplay(npcKey, donorKey, mod, true));
            foreach (var dormant in resolver.FindDormantDistributions(npcKey, mod))
                log.AppendLine($"Dormant distribution: {dormant.Describe()}");
            var wig = resolver.ComputeWigPersistence(donorKey, npcKey, mod);
            log.AppendLine($"Outfit-carried wig persistence: {wig.Reason}; {wig.RuntimeSourceDetail}");
            if (wig.AnyDropped) log.AppendLine($"Wig advice: {wig.FixAdvice}");
            if (resolver.FindRuntimeOutfitWigRisk(npcKey, donorKey, mod) is { } risk)
                log.AppendLine($"Runtime outfit wig risk: {risk.Describe()}");
        });

        Section("Last deployed run (Data/NPC_Token.json)", L.T("Validate.IssueReport.Progress.Section.LastRun"), () =>
        {
            var path = Path.Combine(_environment.DataFolderPath.Path, "NPC_Token.json");
            log.AppendLine($"Ledger path: {path}");
            if (!File.Exists(path)) { log.AppendLine("Ledger missing; last-run coverage unknown."); return; }
            var token = JSONhandler<NpcToken>.LoadJSONFile(path, out var ok, out var error);
            if (!ok || token == null) { log.AppendLine($"Ledger unreadable: {error}"); return; }
            log.AppendLine($"Created: {token.CreationDate}; backend: {token.GetEffectiveOutputBackend()}; patching mode: {token.PatchingMode}; Recast mode: {token.RecastMode}");
            log.AppendLine($"Created plugin count: {token.CreatedPlugins.Count}");
            if (token.ProcessedNpcs.TryGetValue(npcKey, out var entry))
                log.AppendLine($"Patched with: {entry.ModName}; donor: {entry.SourceNpcFormKey}; appearance plugin: {entry.AppearancePlugin}; output plugin: {entry.OutputPlugin}");
            else
                log.AppendLine(token.ProcessedNpcs.Count == 0 ? "Ledger has no coverage data." : "NPC not in patched ledger.");
            if (token.SkippedNpcs.TryGetValue(npcKey, out var reason)) log.AppendLine($"Recorded skip reason: {reason}");
        });

        ct.ThrowIfCancellationRequested();
        ValidationRunResult validation;
        try
        {
            validation = selected
                ? _validate(new[] { npcKey }, progress, ct, includeOutputWideChecks: false)
                : new ValidationRunResult { Blocked = true, BlockReason = "No appearance is selected for this NPC; there is no intended output to validate." };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            validation = new ValidationRunResult { Blocked = true, BlockReason = "Output validation failed.", DiagnosticLog = ex.ToString() };
        }
        ct.ThrowIfCancellationRequested();
        AppendValidation(log, validation);
        // Sanitize at the export boundary so validation traces, exceptions and advice are
        // covered as well as the paths collected directly by this report.
        return new NpcIssueReportResult(RedactUserPaths(log.ToString()),
            GetRecommendations(validation, outputWrittenThisSession).Select(x => RedactUserPaths(x)).ToArray());

        // title is the report file's (English) heading; progressText is the progress window's line.
        void Section(string title, string progressText, Action append)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((0, 0, progressText));
            log.AppendLine().AppendLine($"=== {title} ===");
            try { append(); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log.AppendLine($"Section unavailable: {ex}"); }
        }
    }

    internal static string RedactUserPaths(string text, string? userName = null, string? userProfile = null)
    {
        userName ??= Environment.UserName;
        userProfile ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Also cover stored paths belonging to another Windows profile (including
        // developer paths in exception stacks), forward slashes and JSON-escaped paths.
        text = Regex.Replace(text,
            @"(?<root>[\\/]+(?:Users|Documents and Settings)[\\/]+)[^\\/\r\n""<>|:;]+",
            match => match.Groups["root"].Value + "[REDACTED]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Profiles can live outside C:\Users and need not match the login name.
        var profileParts = userProfile.TrimEnd('\\', '/').Split(new[] { '\\', '/' },
            StringSplitOptions.RemoveEmptyEntries);
        if (profileParts.Length > 1)
        {
            var prefix = userProfile.StartsWith(@"\\") || userProfile.StartsWith("//") ? @"[\\/]{2,}" : "";
            var pattern = prefix + string.Join(@"[\\/]+", profileParts.Select(Regex.Escape))
                + @"(?=[\\/]|$|[\r\n""';,)])";
            text = Regex.Replace(text, pattern, _ => "%USERPROFILE%",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        if (!string.IsNullOrWhiteSpace(userName))
        {
            // Redact the login name anywhere in an absolute path, including custom
            // folders such as D:\Alice's Mods, without changing names in ordinary prose.
            text = Regex.Replace(text, @"(?:[A-Z]:[\\/]+|[\\/]{2})[^\r\n""<>|;]+",
                match => string.Join("[REDACTED]", match.Value.Split("[REDACTED]", StringSplitOptions.None)
                    .Select(part => part.Replace(userName, "[REDACTED]", StringComparison.OrdinalIgnoreCase))),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            text = Regex.Replace(text, @"(?<=[\\/])" + Regex.Escape(userName) + @"(?=[\\/]|$)",
                _ => "[REDACTED]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return text;
    }

    internal static void AppendSettings(StringBuilder log, Settings settings, ModSetting? mod, FormKey npcKey)
    {
        log.AppendLine($"Output backend: {settings.OutputBackend}; patching mode: {settings.PatchingMode}; Recast mode: {settings.RecastMode}; Recast priority: {settings.RecastPatchPriority}");
        log.AppendLine($"Template mode: global={settings.TemplateHandlingMode}; mod={mod?.ModTemplateHandlingMode?.ToString() ?? "inherit"}; effective={settings.GetEffectiveTemplateHandlingMode(mod)}");
        var choice = settings.NpcOutfitOverrides.GetValueOrDefault(npcKey);
        bool include = mod != null && (choice == OutfitOverride.Yes || (choice != OutfitOverride.No && mod.IncludeOutfits));
        log.AppendLine($"Include outfits: mod={mod?.IncludeOutfits.ToString() ?? "unavailable"}; NPC override={choice}; effective intent={include}");
        log.AppendLine("Include-outfit intent is separate from delivery: Create mode copies the donor record; templates and runtime distributors may replace the outfit.");
        log.AppendLine($"Wig mode: global={settings.DefaultWigHandlingMode}; mod={mod?.ModWigHandlingMode?.ToString() ?? "inherit"}; effective mod mode={settings.GetEffectiveWigMode(mod)}");
        log.AppendLine($"Antler mode: global={settings.DefaultAntlerHandlingMode}; mod={mod?.ModAntlerHandlingMode?.ToString() ?? "inherit"}; effective={settings.GetEffectiveAntlerMode(mod)}");
        log.AppendLine($"Converted wig hair tint: global={settings.DefaultWigHairTintMode}; mod={mod?.ModWigHairTintMode?.ToString() ?? "inherit"}; NPC={settings.GetNpcWigHairTintMode(npcKey)?.ToString() ?? "inherit"}; effective={settings.GetEffectiveWigHairTintMode(mod, npcKey)}");
        log.AppendLine($"Wig/headgear choice: {settings.GetWigHeadgearChoice(npcKey)?.ToString() ?? "not set"}");
        log.AppendLine($"Runtime outfit wig choice: {settings.GetRuntimeOutfitWigChoice(npcKey)?.ToString() ?? "not set"}");
        log.AppendLine($"Publish forwarded outfits to SkyPatcher/SPID: {settings.PublishForwardedOutfitsToDistributors}");
        log.AppendLine($"SkyPatcher directives available in selected backend: {settings.SkyPatcherDirectivesAvailable}");
        log.AppendLine($"Auto ESL: {settings.AutoEslIfy}; auto split: {settings.AutoSplitOutput}; split: {settings.SplitOutput}; gender: {settings.SplitOutputByGender}; race: {settings.SplitOutputByRace}; NPC limit: {settings.SplitOutputMaxNpcs}");
        log.AppendLine($"Manual wig scope: {settings.ManualWigBlockScope}; manual antler scope: {settings.ManualAntlerBlockScope}");
        // The effective wig sources are logged separately. Global designation provenance
        // can name unrelated NPCs/mods, so keep only counts here.
        log.AppendLine($"Manual designation counts: wigs={settings.ManualWigArmatures.Count}; non-wigs={settings.ManualNonWigArmatures.Count}; antlers={settings.ManualAntlerHeadParts.Count}");
    }

    private static void AppendNpc(StringBuilder log, string label, INpcGetter? npc)
    {
        if (npc == null) { log.AppendLine($"{label}: unresolved"); return; }
        log.AppendLine($"{label}: {npc.FormKey}; EditorID={npc.EditorID}; name={npc.Name}");
        log.AppendLine($"  Race={npc.Race.FormKey}; flags={npc.Configuration.Flags}; weight={npc.Weight.ToString(CultureInfo.InvariantCulture)}; height={npc.Height.ToString(CultureInfo.InvariantCulture)}");
        log.AppendLine($"  Template={npc.Template.FormKey}; template flags={npc.Configuration.TemplateFlags}");
        log.AppendLine($"  Default outfit={npc.DefaultOutfit.FormKey}; sleeping outfit={npc.SleepingOutfit.FormKey}; skin={npc.WornArmor.FormKey}");
        log.AppendLine($"  Hair color={npc.HairColor.FormKey}; head texture={npc.HeadTexture.FormKey}; head parts={string.Join(", ", npc.HeadParts.Select(x => x.FormKey))}");
    }

    internal static void AppendOutfit(StringBuilder log, OutfitDisplayResult outfit)
    {
        log.AppendLine("This is a static prediction, not an observation of a running game or saved actor.");
        log.AppendLine($"Predicted outfit: {outfit.OutfitFormKey}; source: {outfit.Source}; {outfit.SourceDetail}");
        log.AppendLine($"SkyPatcher competing: {outfit.Contest.SkyPatcher}; outranks NPC2: {outfit.Contest.SkyPatcherOutranksNpc2Ini}; {outfit.Contest.SkyPatcherDetail}");
        log.AppendLine($"SPID competing: {outfit.Contest.Spid}; file: {outfit.Contest.SpidSourceFile}; {outfit.Contest.SpidDetail}");
        log.AppendLine($"Record outfit inert: {outfit.RecordOutfitInert}; inventory template source: {outfit.InventoryTemplateSource}");
        log.AppendLine($"Outfit warning: {outfit.WarningText}");
        foreach (var approximation in outfit.Approximations) log.AppendLine($"Approximation: {approximation}");
    }

    internal static void AppendValidation(StringBuilder log, ValidationRunResult result)
    {
        log.AppendLine().AppendLine("=== Output validation (requested NPC only) ===");
        log.AppendLine($"Status: {(result.Blocked ? "BLOCKED / NOT COMPLETED" : "completed")}; NPCs checked: {result.NpcsChecked}");
        if (result.Blocked) log.AppendLine($"Reason: {result.BlockReason}");
        log.AppendLine($"Findings: {result.Issues.Count(x => x.Severity == ValidationSeverity.Error)} error(s), {result.Issues.Count(x => x.Severity == ValidationSeverity.Warning)} warning(s), {result.Issues.Count(x => x.Severity == ValidationSeverity.Info)} info");
        foreach (var note in result.Notes) log.AppendLine($"Note: {note}");
        foreach (var recommendation in result.Recommendations) log.AppendLine($"Automatic fix recommendation: {recommendation}");
        foreach (var issue in result.Issues)
        {
            log.AppendLine($"[{issue.Severity}/{issue.Check}] {issue.NpcDisplayName} [{issue.NpcFormKey}] FormID={issue.NpcFormId}; selected={issue.SelectedMod}");
            log.AppendLine(issue.Issue);
            log.AppendLine($"Winning source: {issue.WinningSource}");
            log.AppendLine($"Details: {issue.Details}");
            if (!string.IsNullOrWhiteSpace(issue.Recommendation)) log.AppendLine($"Automatic fix recommendation: {issue.Recommendation}");
            log.AppendLine();
        }
        log.AppendLine("--- Validator trace ---").AppendLine(result.DiagnosticLog);
    }

    internal static IReadOnlyList<string> GetRecommendations(ValidationRunResult result, bool staleOutput)
    {
        // Do not send users chasing conflicts in a file view known to predate the patch run.
        if (staleOutput) return new[] { RelaunchRecommendation };
        return result.Recommendations.Concat(result.Issues.Where(x => x.Severity != ValidationSeverity.Info)
            .Select(x => x.Recommendation)).Select(x => x.Trim()).Where(x => x.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static string SuggestFileName(string displayName, FormKey npcKey)
    {
        var safeName = new string(displayName.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim().TrimEnd('.');
        if (safeName.Length > 80) safeName = safeName[..80];
        return $"NPC2 Issue Report - {safeName} - {npcKey.ID:X6}.txt";
    }
}
