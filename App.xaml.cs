// App.xaml.cs
using Autofac;
using SkyRender;
using SkyRender.Character;
using SkyRender.Offscreen;
using SkyRender.Character.Offscreen;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost.Adapters;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Views;
using NPC_Plugin_Chooser_2.View_Models;
using ReactiveUI;
using ReactiveUI.Builder;
using System.Reactive.Concurrency;
using Splat;
using Splat.Autofac;
using System.IO;
using System.Reflection;
using System.Windows;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using System.Collections.Generic;
using System;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using Autofac.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using System.Threading.Tasks;
using NPC_Plugin_Chooser_2.Themes;
using IContainer = Autofac.IContainer; // Added for Task

namespace NPC_Plugin_Chooser_2
{
    public partial class App : Application
    {
        private SplashScreenWindow _splashScreenWindow;
        private IContainer _container;

        // Set by the RenderHarness.json developer flow (see RenderHarnessRunner):
        // when true, OnStartup shuts the app down after core initialization
        // instead of opening the main window.
        private bool _renderHarnessExitRequested;
        public const string ProgramVersion = "2.2.9"; // Central version definition

        // App constructor should be minimal
        public App()
        {
            // InitializeComponent(); // Usually called by App.g.cs
        }

        protected override async void OnStartup(StartupEventArgs e)
        {
            // Log any otherwise-silent startup crash to CrashLog.txt next to the exe. Essential for
            // diagnosing launches under a mod manager (MO2), where the app runs inside a VFS and a
            // pre-UI crash leaves no window and no output.
            AppDomain.CurrentDomain.UnhandledException += (_, ev) => LogCrash("AppDomain.UnhandledException", ev.ExceptionObject as Exception);
            this.DispatcherUnhandledException += (_, ev) => LogCrash("DispatcherUnhandledException", ev.Exception);
            // After the logger, so a recovered 3D-viewport failure is still in CrashLog.txt.
            this.DispatcherUnhandledException += (_, ev) => GlViewportFailsafe.OnDispatcherUnhandledException(
                () => _container?.Resolve<VM_Settings>(), ev);

            // Check for file-based startup logging trigger before anything else
            StartupLogger.InitializeFromFileTrigger();
            StartupLogger.Log("Application starting");

            // Opt-in BSA-contents diagnostic. Off by default — drop a file
            // named LogBsaDiag.txt next to the exe to re-enable for a repro.
            // Must run before any code that calls into BsaHandler / the BSA
            // adapter, since each call site checks IsEnabled and skips
            // expensive trace-string formatting when off.
            BsaContentsDiag.InitializeFromFileTrigger();

            // Opt-in asset-provenance report (AssetProvenance.csv: why each output asset was
            // copied + which NPCs/mods/records pulled it in). Primary control is the "Log Asset
            // Provenance" checkbox in Settings > Logging, applied from settings below once they
            // load. This file-trigger is a dev fallback that force-enables it without the UI.
            // Off means every call site is a cheap IsEnabled check.
            AssetProvenanceDiag.InitializeFromFileTrigger();
            FaceGenLadderDiag.InitializeFromFileTrigger();

            // Opt-in record-provenance report (RecordProvenance.csv: every non-NPC record merged
            // into the output plugin + the reference chain that pulled it in). Primary control is
            // the "Log Record Provenance" checkbox in Settings > Logging, applied from settings
            // below once they load; the file-trigger is a dev fallback.
            RecordProvenanceDiag.InitializeFromFileTrigger();

            // Opt-in per-NPC memory sampler. Off by default — drop a file named
            // LogMemory.txt next to the exe to record managed-heap / working-set
            // bytes to MemoryLog.html on each NPC switch (for diagnosing long-session
            // RAM growth). Off means the per-switch hook is a cheap IsEnabled check.
            MemoryLogger.InitializeFromFileTrigger();

            ApplyDdsUploadPolicyFromFileTrigger();

            using (ContextualPerformanceTracer.Trace("App.OnStartup"))
            {
                base.OnStartup(e);

                // ReactiveUI 20+ no longer auto-registers its WPF platform services on assembly
                // load — they must be set up via the RxAppBuilder before the first IViewFor is
                // created. The splash screen below is a ReactiveUI view (its ctor calls
                // WhenActivated, which needs IActivationForViewFetcher) and is shown before the
                // Autofac-backed resolver exists, so initialize the WPF services into the default
                // Splat locator here first. InitializeCoreApplicationAsync re-runs the builder
                // against the Autofac resolver for the rest of the app; registration is per-resolver
                // and idempotent, so doing both is safe. (The main-thread scheduler is force-set
                // after InitializeCoreApplicationAsync below — WithWpf()'s scheduler doesn't stick.)
                RxAppBuilder.CreateReactiveUIBuilder()
                    .WithWpf()
                    .BuildApp();

                StartupLogger.Log("Showing splash screen");
                var splashVM = VM_SplashScreen.InitializeAndShow(App.ProgramVersion, keepTopMost: false);
                splashVM.UpdateProgress(0, L.T("App.Startup.Initializing"));

                try
                {
                    _container = await InitializeCoreApplicationAsync(splashVM);
                    this.Exit += OnApplicationExit;
                }
                catch (UpdateHandler.SettingsBackupException ex)
                {
                    // Stop before creating a settings VM or registering the exit save.
                    StartupLogger.Log(ex.Message, "ERROR");
                    ScrollableMessageBox.ShowError(
                        L.F("Settings.Load.UpdateBackupFailed.Message", ex.Folder, ex.InnerException?.Message),
                        L.T("Settings.Backup.BackupFailed.Title"));
                    Shutdown(1);
                    return;
                }
                catch (Exception ex)
                {
                    StartupLogger.Log($"Fatal error during startup: {ex.Message}", "ERROR");
                    splashVM?.ShowMessagesOnClose(L.T("App.Startup.Error") + Environment.NewLine + Environment.NewLine + ExceptionLogger.GetExceptionStack(ex));
                }

                // A completed render-harness run (RenderHarness.json) exits
                // instead of opening the main window; OnApplicationExit still
                // runs (settings save, renderer + container disposal).
                if (_renderHarnessExitRequested)
                {
                    await splashVM.CloseSplashScreenAsync();
                    Shutdown();
                    return;
                }

                splashVM.UpdateProgress(95, L.T("App.Startup.LoadingMainWindow"));

                Window mainWindow = null;

                try
                {
                    var mainWindowView = Locator.Current.GetService<IViewFor<VM_MainWindow>>();
                    if (mainWindowView is MainWindow typedMainWindow)
                    {
                        mainWindow = typedMainWindow;
                    }
                    else if (mainWindowView is Window genericWindow)
                    {
                        genericWindow.Show();
                        splashVM.UpdateProgress(100, L.T("App.Startup.Loaded"));
                        await Task.Delay(200);
                        await splashVM.CloseSplashScreenAsync();
                        return; // Skip further logic since it's not the real MainWindow
                    }
                }
                catch (Exception ex)
                {
                    splashVM.UpdateProgress(96, L.F("App.Startup.MainWindowError", ex.Message.Split('\n')[0]));
                    System.Diagnostics.Debug.WriteLine($"Error resolving MainWindow: {ex}");
                }

                if (mainWindow == null)
                {
                    mainWindow = new MainWindow(); // Fallback
                }

                mainWindow.Show();

                // Attempt to get ViewModel from DataContext or container
                var mainWindowViewModel =
                    mainWindow.DataContext as VM_MainWindow ??
                    (mainWindow as MainWindow)?.ViewModel ??
                    Locator.Current.GetService<VM_MainWindow>();

                StartupLogger.Log("Initializing application state");
                using (ContextualPerformanceTracer.Trace("App.OnStartup.InitializeApplicationState"))
                {
                    mainWindowViewModel?.InitializeApplicationState(isStartup: true);
                }

                splashVM.UpdateProgress(100, L.T("App.Startup.Loaded"));

                // If mods folder is blank (e.g. first launch), defer log completion so that
                // initialization after the user selects a mods folder is also captured.
                var settingsModel = _container?.Resolve<Settings>();
                if (StartupLogger.IsEnabled && string.IsNullOrEmpty(settingsModel?.ModsFolder))
                {
                    StartupLogger.DeferCompletion();
                }
                else
                {
                    StartupLogger.Complete();
                }

                await Task.Delay(250);
                await splashVM.CloseSplashScreenAsync();

                // The wizard's Install Location page covers the install-location warning.
                if (!await OfferSetupWizardIfFreshInstallAsync(mainWindow))
                {
                    WarnIfInstalledInsideGameOrModsFolder(settingsModel);
                }

                OfferOverrideHandlingAfterStartup();
            }
        }

