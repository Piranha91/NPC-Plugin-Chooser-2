using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reactive.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using Newtonsoft.Json;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>
/// Handles migrating user settings from older versions of the application to the current version.
/// </summary>
public class UpdateHandler 
{
    private readonly Settings _settings;
    private readonly IReadOnlyList<string> _archiveCacheFolders;

    /// <param name="archiveCacheFolders">Renderer extraction folders the 2.2.6 migration offers to
    /// delete; null means the real ones next to the exe. Tests pass their own (or none), since the
    /// test host's folder holds the integration tests' extractions.</param>
    public UpdateHandler(Settings settings, IReadOnlyList<string>? archiveCacheFolders = null)
    {
        _settings = settings;
        _archiveCacheFolders = archiveCacheFolders ?? new[]
        {
            CharacterViewerHost.BsaAssetMode.ExtractionCacheFolder,
            CharacterViewerHost.BsaAssetMode.LegacyExtractionCacheFolder,
        };
    }

    // Distinct from a read error, which lets the settings loader try the rolling .bak.
    internal sealed class SettingsBackupException(string folder, Exception cause)
        : Exception($"Could not back up settings in {folder}: {cause.Message}", cause)
    {
        public string Folder { get; } = folder;
    }

    // Read only as far as the top-level ProgramVersion (normally the first field).
    // A change that breaks deserialization of a later field must not cost us the original.
    private static string? ReadSettingsVersion(Stream source)
    {
        using var text = new StreamReader(source, leaveOpen: true);
        using var json = new JsonTextReader(text);
        try
        {
            while (json.Read())
            {
                if (json.Depth == 1 && json.TokenType == JsonToken.PropertyName &&
                    string.Equals((string?)json.Value, nameof(Settings.ProgramVersion), StringComparison.OrdinalIgnoreCase))
                    return json.ReadAsString();
            }
        }
        catch (JsonException)
        {
            // No readable version. Leave the existing corrupt-file recovery path in charge.
        }
        return null;
    }

    /// <summary>Preserve the exact file before loading settings, running migrations or enabling saves.</summary>
    internal static void BackUpSettingsBeforeUpdate(FileStream source)
    {
        string? version = ReadSettingsVersion(source);
        if (string.IsNullOrWhiteSpace(version)) return;

        string folder = Path.Combine(Path.GetDirectoryName(source.Name)!, "Backups");
        try
        {
            ProgramVersion savedVersion = version;
            if (savedVersion >= App.ProgramVersion) return;

            Directory.CreateDirectory(folder);
            string stem = Path.Combine(folder, $"Settings-{savedVersion}-to-{App.ProgramVersion}");
            string destination = stem + ".json";
            // Startup may be retried before a save stamps the new version. Reuse an identical
            // backup, but keep both files if a different profile from that version was restored.
            for (int n = 2; File.Exists(destination); n++)
            {
                using var existing = File.OpenRead(destination);
                source.Position = 0;
                if (source.Length == existing.Length && SHA256.HashData(source).SequenceEqual(SHA256.HashData(existing)))
                    return;
                destination = $"{stem}-{n}.json";
            }

            WriteBackup(source, destination);
            StartupLogger.Log($"Saved pre-update settings to {destination}");
        }
        catch (Exception ex)
        {
            throw new SettingsBackupException(folder, ex);
        }
    }

    // Only publish a complete backup. A failed copy must never count as a successful one.
    private static void WriteBackup(Stream source, string destination)
    {
        string temp = destination + $".{Guid.NewGuid():N}.tmp";
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                source.Position = 0;
                source.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, destination, overwrite: false);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    /// <summary>
    /// Checks the settings version against the current program version and applies any necessary updates.
    /// Runs as soon as the settings are read in
    /// </summary>
    public async Task InitialCheckForUpdatesAndPatch(VM_SplashScreen? splashReporter = null)
    {
        // If the settings version is empty (e.g., a new user), there's nothing to migrate.
        if (string.IsNullOrWhiteSpace(_settings.ProgramVersion))
        {
            Debug.WriteLine("New user or fresh settings, skipping update check.");
            // Fresh settings have no stale analysis caches, and every migration is now
            // version-gated. A fresh user's ProgramVersion is stamped to current on first
            // save, so none of the < X.Y.Z gates re-fire — nothing to pre-stamp here.
            return;
        }

        // Use the custom ProgramVersion class for comparison.
        // The string from settings is implicitly converted to a ProgramVersion object.
        ProgramVersion settingsVersion = _settings.ProgramVersion;
        ProgramVersion currentVersion = App.ProgramVersion;

        Debug.WriteLine($"Updating settings from version {settingsVersion} to {currentVersion}");

        // --- Update Logic ---
        // Updates should be cumulative. If a user jumps from 2.0.7 to 2.1.0,
        // all intermediate patches (for < 2.0.8, < 2.0.9, etc.) should be applied in order.
        // The `if` statements are not `else if` for this reason.

        if (settingsVersion < "2.0.4")
        {
            UpdateTo2_0_4_Initial();
        }

        if (settingsVersion < "2.0.7")
        {
            UpdateTo2_0_7_Initial();
        }

        if (settingsVersion < "2.1.7")
        {
            UpdateTo2_1_7_Initial();
            // Must run BEFORE the NPCs/Mods VMs are constructed: those VMs auto-load the
            // previously-selected NPC, which can re-populate the new FaceFinder/AutoGen
            // roots and collide with the migration's File.Move destinations.
            await MaybeMoveLegacyMugshotFiles_Initial(splashReporter);
        }

        if (settingsVersion < "2.2.1")
        {
            UpdateTo2_2_1_Initial();
        }

        // 2.2.3: re-run analysis on mods whose cached snapshot would otherwise hit and skip
        // the current record-less-FaceGen and wig/antler detection. Both null every mod's
        // LastKnownState; calling them together is idempotent.
        if (settingsVersion < "2.2.3")
        {
            InvalidateAnalysisCachesForRecordlessFaceGenNpcs_Initial();
            InvalidateAnalysisCachesForWigScan_Initial();
            RemoveSelfSharedAppearances_Initial();
            MaterializeResourcePluginMergeToggles_Initial();
            InvalidateCachesForAppearanceRaceRule_Initial();
        }

        if (settingsVersion < "2.2.6")
        {
            // Also how an already-installed Recast replacer pack gets imported on upgrade: replacer
            // files are read only on an analysis cache miss, and this nulls every mod's snapshot, so
            // the next population re-reads each mod's Recast TOMLs, adds the guest shares and caches
            // their donors (VM_Mods.ResolveAndApplySkyPatcherGuests). Keep it unconditional while
            // that is true.
            InvalidateCachesForContextFreeRaceVerdicts_Initial();
            // Before the container builds the GameAssetResolver, which reads the mode once.
            await OfferInMemoryArchiveAssets_Initial(splashReporter);
        }

        if (settingsVersion < "2.2.9")
        {
            RetryMissingResourceMasters_Initial();
        }

        Debug.WriteLine("Settings update process complete.");
    }

    // Population checks missing resource masters even on analysis cache hits. Only folders
    // previously rejected for a missing master would skip that scan altogether. Let the
    // normal scan retry them once, before VM_Settings reads the rejection list. A still
    // missing master can be reported again without repeating this migration next launch.
    private void RetryMissingResourceMasters_Initial()
    {
        foreach (var folder in _settings.CachedMissingMasterMods.Keys)
        {
            _settings.CachedNonAppearanceMods.Remove(folder);
        }

        StartupLogger.Log($"2.2.9: checking saved mods for resource masters at startup, " +
                          $"including {_settings.CachedMissingMasterMods.Count} previously rejected folder(s).");
        _settings.CachedMissingMasterMods.Clear();
    }

    // <summary>
    /// Checks the settings version against the current program version and applies any necessary updates.
    /// Runs after UI initializes
    /// </summary>
    public async Task FinalCheckForUpdatesAndPatch(VM_NpcSelectionBar npcsVm, VM_Mods modsVm, PluginProvider pluginProvider,
        Auxilliary aux, EnvironmentStateProvider environmentStateProvider, VM_SplashScreen? splashReporter)
    {
        // If the settings version is empty (e.g., a new user), there's nothing to migrate.
        if (string.IsNullOrWhiteSpace(_settings.ProgramVersion))
        {
            // No rescan either: a new user's mods are all scanned by this launch's analysis.
            Debug.WriteLine("New user or fresh settings, skipping update check.");
            return;
        }

        // Use the custom ProgramVersion class for comparison.
        // The string from settings is implicitly converted to a ProgramVersion object.
        ProgramVersion settingsVersion = _settings.ProgramVersion;
        ProgramVersion currentVersion = App.ProgramVersion;

        // If the settings version is the same or newer, no action is needed.
        if (settingsVersion >= currentVersion)
        {
            await RescanStaleOverrideNeeds(modsVm, pluginProvider, splashReporter);
            return;
        }

        splashReporter?.UpdateStep(L.F("App.Update.Step.FromVersion", settingsVersion, currentVersion));
        Debug.WriteLine($"Updating settings from version {settingsVersion} to {currentVersion}");

        // --- Update Logic ---
        // Updates should be cumulative. If a user jumps from 2.0.7 to 2.1.0,
        // all intermediate patches (for < 2.0.8, < 2.0.9, etc.) should be applied in order.
        // The `if` statements are not `else if` for this reason.

        if (settingsVersion < "2.0.4")
        {
            await UpdateTo2_0_4_Final(modsVm, splashReporter);
        }

        if (settingsVersion < "2.0.5")
        {
            await UpdateTo2_0_5_Final(modsVm, splashReporter);
        }

        if (settingsVersion < "2.0.9")
        {
            await UpdateTo2_0_7_Final(modsVm, npcsVm, splashReporter);
        }

        if (settingsVersion < "2.1.1")
        {
            await UpdateTo2_1_1_Final(modsVm, splashReporter);
        }
        
        if (settingsVersion < "2.1.3")
        {
            await UpdateTo2_1_3_Final(modsVm, npcsVm, pluginProvider, aux, environmentStateProvider, splashReporter);
        }

        if (settingsVersion < "2.1.6")
        {
            await UpdateTo2_1_6_Final(modsVm, pluginProvider, environmentStateProvider, splashReporter);
        }

        if (settingsVersion < "2.1.7")
        {
            await UpdateTo2_1_7_Final(modsVm, splashReporter);
        }

        if (settingsVersion < "2.2.2")
        {
            await UpdateTo2_2_2_Final(modsVm, splashReporter);
        }

        if (settingsVersion < "2.2.3")
        {
            await UpdateTo2_2_3_Final(modsVm, npcsVm, environmentStateProvider, splashReporter);

            // Its own step rather than part of UpdateTo2_2_3_Final: it repairs mod entries, not
            // selections, so it must also run for a user who has not chosen any appearances yet
            // (that migration returns early when they haven't).
            if (environmentStateProvider is not null)
            {
                RepairSourcePluginDisambiguation(modsVm, environmentStateProvider.LoadOrderModKeys);
            }
        }

        // Not version-gated: brings in mods from before 2.2.7 and mods scanned under an older rule alike.
        await RescanStaleOverrideNeeds(modsVm, pluginProvider, splashReporter);

        Debug.WriteLine("Settings update process complete.");
    }

