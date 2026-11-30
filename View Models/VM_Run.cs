// VM_Run.cs
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Models;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using System.IO;
using Mutagen.Bethesda;
using System.Collections.ObjectModel;
using System.Reactive.Disposables;
using System.Reactive.Subjects;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;
using SkyRender.Offscreen;
using SkyRender.Character.Offscreen;
using Mutagen.Bethesda.Archives;
using Mutagen.Bethesda.Plugins.Records;
using Noggog;
using NPC_Plugin_Chooser_2.Views;
using Serilog; // Needed for LinkCache Interface

namespace NPC_Plugin_Chooser_2.View_Models;

public class VM_Run : ReactiveObject, IDisposable
{
    private readonly EnvironmentStateProvider _environmentStateProvider;
    private readonly Settings _settings;
    private readonly VM_Settings _vmSettings;
    private readonly VM_Validate _vmValidate;
    private readonly Lazy<VM_Mods> _lazyVmMods;
    private readonly Patcher _patcher;
    private readonly SplitOutputRunner _splitOutputRunner;
    private readonly Validator _validator;
    private readonly AssetHandler _assetHandler;
    private readonly BsaHandler _bsaHandler;
    private readonly SkyPatcherInterface _skyPatcherInterface;
    private readonly RecastInterface _recastInterface;
    private readonly RecordDeltaPatcher _recordDeltaPatcher;
    private readonly PluginProvider _pluginProvider;
    private readonly RecordHandler _recordHandler;
    private readonly Auxilliary _aux;
    private readonly MasterAnalyzer _masterAnalyzer;
    private readonly WigForwarder _wigForwarder;
    private readonly WigHeadgearChoiceCoordinator _wigHeadgearChoices;
    private readonly Lazy<IOffscreenRenderer> _offscreenRenderer;
    private CancellationTokenSource? _patchingCts;
    private readonly CompositeDisposable _disposables = new();
    private readonly Subject<RunLogEntry> _logMessageSubject = new Subject<RunLogEntry>();

    // --- Constants ---
    public const string ALL_NPCS_GROUP = "<All NPCs>";


    // --- Logging & State ---
    /// <summary>
    /// The log, one entry per rendered line, each carrying the severity the view colours it
    /// with. This replaced a single flat string: besides making per-line colouring possible it
    /// drops the O(n²) rebuild of the whole log on every 250 ms batch.
    /// </summary>
    public ObservableCollection<RunLogEntry> LogLines { get; } = new();
    [Reactive] public bool IsRunning { get; private set; }
    [Reactive] public string RunButtonText { get; private set; } = "Run Patch Generation";
    [Reactive] public double ProgressValue { get; private set; } = 0;
    [Reactive] public string ProgressText { get; private set; } = string.Empty;
    /// <summary>
    /// Whether routine narration reaches the log. Persisted as
    /// <see cref="Settings.LogVerbose"/> (default off).
    /// </summary>
    [Reactive] public bool IsVerboseModeEnabled { get; set; } = false;

    /// <summary>
    /// Gates the per-batch "PERFORMANCE REPORT for Group: [...]" blocks, and the phase timings +
    /// detailed tracer report in the Validate Output log. Persisted as
    /// <see cref="Settings.LogPerformance"/> (default on); the Patcher and OutputValidator read
    /// the setting directly so they can skip generating those reports at all.
    /// </summary>
    [Reactive] public bool IsPerformanceLoggingEnabled { get; set; } = true;

    // --- New Properties for Timestamps ---
    [Reactive] private DateTime? ValidationStartTime { get; set; }
    [Reactive] private DateTime? PatchingStartTime { get; set; }
    [Reactive] private string CurrentProgressMessage { get; set; } = string.Empty;
    [Reactive] private TimeSpan? FinalValidationTime { get; set; }


    // --- Group Filtering ---
    public ObservableCollection<string> AvailableNpcGroups { get; } = new();
    [Reactive] public string SelectedNpcGroup { get; set; } = ALL_NPCS_GROUP;


    // --- Configuration (Mirrored from V1 for backend use) ---
    // These could be exposed in Settings View later if desired, or kept internal
    private bool ClearOutputDirectoryOnRun => true; // Example: default to true

    // --- Internal Data for Patching Run ---

    private Dictionary<string, ModSetting> _modSettingsMap = new(); // Key: DisplayName, Value: ModSetting
    private string _currentRunOutputAssetPath = string.Empty;
    public string CurrentRunOutputAssetPath => _currentRunOutputAssetPath;


    public ReactiveCommand<Unit, Unit> RunCommand { get; }
    public ReactiveCommand<Unit, Unit> GenerateSpawnBatCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowStatusCommand { get; }

    public ReactiveCommand<Unit, Unit> AnalyzeMastersCommand { get; }