        /// <summary>
        /// On a launch with no Settings.json, offers the setup wizard, manual setup, or importing an
        /// existing settings file. Returns true when the wizard ran.
        /// </summary>
        private async Task<bool> OfferSetupWizardIfFreshInstallAsync(Window mainWindow)
        {
            if (!VM_Settings.IsFreshInstall || _container == null) return false;
            try
            {
                var welcome = new WelcomeWindow { Owner = mainWindow };
                welcome.ShowDialog();
                StartupLogger.Log($"Welcome dialog choice: {welcome.Choice}");

                var settingsViewModel = _container.Resolve<VM_Settings>();
                switch (welcome.Choice)
                {
                    case WelcomeChoice.Wizard:
                        await settingsViewModel.ShowSetupWizardAsync();
                        return true;
                    case WelcomeChoice.ImportSettings:
                        settingsViewModel.RestoreSettingsCommand.Execute().Subscribe();
                        return false;
                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                StartupLogger.Log("Setup wizard offer failed: " + ex.Message, "WARN");
                ScrollableMessageBox.ShowError(L.T("App.SetupWizardFailed.Message") + "\n" + ExceptionLogger.GetExceptionStack(ex),
                    L.T("App.SetupWizardFailed.Title"));
                return false;
            }
        }

        /// <summary>The startup run of the override-need prompt (<see cref="VM_Mods.OfferOverrideHandlingForNewFindings"/>):
        /// after the splash and the install checks, once per launch.</summary>
        private void OfferOverrideHandlingAfterStartup()
        {
            try
            {
                _container?.Resolve<VM_Mods>().OfferOverrideHandlingForNewFindings();
            }
            catch (Exception ex)
            {
                StartupLogger.Log("Override-need prompt failed: " + ex.Message, "WARN");
            }
        }

        /// <summary>See <see cref="InstallLocationCheck"/>: Settings.json collides with other tools'
        /// files when N.P.C.2 runs from the (virtual) Data folder, e.g. installed as an MO2 mod.</summary>
        private void WarnIfInstalledInsideGameOrModsFolder(Settings? settingsModel)
        {
            try
            {
                string? dataFolder = _container?.Resolve<EnvironmentStateProvider>()?.DataFolderPath.ToString();
                if (string.IsNullOrWhiteSpace(dataFolder)) dataFolder = settingsModel?.SkyrimGamePath;
                string? warning = InstallLocationCheck.GetWarning(AppContext.BaseDirectory, dataFolder,
                    settingsModel?.ModsFolder);
                if (warning == null) return;
                StartupLogger.Log("Install location warning: " + warning.Split('\n')[0], "WARN");
                ScrollableMessageBox.ShowWarning(warning, L.T("App.InstallLocation.Title"));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Install location check failed: {ex}");
            }
        }


        private async Task<IContainer> InitializeCoreApplicationAsync(VM_SplashScreen splashVM)
        {
            splashVM.UpdateProgress(5, L.T("App.Startup.ConfiguringTypeDescriptors"));
            TypeDescriptor.AddAttributes(typeof(FormKey), new TypeConverterAttribute(typeof(FormKeyTypeConverter)));

            splashVM.UpdateProgress(10, L.T("App.Startup.SettingUpHttp"));
            var services = new ServiceCollection();
            services.AddHttpClient();
            
            var builder = new ContainerBuilder();
            builder.Populate(services);

            StartupLogger.LogPhase("Loading Settings");
            splashVM.UpdateProgress(15, L.T("App.Startup.LoadingSettings"));
            StartupLogger.Log("Loading settings from disk");
            var settingsModel = VM_Settings.LoadSettings(); // Use the static method from your Settings model
            // Render-harness runs must own every render in the process: the NPC bar
            // restores the last-selected NPC during startup and its tiles would kick
            // off autogen renders that race the harness's measured bursts (and append
            // foreign rows to RenderTimings.csv). Disabling the fallback here — before
            // any VM exists — suppresses that kick; the tiles still display existing
            // images. RenderHarnessRunner restores the flag before the exit-time
            // settings save so the user's persisted value is untouched.
            if (RenderHarnessRunner.ConfigExists)
            {
                RenderHarnessRunner.SuppressedUsePortraitCreatorFallback = settingsModel.UsePortraitCreatorFallback;
                settingsModel.UsePortraitCreatorFallback = false;
                StartupLogger.Log("RenderHarness.json detected — startup mugshot auto-generation suppressed for the harness run");
            }
            // Enable startup logging from settings if not already enabled by file trigger
            StartupLogger.InitializeFromSettings(settingsModel.LogStartup);
            // Apply the persisted "Log Asset Provenance" setting (the file trigger, if present, keeps it on).
            AssetProvenanceDiag.SetEnabled(settingsModel.LogAssetProvenance);
            // Likewise for "Log Record Provenance".
            RecordProvenanceDiag.SetEnabled(settingsModel.LogRecordProvenance);
            StartupLogger.Log("Settings loaded successfully");
            // Interface language: before any view is built, since XAML text is looked up once
            // when each element loads.
            L.Load(Localization.InterfaceLanguages.CodeFor(settingsModel.InterfaceLanguage));
            StartupLogger.Log($"Interface language: {L.CurrentCode}" + (L.LoadError != null ? $" (load error: {L.LoadError})" : ""));
            Localization.InterfaceDirection.Apply(Localization.InterfaceLanguages.ByCode(L.CurrentCode)?.RightToLeft == true);
            // Apply theme: prefer saved ThemeName, fall back to IsDarkMode for backward compat
            if (!string.IsNullOrEmpty(settingsModel.ThemeName))
                ThemeManager.ApplyTheme(settingsModel.ThemeName);
            else
                ThemeManager.ApplyTheme(settingsModel.IsDarkMode);
            // Run the update handler to migrate settings before they are used by the application.
            splashVM.UpdateProgress(16, L.T("App.Startup.CheckingSettingUpdates"));
            StartupLogger.Log("Running update handler");
            var updateHandler = new UpdateHandler(settingsModel);
            await updateHandler.InitialCheckForUpdatesAndPatch(splashVM);
            // Before the container builds CharacterPreviewCache, which reads the DDS policy once.
            TextureUploadPolicy.Apply(settingsModel.InternalMugshot.UseCompressedTextures);
            StartupLogger.Log($"DDS upload policy: {TextureUploadPolicy.StampValue}");
            builder.RegisterInstance(settingsModel).AsSelf().SingleInstance();

            StartupLogger.LogPhase("Dependency Injection Setup");
            splashVM.UpdateProgress(20, L.T("App.Startup.RegisteringCoreComponents"));
            StartupLogger.Log("Registering core components");
            builder.RegisterType<EnvironmentStateProvider>().AsSelf().SingleInstance();
            builder.RegisterType<Auxilliary>().AsSelf().SingleInstance();
            builder.RegisterType<Patcher>().AsSelf().SingleInstance();
            builder.RegisterType<SplitOutputRunner>().AsSelf().SingleInstance();
            builder.RegisterType<Validator>().AsSelf().SingleInstance();
            builder.RegisterType<AssetHandler>().AsSelf().SingleInstance();
            builder.RegisterType<BsaHandler>().AsSelf().SingleInstance();
            builder.RegisterType<DataFolderAssetAttributor>().AsSelf().SingleInstance();
            builder.RegisterType<RecordHandler>().AsSelf().SingleInstance();
            builder.RegisterType<RecordDeltaPatcher>().AsSelf().SingleInstance();
            builder.RegisterType<WigForwarder>().AsSelf().SingleInstance();
            builder.RegisterType<WigHeadgearChoiceCoordinator>().AsSelf().SingleInstance();
            builder.RegisterType<HeadPartWigConverter>().AsSelf().SingleInstance();
            builder.RegisterType<RaceMenuDetector>().AsSelf().SingleInstance();
            builder.RegisterType<NpcConsistencyProvider>().AsSelf().SingleInstance();
            builder.RegisterType<NpcDescriptionProvider>().AsSelf().SingleInstance();
            builder.RegisterType<NpcFactsIndex>().AsSelf().SingleInstance();
            builder.RegisterType<NpcFilterStore>().AsSelf().SingleInstance();
            builder.RegisterType<PluginProvider>().AsSelf().SingleInstance();
            builder.RegisterType<SurrogateNpcRegistry>().AsSelf().SingleInstance();
            builder.RegisterType<SkyPatcherInterface>().AsSelf().SingleInstance();
            builder.RegisterType<RecastInterface>().AsSelf().SingleInstance();
            builder.RegisterType<OutputValidator>().AsSelf().SingleInstance();
            builder.RegisterType<NpcIssueReport>().AsSelf().SingleInstance();
            builder.RegisterType<EasyNpcTranslator>().AsSelf().SingleInstance();
            builder.RegisterType<FaceFinderClient>().AsSelf().SingleInstance();
            builder.RegisterType<PortraitCreator>().AsSelf().SingleInstance();
            builder.RegisterType<MasterAnalyzer>().AsSelf().SingleInstance();

            // CharacterViewer.Rendering host adapters — bind NPC2's concrete services
            // behind the renderer's interfaces so the renderer never sees Mutagen
            // or NPC2-specific types directly.
            builder.RegisterType<NpcChooserViewerLoggerAdapter>().As<IRenderLogger>().SingleInstance();
            builder.RegisterType<NpcChooserSettingsAdapter>().AsSelf().As<ICharacterViewerSettings>().SingleInstance();
            builder.RegisterType<NpcChooserDataFolderAdapter>().As<IDataFolderProvider>().SingleInstance();
            // AsSelf too: BatchMugshotGenerator needs the concrete adapter for
            // RefreshArchivesForMod (mid-session BSA re-index on a forced
            // re-render), which is NPC2-side and deliberately not on the
            // renderer's IBsaArchiveProvider interface. Same SingleInstance,
            // so both resolutions hand back the one latched adapter.
            builder.RegisterType<NpcChooserBsaProviderAdapter>()
                .AsSelf().As<IBsaArchiveProvider>().SingleInstance();
            builder.RegisterType<NpcChooserNpcMeshDataSourceAdapter>().As<INpcMeshDataSource>().SingleInstance();
            builder.RegisterType<WpfDispatcherMarshaller>().As<IRenderThreadMarshaller>().SingleInstance();

            // CharacterViewer.Rendering leaf services.
            builder.RegisterType<NpcMeshResolver>().AsSelf().SingleInstance();
            builder.RegisterType<RenderLogGate>().AsSelf().SingleInstance();
            builder.RegisterType<RenderLogCapture>().AsSelf().SingleInstance();
            // Lambda rather than RegisterType: the BSA serving mode is an init
            // property, chosen at startup by BsaAssetMode (setting, or env var /
            // file trigger overriding it).
            builder.Register(c =>
                {
                    var mode = BsaAssetMode.Read(c.Resolve<Settings>().InternalMugshot);
                    StartupLogger.Log($"BSA asset mode: {(mode.ExtractToDisk ? "extract" : "memory")} " +
                                      $"budget={(mode.BudgetBytes is { } b ? $"{b / (1024 * 1024)}MB" : "default")} (from {mode.Source})");
                    var dataFolder = c.Resolve<IDataFolderProvider>();
                    var bsaProvider = c.Resolve<IBsaArchiveProvider>();
                    var logGate = c.Resolve<RenderLogGate>();
                    var logger = c.Resolve<IRenderLogger>();
                    return mode.BudgetBytes is { } budget
                        ? new GameAssetResolver(dataFolder, bsaProvider, logGate, logger)
                            { ExtractBsaAssetsToDisk = mode.ExtractToDisk, InMemoryAssetBudgetBytes = budget }
                        : new GameAssetResolver(dataFolder, bsaProvider, logGate, logger)
                            { ExtractBsaAssetsToDisk = mode.ExtractToDisk };
                })
                .AsSelf().SingleInstance();
            builder.RegisterType<CharacterPreviewCache>().AsSelf().SingleInstance();
            // Transient, one per preview window or live tile. ExternallyOwned: VM_InternalMugshotPreview
            // disposes its viewer. Without that the root scope keeps every viewer, and through it the
            // preview and its tile, until exit.
            builder.RegisterType<VM_CharacterViewer>().AsSelf().ExternallyOwned();

            builder.RegisterType<InternalMugshotGenerator>().AsSelf().SingleInstance();
            builder.RegisterType<BatchMugshotGenerator>().AsSelf().SingleInstance();
            builder.RegisterType<NpcMugshotPrewarmer>().AsSelf().SingleInstance();
            builder.RegisterType<MugshotStalenessChecker>().AsSelf().SingleInstance();
            // Effective-outfit simulation (patch-mode plugin level + SkyPatcher/
            // SPID runtime layers) for the character previews and mugshot
            // staleness. Caches parsed distributor configs; self-invalidates on
            // LinkCache identity changes and config-file mtime drift.
            builder.RegisterType<BackEnd.OutfitDistribution.OutfitDisplayResolver>().AsSelf().SingleInstance();
            builder.RegisterType<BackEnd.OutfitDistribution.ForwardedOutfitDistributor>().AsSelf().SingleInstance();
            builder.RegisterType<GeneratedMugshotTracker>().AsSelf().SingleInstance();
            builder.RegisterType<FaceFinderCacheTracker>().AsSelf().SingleInstance();
            builder.RegisterType<MeshSurveyRunner>().AsSelf().SingleInstance();
            builder.RegisterType<FaceGenAnalysisCache>().AsSelf().SingleInstance();
            builder.RegisterType<FaceGenConsistencyAnalyzer>().AsSelf().SingleInstance();
            builder.RegisterType<ModIssuesCache>().AsSelf().SingleInstance();
            builder.RegisterType<ModIssueScanner>().AsSelf().SingleInstance();

            // Offscreen renderer is a managed singleton — its GameWindow + FBO
            // are amortized across many mugshot renders. The factory must be
            // called from the WPF UI thread (GLFW init constraint); see the
            // eager resolution below in InitializeCoreApplicationAsync.
            builder.Register(c => NpcOffscreenRendererFactory.Create(
                    c.Resolve<CharacterPreviewCache>(),
                    c.Resolve<GameAssetResolver>(),
                    c.Resolve<ICharacterViewerSettings>(),
                    c.Resolve<RenderLogGate>(),
                    c.Resolve<IRenderLogger>()))
                .As<IOffscreenRenderer>()
                .SingleInstance();

            splashVM.UpdateProgress(30, L.T("App.Startup.RegisteringViewModels"));
            builder.RegisterType<VM_NavigationHistory>().AsSelf().SingleInstance();
            builder.RegisterType<VM_MainWindow>().AsSelf().SingleInstance();
            builder.RegisterType<VM_NpcSelectionBar>().AsSelf().SingleInstance();
            builder.RegisterType<VM_Settings>().AsSelf().SingleInstance(); 
            builder.RegisterType<VM_Run>().AsSelf().SingleInstance();
            builder.RegisterType<VM_Validate>().AsSelf().SingleInstance();
            builder.RegisterType<VM_Mods>().AsSelf().SingleInstance();
            builder.RegisterType<VM_ModIssues>().AsSelf().SingleInstance();
            builder.RegisterType<VM_Summary>().AsSelf().SingleInstance();
            // The disposable per-item view models below are ExternallyOwned: whoever creates one disposes it.
            // Without that, the root scope tracks every instance until exit, so each mugshot tile ever shown
            // stayed alive together with its decoded image.
            builder.RegisterType<VM_FavoriteFaces>().AsSelf().ExternallyOwned();
            builder.RegisterType<VM_FullScreenImage>().AsSelf();
            builder.RegisterType<VM_ModsMenuMugshot>().AsSelf().ExternallyOwned();
            builder.RegisterType<VM_NpcsMenuMugshot>().AsSelf().ExternallyOwned();
            builder.RegisterType<VM_SummaryMugshot >().AsSelf().ExternallyOwned();
            builder.RegisterType<VM_MultiImageDisplay>().AsSelf().ExternallyOwned();
            builder.RegisterType<VM_ModSetting>().AsSelf();
            builder.RegisterType<VM_ModFaceFinderLinker>().AsSelf();
            builder.RegisterType<VM_InternalMugshotPreview>().AsSelf().ExternallyOwned();
            builder.RegisterType<VM_FullScreen3DPreview>().AsSelf();
            builder.RegisterType<ImagePacker>().AsSelf().SingleInstance();
            
            builder.RegisterType<EventLogger>().AsSelf().SingleInstance();

            splashVM.UpdateProgress(40, L.T("App.Startup.RegisteringViews"));
            builder.RegisterType<MainWindow>().As<IViewFor<VM_MainWindow>>();
            builder.RegisterType<NpcsView>().As<IViewFor<VM_NpcSelectionBar>>();
            builder.RegisterType<SettingsView>().As<IViewFor<VM_Settings>>();
            builder.RegisterType<RunView>().As<IViewFor<VM_Run>>();
            builder.RegisterType<ValidateView>().As<IViewFor<VM_Validate>>();
            builder.RegisterType<SummaryView>().As<IViewFor<VM_Summary>>();
            builder.RegisterType<ModsView>().As<IViewFor<VM_Mods>>();
            builder.RegisterType<ModIssuesView>().As<IViewFor<VM_ModIssues>>();
            builder.RegisterType<FullScreenImageView>().As<IViewFor<VM_FullScreenImage>>();
            builder.RegisterType<FullScreen3DPreviewView>().As<IViewFor<VM_FullScreen3DPreview>>();
            builder.RegisterType<MultiImageDisplayView>().As<IViewFor<VM_MultiImageDisplay>>();


            splashVM.UpdateProgress(50, L.T("App.Startup.InitializingReactiveUI"));
            var autofacResolver = builder.UseAutofacDependencyResolver();
            builder.RegisterInstance(autofacResolver);
            Locator.SetLocator(autofacResolver);
            Locator.CurrentMutable.InitializeSplat();
            // ReactiveUI 20+ removed Locator.CurrentMutable.InitializeReactiveUI(); platform
            // services are now registered through the RxAppBuilder fluent API. WithWpf() wires up
            // the WPF DispatcherScheduler (RxSchedulers.MainThreadScheduler) plus the WPF binding
            // converters and platform services. Views remain registered manually below, so we omit
            // WithViewsFromAssembly() to preserve the existing registration behaviour.
            autofacResolver.CreateReactiveUIBuilder()
                .WithWpf()
                .BuildApp();

            splashVM.UpdateProgress(55, L.T("App.Startup.RegisteringViewFactories"));
            Locator.CurrentMutable.Register(() => new MainWindow(), typeof(IViewFor<VM_MainWindow>));
            Locator.CurrentMutable.Register(() => new NpcsView(), typeof(IViewFor<VM_NpcSelectionBar>));
            Locator.CurrentMutable.Register(() => new SettingsView(), typeof(IViewFor<VM_Settings>));
            Locator.CurrentMutable.Register(() => new RunView(), typeof(IViewFor<VM_Run>));
            Locator.CurrentMutable.Register(() => new ValidateView(), typeof(IViewFor<VM_Validate>));
            Locator.CurrentMutable.Register(() => new SummaryView(), typeof(IViewFor<VM_Summary>));
            Locator.CurrentMutable.Register(() => new ModsView(), typeof(IViewFor<VM_Mods>));
            Locator.CurrentMutable.Register(() => new ModIssuesView(), typeof(IViewFor<VM_ModIssues>));
            Locator.CurrentMutable.Register(() => new FullScreenImageView(), typeof(IViewFor<VM_FullScreenImage>));
            Locator.CurrentMutable.Register(() => new FullScreen3DPreviewView(), typeof(IViewFor<VM_FullScreen3DPreview>));
            Locator.CurrentMutable.Register(() => new MultiImageDisplayView(), typeof(IViewFor<VM_MultiImageDisplay>));

            splashVM.UpdateProgress(60, L.T("App.Startup.BuildingContainer"));
            StartupLogger.Log("Building DI container");
            var container = builder.Build();
            autofacResolver.SetLifetimeScope(container);

            // CRITICAL — must run BEFORE any ViewModel / ReactiveCommand is resolved below.
            // ReactiveCommand captures RxSchedulers.MainThreadScheduler at CREATION time and uses it to
            // marshal its CanExecute/output notifications forever. The RxAppBuilder leaves
            // MainThreadScheduler as DefaultScheduler (= thread pool; WithWpf()'s WaitForDispatcherScheduler
            // does not stick in this app), so commands created during mod population would raise
            // CanExecute on a background thread — and when a bound Button reads its Command DP it throws a
            // cross-thread WPF InvalidOperationException. Force the real UI dispatcher here (the
            // Application dispatcher is resolvable from any thread).
            ReactiveUI.RxSchedulers.MainThreadScheduler = new DispatcherScheduler(Application.Current.Dispatcher);

            // WigForwarder wires OutfitDisplayResolver's wig-and-headgear probe in its constructor
            // (it depends on the resolver, so the resolver cannot take it). Built here, before any
            // preview or mugshot stamp asks the resolver for a per-NPC wig mode.
            container.Resolve<WigForwarder>();

            StartupLogger.LogPhase("Application Initialization");
            splashVM.UpdateProgress(65, L.T("App.Startup.InitializingServices"));
            VM_Settings? settingsViewModel;
            StartupLogger.Log("Resolving VM_Settings");
            using (ContextualPerformanceTracer.Trace("InitializeCoreApplicationAsync.ResolveSettingsVM"))
            {
                settingsViewModel = container.Resolve<VM_Settings>();
            }

            StartupLogger.Log("Starting VM_Settings.InitializeAsync");
            await settingsViewModel.InitializeAsync(splashVM); // Pass splashVM implicitly if injected, or explicitly if needed
            StartupLogger.Log("VM_Settings.InitializeAsync complete");

            // Sync VM_Mods.AllModSettings into Settings.ModSettings so downstream
            // services that iterate the model (the BSA pre-warm below, the
            // Patcher's PreInitializationLogicAsync, etc.) see the data
            // PopulateModSettingsAsync just discovered. On a fresh install with
            // no Settings.json yet, the model otherwise stays empty until the
            // next throttled SaveSettings fires — and the BSA pre-warm runs
            // against zero mods, sets _allOpened=true, and silently locks out
            // every later EnsureAllArchivesOpened call from doing real work.
            try
            {
                container.Resolve<VM_Mods>().SaveModSettingsToModel();
                StartupLogger.Log("VM_Mods → Settings.ModSettings sync complete");
            }
            catch (Exception ex)
            {
                StartupLogger.Log("VM_Mods → Settings.ModSettings sync failed: " + ex.Message, "WARN");
            }

            StartupLogger.Log("Initializing PortraitCreator");
            var portraitCreator = container.Resolve<PortraitCreator>();
            await portraitCreator.InitializeAsync();
            StartupLogger.Log("PortraitCreator initialized");

            // SkyRender bundled-DLL version check. Bump the
            // required version when this build starts depending on an API
            // introduced in a newer release of SkyRender.
            // Policy is documented at the top of SkyRenderInfo.cs:
            // Major = breaking, Minor = additive, Patch = bugfix.
            //
            // 1.1.0 added OffscreenRenderRequest.AdditionalDataFolders +
            // VM_CharacterViewer.AdditionalDataFolders (consumed by both the
            // mugshot generator and the live preview), plus the per-render
            // GL context release that fixes "WGL: Failed to make context
            // current: The requested resource is in use" on parallel renders.
            // 1.2.0 added the strict two-phase scope chain
            // (OffscreenRenderRequest.AdditionalScopes + RenderScope +
            // IBsaArchiveProvider.TryLocateInScopedBsa) so the active mod's
            // BSAs win over vanilla when both ship the same relative path
            // (e.g. mod-overridden FaceGen NIFs).
            // 2.5.19 added the tone-map Exposure multiplier (u_exposure /
            // OffscreenRenderRequest.Exposure). It degrades gracefully on an
            // older renderer (the property is simply absent / defaults), so
            // this stays a soft warning rather than a hard requirement.
            // 2.6.2 added the structured mesh-override warnings
            // (MeshOverrideWarning / OffscreenRenderRequest
            // .MeshOverrideWarningDetailsOut) that the stale-physics-config
            // icon and its staleness exemption are built on — this build
            // compiles against those types, so an older DLL won't load at all;
            // the warning documents the floor for the bundled-DLL swap case.
            // 2.8.0 added engine-order asset resolution
            // (OffscreenRenderRequest.AllowLoadOrderFallback +
            // RenderScope.DeprioritizeBelowDataFolder), which the mugshot
            // generator, 3D previews, and Mod Issues scan all rely on for
            // out-of-scope BSA assets (e.g. hair textures referencing the
            // original hair mod's archive).
            // 3.0.0 split the renderer into SkyRender + SkyRender.Character (renamed
            // namespaces and types, NpcRenderRequest): an older DLL won't load at all.
            // 3.1.0 added IBsaArchiveByteReader (in-memory BSA assets, the
            // NpcChooserBsaProviderAdapter's TryReadBytes) and AssetCache.Resolver.
            // 3.1.1 added OrbitCamera.OnMouseMove(x, y, viewportHeight), the
            // cursor-locked pan both 3D viewports call.
            // 4.1.0 added VM_CharacterViewer.SetWornHairSlotTint (the preview's
            // in-place wig recolor) and tints worn wigs that arrive as armor or
            // headgear overrides (MeshOverride.IsWornHairSlotItem).
            var requiredViewerVersion = new Version(4, 1, 0);
            if (SkyRenderInfo.Version < requiredViewerVersion)
            {
                StartupLogger.Log(
                    $"Bundled SkyRender is v{SkyRenderInfo.Version}; " +
                    $"this build of NPC2 expects v{requiredViewerVersion} or newer. " +
                    "Some Internal-renderer features may be unavailable.",
                    "WARN");
            }

            // GLFW requires the OffscreenRenderer to be constructed on the WPF UI
            // thread. We're already on it here; eagerly resolve so the GameWindow
            // is built now and subsequent background-thread render calls succeed.
            // Per-render context release is handled inside the rendering library
            // (CharacterViewer.Rendering 1.1.0+) so we no longer need to detach
            // here ourselves.
            try
            {
                StartupLogger.Log("Initializing CharacterViewer offscreen renderer");
                container.Resolve<IOffscreenRenderer>();
                StartupLogger.Log("CharacterViewer offscreen renderer initialized");
            }
            catch (Exception ex)
            {
                StartupLogger.Log("OffscreenRenderer initialization failed: " + ex.Message, "WARN");
            }

            // Pre-warm the BSA reader cache on a background thread. The Internal
            // renderer's broadcast-lookup adapter (NpcChooserBsaProviderAdapter)
            // needs every mod's archives indexed; doing this lazily on the first
            // mugshot generation would block the calling thread for several
            // seconds with hundreds of mods. Fire-and-forget here so the work
            // overlaps with the rest of startup.
            try
            {
                var bsaProvider = container.Resolve<IBsaArchiveProvider>();
                _ = Task.Run(() =>
                {
                    try { bsaProvider.EnsureAllArchivesOpened(); }
                    catch (Exception ex)
                    {
                        StartupLogger.Log("Background BSA pre-warm failed: " + ex.Message, "WARN");
                    }

                    // Then the enabled load order's data-folder archives (the
                    // engine-order broadcast tier), so the one-time widen never
                    // stalls the first mugshot render mid-click. Ordered after
                    // the ModSettings walk above: that walk populates the index
                    // entries the widen's already-indexed filter keys on.
                    try
                    {
                        (bsaProvider as BackEnd.CharacterViewerHost.Adapters.NpcChooserBsaProviderAdapter)
                            ?.PrewarmEnabledLoadOrderArchives();
                    }
                    catch (Exception ex)
                    {
                        StartupLogger.Log("Background load-order archive pre-warm failed: " + ex.Message, "WARN");
                    }
                });
            }
            catch (Exception ex)
            {
                StartupLogger.Log("Could not schedule BSA pre-warm: " + ex.Message, "WARN");
            }

            var modsViewModel = container.Resolve<VM_Mods>();
            var npcsViewModel = container.Resolve<VM_NpcSelectionBar>();
            var pluginProvider = container.Resolve<PluginProvider>();
            var aux = container.Resolve<Auxilliary>();
            var environmentProvider = container.Resolve<EnvironmentStateProvider>();
            StartupLogger.Log("Running final update checks");
            await updateHandler.FinalCheckForUpdatesAndPatch(npcsViewModel, modsViewModel, pluginProvider, aux, environmentProvider, splashVM);

            // Developer render harness: RenderHarness.json next to the exe
            // renders the mugshots it lists (per parameter variant) and, by
            // default, requests app exit — see RenderHarnessRunner. Runs after
            // the full startup pipeline so mod settings, environment, and the
            // eagerly-created offscreen renderer are all available.
            if (RenderHarnessRunner.ConfigExists)
            {
                StartupLogger.Log("RenderHarness.json detected — running render harness");
                splashVM.UpdateProgress(90, L.T("App.Startup.RunningRenderHarness"));
                _renderHarnessExitRequested = await RenderHarnessRunner.RunAsync(
                    container.Resolve<Settings>(),
                    container.Resolve<InternalMugshotGenerator>(),
                    container.Resolve<GameAssetResolver>(),
                    container.Resolve<ModIssueScanner>());
                StartupLogger.Log($"Render harness finished (exitRequested={_renderHarnessExitRequested})");
            }

            // Outfit-rendering audit scan: AuditScan.json next to the exe walks
            // every NPC's outfit records + world-model NIFs and writes a CSV of
            // records affected by the audit findings (AUD-1..7). Run through
            // MO2 so it sees the real modlist. See AuditScanRunner and
            // Docs/OutfitRenderingAudit-2026-07.md.
            if (AuditScanRunner.ConfigExists)
            {
                StartupLogger.Log("AuditScan.json detected — running outfit-rendering audit scan");
                splashVM.UpdateProgress(90, L.T("App.Startup.RunningAuditScan"));
                bool auditExitRequested = await AuditScanRunner.RunAsync(container);
                _renderHarnessExitRequested = _renderHarnessExitRequested || auditExitRequested;
                StartupLogger.Log("Audit scan finished");
            }

            // Patch verification harness: PatchVerify.json next to the exe runs a full patch
            // against the live settings into a throwaway output mod, then writes the FaceGen
            // ladder CSV, console spawn bats, and an HTML manifest pairing each NPC with its
            // reference mugshot. Run through MO2 so it sees the real modlist. See
            // PatchVerifyRunner.
            if (PatchVerifyRunner.ConfigExists)
            {
                StartupLogger.Log("PatchVerify.json detected — running patch verification harness");
                splashVM.UpdateProgress(90, L.T("App.Startup.RunningPatchVerification"));
                bool verifyExitRequested = await PatchVerifyRunner.RunAsync(container);
                _renderHarnessExitRequested = _renderHarnessExitRequested || verifyExitRequested;
                StartupLogger.Log("Patch verification finished");
            }

            splashVM.UpdateProgress(90, L.T("App.Startup.CoreInitComplete")); // After heavy lifting in InitializeAsync
            return container;
        }

        /// <summary>
        /// Dev A/B switch for CharacterViewer.Rendering's DDS upload route, overriding the
        /// "Use compressed textures" setting. Drop a <c>DdsMaxFinalMip.txt</c> next to the exe whose
        /// contents are a <c>CVR_DDS_MAX_FINAL_MIP_DIMENSION</c> value (a positive integer,
        /// <c>unlimited</c>, or <c>decoded</c> for a control run); it is set process-scoped so other
        /// hosts are unaffected. Must run before <see cref="TextureUploadPolicy.Apply"/> and the
        /// container's <c>CharacterPreviewCache</c>. An already-set variable wins over the file.
        /// </summary>
        private static void ApplyDdsUploadPolicyFromFileTrigger()
        {
            const string variable = "CVR_DDS_MAX_FINAL_MIP_DIMENSION";
            try
            {
                string triggerPath = Path.Combine(AppContext.BaseDirectory, "DdsMaxFinalMip.txt");
                if (!File.Exists(triggerPath)) return;
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
                {
                    StartupLogger.Log($"DdsMaxFinalMip.txt ignored: {variable} already set to '{Environment.GetEnvironmentVariable(variable)}'");
                    return;
                }
                string value = File.ReadAllText(triggerPath).Trim();
                Environment.SetEnvironmentVariable(variable, value);
                StartupLogger.Log($"DdsMaxFinalMip.txt: {variable}='{value}'");
            }
            catch (Exception ex)
            {
                StartupLogger.Log($"DdsMaxFinalMip.txt could not be applied: {ex.Message}");
            }
        }

        /// <summary>
        /// Last-ditch crash logger: appends an unhandled exception to CrashLog.txt next to the exe so
        /// failures that occur before (or instead of) any UI — notably when launched under a mod
        /// manager's virtual file system — leave a diagnosable trace instead of silently vanishing.
        /// </summary>
        private static void LogCrash(string source, Exception? ex)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(AppContext.BaseDirectory, "CrashLog.txt"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {source}:{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
            }
            catch { /* nothing more we can do */ }
        }

        private void OnApplicationExit(object sender, ExitEventArgs e)
        {
            // Resolve the VM_Settings instance from the container
            var settingsViewModel = _container.Resolve<VM_Settings>();
            settingsViewModel.SaveSettings(); // Call the save method
            
            // Save the Portrait Creator output log
            var portraitCreator = _container.Resolve<PortraitCreator>();
            portraitCreator.SaveOutputLog();
            
            // NEW: Clean up the temporary extraction directory
            try
            {
                string tempPath = portraitCreator.TempExtractionPath;
                if (Directory.Exists(tempPath))
                {
                    Directory.Delete(tempPath, recursive: true);
                }
            }
            catch (Exception ex)
            {
                // Log the error, but don't prevent the app from closing.
                System.Diagnostics.Debug.WriteLine($"Failed to clean up temporary directory: {ex.Message}");
            }

            // Dispose the offscreen renderer's GL context before the container goes away.
            try
            {
                if (_container.TryResolve<IOffscreenRenderer>(out var offscreenRenderer))
                {
                    offscreenRenderer.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to dispose OffscreenRenderer: {ex.Message}");
            }

            // Your existing disposal logic
            var pluginProvider = _container.Resolve<PluginProvider>();
            pluginProvider.Dispose();

            _container.Dispose();
        }
    }
}