    /// <summary>
    /// 2.1.6 migration. Three passes over every mod setting:
    ///   1. Populate <see cref="VM_ModSetting.ReplacerTargetModKeys"/> by re-parsing the
    ///      mod's SkyPatcher INIs against the live load order + the plugins currently
    ///      attached to the VM. SkyPatcher template replacers (e.g. <c>t_Amalee_Replacer.esp</c>
    ///      patching Amalee in <c>3DNPC.esp</c>) don't override the foundation's NPC records,
    ///      so without this signal step 2 can't recognise the foundation and would re-attach
    ///      its folder. <see cref="VM_Mods.AnalyzeModSettingsAsync"/> populates this set for
    ///      mods that pass full analysis, but cache-hit mods come into the migration with it
    ///      empty — hence the explicit population here.
    ///   2. <see cref="VM_Mods.CleanupCorrespondingFolders"/> — drops stale entries from
    ///      <c>CorrespondingFolderPaths</c> that the current missing-master detector would
    ///      not re-add. Older versions of that detector attached foundation-mod folders
    ///      (e.g. "Interesting NPCs SE") to replacers (e.g. "Amalee Replacer - by Taranis")
    ///      even when the master plugin was already in the load order, or when the replacer
    ///      patched it via SkyPatcher rather than via record overrides.
    ///   3. <see cref="VM_ModSetting.RecomputeResourceOnlyPlugins"/> — re-derives
    ///      <c>ResourceOnlyModKeys</c> from master relationships and folder co-residence,
    ///      so multi-ESP foundations (e.g. 3DNPC.esp + 3DNPC0.esp + 3DNPC1.esp) are all
    ///      flagged together. Belt-and-suspenders for mods skipped by step 2.
    /// Together these prevent the NPC-base-plugin records from being duplicated into the
    /// output patch during dependency merge.
    /// </summary>
    private async Task UpdateTo2_1_6_Final(VM_Mods modsVm, PluginProvider pluginProvider,
        EnvironmentStateProvider environmentStateProvider, VM_SplashScreen? splashReporter)
    {
        splashReporter?.UpdateStep(L.T("App.Update.Step.V216Cleanup"));

        var warnings = new System.Collections.Concurrent.ConcurrentBag<NPC_Plugin_Chooser_2.View_Models.InitializationWarning>();

        // Built once and reused across all mods. Captures the user's actual load order so
        // EditorID-based filterByNpcs entries (e.g. "Amalee3DNPC") that don't include a
        // plugin scope can still resolve when the foundation is enabled in the LO.
        var environmentEditorIdMap = environmentStateProvider.LoadOrder.PriorityOrder.Npc().WinningOverrides()
            .Where(npc => !string.IsNullOrWhiteSpace(npc.EditorID))
            .GroupBy(npc => npc.EditorID!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key,
                g => g.Select(npc => npc.FormKey).ToHashSet(),
                StringComparer.OrdinalIgnoreCase);

        await Task.Run(() =>
        {
            var modsToProcess = modsVm.AllModSettings.ToList();
            int processed = 0;
            foreach (var modVm in modsToProcess)
            {
                try
                {
                    PopulateSkyPatcherTargetsForMigration(modVm, pluginProvider, environmentEditorIdMap);

                    modsVm.CleanupCorrespondingFolders(modVm, warnings);
                    modVm.RecomputeResourceOnlyPlugins();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"UpdateTo2_1_6_Final: failed for {modVm.DisplayName}: {ex.Message}");
                }
                processed++;
                splashReporter?.UpdateProgress((double)processed / modsToProcess.Count * 100,
                    L.F("App.Update.Progress.UpdatingModEntry", modVm.DisplayName));
            }
        });

        if (!warnings.IsEmpty)
        {
            Debug.WriteLine("2.1.6 cleanup warnings:" + Environment.NewLine +
                            string.Join(Environment.NewLine, warnings));
        }