    public VM_Run(
        EnvironmentStateProvider environmentStateProvider,
        Settings settings,
        VM_Settings vmSettings,
        VM_Validate vmValidate,
        Lazy<VM_Mods> lazyVmMods,
        Patcher patcher,
        SplitOutputRunner splitOutputRunner,
        Validator validator,
        AssetHandler assetHandler,
        BsaHandler bsaHandler,
        SkyPatcherInterface skyPatcherInterface,
        RecastInterface recastInterface,
        RecordDeltaPatcher recordDeltaPatcher,
        Auxilliary aux,
        PluginProvider pluginProvider,
        RecordHandler recordHandler,
        MasterAnalyzer masterAnalyzer,
        NPC_Plugin_Chooser_2.BackEnd.OutfitDistribution.ForwardedOutfitDistributor forwardedOutfitDistributor,
        WigForwarder wigForwarder,
        WigHeadgearChoiceCoordinator wigHeadgearChoices,
        Lazy<IOffscreenRenderer> offscreenRenderer)
    {
        _environmentStateProvider = environmentStateProvider;
        _settings = settings;
        _vmSettings = vmSettings;
        _vmValidate = vmValidate;
        _lazyVmMods = lazyVmMods;
        _patcher = patcher;
        _splitOutputRunner = splitOutputRunner;
        _validator = validator;
        _assetHandler = assetHandler;
        _bsaHandler = bsaHandler;
        _skyPatcherInterface = skyPatcherInterface;
        _recastInterface = recastInterface;
        _recordDeltaPatcher = recordDeltaPatcher;
        _aux = aux;
        _pluginProvider = pluginProvider;
        _recordHandler = recordHandler;
        _masterAnalyzer = masterAnalyzer;
        _wigForwarder = wigForwarder;
        _wigHeadgearChoices = wigHeadgearChoices;
        _offscreenRenderer = offscreenRenderer;

        _patcher.ConnectToUILogger(AppendLog, UpdateProgress, ResetProgress, ResetLog);
        _splitOutputRunner.ConnectToUILogger(AppendLog, UpdateProgress, ResetProgress, ResetLog);
        _validator.ConnectToUILogger(AppendLog, UpdateProgress, ResetProgress, ResetLog);
        _assetHandler.ConnectToUILogger(AppendLog, UpdateProgress, ResetProgress, ResetLog);
        _bsaHandler.ConnectToUILogger(AppendLog, UpdateProgress, ResetProgress, ResetLog);
        _recordDeltaPatcher.ConnectToUILogger(AppendLog, UpdateProgress, ResetProgress, ResetLog);
        _skyPatcherInterface.ConnectToUILogger(AppendLog, UpdateProgress, ResetProgress, ResetLog);
        _recastInterface.ConnectToUILogger(AppendLog, UpdateProgress, ResetProgress, ResetLog);
        forwardedOutfitDistributor.ConnectToUILogger(AppendLog, UpdateProgress, ResetProgress, ResetLog);

        this.WhenAnyValue(x => x.IsRunning)
            .Select(isRunning => isRunning ? "Cancel Patching" : "Run Patch Generation")
            .ObserveOn(RxApp.MainThreadScheduler)
            .BindTo(this, x => x.RunButtonText)
            .DisposeWith(_disposables);

        // Command should be executable if the environment is valid (to start) OR if it's already running (to cancel).
        var canExecute = this.WhenAnyValue(
            x => x.IsRunning,
            x => x._environmentStateProvider.Status,
            (running, status) => running || status == EnvironmentStateProvider.EnvironmentStatus.Valid);

        // This command's delegate is SYNCHRONOUS. It fires off the async work or cancels it.
        RunCommand = ReactiveCommand.Create(TogglePatcherExecution, canExecute).DisposeWith(_disposables);

        // DO NOT bind IsExecuting to IsRunning. We are managing IsRunning manually.

        // Note: Since the command's task is now synchronous and short-lived,
        // the ThrownExceptions subscription is less likely to fire for patching errors.
        // We will handle exceptions within the async method itself.
        RunCommand.ThrownExceptions.Subscribe(ex =>
        {
            // This will now only catch rare errors within TogglePatcherExecution itself.
            AppendLog($"FATAL UI ERROR: {ExceptionLogger.GetExceptionStack(ex)}", true);
        }).DisposeWith(_disposables);

        // --- Timestamp and Progress Text Composition Logic ---
        var runningTimer = this.WhenAnyValue(x => x.IsRunning)
            .Select(running => running
                ? Observable.Interval(TimeSpan.FromSeconds(1), RxApp.MainThreadScheduler).Select(_ => Unit.Default)
                : Observable.Empty<Unit>())
            .Switch();

        // React to changes in any property that affects the progress text
        var progressChanged = this.WhenAnyValue(x => x.CurrentProgressMessage, x => x.ValidationStartTime,
                x => x.PatchingStartTime, x => x.FinalValidationTime)
            .Select(_ => Unit.Default);

        Observable.Merge(runningTimer, progressChanged)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                if (!IsRunning && string.IsNullOrEmpty(CurrentProgressMessage))
                {
                    ProgressText = string.Empty;
                    return;
                }

                if (!IsRunning)
                {
                    ProgressText = CurrentProgressMessage;
                    return;
                }

                var sb = new StringBuilder();

                if (FinalValidationTime.HasValue) // If validation time is frozen, display it
                {
                    sb.Append($"Validation: {FinalValidationTime.Value:hh\\:mm\\:ss}");
                }
                else if (ValidationStartTime.HasValue) // Otherwise, calculate running time
                {
                    var validationTime = (DateTime.Now - ValidationStartTime.Value);
                    sb.Append($"Validation: {validationTime:hh\\:mm\\:ss}");
                }

                if (PatchingStartTime.HasValue) // Patching timer logic is separate and simple
                {
                    if (sb.Length > 0) sb.Append(" | ");
                    var patchingTime = (DateTime.Now - PatchingStartTime.Value);
                    sb.Append($"Execution: {patchingTime:hh\\:mm\\:ss}");
                }

                if (sb.Length > 0) sb.Append(" | ");
                sb.Append(CurrentProgressMessage);

                ProgressText = sb.ToString();
            })
            .DisposeWith(_disposables);
        // --- End of New Logic ---

        // Bat command logic
        var canGenerateBat = this.WhenAnyValue(
            x => x.IsRunning,
            x => x.SelectedNpcGroup,
            (running, group) => !running && !string.IsNullOrEmpty(group) &&
                                _environmentStateProvider.Status == EnvironmentStateProvider.EnvironmentStatus.Valid
        );

        GenerateSpawnBatCommand = ReactiveCommand.CreateFromTask(GenerateSpawnBatFileAsync, canGenerateBat)
            .DisposeWith(_disposables);

        GenerateSpawnBatCommand.ThrownExceptions.Subscribe(ex =>
        {
            AppendLog($"ERROR: Failed to generate spawn bat file: {ExceptionLogger.GetExceptionStack(ex)}", true);
        }).DisposeWith(_disposables);

        ShowStatusCommand = ReactiveCommand.CreateFromTask(GenerateEnvironmentReportAsync).DisposeWith(_disposables);

        ShowStatusCommand.ThrownExceptions.Subscribe(ex =>
        {
            AppendLog($"ERROR: Failed to get status report: {ExceptionLogger.GetExceptionStack(ex)}", true);
        }).DisposeWith(_disposables);

        _logMessageSubject
            .Buffer(TimeSpan.FromMilliseconds(250), RxApp.TaskpoolScheduler) // Collect messages for 250ms
            .Where(buffer => buffer.Any()) // Only continue if there are messages in the buffer
            .ObserveOn(RxApp.MainThreadScheduler) // Switch to the UI thread to touch LogLines
            .Subscribe(messages =>
            {
                foreach (var msg in messages)
                foreach (var line in RunLogClassifier.SplitIntoLines(msg))
                {
                    LogLines.Add(line);
                }
            })
            .DisposeWith(_disposables);

        // Both log toggles mirror their persisted setting. Skip(1) so seeding the properties from
        // the model does not immediately write them back.
        IsPerformanceLoggingEnabled = _settings.LogPerformance;
        this.WhenAnyValue(x => x.IsPerformanceLoggingEnabled)
            .Skip(1)
            .Subscribe(enabled => _settings.LogPerformance = enabled)
            .DisposeWith(_disposables);

        IsVerboseModeEnabled = _settings.LogVerbose;
        this.WhenAnyValue(x => x.IsVerboseModeEnabled)
            .Skip(1)
            .Subscribe(enabled => _settings.LogVerbose = enabled)
            .DisposeWith(_disposables);

        // Update Available Groups when NpcGroupAssignments changes in settings
        UpdateAvailableGroups();

        // Subscribe to VM_Settings EnvironmentStatus changes to refresh groups when env becomes valid
        _vmSettings.WhenAnyValue(x => x.EnvironmentStatus)
            .Where(status => status == EnvironmentStateProvider.EnvironmentStatus.Valid)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => UpdateAvailableGroups())
            .DisposeWith(_disposables);

        // Subscribe to group change messages
        MessageBus.Current.Listen<NpcGroupsChangedMessage>()
            .ObserveOn(RxApp.MainThreadScheduler) // Ensure update happens on UI thread
            .Subscribe(_ =>
            {
                AppendLog("NPC Groups potentially changed. Refreshing dropdown..."); // Verbose only
                UpdateAvailableGroups();
            })
            .DisposeWith(_disposables); // Add subscription to disposables
        
        // Analyze Masters command - can execute when not running and environment is valid
        var canAnalyzeMasters = this.WhenAnyValue(
            x => x.IsRunning,
            x => x._environmentStateProvider.Status,
            (running, status) => !running && status == EnvironmentStateProvider.EnvironmentStatus.Valid);

        AnalyzeMastersCommand = ReactiveCommand.CreateFromTask(AnalyzeMastersAsync, canAnalyzeMasters)
            .DisposeWith(_disposables);

        AnalyzeMastersCommand.ThrownExceptions.Subscribe(ex =>
        {
            AppendLog($"ERROR: Failed to analyze masters: {ExceptionLogger.GetExceptionStack(ex)}", true);
        }).DisposeWith(_disposables);
    }

    private void TogglePatcherExecution()
    {
        if (IsRunning)
        {
            // If it's running, cancel.
            AppendLog("Cancellation requested by user.");
            _patchingCts?.Cancel();
        }
        else
        {
            // If it's not running, start the patching process in the background.
            // We use `_ = ` to discard the task, telling the compiler we are intentionally not awaiting it.
            _ = ExecutePatchingAsync();
        }
    }


    private async Task ExecutePatchingAsync()
    {
        _patchingCts = new CancellationTokenSource();
        var token = _patchingCts.Token;

        // The patcher reads wig-and-headgear answers from Settings on its own threads, so remembered
        // answers may not be cleared while this run is going (the Settings button checks this mark).
        IDisposable? wigHeadgearRunMark = null;
        // Answers given in this run's wig-and-headgear window WITHOUT "remember": written to Settings
        // for the patcher to read, and taken out again in the finally below, however the run ends.
        IDisposable? runOnlyWigHeadgearChoices = null;
        // The same for the runtime-outfit wig window's answers.
        IDisposable? runOnlyRuntimeOutfitWigChoices = null;

        try
        {
            // MANUALLY set IsRunning to true. This will update the UI.
            IsRunning = true;
            ValidationStartTime = null;
            PatchingStartTime = null;
            wigHeadgearRunMark = _wigHeadgearChoices.BeginRun();

            // --- *** Save Mod Settings Before Proceeding *** ---
            try
            {
                var vmMods = _lazyVmMods.Value;
                if (vmMods == null) throw new InvalidOperationException("VM_Mods instance could not be resolved.");
                vmMods.SaveModSettingsToModel();
            }
            catch (Exception ex)
            {
                AppendLog($"CRITICAL ERROR: Failed to save Mod Settings: {ExceptionLogger.GetExceptionStack(ex)}",
                    true);
                return; // Abort
            }

            // --- *** End Save Mod Settings *** ---
            if (_settings.ModSettings == null || !_settings.ModSettings.Any())
            {
                AppendLog("ERROR: No Mod Settings configured. Aborting.", true);
                return; // Abort
            }

            var modSettingsMap = _patcher.BuildModSettingsMap();

            // Last gate on the SkyPatcher + Forward To Outfit naked-NPC combination (see
            // HandlingModeDisplay.SkyPatcherForwardToOutfitWarning). The Settings dropdowns
            // only see the GLOBAL default, so this is the check that catches a per-mod
            // override — and the one that catches ForwardToSkin's silent per-NPC fallback to
            // ForwardToOutfit for appearance plugins that assign no WNAM. Raised before any
            // real work so declining costs nothing.
            if (_settings.SkyPatcherDirectivesAvailable && !_settings.SuppressPopupWarnings)
            {
                var outfitForwardingMods = modSettingsMap.Values
                    .Where(ms => _settings.GetEffectiveWigMode(ms) == WigHandlingMode.ForwardToOutfit)
                    .Select(ms => ms.DisplayName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (outfitForwardingMods.Any())
                {
                    CurrentProgressMessage = "Waiting for user input...";

                    var warning = new StringBuilder(HandlingModeDisplay.SkyPatcherForwardToOutfitWarning);
                    warning.AppendLine().AppendLine();
                    warning.AppendLine($"Wigs forward to outfits for {outfitForwardingMods.Count} mod(s):");
                    foreach (var modName in outfitForwardingMods)
                    {
                        warning.AppendLine("    " + modName);
                    }
                    warning.Append("\nContinue patching anyway?");

                    bool proceed = true;
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        proceed = ScrollableMessageBox.Confirm(warning.ToString(),
                            HandlingModeDisplay.SkyPatcherForwardToOutfitWarningTitle, MessageBoxImage.Warning);
                    });

                    if (!proceed)
                    {
                        AppendLog("Patching aborted: SkyPatcher mode with wigs forwarded to outfits.", true);
                        return; // Abort
                    }
                }
            }

            // Recast-only drops whatever only SkyPatcher can deliver. Say what, once, and offer
            // Hybrid, which keeps the Recast face and adds an ini for the rest.
            if (_settings.UsesRecast && _settings.RecastMode == RecastMode.RecastOnly && !_settings.SuppressPopupWarnings)
            {
                var outfitMods = modSettingsMap.Values.Where(ms => ms.IncludeOutfits)
                    .Select(ms => ms.DisplayName).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                var keywordMods = modSettingsMap.Values.Where(ms => ms.Keywords.Any(k => !string.IsNullOrWhiteSpace(k)))
                    .Select(ms => ms.DisplayName).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

                if (outfitMods.Any() || keywordMods.Any())
                {
                    CurrentProgressMessage = "Waiting for user input...";

                    var message = new StringBuilder(
                        "Recast-only output applies faces but cannot deliver race changes, outfits or keywords. " +
                        "Cross-race selections that would not render correctly are skipped during screening.");
                    message.AppendLine().AppendLine();
                    if (outfitMods.Any())
                    {
                        message.AppendLine($"Include Outfits is on for {outfitMods.Count} mod(s); their outfits will not be applied:");
                        foreach (var name in outfitMods) message.AppendLine("    " + name);
                        message.AppendLine();
                    }
                    if (keywordMods.Any())
                    {
                        message.AppendLine($"{keywordMods.Count} mod(s) add keywords, which will not be applied:");
                        foreach (var name in keywordMods) message.AppendLine("    " + name);
                        message.AppendLine();
                    }
                    message.Append("Hybrid keeps the Recast faces and delivers these through SkyPatcher.");

                    bool? switchToHybrid = null;
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        switchToHybrid = ScrollableMessageBox.ChooseWithCancel(message.ToString(),
                            "Recast-only output", "Switch to Hybrid", "Continue Recast-only", MessageBoxImage.Warning);
                    });

                    if (switchToHybrid == null)
                    {
                        AppendLog("Patching aborted at the Recast-only warning.", true);
                        return; // Abort
                    }
                    if (switchToHybrid == true)
                    {
                        Application.Current?.Dispatcher.Invoke(() => _vmSettings.SelectedRecastMode = RecastMode.Hybrid);
                        _settings.RecastMode = RecastMode.Hybrid;
                        AppendLog("Recast mode switched to Hybrid for this and later runs.", false, true);
                    }
                }
            }

            await _patcher.PreInitializationLogicAsync();

            // Arm per-NPC diagnostic logging for the user-selected NPCs. This
            // overwrites last run's files and stays armed across validation and all
            // patch batches; the handles are closed in the finally below.
            NpcDiagnosticLogger.Configure(BuildNpcLogTargets());

            ValidationStartTime = DateTime.Now;

            var validationReport = await _validator.ScreenSelectionsAsync(modSettingsMap, SelectedNpcGroup, token);
            FinalValidationTime = DateTime.Now - ValidationStartTime.Value;

            // Hand the rejections to the patcher so they reach NPC_Token.json. Done before the
            // confirmation dialog: if the user backs out there is no run and no token to pollute,
            // and if they continue the map is already in place for the token written at the end.
            _patcher.RecordScreenedOutNpcs(_validator.GetRejectedSelections());

            bool continuePatching = true;
            if (validationReport.InvalidSelections.Any())
            {
                CurrentProgressMessage = "Waiting for user input...";

                // Presented as an issue -> mod -> NPC tree: a load order can reject hundreds of
                // NPCs for one shared reason, and repeating that reason on every line makes the
                // dialog unreadable. Reports built without structured entries (callers predating
                // them) are lifted into one catch-all issue so the tree still has something to
                // show rather than silently going empty.
                var details = validationReport.DetailedSelections;
                if (!details.Any())
                {
                    details = validationReport.InvalidSelections
                        .Select(line => new Validator.InvalidSelection(line, "(unspecified)", "Invalid selection"))
                        .ToList();
                }

                Application.Current?.Dispatcher.Invoke(() =>
                {
                    continuePatching = InvalidSelectionsWindow.Confirm(details);
                });
            }

            if (continuePatching)
            {
                var validSelections = _validator.GetScreeningCache().Where(kv => kv.Value.SelectionIsValid).ToList();

                // Remembered wig answers whose conflict is gone are forgotten first (N6 gap c): an
                // answer applies only while its conflict exists, and the Settings button's count
                // then says how many are still in force as this run finds them.
                await ForgetStaleWigAnswersAsync(token);

                // Second pre-run window: valid selections whose wig 'Forward to Outfit' would add to
                // an outfit that already holds headgear on the same slot. They stay valid; the user
                // says what to do with the wig, or cancels. Asked before PatchingStartTime is set,
                // so cancelling here leaves the run as untouched as declining the dialog above.
                var (continueAfterWigQuestion, runOnlyChoices) =
                    await AskAboutWigHeadgearConflictsAsync(validSelections, token);
                runOnlyWigHeadgearChoices = runOnlyChoices;
                if (!continueAfterWigQuestion)
                {
                    AppendLog("Patching cancelled by user at the wig and headgear window.");
                    ResetProgress();
                    return; // Abort
                }

                // Third: valid selections whose wig rides an outfit that an installed SPID or
                // SkyPatcher outfit line replaces (item N15 c). Same shape as the window above.
                var (continueAfterOutfitQuestion, runOnlyOutfitChoices) =
                    await AskAboutRuntimeOutfitWigsAsync(validSelections, token);
                runOnlyRuntimeOutfitWigChoices = runOnlyOutfitChoices;
                if (!continueAfterOutfitQuestion)
                {
                    AppendLog("Patching cancelled by user at the wig and outfit distributor window.");
                    ResetProgress();
                    return; // Abort
                }

                PatchingStartTime = DateTime.Now;

                // Fresh output mod, then the patcher once -- or once per group when the user splits
                // the output -- then the unified NPC token file. Shared with the headless runners.
                await _splitOutputRunner.RunAsync(validSelections, token);

                if (PatchingStartTime.HasValue && FinalValidationTime.HasValue)
                {
                    var patchingDuration = DateTime.Now - PatchingStartTime.Value;
                    var totalDuration = FinalValidationTime.Value + patchingDuration;
                    AppendLog($"\nPatch generation process completed in {totalDuration:hh\\:mm\\:ss}.", forceLog: true);
                }
            }
            else
            {
                AppendLog("Patching cancelled by user due to invalid selections.");
                ResetProgress();
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog("Patching was cancelled.", false, true);
            ResetProgress();
        }
        catch (Exception ex)
        {
            // Centralized exception handling for the async process
            AppendLog($"ERROR: {ex.GetType().Name} - {ExceptionLogger.GetExceptionStack(ex)}", true);
            AppendLog(ExceptionLogger.GetExceptionStack(ex), true);
            AppendLog("ERROR: Patching failed.", true);
            ResetProgress();
        }
        finally
        {
            // This run's own wig-and-headgear answers leave Settings again, whether the run
            // succeeded, failed or was cancelled; then remembered answers may be cleared again.
            runOnlyWigHeadgearChoices?.Dispose();
            runOnlyRuntimeOutfitWigChoices?.Dispose();
            wigHeadgearRunMark?.Dispose();

            // Close per-NPC diagnostic files opened for this run.
            NpcDiagnosticLogger.Shutdown();

            // Drop the offscreen renderer's caches after any run that reached
            // patching (PatchingStartTime is set right before the first
            // RunPatchingLogic call and stays null on the abort paths). The
            // renderer's GameAssetResolver latches NotFound verdicts — a BSA
            // extraction that failed while the run had the readers in flux
            // would otherwise leave that asset "missing" for the rest of the
            // session (headless mugshots/previews). Safe from any thread; the
            // cost is one cache re-warm on the next render.
            if (PatchingStartTime.HasValue)
            {
                // Same "this run touched the disk" signal: arm the Validate Output confirmation.
                // Under a mod manager the VFS this process sees was built at launch, so the
                // validator can no longer trust the Data folder until N.P.C.2 is relaunched.
                _vmValidate.NotifyPatchRunCompleted();

                try { _offscreenRenderer.Value.InvalidateCaches(); }
                catch (Exception ex)
                {
                    AppendLog($"Note: could not invalidate renderer caches: {ex.Message}");
                }
            }

            // CRITICAL: Ensure IsRunning is always set back to false,
            // and the CancellationTokenSource is disposed.
            IsRunning = false;
            _patchingCts?.Dispose();
            _patchingCts = null;
        }
    }

    /// <summary>
    /// The wig-and-headgear step of validation. Scans the valid selections off the UI thread
    /// (<see cref="WigForwarder.FindUnansweredHeadgearConflicts"/>; it returns at once when no
    /// selected mod forwards wigs to outfits) and, when it finds cases, shows
    /// <see cref="WigHeadgearConflictWindow"/>.
    /// </summary>
    /// <returns>Whether to go on patching, and, for an answer the user did not ask to have
    /// remembered, the handle that takes it out of Settings again when disposed (null otherwise).
    /// A remembered answer is stored and stays; "Cancel run" stores nothing.</returns>
    private async Task<(bool Continue, IDisposable? RunOnlyChoices)> AskAboutWigHeadgearConflictsAsync(
        List<KeyValuePair<FormKey, ScreeningResult>> validSelections, CancellationToken token)
    {
        CurrentProgressMessage = "Checking wigs against headgear...";
        var cases = await Task.Run(() => _wigForwarder.FindUnansweredHeadgearConflicts(validSelections, token), token);
        if (cases.Count == 0) return (true, null);

        // No UI to ask through: the cases stay unanswered, which the patcher forwards and lists
        // in its end-of-run warnings (what a headless run does).
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return (true, null);

        CurrentProgressMessage = "Waiting for user input...";

        var decision = WigHeadgearConflictDecision.CancelRun;
        dispatcher.Invoke(() => { decision = WigHeadgearConflictWindow.Ask(cases); });

        if (decision.Choice is not { } choice) return (false, null);

        var npcs = cases.Select(c => c.TargetNpcFormKey).ToList();
        var handle = _wigHeadgearChoices.ApplyForRun(npcs, choice, decision.Remember);

        string what = choice switch
        {
            WigHeadgearChoice.Omit => "the wig is omitted",
            WigHeadgearChoice.ConvertToHeadParts => "the wig is converted to head parts",
            _ => "the wig is forwarded",
        };
        AppendLog($"Wig and headgear on the same slot: {what} for {npcs.Count} NPC(s) " +
                  (decision.Remember ? "(choice remembered)." : "(this run only)."), forceLog: true);

        return (true, decision.Remember ? null : handle);
    }

    /// <summary>
    /// N6 gap (c): forgets the remembered wig answers whose conflict this run's screening no
    /// longer finds (<see cref="WigForwarder.FindStaleWigAnswers"/>), and says so in the log. Off
    /// the UI thread; a failure leaves every answer as it was (they are then still ignored while
    /// stale, by every reader).
    /// </summary>
    private async Task ForgetStaleWigAnswersAsync(CancellationToken token)
    {
        try
        {
            var screened = _validator.GetScreeningCache().ToList();
            var stale = await Task.Run(() => _wigForwarder.FindStaleWigAnswers(screened, token), token);
            if (stale.Count == 0) return;

            int removed = _wigHeadgearChoices.ForgetStale(stale.Headgear, stale.RuntimeOutfit, stale.RuntimeOutfitAntlers);
            if (removed > 0)
            {
                AppendLog($"Forgot {removed} remembered wig choice(s) whose case no longer exists " +
                          "(the outfit no longer holds the headgear or is no longer replaced, the wig is no longer " +
                          "in the outfit, or the NPC has no selection).", forceLog: true);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppendLog($"Note: could not check remembered wig choices: {ex.Message}");
        }
    }

    /// <summary>
    /// The runtime-outfit wig step of validation (item N15 c). Scans the valid selections off the
    /// UI thread (<see cref="WigForwarder.FindUnansweredRuntimeOutfitWigRisks"/>) and, when it
    /// finds cases, shows <see cref="RuntimeOutfitWigWindow"/>. Same contract as
    /// <see cref="AskAboutWigHeadgearConflictsAsync"/>.
    /// </summary>
    private async Task<(bool Continue, IDisposable? RunOnlyChoices)> AskAboutRuntimeOutfitWigsAsync(
        List<KeyValuePair<FormKey, ScreeningResult>> validSelections, CancellationToken token)
    {
        CurrentProgressMessage = "Checking wigs against outfit distributors...";
        var cases = await Task.Run(() => _wigForwarder.FindUnansweredRuntimeOutfitWigRisks(validSelections, token), token);
        if (cases.Count == 0) return (true, null);

        // No UI to ask through: the wig stays in the outfit, as the settings ask, and the run log
        // names each NPC.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            foreach (var c in cases)
            {
                AppendLog($"WARNING: {c.TargetNpcDisplay} ({c.AppearanceModName}): {c.Risk.Describe()}.", forceLog: true);
            }
            return (true, null);
        }

        CurrentProgressMessage = "Waiting for user input...";

        var decision = RuntimeOutfitWigDecision.CancelRun;
        bool canConvert = _settings.WigHandlingActiveForOutputMode;
        dispatcher.Invoke(() => { decision = RuntimeOutfitWigWindow.Ask(cases, canConvert); });

        if (decision.Choice is not { } choice) return (false, null);

        var npcs = cases.Select(c => c.TargetNpcFormKey).ToList();
        var handle = _wigHeadgearChoices.ApplyForRun(npcs, choice, decision.Remember);

        string what = choice switch
        {
            RuntimeOutfitWigChoice.ForwardToSkin => "the wig is forwarded to the skin",
            RuntimeOutfitWigChoice.ConvertToHeadParts => "the wig is converted to head parts",
            _ => "the wig stays in the outfit and may be lost",
        };
        AppendLog($"Wig in an outfit an outfit distributor replaces: {what} for {npcs.Count} NPC(s) " +
                  (decision.Remember ? "(choice remembered)." : "(this run only)."), forceLog: true);

        return (true, decision.Remember ? null : handle);
    }

    /// <summary>
    /// Resolves the user-selected "NPCs to log" (<see cref="Settings.NpcsToLog"/>)
    /// into (FormKey, display-string) pairs for <see cref="NpcDiagnosticLogger"/>.
    /// The display string is the NPC's name (falling back to EditorID/FormKey) and
    /// becomes the per-NPC log filename; the FormKey is appended for uniqueness.
    /// </summary>
    private List<(FormKey FormKey, string DisplayString)> BuildNpcLogTargets()
    {
        var targets = new List<(FormKey, string)>();
        var toLog = _settings.NpcsToLog;
        if (toLog == null || toLog.Count == 0) return targets;

        var lang = _settings.LocalizationLanguage;
        var linkCache = _environmentStateProvider.LinkCache;

        foreach (var formKey in toLog)
        {
            if (formKey.IsNull) continue;
            string display = formKey.ToString();
            if (linkCache != null && linkCache.TryResolve<INpcGetter>(formKey, out var npc) && npc != null)
            {
                display = Auxilliary.GetLogString(npc, lang);
            }
            targets.Add((formKey, display));
        }

        return targets;
    }

    private async Task GenerateSpawnBatFileAsync()
    {
        string initialDirectory;
        string outputDirSetting = _settings.OutputDirectory;

        // If the OutputDirectory is a full, absolute path, use it directly.
        if (!string.IsNullOrWhiteSpace(outputDirSetting) && Path.IsPathRooted(outputDirSetting))
        {
            initialDirectory = outputDirSetting;
        }
        // If the ModsFolder is valid, combine it with the relative OutputDirectory.
        else if (!string.IsNullOrWhiteSpace(_settings.ModsFolder) && Directory.Exists(_settings.ModsFolder))
        {
            initialDirectory = Path.Combine(_settings.ModsFolder, outputDirSetting);
        }
        else
        {
            // As a fallback, use the game's Data folder.
            initialDirectory = _environmentStateProvider.DataFolderPath;
        }
        // --- End of new logic ---

        string groupNameForFile = SelectedNpcGroup;
        groupNameForFile = Regex.Replace(groupNameForFile, @"[^a-zA-Z0-9]", "");

        var saveFileDialog = new SaveFileDialog
        {
            // Guard against a non-existent directory: the WPF SaveFileDialog throws
            // E_INVALIDARG ("Value does not fall within the expected range") if
            // InitialDirectory does not resolve to a real folder.
            InitialDirectory = Auxilliary.GetSafeInitialDirectory(initialDirectory, _environmentStateProvider.DataFolderPath),
            FileName = $"{groupNameForFile}.txt",
            DefaultExt = ".txt",
            Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*"
        };

        if (saveFileDialog.ShowDialog() != true)
        {
            AppendLog("Spawn bat file generation cancelled by user.");
            return;
        }

        try
        {
            AppendLog($"Generating spawn bat file for group '{SelectedNpcGroup}'...");

            List<FormKey> npcsToProcess;

            if (SelectedNpcGroup == ALL_NPCS_GROUP)
            {
                // If "All NPCs" is selected, get all NPCs that have any appearance mod selected.
                // This data comes from the dictionary updated by the NpcConsistencyProvider.
                npcsToProcess = _settings.SelectedAppearanceMods.Keys.ToList();
            }
            else
            {
                // Otherwise, get NPCs from the specifically selected group.
                npcsToProcess = _settings.NpcGroupAssignments
                    .Where(kvp =>
                        kvp.Value != null && kvp.Value.Contains(SelectedNpcGroup, StringComparer.OrdinalIgnoreCase))
                    .Select(kvp => kvp.Key)
                    .ToList();
            }

            if (!npcsToProcess.Any())
            {
                // Provide a more specific warning message based on the user's selection.
                string warningMessage = SelectedNpcGroup == ALL_NPCS_GROUP
                    ? "Warning: No appearance selections have been made. File will be empty."
                    : $"Warning: No NPCs found in group '{SelectedNpcGroup}'. File will be empty.";

                AppendLog(warningMessage, isError: true);
                await File.WriteAllTextAsync(saveFileDialog.FileName, string.Empty);
                return;
            }

            string content = _aux.BuildSpawnBatchContent(npcsToProcess, _settings.BatFilePreCommands,
                _settings.BatFilePostCommands, out int successCount, out var unresolvedFormKeys);

            foreach (var unresolvedFormKey in unresolvedFormKeys)
            {
                AppendLog($"Warning: Could not resolve FormID for {unresolvedFormKey}. It will be skipped.",
                    isError: true);
            }

            await File.WriteAllTextAsync(saveFileDialog.FileName, content);
            AppendLog($"Successfully generated spawn bat file with {successCount} NPC(s) at: {saveFileDialog.FileName}",
                forceLog: true);
        }
        catch (Exception ex)
        {
            AppendLog(
                $"FATAL: An unexpected error occurred during bat file generation: {ExceptionLogger.GetExceptionStack(ex)}",
                true);
        }
    }

    private void UpdateAvailableGroups()
    {
        // (Implementation remains the same as before)
        RxApp.MainThreadScheduler.Schedule(() =>
        {
            string currentSelection = SelectedNpcGroup;
            AvailableNpcGroups.Clear();
            AvailableNpcGroups.Add(ALL_NPCS_GROUP);

            if (_settings.NpcGroupAssignments != null)
            {
                var distinctGroups = _settings.NpcGroupAssignments.Values
                    .SelectMany(set => set ?? Enumerable.Empty<string>())
                    .Where(g => !string.IsNullOrWhiteSpace(g))
                    .Select(g => g.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g);

                foreach (var group in distinctGroups)
                {
                    AvailableNpcGroups.Add(group);
                }
            }

            if (AvailableNpcGroups.Contains(currentSelection))
            {
                SelectedNpcGroup = currentSelection;
            }
            else
            {
                SelectedNpcGroup = ALL_NPCS_GROUP;
            }
        });
    }

    /// <summary>
    /// Handles the Analyze Masters command execution.
    /// Prompts user to select a plugin, shows master selection dialog, then displays analysis results.
    /// </summary>
    private async Task AnalyzeMastersAsync()
    {
        // Step 1: Prompt user to select an ESP/ESM/ESL file
        var openFileDialog = new OpenFileDialog
        {
            Title = "Select Plugin to Analyze",
            Filter = "Plugin files (*.esp;*.esm;*.esl)|*.esp;*.esm;*.esl|All files (*.*)|*.*",
            InitialDirectory = Auxilliary.GetSafeInitialDirectory(_environmentStateProvider.DataFolderPath),
            CheckFileExists = true
        };

        if (openFileDialog.ShowDialog() != true)
        {
            AppendLog("Master analysis cancelled - no file selected.");
            return;
        }

        string targetPluginPath = openFileDialog.FileName;
        AppendLog($"Selected plugin for analysis: {Path.GetFileName(targetPluginPath)}", forceLog: true);

        // Step 2: Read masters from the selected plugin
        var masters = _masterAnalyzer.GetMastersFromPlugin(targetPluginPath);

        if (!masters.Any())
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                ScrollableMessageBox.ShowWarning(
                    $"The selected plugin '{Path.GetFileName(targetPluginPath)}' has no master files listed in its header.",
                    "No Masters Found");
            });
            return;
        }

        AppendLog($"Found {masters.Count} master(s) in plugin header.", forceLog: true);

        // Step 3: Show master selection dialog
        List<ModKey>? selectedMasters = null;

        Application.Current?.Dispatcher.Invoke(() =>
        {
            var selectionWindow = new Views.MasterSelectionWindow();
    
            // Find the main window safely - avoid setting Owner to itself
            var mainWindow = Application.Current.Windows
                                 .OfType<Window>()
                                 .FirstOrDefault(w => w is not Views.MasterSelectionWindow && w.IsActive)
                             ?? Application.Current.Windows
                                 .OfType<Window>()
                                 .FirstOrDefault(w => w is not Views.MasterSelectionWindow);
    
            if (mainWindow != null && mainWindow != selectionWindow)
            {
                selectionWindow.Owner = mainWindow;
            }
    
            selectionWindow.Initialize(targetPluginPath, masters);

            if (selectionWindow.ShowDialog() == true)
            {
                selectedMasters = selectionWindow.SelectedMasters;
            }
        });

        if (selectedMasters == null || !selectedMasters.Any())
        {
            AppendLog("Master analysis cancelled - no masters selected.");
            return;
        }

        AppendLog($"Analyzing {selectedMasters.Count} selected master(s)...", forceLog: true);

        // Step 4: Run the analysis
        MasterAnalysisResult? result = null;

        try
        {

            // Run analysis on a background thread
            result = await Task.Run(() =>
                _masterAnalyzer.AnalyzeMasterReferences(
                    targetPluginPath,
                    selectedMasters,
                    IsVerboseModeEnabled));
        }
        catch (OperationCanceledException)
        {
            AppendLog("Master analysis was cancelled.");
            ResetProgress();
            return;
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR during master analysis: {ex.Message}", true);
            ResetProgress();
            return;
        }

        ResetProgress();

        if (result == null)
        {
            AppendLog("ERROR: Analysis returned no results.", true);
            return;
        }

        // Step 5: Display results
        if (!string.IsNullOrEmpty(result.ErrorMessage))
        {
            AppendLog($"ERROR during master analysis: {result.ErrorMessage}", true);
            Application.Current?.Dispatcher.Invoke(() =>
                ScrollableMessageBox.ShowWarning(result.ErrorMessage, "Master Analysis"));
            return;
        }

        // Log summary to the Run view log
        int totalReferences = result.ReferencesByMaster.Values.Sum(list => list.Count);
        AppendLog(
            $"Analysis complete. Found {totalReferences} total reference(s) across {selectedMasters.Count} master(s).",
            forceLog: true);

        // Show detailed results in a sortable/filterable table (matching the Validate Output and
        // pre-run invalid-selections windows); the classic indented text report stays available
        // behind the window's Copy Text button.
        string report = _masterAnalyzer.FormatAnalysisReport(result);
        Application.Current?.Dispatcher.Invoke(() =>
        {
            var resultsVm = new VM_MasterAnalysisResultsWindow(result, report);
            var resultsWindow = new Views.MasterAnalysisResultsWindow { DataContext = resultsVm };
            resultsWindow.Closed += (_, _) => resultsVm.Dispose(); // modeless: dispose VM subscriptions on close
            var mainWindow = Application.Current?.MainWindow;
            if (mainWindow != null && mainWindow != resultsWindow)
            {
                resultsWindow.Owner = mainWindow;
            }
            resultsWindow.Show();
        });
    }

    private void ResetProgress()
    {
        ProgressValue = 0;
        CurrentProgressMessage = string.Empty;
        ValidationStartTime = null;
        PatchingStartTime = null;
    }

    private void UpdateProgress(int current, int total, string message)
    {
        RxApp.MainThreadScheduler.Schedule(() =>
        {
            if (total > 0)
            {
                ProgressValue = (double)current / total * 100.0;
                CurrentProgressMessage = $"[{current}/{total}] {message}";
            }
            else
            {
                ProgressValue = 0;
                CurrentProgressMessage = message;
            }
        });
    }

    private async Task GenerateEnvironmentReportAsync()
    {
        AppendLog("Program Version: " + App.ProgramVersion, forceLog: true);
        AppendLog("===Game Environment===", forceLog: true);
        AppendLog("Game Type: " + _environmentStateProvider.SkyrimVersion, forceLog: true);
        AppendLog("Game Directory: " + _environmentStateProvider.DataFolderPath, forceLog: true);
        AppendLog("Creation Club Path: " + _environmentStateProvider.CreationClubListingsFilePath, forceLog: true);
        AppendLog(
            "Core Plugins:" + Environment.NewLine + string.Join(Environment.NewLine,
                _environmentStateProvider.BaseGamePlugins.Select(x => "\t" + x.ToString())), forceLog: true);
        AppendLog(
            "CC Plugins:" + Environment.NewLine + string.Join(Environment.NewLine,
                _environmentStateProvider.CreationClubPlugins.Select(x => "\t" + x.ToString())), forceLog: true);
        AppendLog(
            "Load Order:" + Environment.NewLine + string.Join(Environment.NewLine,
                _environmentStateProvider.LoadOrder.Select(x =>
                    "\t" + (x.Value.Enabled ? "*" : "-") + x.Key.ToString())), forceLog: true);
        AppendLog("Environment Status: " + _environmentStateProvider.Status, forceLog: true);
        AppendLog(Environment.NewLine, forceLog: true);
        AppendLog("===Program Variables===", forceLog: true);
        AppendLog(_vmSettings.GetStatusReport(), forceLog: true);
        AppendLog(_lazyVmMods.Value.GetStatusReport(), forceLog: true);
        AppendLog(Environment.NewLine, forceLog: true);
        AppendLog("Plugin Provider: " + _pluginProvider.GetStatusReport(), forceLog: true);
        AppendLog("Record Handler: " + _recordHandler.GetStatusReport(), forceLog: true);
        AppendLog("BSA Handler: " + _bsaHandler.GetStatusReport(), forceLog: true);
    }

    // Add Dispose method if not present
    public void Dispose()
    {
        _disposables.Dispose();
    }

    /// <summary>
    /// Appends a log line in a way that keeps the UI thread responsive **and** scales well
    /// with large logs.
    ///
    /// * **Thread-safety / UI affinity** – <see cref="LogLines"/> is an
    ///   <see cref="ObservableCollection{T}"/> and so may only be mutated on the UI thread.
    ///   Rather than touch it here, the method pushes the message onto
    ///   <c>_logMessageSubject</c>; the constructor's subscription batches 250 ms of messages,
    ///   hops to <see cref="RxApp.MainThreadScheduler"/> and appends them there. Callers may
    ///   therefore invoke <c>AppendLog</c> freely from background threads.
    ///
    /// * **Low allocation pressure** – Each message becomes one entry per physical line and
    ///   nothing else is rebuilt, so the log costs O(<i>n</i>) overall instead of the
    ///   O(<i>n</i><sup>2</sup>) of republishing the entire log text on every batch.
    ///
    /// The optional flags allow you to suppress routine messages unless verbose mode is
    /// enabled, while still forcing important or error messages to appear.
    /// </summary>
    /// <param name="message">Text to write to the log.</param>
    /// <param name="isError">
    /// Marks the entry as an error so it bypasses verbose filtering. It also seeds the entry's
    /// severity, but only as a fallback: a line that carries its own marker (<c>"WARNING: "</c>,
    /// <c>"ERROR: "</c>, …) is coloured by that marker instead, because many callers pass
    /// warnings through this flag to get them past the verbose gate. See
    /// <see cref="RunLogClassifier"/>.
    /// </param>
    /// <param name="forceLog">
    /// When <c>true</c>, the entry is logged even if verbose mode is off and
    /// <paramref name="isError"/> is <c>false</c>.
    /// </param>
    public void AppendLog(string message, bool isError = false, bool forceLog = false)
    {
        if (!IsVerboseModeEnabled && !isError && !forceLog) return;

        // Instead of scheduling directly on the UI thread,
        // push the message to the subject, which will handle batching and updating.
        _logMessageSubject.OnNext(
            new RunLogEntry(message, isError ? RunLogSeverity.Error : RunLogSeverity.Info));
    }

    public void ResetLog()
    {
        // Called from the patcher on a background thread; an ObservableCollection may only be
        // mutated on the UI thread, so marshal rather than clearing in place.
        RxApp.MainThreadScheduler.Schedule(() => LogLines.Clear());
    }
}