        Debug.WriteLine("2.1.6 resource-only / corresponding-folder cleanup complete.");
    }

    /// <summary>
    /// 2.1.7 recovery. Repairs mods whose <see cref="VM_ModSetting.ResourceOnlyModKeys"/>
    /// got corrupted by the transient-IO race fixed in <see cref="VM_ModSetting.RecomputeResourceOnlyPlugins"/>.
    ///
    /// Failure shape: every plugin in <c>CorrespondingModKeys</c> ends up in
    /// <c>ResourceOnlyModKeys</c>, <c>NpcFormKeysToDisplayName</c> is empty, and the mod
    /// disappears from the NPC tab dropdown even though it's still visible in the Mods tab.
    /// Root cause was <see cref="Auxilliary.GetModKeysInDirectory"/> swallowing IO errors
    /// from <c>Directory.EnumerateFiles</c> and returning an empty list; the caller then
    /// flipped every key to resource-only and the throttled <c>SaveSettings</c> persisted it.
    ///
    /// Conservative detection (see <see cref="IsCorruptedAllResourceOnly"/>): only mods that
    /// have evidence of a prior successful analysis (non-empty <c>PluginsWithOverrideRecords</c>
    /// or <c>NpcFormKeysToNotifications</c>) qualify, so legitimate all-resource entries
    /// aren't touched. Recovery clears <c>ResourceOnlyModKeys</c> and delegates the
    /// re-analysis to <see cref="VM_Mods.RefreshSingleModSettingAsync"/> — the same code
    /// path the user's "Refresh Mod Data" button uses — so plugin loading, FaceGen cache
    /// scoping, <c>RefreshNpcLists</c>, and NPC-bar <c>AppearanceMods</c> re-linking stay
    /// in one place. Once fix #1 is in place, <c>RecomputeResourceOnlyPlugins</c> can't
    /// re-corrupt the state on a second IO blip.
    /// </summary>
    private async Task UpdateTo2_1_7_Final(VM_Mods modsVm, VM_SplashScreen? splashReporter)
    {
        await RepairResourceOnlyCorruption_2_1_7(modsVm, splashReporter);

        PurgeLegacyFFAndAutogenMugshotFolderPaths(modsVm);

        StripNowEmptyCuratedMugshotFolderPaths(modsVm);

        // Mirror the existing post-migration save pattern (see App.xaml.cs:315) so the
        // repaired / cleaned state is written back through the model before the next
        // throttled SaveSettings.
        modsVm.SaveModSettingsToModel();
    }

    /// <summary>
    /// 2.2.2 migration: one-time scan of every existing mod for assets that sit at base game /
    /// Creation Club asset paths (e.g. loose skin textures shipped by overhauls like Cathedral
    /// HMB). From 2.2.2 on, the patcher skips copying such assets unless the user opts in via
    /// the per-mod "Overwrite Base Game Assets" checkbox; this scan populates the persisted
    /// <c>HasBaseGameAssetPaths</c>/<c>BaseGameAssetPathCount</c> flags that make the checkbox
    /// appear. Mods imported or refreshed after this migration are scanned by
    /// <see cref="VM_Mods.AnalyzeModSettingsAsync"/> / <see cref="VM_Mods.RefreshSingleModSettingAsync"/>
    /// and never need it. Gated by <c>settingsVersion &lt; "2.2.2"</c>, so it runs once when
    /// upgrading from an older release and never again after the version stamp advances.
    /// </summary>
    private async Task UpdateTo2_2_2_Final(VM_Mods modsVm, VM_SplashScreen? splashReporter)
    {
        splashReporter?.UpdateStep(L.T("App.Update.Step.V222Overlaps"));

        var modsToProcess = modsVm.AllModSettings.ToList();
        if (modsToProcess.Count > 0)
        {
            // Same parallelism shape as VM_Mods.AnalyzeModSettingsAsync — the scan is disk-bound
            // per mod, and this migration runs exactly once.
            var semaphore = new SemaphoreSlim(Environment.ProcessorCount);
            int processed = 0;
            var scanTasks = modsToProcess.Select(async modVm =>
            {
                await semaphore.WaitAsync();
                try
                {
                    await modsVm.ScanForBaseGameAssetPathsAsync(modVm);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"UpdateTo2_2_2_Final: scan failed for {modVm.DisplayName}: {ex.Message}");
                }
                finally
                {
                    int current = Interlocked.Increment(ref processed);
                    splashReporter?.UpdateProgress((double)current / modsToProcess.Count * 100,
                        L.F("App.Update.Progress.Scanned", modVm.DisplayName));
                    semaphore.Release();
                }
            }).ToList();
            await Task.WhenAll(scanTasks);
        }

        // Mirror the existing post-migration save pattern so the scan results are written back
        // through the model before the next throttled SaveSettings.
        modsVm.SaveModSettingsToModel();

        Debug.WriteLine("2.2.2 base-game-asset scan complete.");
    }

    /// <summary>
    /// Runs at every startup (introduced as the 2.2.7 migration): the override-need scan
    /// (<see cref="VM_ModSetting.ScanForOverrideNeeds"/>) of each mod stamped with an older
    /// <see cref="OverrideNeedDetector.ScanVersion"/> — mods imported before the scan existed, and mods
    /// scanned under an older rule. Usually there are none and it costs one pass over the list. Only that
    /// scan: each mod's plugins are loaded, scanned and unloaded, with no other analysis. Mods the
    /// startup analysis already scanned this launch (cache misses, new imports) are skipped. The
    /// startup prompt (<see cref="VM_Mods.OfferOverrideHandlingForNewFindings"/>) runs after this and
    /// offers whatever it found.
    /// </summary>
    private async Task RescanStaleOverrideNeeds(VM_Mods modsVm, PluginProvider pluginProvider, VM_SplashScreen? splashReporter)
    {
        var modsToProcess = modsVm.AllModSettings
            .Where(m => !m.IsAutoGenerated && !m.IsMugshotOnlyEntry && m.CorrespondingModKeys.Any() &&
                        m.OverrideNeedScanVersion < OverrideNeedDetector.ScanVersion)
            .ToList();
        if (modsToProcess.Count == 0) return;

        splashReporter?.UpdateStep(L.T("App.Update.Step.OverrideNeeds"));
        {
            // Same parallelism shape as UpdateTo2_2_2_Final; the scan itself is about a second per mod.
            var semaphore = new SemaphoreSlim(Environment.ProcessorCount);
            int processed = 0;
            var scanTasks = modsToProcess.Select(async modVm =>
            {
                await semaphore.WaitAsync();
                try
                {
                    await Task.Run(() =>
                    {
                        var folders = modVm.CorrespondingFolderPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var plugins = pluginProvider.LoadPlugins(modVm.CorrespondingModKeys, folders, out var loadedPaths);
                        try
                        {
                            modVm.ScanForOverrideNeeds(plugins);
                        }
                        finally
                        {
                            pluginProvider.UnloadPlugins(loadedPaths);
                        }
                    });
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"RescanStaleOverrideNeeds: scan failed for {modVm.DisplayName}: {ex.Message}");
                }
                finally
                {
                    int current = Interlocked.Increment(ref processed);
                    splashReporter?.UpdateProgress((double)current / modsToProcess.Count * 100,
                        L.F("App.Update.Progress.Checked", modVm.DisplayName));
                    semaphore.Release();
                }
            }).ToList();
            await Task.WhenAll(scanTasks);
        }

        modsVm.SaveModSettingsToModel();

        Debug.WriteLine($"Stale override-need rescan complete ({modsToProcess.Count} mods).");
    }

    private async Task RepairResourceOnlyCorruption_2_1_7(VM_Mods modsVm, VM_SplashScreen? splashReporter)
    {
        splashReporter?.UpdateStep(L.T("App.Update.Step.V217Corruption"));

        var corrupted = modsVm.AllModSettings.Where(IsCorruptedAllResourceOnly).ToList();
        if (corrupted.Count == 0)
        {
            Debug.WriteLine("2.1.7 recovery: no corrupted mods detected.");
            return;
        }

        Debug.WriteLine($"2.1.7 recovery: detected {corrupted.Count} corrupted mod(s): " +
                        string.Join(", ", corrupted.Select(m => m.DisplayName)));

        int processed = 0;
        foreach (var vm in corrupted)
        {
            try
            {
                // Wipe the corrupted set so RefreshSingleModSettingAsync's downstream
                // RefreshNpcLists no longer skips every plugin. RecomputeResourceOnlyPlugins
                // (called inside Refresh via UpdateCorrespondingModKeys) will recompute the
                // correct set from disk — and with the bail-out guard added in 2.1.7,
                // it can no longer re-corrupt on a second IO blip.
                vm.ResourceOnlyModKeys.Clear();

                splashReporter?.UpdateStep(L.F("App.Update.Step.Reanalyzing", vm.DisplayName));
                var (ok, reason) = await modsVm.RefreshSingleModSettingAsync(vm);
                if (!ok)
                {
                    Debug.WriteLine($"2.1.7 recovery: re-analysis of '{vm.DisplayName}' returned (false, '{reason}').");
                }
                else
                {
                    Debug.WriteLine($"2.1.7 recovery: re-analyzed '{vm.DisplayName}'; " +
                                    $"NpcFormKeysToDisplayName now has {vm.NpcFormKeysToDisplayName.Count} entries, " +
                                    $"ResourceOnlyModKeys now has {vm.ResourceOnlyModKeys.Count} entries.");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"2.1.7 recovery: failed for '{vm.DisplayName}': {ex.Message}");
            }

            processed++;
            splashReporter?.UpdateProgress((double)processed / corrupted.Count * 100,
                L.F("App.Update.Progress.Recovered", vm.DisplayName));
        }

        Debug.WriteLine("2.1.7 recovery complete.");
    }

    /// <summary>
    /// Strips every <see cref="VM_ModSetting.MugShotFolderPaths"/> entry whose normalized
    /// root resolves under the effective AutoGen or FaceFinder roots. Earlier builds
    /// appended those per-mod cache folders to <c>MugShotFolderPaths</c> after each
    /// render/cache-hit, turning a user-config field into a dumping ground for ephemeral
    /// runtime state. As of 2.1.7 <c>MugShotFolderPaths</c> is reserved for curated
    /// mugshot folders only.
    /// </summary>
    private void PurgeLegacyFFAndAutogenMugshotFolderPaths(VM_Mods modsVm)
    {
        var autogenRoot = Auxilliary.NormalizeFolderForCompare(
            Settings.GetEffectiveAutogenMugshotsFolder(_settings));
        var faceFinderRoot = Auxilliary.NormalizeFolderForCompare(
            Settings.GetEffectiveFaceFinderMugshotsFolder(_settings));

        int affectedMods = 0;
        int removedEntries = 0;

        foreach (var vm in modsVm.AllModSettings)
        {
            if (vm.MugShotFolderPaths.Count == 0) continue;

            var keep = vm.MugShotFolderPaths
                .Where(p =>
                {
                    var normalized = Auxilliary.NormalizeFolderForCompare(p);
                    if (string.IsNullOrEmpty(normalized)) return false;
                    return !Auxilliary.IsUnderRoot(normalized, autogenRoot)
                        && !Auxilliary.IsUnderRoot(normalized, faceFinderRoot);
                })
                .ToList();

            if (keep.Count == vm.MugShotFolderPaths.Count) continue;

            removedEntries += vm.MugShotFolderPaths.Count - keep.Count;
            affectedMods++;

            // Replace contents of the ObservableCollection in place so the reactive
            // subscriptions on MugShotFolderPaths fire — the property is `private set`
            // on the VM, so we can't reassign it.
            vm.MugShotFolderPaths.Clear();
            foreach (var p in keep) vm.MugShotFolderPaths.Add(p);
        }

        if (affectedMods > 0)
        {
            Debug.WriteLine($"2.1.7 mugshot-split: stripped {removedEntries} legacy FF/AutoGen entr(ies) " +
                            $"from MugShotFolderPaths across {affectedMods} mod(s).");
        }
    }

    /// <summary>
    /// Strips entries from each VM's <c>MugShotFolderPaths</c> that point under the
    /// curated <see cref="Settings.MugshotsFolder"/> at a folder tree that no longer
    /// holds any files — typically because the Initial-phase migration just moved the
    /// FF/AutoGen content out. Folders that still hold curated content, or untracked
    /// leftovers the migration deliberately didn't touch, keep their entry.
    /// </summary>
    private void StripNowEmptyCuratedMugshotFolderPaths(VM_Mods modsVm)
    {
        if (string.IsNullOrWhiteSpace(_settings.MugshotsFolder)) return;

        var oldRoot = Auxilliary.NormalizeFolderForCompare(_settings.MugshotsFolder);
        if (string.IsNullOrEmpty(oldRoot)) return;

        int strippedPathEntries = 0, strippedFromMods = 0;

        foreach (var vm in modsVm.AllModSettings)
        {
            if (vm.MugShotFolderPaths.Count == 0) continue;

            var keep = vm.MugShotFolderPaths
                .Where(p =>
                {
                    var n = Auxilliary.NormalizeFolderForCompare(p);
                    if (string.IsNullOrEmpty(n)) return true;
                    if (!Auxilliary.IsUnderRoot(n, oldRoot)) return true;
                    return !IsFolderTreeEmptyOfFiles(p);
                })
                .ToList();

            if (keep.Count == vm.MugShotFolderPaths.Count) continue;

            strippedPathEntries += vm.MugShotFolderPaths.Count - keep.Count;
            strippedFromMods++;

            vm.MugShotFolderPaths.Clear();
            foreach (var p in keep) vm.MugShotFolderPaths.Add(p);
        }

        if (strippedPathEntries > 0)
        {
            Debug.WriteLine(
                $"2.1.7 mugshot-split: stripped {strippedPathEntries} now-empty curated " +
                $"MugShotFolderPaths entr(ies) from {strippedFromMods} mod(s).");
        }
    }

    /// <summary>
    /// Asks the user whether to migrate their existing FaceFinder and auto-generated
    /// mugshots out of the curated <see cref="Settings.MugshotsFolder"/> into the new
    /// dedicated FF / AutoGen roots. Silently no-ops when the curated folder is unset
    /// or when both fallbacks are off with empty tracker sets — there is nothing to
    /// move and no future writes to surprise the user with.
    ///
    /// MUST run in the Initial phase (before <c>VM_NpcSelectionBar</c> / <c>VM_Mods</c>
    /// are constructed). Those VMs auto-load the previously-selected NPC, which can
    /// trigger fresh FaceFinder downloads into the new cache root and collide with
    /// this migration's <c>File.Move</c> destinations.
    /// </summary>
    private async Task MaybeMoveLegacyMugshotFiles_Initial(VM_SplashScreen? splashReporter)
    {
        if (string.IsNullOrWhiteSpace(_settings.MugshotsFolder))
        {
            return;
        }

        bool nothingTracked = _settings.CachedFaceFinderPaths.Count == 0
                              && _settings.GeneratedMugshotPaths.Count == 0;
        bool bothFallbacksOff = !_settings.UseFaceFinderFallback
                                && !_settings.UsePortraitCreatorFallback;
        if (bothFallbacksOff && nothingTracked)
        {
            return;
        }

        var message = L.T("App.Update.MugshotSplit.Message");

        if (!ScrollableMessageBox.Confirm(message, L.T("App.Update.MugshotSplit.Title"),
                MessageBoxImage.Information))
        {
            Debug.WriteLine("2.1.7 mugshot-split: user declined the file migration.");
            return;
        }

        splashReporter?.UpdateStep(L.T("App.Update.MugshotSplit.Step"));

        var oldRoot = Auxilliary.NormalizeFolderForCompare(_settings.MugshotsFolder);
        var ffRoot = Settings.GetEffectiveFaceFinderMugshotsFolder(_settings);
        var autogenRoot = Settings.GetEffectiveAutogenMugshotsFolder(_settings);

        int ffMoved = 0, ffSkipped = 0, ffFailed = 0;
        int agMoved = 0, agSkipped = 0, agFailed = 0;
        // Top-level subdirectories of oldRoot that we moved files out of. We prune each
        // tree bottom-up after the move so emptied intermediate folders disappear too,
        // not just the immediate leaf the file lived in.
        var touchedTopLevelDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failureLines = new List<string>();

        await Task.Run(() =>
        {
            // FaceFinder writes a ".ffmeta.json" sidecar next to each .webp; without
            // moving it the source folder stays non-empty and the leaf-prune + the
            // Final-phase MugShotFolderPaths strip both decline to act on it.
            (ffMoved, ffSkipped, ffFailed) = MoveTrackedFiles(
                _settings.CachedFaceFinderPaths, oldRoot, ffRoot, touchedTopLevelDirs,
                failureLines, "FaceFinder",
                sidecarSuffix: FaceFinderClient.MetadataFileExtension);
            // AutoGen mugshots embed their metadata inside the PNG (tEXt chunks),
            // so no sidecar to chase.
            (agMoved, agSkipped, agFailed) = MoveTrackedFiles(
                _settings.GeneratedMugshotPaths, oldRoot, autogenRoot, touchedTopLevelDirs,
                failureLines, "AutoGen",
                sidecarSuffix: null);

            // Recursively delete empty directory trees we touched. Stops as soon as it
            // hits any file, so this can never delete curated content.
            foreach (var dir in touchedTopLevelDirs)
            {
                DeleteEmptyDirectoryTree(dir);
            }
        });

        string? failureLogPath = null;
        if (failureLines.Count > 0)
        {
            failureLogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                "2.1.7-mugshot-migration.log");
            try
            {
                var header = new[]
                {
                    $"NPC2 2.1.7 mugshot migration — failures recorded {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                    $"Curated root: {_settings.MugshotsFolder}",
                    $"FaceFinder destination: {ffRoot}",
                    $"AutoGen destination: {autogenRoot}",
                    new string('-', 72),
                };
                File.WriteAllLines(failureLogPath, header.Concat(failureLines));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"2.1.7 mugshot-split: could not write failure log: {ex.Message}");
                failureLogPath = null;
            }
        }

        // MugShotFolderPaths cleanup runs in the Final phase (see
        // StripNowEmptyCuratedMugshotFolderPaths) once the per-mod VMs exist and have
        // their reactive subscriptions wired up.

        Debug.WriteLine(
            $"2.1.7 mugshot-split: FaceFinder moved={ffMoved}, skipped={ffSkipped}, failed={ffFailed}; " +
            $"AutoGen moved={agMoved}, skipped={agSkipped}, failed={agFailed}.");

        ShowMugshotMigrationReport(ffMoved, ffSkipped, ffFailed, agMoved, agSkipped, agFailed,
            failureLogPath);
    }

    private static void ShowMugshotMigrationReport(
        int ffMoved, int ffSkipped, int ffFailed,
        int agMoved, int agSkipped, int agFailed,
        string? failureLogPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L.F("App.Update.MugshotMigration.FaceFinderLine", ffMoved, ffSkipped, ffFailed));
        sb.AppendLine(L.F("App.Update.MugshotMigration.AutoGenLine", agMoved, agSkipped, agFailed));

        if (ffFailed > 0 || agFailed > 0)
        {
            sb.AppendLine();
            sb.AppendLine(L.T("App.Update.MugshotMigration.SomeFailed"));
            if (!string.IsNullOrEmpty(failureLogPath))
            {
                sb.AppendLine();
                sb.AppendLine(L.T("App.Update.MugshotMigration.FailureLog"));
                sb.AppendLine(failureLogPath);
            }
            ScrollableMessageBox.ShowWarning(sb.ToString(), L.T("App.Update.MugshotMigration.Title"));
        }
        else
        {
            ScrollableMessageBox.Show(sb.ToString(), L.T("App.Update.MugshotMigration.Title"),
                MessageBoxImage.Information);
        }
    }

    /// <summary>True when <paramref name="path"/> doesn't exist, or exists but contains
    /// no files at any depth (empty subdirectories are allowed). Used to decide whether
    /// a stale <see cref="VM_ModSetting.MugShotFolderPaths"/> entry can be safely
    /// dropped after the migration.</summary>
    private static bool IsFolderTreeEmptyOfFiles(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        try
        {
            if (!Directory.Exists(path)) return true;
            return !Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any();
        }
        catch
        {
            // Can't enumerate (permissions, etc.) → assume non-empty so we keep the entry.
            return false;
        }
    }

    /// <summary>Recursively deletes empty subdirectories of <paramref name="dir"/>,
    /// then deletes <paramref name="dir"/> itself if it's empty. Stops at the first
    /// file encountered, so curated content prevents the prune from biting in.</summary>
    private static void DeleteEmptyDirectoryTree(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            if (!Directory.Exists(dir)) return;

            foreach (var sub in Directory.GetDirectories(dir))
            {
                DeleteEmptyDirectoryTree(sub);
            }

            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch
        {
            // Best effort — leave behind anything the OS won't let us touch.
        }
    }

    /// <summary>Moves files whose tracked absolute paths sit under <paramref name="oldRoot"/>
    /// into <paramref name="newRoot"/>, preserving their sub-path. Updates the tracker set
    /// in place: old paths come out, new paths go in. Counts returned as (moved, skipped, failed).
    /// Skipped covers files that no longer exist on disk and entries already outside
    /// <paramref name="oldRoot"/>; failed covers IO / access errors during the move.</summary>
    private static (int moved, int skipped, int failed) MoveTrackedFiles(
        HashSet<string> trackerSet,
        string normalizedOldRoot,
        string newRoot,
        HashSet<string> touchedTopLevelDirs,
        List<string> failureLines,
        string bucketLabel,
        string? sidecarSuffix)
    {
        if (trackerSet.Count == 0) return (0, 0, 0);

        var normalizedNewRoot = Auxilliary.NormalizeFolderForCompare(newRoot);
        if (string.IsNullOrEmpty(normalizedOldRoot)
            || normalizedNewRoot.Equals(normalizedOldRoot, StringComparison.OrdinalIgnoreCase))
        {
            // Either no curated folder to migrate from, or the user has manually pointed
            // the new root at the curated folder — nothing to move.
            return (0, trackerSet.Count, 0);
        }

        int moved = 0, skipped = 0, failed = 0;

        // Snapshot before mutating, to avoid concurrent-modification on the HashSet.
        foreach (var oldPath in trackerSet.ToList())
        {
            if (string.IsNullOrWhiteSpace(oldPath))
            {
                trackerSet.Remove(oldPath);
                skipped++;
                continue;
            }

            var normalizedOldPath = Auxilliary.NormalizeFolderForCompare(oldPath);
            if (!Auxilliary.IsUnderRoot(normalizedOldPath, normalizedOldRoot))
            {
                // Already outside the curated folder — leave it alone.
                skipped++;
                continue;
            }

            if (!File.Exists(oldPath))
            {
                // Stale tracker entry — drop it so subsequent "Delete All" sweeps don't
                // chase phantoms.
                trackerSet.Remove(oldPath);
                skipped++;
                continue;
            }

            // Preserve sub-path under the curated root when rebasing onto the new root.
            // normalizedOldPath starts with normalizedOldRoot + separator (IsUnderRoot
            // returned true), so this slice is always safe.
            var relative = normalizedOldPath.Substring(normalizedOldRoot.Length)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var newPath = Path.Combine(newRoot, relative);

            try
            {
                Auxilliary.CreateDirectoryIfNeeded(newPath, Auxilliary.PathType.File);
                File.Move(oldPath, newPath, overwrite: false);

                trackerSet.Remove(oldPath);
                trackerSet.Add(newPath);

                // Move the metadata sidecar alongside the image (FaceFinder: ".ffmeta.json").
                // Sidecar issues are not failures — we still count the main file as moved.
                if (!string.IsNullOrEmpty(sidecarSuffix))
                {
                    var oldSidecar = oldPath + sidecarSuffix;
                    var newSidecar = newPath + sidecarSuffix;
                    if (File.Exists(oldSidecar))
                    {
                        try
                        {
                            File.Move(oldSidecar, newSidecar, overwrite: false);
                        }
                        catch (Exception sidecarEx) when (sidecarEx is IOException || sidecarEx is UnauthorizedAccessException)
                        {
                            var line = $"[{bucketLabel}/sidecar] {oldSidecar} → {newSidecar} : {sidecarEx.Message}";
                            Debug.WriteLine($"2.1.7 mugshot-split: {line}");
                            lock (failureLines) failureLines.Add(line);
                        }
                    }
                }

                // Top-level subdirectory under the curated root (e.g. "<oldRoot>/<modName>")
                // — bottom-up prune at the caller will collapse this whole tree if empty.
                var firstSegment = relative.Split(
                    new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    2, StringSplitOptions.RemoveEmptyEntries);
                if (firstSegment.Length > 0)
                {
                    touchedTopLevelDirs.Add(Path.Combine(normalizedOldRoot, firstSegment[0]));
                }
                else
                {
                    var sourceDir = Path.GetDirectoryName(oldPath);
                    if (!string.IsNullOrEmpty(sourceDir)) touchedTopLevelDirs.Add(sourceDir);
                }

                moved++;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                var line = $"[{bucketLabel}] {oldPath} → {newPath} : {ex.Message}";
                Debug.WriteLine($"2.1.7 mugshot-split: {line}");
                lock (failureLines) failureLines.Add(line);
                failed++;
            }
        }

        return (moved, skipped, failed);
    }

    /// <summary>
    /// Strong signature for the IO-blip ResourceOnlyModKeys corruption surfaced in
    /// caracal100's 2.1.6 bug report. Every condition must hold to qualify for
    /// auto-repair, so legitimate all-resource entries (e.g. master-only dependency
    /// mods) aren't disturbed.
    /// </summary>
    private static bool IsCorruptedAllResourceOnly(VM_ModSetting vm)
    {
        if (vm.IsFaceGenOnlyEntry) return false;
        if (vm.IsMugshotOnlyEntry) return false;
        if (vm.IsAutoGenerated) return false;
        if (vm.CorrespondingFolderPaths.Count == 0) return false;
        if (vm.CorrespondingModKeys.Count == 0) return false;

        // Every plugin in CorrespondingModKeys is flagged as resource-only.
        if (!vm.CorrespondingModKeys.All(k => vm.ResourceOnlyModKeys.Contains(k)))
            return false;

        // The NPC dropdown source is empty — i.e. the mod actually disappeared
        // from the NPC tab from the user's perspective.
        if (vm.NpcFormKeysToDisplayName.Count != 0) return false;

        // Evidence of prior successful analysis — proves the plugins really did
        // have appearance content the analyzer recognised. This is what
        // distinguishes a true IO-corruption victim from a mod that's
        // legitimately all-resource.
        return vm.HasPluginWithOverrideRecords
               || vm.NpcFormKeysToNotifications.Count > 0;
    }

    /// <summary>
    /// Loads the plugins currently associated with <paramref name="vm"/>, builds a per-VM
    /// editor-id map from them, and uses it to resolve the SkyPatcher INI targets so
    /// <see cref="VM_ModSetting.ReplacerTargetModKeys"/> reflects the foundation plugins
    /// the mod patches. Must run BEFORE <see cref="VM_Mods.CleanupCorrespondingFolders"/>
    /// so the cleanup pass sees the targets and excludes them from missing-master discovery.
    /// </summary>
    private static void PopulateSkyPatcherTargetsForMigration(
        VM_ModSetting vm,
        PluginProvider pluginProvider,
        IReadOnlyDictionary<string, HashSet<FormKey>> environmentEditorIdMap)
    {
        if (vm.IsMugshotOnlyEntry || vm.IsAutoGenerated) return;
        if (vm.CorrespondingFolderPaths.Count == 0 || vm.CorrespondingModKeys.Count == 0) return;

        var modFolderPaths = vm.CorrespondingFolderPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plugins = pluginProvider.LoadPlugins(vm.CorrespondingModKeys, modFolderPaths, out var loadedPaths);
        try
        {
            // Per-VM map mirrors AnalyzeModSettingsAsync: gives EditorID lookups access to the
            // foundation's NPCs while the foundation folder is still attached (which it is at
            // this point — that's exactly the polluted state we're about to clean up).
            var modEditorIdMap = plugins.SelectMany(x => x.Npcs)
                .Where(npc => !string.IsNullOrWhiteSpace(npc.EditorID))
                .GroupBy(npc => npc.EditorID!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key,
                    g => g.Select(npc => npc.FormKey).ToHashSet(),
                    StringComparer.OrdinalIgnoreCase);

            // .Result is acceptable here: we're already on a Task.Run thread, and
            // GetReplacerTargetModKeysAsync's only async work is File.ReadAllLinesAsync.
            // Widened lookup (env→mod fallback) catches foundations that exist on disk but
            // aren't enabled in the user's LO — exactly the polluted-state case the
            // migration is designed to clean up.
            vm.ReplacerTargetModKeys = vm
                .GetReplacerTargetModKeysAsync(environmentEditorIdMap, modEditorIdMap).Result;
        }
        finally
        {
            pluginProvider.UnloadPlugins(loadedPaths);
        }
    }

    /// <summary>
    /// 2.2.6: the internal renderer reads BSA assets into memory by default
    /// (<see cref="InternalMugshotSettings.ServeArchiveAssetsFromMemory"/>) instead of extracting
    /// them to its cache folder. Existing settings files have no value for it, so they pick up
    /// the new default; a user who still has extracted files is asked whether to delete them and
    /// keep the new behavior, or keep extracting. Mugshots and the 3D preview both filled the
    /// folder, so its contents decide, not the mugshot renderer setting. Releases up to 2.2.5
    /// (CharacterViewer.Rendering) extracted to CharacterViewerCache, SkyRender builds to
    /// SkyRenderCache; both sit next to the exe. The renderer's even older
    /// %TEMP%\SynthEBD_ViewerCache is left alone: SynthEBD's own preview shared it.
    /// </summary>
    private async Task OfferInMemoryArchiveAssets_Initial(VM_SplashScreen? splashReporter)
    {
        await OfferInMemoryArchiveAssets(_settings, _archiveCacheFolders,
            message => ScrollableMessageBox.Confirm(message, L.T("App.Update.ArchiveAssets.Title")),
            splashReporter);
    }

    internal enum ArchiveAssetOfferOutcome { NotApplicable, NothingToDelete, Accepted, Declined }

    /// <summary>Core of <see cref="OfferInMemoryArchiveAssets_Initial"/>, with the cache folders
    /// and the prompt passed in so it can run against temp folders in tests. Asks only when the
    /// in-memory mode is still on (not switched off by an earlier "No") and the folders hold
    /// files; so it stops asking once answered, even on a build whose version still satisfies
    /// the &lt; 2.2.6 gate.</summary>
    internal static async Task<ArchiveAssetOfferOutcome> OfferInMemoryArchiveAssets(Settings settings,
        IReadOnlyList<string> cacheFolders, Func<string, bool> confirm, VM_SplashScreen? splashReporter = null)
    {
        if (!settings.InternalMugshot.ServeArchiveAssetsFromMemory)
        {
            return ArchiveAssetOfferOutcome.NotApplicable;
        }

        var present = new List<(string Folder, int Files, long Bytes)>();
        foreach (var folder in cacheFolders)
        {
            var (files, bytes) = CountFiles(folder);
            if (files > 0) present.Add((folder, files, bytes));
        }
        if (present.Count == 0) return ArchiveAssetOfferOutcome.NothingToDelete;

        int totalFiles = present.Sum(p => p.Files);
        long totalBytes = present.Sum(p => p.Bytes);
        var message = new StringBuilder();
        message.AppendLine(L.T("App.Update.ArchiveAssets.Intro"));
        message.AppendLine();
        message.AppendLine(L.F("App.Update.ArchiveAssets.Current", totalFiles, FormatSize(totalBytes)));
        foreach (var p in present) message.AppendLine($"  {p.Folder}");
        message.AppendLine();
        message.AppendLine(L.T("App.Update.ArchiveAssets.Question"));
        message.AppendLine();
        message.Append(L.T("App.Update.ArchiveAssets.SwitchBack"));

        if (!confirm(message.ToString()))
        {
            settings.InternalMugshot.ServeArchiveAssetsFromMemory = false;
            Debug.WriteLine("2.2.6 Update: user kept extracting BSA assets to disk.");
            return ArchiveAssetOfferOutcome.Declined;
        }

        splashReporter?.UpdateStep(L.T("App.Update.ArchiveAssets.Step"));
        var failures = await Task.Run(() =>
        {
            var failed = new List<string>();
            foreach (var p in present)
            {
                try { Directory.Delete(p.Folder, recursive: true); }
                catch (Exception ex) { failed.Add($"{p.Folder}: {ex.Message}"); }
            }
            return failed;
        });
        if (failures.Count > 0)
        {
            // In-memory mode stays on; leftover files are only wasted space.
            ScrollableMessageBox.ShowWarning(
                L.T("App.Update.ArchiveAssets.DeleteFailed") + "\n\n" +
                string.Join("\n", failures), L.T("App.Update.ArchiveAssets.Title"));
        }
        Debug.WriteLine($"2.2.6 Update: deleted {totalFiles} extracted renderer files ({totalBytes} bytes).");
        return ArchiveAssetOfferOutcome.Accepted;
    }

    private static (int Files, long Bytes) CountFiles(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return (0, 0);
            int files = 0;
            long bytes = 0;
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                files++;
                bytes += f.Length;
            }
            return (files, bytes);
        }
        catch
        {
            return (0, 0); // unreadable: nothing we could delete either
        }
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024.0 * 1024 * 1024):0.#} GB" : $"{Math.Max(1, bytes / (1024 * 1024)):N0} MB";

    private void UpdateTo2_0_4_Initial()
    {
        var message = L.T("App.Update.V204.Message");
        ScrollableMessageBox.Show(message, L.T("App.Update.V204.Title"));
    }

    private void UpdateTo2_0_7_Initial()
    {
        bool shouldReset = true;

        if (_settings.UsePortraitCreatorFallback)
        {
            var message = L.T("App.Update.V207PortraitCreator.Message");

            shouldReset = ScrollableMessageBox.Confirm(message, L.T("App.Update.V207PortraitCreator.Title"));
        }

        if (shouldReset)
        {
            // Reset all Portrait Creator settings to their new defaults
            _settings.MugshotBackgroundColor = Color.FromRgb(58, 61, 64);
            _settings.VerticalFOV = 25;
            _settings.HeadTopOffset = 0.0f;
            _settings.HeadBottomOffset = -0.05f;
            _settings.CamPitch = 2.0f;
            _settings.CamYaw = 90.0f;
            _settings.CamRoll = 0.0f;
            _settings.CamX = 0.0f;
            _settings.CamY = 0.0f;
            _settings.CamZ = 0.0f;
            _settings.SelectedCameraMode = PortraitCameraMode.Portrait;

            _settings.DefaultLightingJsonString = @"
{
    ""lights"": [
        {
            ""color"": [
                1.0,
                0.8799999952316284,
                0.699999988079071
            ],
            ""intensity"": 0.6499999761581421,
            ""type"": ""ambient""
        },
        {
            ""color"": [
                1.0,
                0.8500000238418579,
                0.6499999761581421
            ],
            ""direction"": [
                -0.0798034518957138,
                -0.99638432264328,
                -0.029152285307645798
            ],
            ""intensity"": 1.600000023841858,
            ""type"": ""directional""
        },
        {
            ""color"": [
                1.0,
                0.8700000047683716,
                0.6800000071525574
            ],
            ""direction"": [
                0.12252168357372284,
                -0.6893905401229858,
                0.7139532566070557
            ],
            ""intensity"": 0.800000011920929,
            ""type"": ""directional""
        }
    ]
}";
            _settings.EnableNormalMapHack = true;

            Debug.WriteLine("Portrait Creator settings reset to 1.0.7 defaults.");
        }
    }

    /// <summary>
    /// 2.1.7 migration: silently switch <c>SubsurfaceStrength</c> from the prior 2.0
    /// default to 0.1 for users who never touched it.
    ///
    /// The 2.0 default introduced earlier was meant to push skin toward a more
    /// pronounced "warm-flesh" portrait look, but in practice it desaturates
    /// high-chroma races (Orcs go olive, Redguards go Mediterranean) — likely an
    /// SSS implementation or lighting-setup interaction issue to revisit later.
    /// Until then, the default is a faint 0.1 — enough warmth to be visible
    /// without the desaturation 2.0 produced.
    ///
    /// Strict equality at 2.0f is the "untouched" signal: the prior default was
    /// literal <c>2.0f</c>, JSON serialization preserves it exactly, and any user
    /// who tuned it (1.5, 0.5, etc.) keeps their value. The migration is silent
    /// and idempotent — after first run the value is 0.1, so the equality check
    /// fails on every subsequent run until the program version is bumped.
    /// </summary>
    private void UpdateTo2_1_7_Initial()
    {
        const float priorDefault = 2.0f;
        if (_settings.InternalMugshot.SubsurfaceStrength == priorDefault)
        {
            _settings.InternalMugshot.SubsurfaceStrength = 0.1f;
            Debug.WriteLine("2.1.7 Update: SubsurfaceStrength was at the prior default of 2.0; reverted to 0.1.");
        }
    }

    /// <summary>
    /// 2.2.1 migration: bump <c>SubsurfaceStrength</c> from the prior 0.1 default to
    /// 1.0 for users who never touched it.
    ///
    /// 1.0 is "honest" SSS at the source NIF rolloff values, pairing with the
    /// game-faithful skin soft-lighting path in CharacterViewer.Rendering
    /// (SkinFaithfulSoftLight) added this release. At the prior faint 0.1 the warm
    /// terminator band was effectively invisible.
    ///
    /// Strict equality at 0.1f is the "untouched" signal: 0.1 was the shipped
    /// default from 2.1.7 through 2.2.0 (and the value the 2.1.7 migration wrote for
    /// users coming from the 2.0 default). Any user who tuned it (0.5, 1.5, 2.0, ...)
    /// keeps their value. Silent and idempotent — after first run the value is 1.0,
    /// so the equality check fails on every subsequent run until the version bumps.
    /// </summary>
    private void UpdateTo2_2_1_Initial()
    {
        const float priorDefault = 0.1f;
        if (_settings.InternalMugshot.SubsurfaceStrength == priorDefault)
        {
            _settings.InternalMugshot.SubsurfaceStrength = 1.0f;
            Debug.WriteLine("2.2.1 Update: SubsurfaceStrength was at the prior default of 0.1; bumped to 1.0.");
        }
    }

    /// <summary>
    /// One-time (2.2.3) invalidation of every mod's analysis cache (LastKnownState)
    /// so the next population pass runs <see cref="VM_ModSetting.ScanForWigs"/> on
    /// existing mods. Without this, mods with a valid cached snapshot would never
    /// get wig/antler detection and the Wig Handling Mode dropdown would never
    /// appear for them. Gated by the settings <c>ProgramVersion</c> (&lt; 2.2.3),
    /// consistent with the other one-time migrations. Covers the initial
    /// wig/antler detection, the later extension to WornArmor-baked ArmorAddons
    /// and FaceGen head parts (persisted DetectedAntlerArmatures /
    /// DetectedAntlerHeadParts), the skin-carried WNAM wig scan (persisted
    /// DetectedWigArmatures), and the per-NPC wig-source association map
    /// (persisted NpcWigSources, driving the NPC-menu "has wig" badge), since
    /// all landed in the 2.2.3 cycle. If any of these detection sets gains a
    /// source AFTER 2.2.3 ships, add a NEW version-gated invalidation rather
    /// than reusing this one.
    /// </summary>
    private void InvalidateAnalysisCachesForWigScan_Initial()
    {
        foreach (var modSetting in _settings.ModSettings)
        {
            modSetting.LastKnownState = null;
        }

        Debug.WriteLine(
            "One-time analysis-cache invalidation applied so wig/antler detection runs on this launch.");
    }

    /// <summary>
    /// One-time (&lt; 2.2.6) invalidation for order-independent NPC acceptance. Before 2.2.6 the race
    /// verdict cache and the Leveled-terminus chain cache were keyed by FormKey alone, while both
    /// verdicts can depend on which mod's plugins supplied the record; whichever mod parallel analysis
    /// reached first decided for the rest. Two places kept such a verdict across launches:
    /// <list type="number">
    /// <item>RaceEvalCache.json, which is no longer written or read and is deleted here;</item>
    /// <item>each mod's analysis snapshot, whose persisted NpcFormKeys a cache hit reuses without
    ///       re-analysis (how Base Game kept or lost 0B28A5:Skyrim.esm between launches) — nulled so
    ///       every mod is re-derived once under the order-independent rule;</item>
    /// <item>the non-appearance mod cache, which would hide a mod every one of whose NPCs was
    ///       rejected on another mod's verdict.</item>
    /// </list>
    /// </summary>
    private void InvalidateCachesForContextFreeRaceVerdicts_Initial()
    {
        Auxilliary.DeletePersistedRaceValidityCache();

        foreach (var modSetting in _settings.ModSettings)
        {
            modSetting.LastKnownState = null;
        }

        int forgottenFolders = _settings.CachedNonAppearanceMods.Count;
        _settings.CachedNonAppearanceMods.Clear();
        _settings.CachedMissingMasterMods.Clear(); // keyed on the above; orphans have nothing to describe

        Debug.WriteLine(
            $"2.2.6: deleted the race verdict cache, invalidated analysis snapshots and cleared {forgottenFolders} " +
            "cached non-appearance mod folder(s) so NPC acceptance is re-derived independent of analysis order.");
    }

    /// <summary>
    /// One-time (&lt; 2.2.3) cache invalidation for the rewritten appearance-race rule. 2.2.3
    /// replaced the <c>ActorTypeNPC</c> keyword test with the RACE record's <c>FaceGenHead</c>
    /// flag and moved the test onto the template chain terminus (see
    /// <see cref="Auxilliary.IsValidAppearanceRace"/>), which changes the verdict for a number of
    /// NPCs in both directions. Three caches would otherwise hide that:
    /// <list type="number">
    /// <item>the persisted per-race verdicts in RaceEvalCache.json, computed under the old rule;</item>
    /// <item>each mod's analysis snapshot (already nulled by the sibling 2.2.3 invalidations, so
    ///       RefreshNpcLists re-runs and re-derives NpcFormKeys under the new rule);</item>
    /// <item>the non-appearance mod cache, which skips whole folders at scan time — a mod parked
    ///       there because every one of its NPCs was rejected (e.g. a Miraak or custom-race
    ///       follower mod) would never get a second look.</item>
    /// </list>
    /// Clearing the last one is what lets previously-discarded NPCs come back silently.
    /// </summary>
    private void InvalidateCachesForAppearanceRaceRule_Initial()
    {
        Auxilliary.DeletePersistedRaceValidityCache();

        int forgottenFolders = _settings.CachedNonAppearanceMods.Count;
        _settings.CachedNonAppearanceMods.Clear();
        _settings.CachedMissingMasterMods.Clear(); // keyed on the above; orphans have nothing to describe

        Debug.WriteLine(
            $"2.2.3: cleared the race verdict cache and {forgottenFolders} cached non-appearance mod folder(s) " +
            "so the new FaceGenHead-based rule is applied from scratch.");
    }

    /// <summary>
    /// One-time (&lt; 2.2.3) invalidation of every mod's analysis cache (LastKnownState) so
    /// the next population pass re-runs RefreshNpcLists, which detects FaceGen files shipped
    /// without a plugin record inside plugin-backed mods and surfaces those NPCs as
    /// selectable FaceGen-only entries (with an issue-notification icon). Without this,
    /// mods with a valid cached snapshot would never recompute FaceGenOnlyNpcFormKeys.
    /// Gated by the settings <c>ProgramVersion</c> (&lt; 2.2.3), consistent with the other
    /// one-time migrations. (Historically counter-guarded to force re-scans as the detection
    /// evolved — resource-only records counting as record-backed, tooltip rewording — but all
    /// of that predates 2.2.3, so a single version gate now covers every upgrader.)
    /// </summary>
    private void InvalidateAnalysisCachesForRecordlessFaceGenNpcs_Initial()
    {
        foreach (var modSetting in _settings.ModSettings)
        {
            modSetting.LastKnownState = null;
        }

        Debug.WriteLine(
            "One-time analysis-cache invalidation applied so record-less FaceGen NPCs get discovered on this launch.");
    }

    /// <summary>
    /// One-time (&lt; 2.2.3) repair of "shared with itself" appearances. Until 2.2.3 the share
    /// dialog let the user pick the appearance's own source NPC as the share target, writing a
    /// <see cref="Settings.GuestAppearances"/> entry whose donor equals its target. Such an entry
    /// duplicates the NPC's own native appearance, so its tile is built with
    /// <c>IsGuestAppearance == false</c> and the "Unshare from this NPC" menu item never appears —
    /// leaving the user no way to remove it. Sharing is now blocked at every entry point
    /// (<see cref="VM_NpcSelectionBar.AddGuestAppearance"/>,
    /// <c>VM_Mods.AddGuestAppearanceToSettings</c>, and the picker itself), so this only has to
    /// clean up what earlier versions persisted.
    /// <para>Runs in the Initial pass, i.e. before the NPC/Mods VMs are built, so the bad entries
    /// are gone before anything reads them. Selections are deliberately left alone: the removed
    /// entry described the NPC's own appearance, which remains a valid selection on its own. The
    /// <see cref="Settings.RandomizedGuestAppearances"/> subset is swept in step, and a donor key
    /// no longer referenced by any share drops its
    /// <see cref="Settings.CachedSkyPatcherTemplates"/> flag — the same bookkeeping
    /// <see cref="VM_NpcSelectionBar.PruneStaleGuestAppearances"/> does — so a self-share written
    /// by the SkyPatcher import can't keep a real NPC hidden from the NPC list.</para>
    /// </summary>
    private void RemoveSelfSharedAppearances_Initial()
    {
        int removed = 0;
        var affectedNpcs = new HashSet<FormKey>();

        foreach (var map in new[] { _settings.GuestAppearances, _settings.RandomizedGuestAppearances })
        {
            if (map == null) continue;

            foreach (var targetKey in map.Keys.ToList())
            {
                var guestSet = map[targetKey];
                int dropped = guestSet.RemoveWhere(guest => guest.NpcFormKey.Equals(targetKey));
                if (dropped == 0) continue;

                removed += dropped;
                affectedNpcs.Add(targetKey);
                if (guestSet.Count == 0)
                {
                    map.Remove(targetKey);
                }
            }
        }

        if (removed == 0) return;

        foreach (var npcKey in affectedNpcs)
        {
            bool stillReferenced = _settings.GuestAppearances
                .Any(kvp => kvp.Value.Any(guest => guest.NpcFormKey.Equals(npcKey)));
            if (!stillReferenced)
            {
                _settings.CachedSkyPatcherTemplates.Remove(npcKey);
            }
        }

        Debug.WriteLine($"2.2.3 Update: removed {removed} self-shared appearance(s) across " +
                        $"{affectedNpcs.Count} NPC(s) that could not be unshared.");
    }

    /// <summary>
    /// 2.2.3 migration: writes the new per-plugin merge-in toggles for every resource-only
    /// plugin in every existing mod entry.
    ///
    /// <para>Before 2.2.3, merge-in was a single per-mod switch. A mod whose switch was OFF
    /// (because its NPC plugins stay in the load order) also refused to merge records from its
    /// bundled resource-only plugins — and those frequently AREN'T in the load order, so the
    /// output plugin ended up referencing a master that cannot be written and the save failed
    /// outright. <see cref="MergeEligibility"/> now resolves the two independently.</para>
    ///
    /// <para>New behaviour applies to upgrading users automatically (an absent override falls
    /// through to the live default), so this pass exists to make the resulting state explicit
    /// and auditable in the Set Resource-Only Plugins dialog rather than to change it. Only
    /// resource-only plugins get an entry: non-resource plugins mirror the mod's own toggle by
    /// design and must stay unset so they keep following it. Nothing is written where an entry
    /// already exists, so re-running is a no-op and a user's own choices are never clobbered.</para>
    /// </summary>
    private void MaterializeResourcePluginMergeToggles_Initial()
    {
        if (_settings.ModSettings == null || _settings.ModSettings.Count == 0) return;

        var ownerIndex = MergeEligibility.BuildNpcProvidingOwnerIndex(_settings.ModSettings);

        int stamped = 0;
        int modsTouched = 0;

        foreach (var mod in _settings.ModSettings)
        {
            if (mod?.ResourceOnlyModKeys == null || mod.ResourceOnlyModKeys.Count == 0) continue;
            if (mod.CorrespondingModKeys == null) continue;

            mod.PluginMergeInOverrides ??= new Dictionary<ModKey, bool>();

            bool touched = false;
            foreach (var plugin in mod.CorrespondingModKeys.Distinct())
            {
                if (!mod.ResourceOnlyModKeys.Contains(plugin)) continue;
                if (mod.PluginMergeInOverrides.ContainsKey(plugin)) continue; // never overwrite a user choice

                mod.PluginMergeInOverrides[plugin] =
                    MergeEligibility.IsPluginMergeEligible(mod, plugin, ownerIndex);
                stamped++;
                touched = true;
            }

            if (touched) modsTouched++;
        }

        Debug.WriteLine($"2.2.3 Update: set per-plugin merge-in toggles for {stamped} resource-only " +
                        $"plugin(s) across {modsTouched} mod(s).");
    }

    private async Task UpdateTo2_0_4_Final(VM_Mods modsVm, VM_SplashScreen? splashReporter)
    {
        var modsToScan = modsVm.AllModSettings.Where(modVm =>
            modVm.DisplayName != VM_Mods.BaseGameModSettingName &&
            modVm.DisplayName != VM_Mods.CreationClubModsettingName &&
            !modVm.IsFaceGenOnlyEntry).ToList();

        splashReporter?.UpdateStep(L.T("App.Update.V204.Step"), modsToScan.Count);

        var modsWithInjectedRecords = new ConcurrentBag<VM_ModSetting>();

        // 1. Perform the expensive, IO-bound work on background threads
        await Task.Run(() =>
        {
            Parallel.ForEach(modsToScan, modVm =>
            {
                // .Result is acceptable here as we are already inside a background thread via Task.Run
                if (modVm.CheckForInjectedRecords(splashReporter == null ? null : splashReporter.ReportWarning,
                        _settings.LocalizationLanguage).Result)
                {
                    modsWithInjectedRecords.Add(modVm);
                }

                splashReporter?.IncrementProgress(string.Empty);
            });
        });

        // 2. Perform the UI update on the UI thread after all parallel work is complete
        foreach (var modVm in modsWithInjectedRecords)
        {
            modVm.HasAlteredHandleInjectedRecordsLogic = true;
        }
    }

    private async Task UpdateTo2_0_5_Final(VM_Mods modsVm, VM_SplashScreen? splashReporter)
    {
        // Call the public refresh coordinator, passing the existing splash screen reporter
        await modsVm.RefreshAllModSettingsAsync(splashReporter);
    }

    private async Task UpdateTo2_0_7_Final(VM_Mods modsVm, VM_NpcSelectionBar npcSelectionBar,
        VM_SplashScreen? splashReporter)
    {
        string messageStr =
            L.T("App.Update.V207Selections.Message");
        if (!ScrollableMessageBox.Confirm(messageStr, L.T("App.Update.V207Selections.Title")))
        {
            return;
        }

        splashReporter?.UpdateStep(L.T("App.Update.V207Selections.Step"));

        var invalidSelections = new List<(FormKey npcKey, string modName, string reason)>();

        // Check all existing selections
        foreach (var selection in _settings.SelectedAppearanceMods.ToList())
        {
            var npcFormKey = selection.Key;
            var (modName, sourceNpcFormKey) = selection.Value;

            // Find the corresponding mod setting
            var modSetting = modsVm.AllModSettings.FirstOrDefault(m =>
                m.DisplayName.Equals(modName, StringComparison.OrdinalIgnoreCase));

            if (modSetting == null)
            {
                // Mod no longer exists - this is a different issue, skip for now
                continue;
            }

            // Validate the selection
            var (isValid, failureReason) = npcSelectionBar.ValidateSelection(npcFormKey, modSetting);

            if (!isValid)
            {
                invalidSelections.Add((npcFormKey, modName, failureReason));
            }
        }

        if (invalidSelections.Any())
        {
            var message = new StringBuilder();
            message.AppendLine(L.F("App.Update.InvalidSelections.Found", invalidSelections.Count));
            message.AppendLine();
            message.AppendLine(L.T("App.Update.InvalidSelections.Explanation"));
            message.AppendLine();
            message.AppendLine(L.T("App.Update.InvalidSelections.Question"));
            message.AppendLine();
            message.AppendLine(L.T("App.Update.InvalidSelections.Details"));
            message.AppendLine();

            foreach (var (npcKey, modName, reason) in invalidSelections)
            {
                message.AppendLine($"• {reason}");
            }

            if (ScrollableMessageBox.Confirm(message.ToString(), L.T("App.Update.InvalidSelections.Title"),
                    MessageBoxImage.Warning))
            {
                // User confirmed - deselect all problematic NPCs
                foreach (var (npcKey, modName, _) in invalidSelections)
                {
                    _settings.SelectedAppearanceMods.Remove(npcKey);
                    Debug.WriteLine($"Deselected invalid selection: {npcKey} -> {modName}");
                }

                ScrollableMessageBox.Show(L.F("App.Update.InvalidSelections.Cleared.Message", invalidSelections.Count),
                    L.T("App.Update.InvalidSelections.Cleared.Title"));
            }
            else
            {
                ScrollableMessageBox.ShowWarning(
                    L.T("App.Update.InvalidSelections.Kept.Message"),
                    L.T("App.Update.InvalidSelections.Kept.Title"));
            }
        }
        else
        {
            Debug.WriteLine("No invalid NPC selections found during update check.");
        }
    }

    private async Task UpdateTo2_1_1_Final(VM_Mods modsVm, VM_SplashScreen? splashReporter)
    {
        splashReporter?.UpdateStep(L.T("App.Update.V211.Step"));

        // We need empty maps because GetReplacerImportsAsync requires them for resolving editor IDs,
        // though for this specific update we are mostly interested in FormKey matches which don't need the map.
        // If your mods rely heavily on EditorID mapping for SkyPatcher, we might miss some here without full maps,
        // but building full maps is expensive. 
        // Ideally, we reuse the maps if available, but passing empty ones is safe to prevent crashes.
        var emptyMap = new Dictionary<string, HashSet<FormKey>>();

        var allMods = modsVm.AllModSettings.ToList();
        int count = 0;

        await Task.Run(async () =>
        {
            foreach (var mod in allMods)
            {
                try
                {
                    // Re-parse the INIs for this mod
                    var imports = await mod.GetReplacerImportsAsync(emptyMap, emptyMap);

                    foreach (var import in imports)
                    {
                        // Cache the SOURCE NPC (the template)
                        lock (_settings.CachedSkyPatcherTemplates)
                        {
                            _settings.CachedSkyPatcherTemplates.Add(import.SourceNpc);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Error scanning SkyPatcher INIs for {mod.DisplayName}: {ex.Message}");
                }

                count++;
                splashReporter?.UpdateProgress((double)count / allMods.Count * 100, L.F("App.Update.Progress.Scanning", mod.DisplayName));
            }
        });

        Debug.WriteLine(
            $"SkyPatcher Template Scan Complete. Cached {_settings.CachedSkyPatcherTemplates.Count} templates.");
    }
    
    /// <summary>
    /// Prunes NPCs from all mod entries that no longer pass the updated race/template
    /// validation (e.g. templated dragons, spiders, etc. that were previously allowed
    /// through because any templated NPC bypassed the ActorTypeNPC check).
    /// 
    /// When the same NPC appears in multiple plugins within a single VM_ModSetting,
    /// priority is determined by CorrespondingModKeys order (last = highest priority).
    /// If the highest-priority version passes the check, the NPC is kept even if a
    /// lower-priority version would fail.
    /// </summary>
    private async Task UpdateTo2_1_3_Final(VM_Mods modsVm, VM_NpcSelectionBar npcsVm,
        PluginProvider pluginProvider, Auxilliary aux, EnvironmentStateProvider environmentStateProvider, 
        VM_SplashScreen? splashReporter)
    {
        splashReporter?.UpdateStep(L.T("App.Update.V213.Step"));

        var modsToCheck = modsVm.AllModSettings.ToList();

        if (!modsToCheck.Any())
        {
            Debug.WriteLine("2.1.3 Update: No mod entries found.");
            return;
        }

        // --- Phase 1: Scan all mods and compile the full removal manifest on a background thread ---
        // Key: VM_ModSetting  Value: list of (FormKey, logString) pairs flagged for removal
        var removalManifest = new Dictionary<VM_ModSetting, List<(FormKey NpcFormKey, string LogString)>>();
        // Track which plugins were loaded per mod so we can unload them afterwards
        var loadedPathsByMod = new Dictionary<VM_ModSetting, HashSet<string>>();
        // Keep the loaded plugins alive for Phase 3 (NpcNames/NpcEditorIDs rebuild)
        var pluginsByMod = new Dictionary<VM_ModSetting, HashSet<ISkyrimModGetter>>();

        await Task.Run(() =>
        {
            int modIndex = 0;
            foreach (var vm in modsToCheck)
            {
                modIndex++;
                splashReporter?.UpdateProgress((double)modIndex / modsToCheck.Count * 50,
                    L.F("App.Update.Progress.Scanning", vm.DisplayName));

                var modFolderPaths = vm.CorrespondingFolderPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var plugins = pluginProvider.LoadPlugins(vm.CorrespondingModKeys, modFolderPaths, out var loadedPaths);
                loadedPathsByMod[vm] = loadedPaths;
                pluginsByMod[vm] = plugins;

                // Build a lookup of NPC records respecting CorrespondingModKeys priority.
                // Iterate plugins in CorrespondingModKeys order so that later (higher-priority)
                // entries overwrite earlier ones.
                var npcLookup = new Dictionary<FormKey, INpcGetter>();
                foreach (var modKey in vm.CorrespondingModKeys)
                {
                    var plugin = plugins.FirstOrDefault(p => p.ModKey == modKey);
                    if (plugin == null) continue;

                    foreach (var npc in plugin.Npcs)
                    {
                        npcLookup[npc.FormKey] = npc; // last-wins: higher-priority ModKey overwrites
                    }
                }

                var flaggedForRemoval = new List<(FormKey, string)>();
                var templateChainScope = new Auxilliary.TemplateChainScope(plugins);

                // Races this mod's own plugins define — the only source, besides the load order, that
                // IsValidAppearanceRace may judge a race on (it ignores these for races the load order has).
                var ownRaces = new Dictionary<FormKey, IRaceGetter>();
                foreach (var plugin in plugins)
                {
                    foreach (var race in plugin.Races)
                    {
                        ownRaces.TryAdd(race.FormKey, race);
                    }
                }

                foreach (var npcFormKey in vm.NpcFormKeys)
                {
                    // If the NPC isn't in the loaded plugins, it may have come from another source
                    // (e.g. FaceGen-only or mugshot-only). Leave it alone.
                    if (!npcLookup.TryGetValue(npcFormKey, out var npcGetter))
                    {
                        continue;
                    }

                    if (!aux.IsValidAppearanceRace(npcGetter.Race.FormKey, npcGetter,
                            _settings.LocalizationLanguage, out string rejectionMessage, out var resolvedRace,
                            sourcePluginRace: ownRaces.GetValueOrDefault(npcGetter.Race.FormKey),
                            resolveRace: fk => ownRaces.GetValueOrDefault(fk),
                            resolveNpc: fk => npcLookup.TryGetValue(fk, out var own)
                                ? own
                                : environmentStateProvider.LinkCache.TryResolve<INpcGetter>(fk, out var g)
                                    ? g
                                    : null))
                    {
                        var raceLogStr = npcGetter.Race.FormKey.ToString();
                            if (resolvedRace != null)
                            {
                                raceLogStr = Auxilliary.GetLogString(resolvedRace, _settings.LocalizationLanguage,
                                    fullString: false);
                            }
                            else if (environmentStateProvider.LinkCache.TryResolve<IRaceGetter>(npcGetter.Race, out var raceGetter) && raceGetter != null)
                            {
                                raceLogStr = Auxilliary.GetLogString(raceGetter, _settings.LocalizationLanguage,
                                    fullString: false);
                            }
                        var logStr = Auxilliary.GetLogString(npcGetter, _settings.LocalizationLanguage, fullString: true)
                                     + $" [Race: {raceLogStr}]";
                        flaggedForRemoval.Add((npcFormKey, logStr));
                        Debug.WriteLine(
                            $"2.1.3 Update: Flagging {logStr} from {vm.DisplayName} because {rejectionMessage}");
                    }
                    // Second check: if the NPC passed the race check, see if its template
                    // chain terminates in a Leveled NPC (these can't have unique appearances).
                    else if (Auxilliary.IsValidTemplatedNpc(npcGetter) &&
                             aux.TemplateChainTerminatesInLeveledNpc(npcGetter, templateChainScope))
                    {
                        var logStr = Auxilliary.GetLogString(npcGetter, _settings.LocalizationLanguage, fullString: true);
                        var leveledReason = "its template chain terminates in a Leveled NPC.";
                        flaggedForRemoval.Add((npcFormKey, logStr));
                        Debug.WriteLine(
                            $"2.1.3 Update: Flagging {logStr} from {vm.DisplayName} because {leveledReason}");
                    }
                }

                if (flaggedForRemoval.Any())
                {
                    removalManifest[vm] = flaggedForRemoval;
                }
            }
        });

        // If nothing to remove, clean up and return early
        if (!removalManifest.Any())
        {
            Debug.WriteLine("2.1.3 Update: No invalid templated NPCs or leveled NPC template chains found across any mods.");
            foreach (var kvp in loadedPathsByMod)
            {
                pluginProvider.UnloadPlugins(kvp.Value);
            }
            return;
        }

        // --- Phase 2: User notification and optional backup (UI thread) ---
        int totalFlagged = removalManifest.Values.Sum(list => list.Count);

        // Build a combined display message
        var displayMessage = new StringBuilder();
        displayMessage.AppendLine(
            "2.1.3 has updated its NPC loader to exclude non-humanoid template NPCs and NPCs whose " +
            "template chain terminates in a Leveled NPC, which previously had been erroneously included " +
            "in the NPC list. The following NPCs are slated for removal:");
        displayMessage.AppendLine();

        foreach (var (vm, flagged) in removalManifest)
        {
            displayMessage.AppendLine($"[{vm.DisplayName}] ({flagged.Count} NPC(s)):");
            foreach (var (_, logStr) in flagged)
            {
                displayMessage.AppendLine($"  • {logStr}");
            }
            displayMessage.AppendLine();
        }

        // Check if any flagged NPCs have user assignments
        var allFlaggedFormKeys = removalManifest.Values
            .SelectMany(list => list.Select(entry => entry.NpcFormKey))
            .ToHashSet();

        var flaggedWithAssignments = allFlaggedFormKeys
            .Where(fk => _settings.SelectedAppearanceMods.ContainsKey(fk))
            .ToList();

        if (flaggedWithAssignments.Any())
        {
            var backupMessage = new StringBuilder();
            backupMessage.AppendLine(L.T("App.Update.V213Backup.Message"));
            backupMessage.AppendLine();

            foreach (var fk in flaggedWithAssignments)
            {
                var (modName, _) = _settings.SelectedAppearanceMods[fk];
                // Find the log string from the manifest
                var logStr = removalManifest.Values
                    .SelectMany(list => list)
                    .FirstOrDefault(entry => entry.NpcFormKey == fk).LogString ?? fk.ToString();
                backupMessage.AppendLine($"  • {logStr}  →  [{modName}]");
            }

            if (ScrollableMessageBox.Confirm(backupMessage.ToString(), L.T("App.Update.V213Backup.Title"),
                    MessageBoxImage.Warning))
            {
                // Execute the same export that the Export button uses
                try
                {
                    await npcsVm.ExportChoicesCommand.Execute().FirstAsync();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"2.1.3 Update: Export failed or was cancelled: {ex.Message}");
                    // If the export failed, we still proceed with the removal
                }
            }
        }

        // --- Phase 3: Perform the removal and rebuild NpcNames/NpcEditorIDs on a background thread ---
        splashReporter?.UpdateStep(L.T("App.Update.V213.RemovingStep"));

        await Task.Run(() =>
        {
            int totalRemoved = 0;

            foreach (var (vm, flagged) in removalManifest)
            {
                var formKeysToRemove = flagged.Select(entry => entry.NpcFormKey).ToHashSet();

                // Remove from all mod-level collections
                foreach (var formKey in formKeysToRemove)
                {
                    vm.NpcFormKeys.Remove(formKey);
                    vm.NpcFormKeysToDisplayName.Remove(formKey);
                    vm.AvailablePluginsForNpcs.Remove(formKey);
                    vm.NpcFormKeysToNotifications.Remove(formKey);
                    vm.AmbiguousNpcFormKeys.Remove(formKey);

                    // Clear any user selection for the pruned NPC
                    _settings.SelectedAppearanceMods.Remove(formKey);
                }

                // Rebuild NpcNames and NpcEditorIDs from the remaining NPCs
                var remainingNpcNames = new HashSet<string>();
                var remainingNpcEditorIDs = new HashSet<string>();
                var npcFormKeysFoundInPlugins = new HashSet<FormKey>();

                if (pluginsByMod.TryGetValue(vm, out var plugins))
                {
                    foreach (var plugin in plugins)
                    {
                        foreach (var npc in plugin.Npcs)
                        {
                            // Only include NPCs that are still in the mod's NPC list
                            if (!vm.NpcFormKeys.Contains(npc.FormKey)) continue;
                            npcFormKeysFoundInPlugins.Add(npc.FormKey);

                            if (Auxilliary.TryGetName(npc, _settings.LocalizationLanguage,
                                    _settings.FixGarbledText, out string name))
                            {
                                remainingNpcNames.Add(name);
                            }

                            if (!string.IsNullOrEmpty(npc.EditorID))
                            {
                                remainingNpcEditorIDs.Add(npc.EditorID);
                            }
                        }
                    }
                }
                
                // For remaining NPCs not found in plugins (mugshot-only, FaceGen-only),
                // preserve their display names so search still works
                foreach (var npcFormKey in vm.NpcFormKeys)
                {
                    if (npcFormKeysFoundInPlugins.Contains(npcFormKey)) continue;
                    if (vm.NpcFormKeysToDisplayName.TryGetValue(npcFormKey, out var displayName)
                        && !string.IsNullOrEmpty(displayName))
                    {
                        remainingNpcNames.Add(displayName);
                    }
                }

                vm.NpcNames = remainingNpcNames;
                vm.NpcEditorIDs = remainingNpcEditorIDs;
                vm.RefreshNpcCount();

                totalRemoved += formKeysToRemove.Count;
                Debug.WriteLine(
                    $"2.1.3 Update: Removed {formKeysToRemove.Count} invalid NPC(s) from {vm.DisplayName}");
            }

            Debug.WriteLine($"2.1.3 Update: Pruning complete. Removed {totalRemoved} invalid NPC(s) total.");
        });
        
        // --- Phase 4: Synchronize the NPC selection bar (UI thread) ---
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            npcsVm.PruneRemovedNpcs(allFlaggedFormKeys);
        });

        // --- Cleanup: Unload all plugins that were loaded during the scan ---
        foreach (var kvp in loadedPathsByMod)
        {
            pluginProvider.UnloadPlugins(kvp.Value);
        }
    }

    /// <summary>
    /// 2.2.3 migration: reconciles the user's saved selections with the rewritten appearance-race
    /// rule (<see cref="Auxilliary.IsValidAppearanceRace"/> — RACE <c>FaceGenHead</c> flag,
    /// evaluated on the template chain terminus, instead of the <c>ActorTypeNPC</c> keyword on the
    /// NPC's own record).
    ///
    /// <para>By the time this runs, mod population has already re-derived every mod's NpcFormKeys
    /// under the new rule — <see cref="InvalidateCachesForAppearanceRaceRule_Initial"/> cleared the
    /// three caches that could have short-circuited it, including the non-appearance mod cache, so
    /// folders previously written off entirely get a second look. Newly-valid NPCs therefore need
    /// no action here: they are simply present, silently, which is the intent.</para>
    ///
    /// <para>The one case that cannot be silent is an NPC the user has already chosen an appearance
    /// for that the new rule no longer offers. Dropping it without asking would discard their work;
    /// keeping it without saying so would let a selection the patcher can no longer honour sit
    /// there invisibly. So those are listed by name and the choice is handed to the user.</para>
    /// </summary>
    /// <summary>
    /// One-time (&lt; 2.2.3) repair of source-plugin disambiguations that the pre-2.2.3 default
    /// rule got backwards. When several of a mod entry's plugins carried the same NPC and all were
    /// in the load order, it picked the EARLIEST-loading one instead of the winner, and persisted
    /// that indistinguishably from a hand-made choice — so correcting the rule alone would not
    /// have fixed anyone's existing settings.
    ///
    /// <para>Worst hit is the synthetic "Base Game" entry, where it meant every DLC-overridden
    /// vanilla NPC forwarded the Skyrim.esm record rather than the DLC's. On the measuring load
    /// order that was 123 of its NPCs — the Dawnguard vampires among them, which dark-faced
    /// because Dawnguard drops a head part their regenerated FaceGen no longer contains.</para>
    ///
    /// <para>Deliberately narrow: only entries whose sources are ALL in the load order are
    /// rewritten, which is exactly the branch the inverted comparison served. Choices made when
    /// some source was missing came from the master-depth/alphabetical fallbacks and are left
    /// alone, as is any entry already naming the winner. Rewrites rather than clears, so the fix
    /// does not depend on a later re-analysis pass.</para>
    /// </summary>
    /// <summary>
    /// Pure core of the disambiguation repair: rewrites every entry of one map whose sources are
    /// ALL in the load order but whose chosen plugin is not the last-loading of them. Returns how
    /// many were changed. No state, no logging, so it can be tested directly.
    /// </summary>
    internal static int RepairDisambiguationMap(
        Dictionary<FormKey, ModKey> disambiguation,
        IReadOnlyDictionary<FormKey, List<ModKey>> availablePlugins,
        IReadOnlyDictionary<ModKey, int> loadOrderPosition)
    {
        if (disambiguation.Count == 0 || loadOrderPosition.Count == 0) return 0;

        int repaired = 0;
        foreach (var npcFormKey in disambiguation.Keys.ToList())
        {
            if (!availablePlugins.TryGetValue(npcFormKey, out var sources) || sources.Count < 2)
            {
                continue;
            }

            // Only the all-present branch; anything else was decided by a different rule.
            if (!sources.All(loadOrderPosition.ContainsKey)) continue;

            var winner = sources.OrderByDescending(s => loadOrderPosition[s]).First();
            if (disambiguation[npcFormKey].Equals(winner)) continue;

            disambiguation[npcFormKey] = winner;
            repaired++;
        }

        return repaired;
    }

    private void RepairSourcePluginDisambiguation(VM_Mods? modsVm, IEnumerable<ModKey>? loadOrderModKeys)
    {
        var loadOrder = loadOrderModKeys?.ToList();
        if (loadOrder == null || loadOrder.Count == 0)
        {
            Debug.WriteLine("Disambiguation repair skipped: no load order available.");
            return;
        }

        var position = new Dictionary<ModKey, int>();
        for (int i = 0; i < loadOrder.Count; i++) position[loadOrder[i]] = i;

        int repaired = 0;
        foreach (var modSetting in _settings.ModSettings)
        {
            repaired += RepairDisambiguationMap(
                modSetting.NpcPluginDisambiguation, modSetting.AvailablePluginsForNpcs, position);
        }

        // The view models too. VM_ModSetting COPIES both dictionaries out of its model on load and
        // writes them back on save, so a model-only repair is undone by the next save — which is
        // exactly what happened the first time this shipped: the settings still read Skyrim.esm
        // after a rebuild, re-patch and re-validate.
        if (modsVm != null)
        {
            foreach (var vm in modsVm.AllModSettings)
            {
                repaired += RepairDisambiguationMap(
                    vm.NpcPluginDisambiguation, vm.AvailablePluginsForNpcs, position);
            }
        }

        Debug.WriteLine($"Repaired {repaired} source-plugin disambiguation(s) to the load-order winner.");
    }

    private async Task UpdateTo2_2_3_Final(VM_Mods modsVm, VM_NpcSelectionBar npcsVm,
        EnvironmentStateProvider environmentStateProvider, VM_SplashScreen? splashReporter)
    {
        if (_settings.SelectedAppearanceMods.Count == 0)
        {
            return;
        }

        splashReporter?.UpdateStep(L.T("App.Update.V223.Step"));

        // The post-population mod lists ARE the new verdict.
        var offeredByAnyMod = new HashSet<FormKey>();
        var installedModNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vm in modsVm.AllModSettings)
        {
            offeredByAnyMod.UnionWith(vm.NpcFormKeys);
            installedModNames.Add(vm.DisplayName);
        }

        // An NPC still shown in the menu (e.g. backed only by a downloaded mugshot) is not orphaned
        // even if no mod entry lists its FormKey.
        var stillInMenu = npcsVm.AllNpcs.Select(n => n.NpcFormKey).ToHashSet();

        var orphaned = new List<(FormKey NpcFormKey, string ModName, string Label)>();
        foreach (var (npcFormKey, selection) in _settings.SelectedAppearanceMods)
        {
            if (offeredByAnyMod.Contains(npcFormKey) || stillInMenu.Contains(npcFormKey))
            {
                continue;
            }

            // Only attribute the loss to the new rule when the selected mod is still installed and
            // has merely stopped offering this NPC. If the mod itself is gone, the selection was
            // already orphaned before this update and blaming 2.2.3 for it would mislead.
            if (!installedModNames.Contains(selection.ModName))
            {
                continue;
            }

            orphaned.Add((npcFormKey, selection.ModName,
                DescribeNpcForMigration(npcFormKey, environmentStateProvider)));
        }

        if (orphaned.Count == 0)
        {
            Debug.WriteLine("2.2.3 Update: every existing selection survived the new appearance-race rule.");
            return;
        }

        orphaned.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));

        var message = new StringBuilder();
        message.AppendLine(L.T("App.Update.V223.Intro"));
        message.AppendLine();
        message.AppendLine(L.T("App.Update.V223.Effect"));
        message.AppendLine();
        message.AppendLine(L.F("App.Update.V223.Orphaned", orphaned.Count));
        message.AppendLine();

        foreach (var (_, modName, label) in orphaned)
        {
            message.AppendLine($"  • {label}  →  [{modName}]");
        }

        message.AppendLine();
        message.AppendLine(L.T("App.Update.V223.Question"));
        message.AppendLine();
        message.AppendLine(L.T("App.Update.V223.YesOption"));
        message.AppendLine(L.T("App.Update.V223.NoOption"));

        bool keepSelections = ScrollableMessageBox.Confirm(message.ToString(),
            L.T("App.Update.V223.Title"), MessageBoxImage.Warning);

        if (keepSelections)
        {
            Debug.WriteLine($"2.2.3 Update: user kept {orphaned.Count} selection(s) for NPCs the new rule excludes.");
            return;
        }

        var removedFormKeys = new HashSet<FormKey>();
        await Task.Run(() =>
        {
            foreach (var (npcFormKey, _, _) in orphaned)
            {
                _settings.SelectedAppearanceMods.Remove(npcFormKey);
                _settings.GuestAppearances.Remove(npcFormKey);
                _settings.RandomizedGuestAppearances.Remove(npcFormKey);
                _settings.RandomizedSelections.Remove(npcFormKey);
                removedFormKeys.Add(npcFormKey);
            }
        });

        // These NPCs are already absent from the menu (population dropped them), so this is
        // normally a no-op; it is here so the VM stays consistent if any survived as a stub.
        await Application.Current.Dispatcher.InvokeAsync(() => npcsVm.PruneRemovedNpcs(removedFormKeys));

        Debug.WriteLine($"2.2.3 Update: removed {removedFormKeys.Count} selection(s) for NPCs the new rule excludes.");
    }

    /// <summary>
    /// Best-effort human-readable label for an NPC that may no longer be in any of the app's
    /// lists. Falls back through the load order to the raw FormKey so a migration message never
    /// shows a bare blank entry.
    /// </summary>
    private string DescribeNpcForMigration(FormKey npcFormKey, EnvironmentStateProvider environmentStateProvider)
    {
        if (environmentStateProvider.LinkCache.TryResolve<INpcGetter>(npcFormKey, out var npcGetter) &&
            npcGetter != null)
        {
            return Auxilliary.GetLogString(npcGetter, _settings.LocalizationLanguage, fullString: true);
        }

        return npcFormKey.ToString();
    }
}