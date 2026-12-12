// View Models/VM_SummaryMugshot.cs
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Windows;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Views;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using Splat;
using System.Net.Http;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.View_Models;

    [DebuggerDisplay("{NpcDisplayName} -> {ModDisplayName}")]
    public partial class VM_SummaryMugshot : ReactiveObject, IHasMugshotImage, IDisposable
    {
        private readonly CompositeDisposable _disposables = new();
        private readonly Lazy<VM_MainWindow> _lazyMainWindowVm;
        private readonly VM_ModSetting? _associatedModSetting;
        private readonly Settings _settings;
        private readonly FaceFinderClient _faceFinderClient;
        private readonly PortraitCreator _portraitCreator;
        private readonly InternalMugshotGenerator _internalMugshotGenerator;
        private readonly MugshotStalenessChecker _stalenessChecker;

        // IHasMugshotImage Implementation
        public string ImagePath { get; set; }
        [Reactive] public double ImageWidth { get; set; }
        [Reactive] public double ImageHeight { get; set; }
        public int OriginalPixelWidth { get; set; }
        public int OriginalPixelHeight { get; set; }
        public double OriginalDipWidth { get; set; }
        public double OriginalDipHeight { get; set; }
        public double OriginalDipDiagonal { get; set; }
        public bool IsVisible { get; set; } = true;
        [Reactive] public ImageSource? MugshotSource { get; set; }
        [Reactive] public bool IsSelected { get; set; } // for use by Favorites menu

        // Display Properties
        public FormKey TargetNpcFormKey { get; }
        public string NpcDisplayName { get; }
        public string ModDisplayName { get; }
        public string SourceNpcDisplayName { get; }
        [Reactive] public bool IsLoading { get; private set; }
        public FormKey SourceNpcFormKey { get; }

        // Decorator Icon Properties
        public bool IsGuestAppearance { get; }
        public bool IsAmbiguousSource { get; }
        public bool HasIssueNotification { get; }
        public string IssueNotificationText { get; }
        public bool HasNoData { get; }
        public string NoDataNotificationText { get; }
        [Reactive] public bool HasMugshot { get; private set; }
        
        // --- 2. Add properties and command for Mod Page links ---
        public record ModPageInfo(string DisplayName, string Url);
        public ObservableCollection<ModPageInfo> ModPageUrls { get; } = new();
        [ObservableAsProperty] public bool CanVisitModPage { get; }
        [ObservableAsProperty] public bool HasSingleModPage { get; }

        // Commands
        public ReactiveCommand<Unit, Unit> ToggleFullScreenCommand { get; }
        public ReactiveCommand<Unit, Unit> JumpToNpcCommand { get; }
        public ReactiveCommand<Unit, Unit> JumpToModCommand { get; }
        public ReactiveCommand<string, Unit> VisitModPageCommand { get; }
        
        // --- NEW: Placeholder Image Configuration --- 
        private const string PlaceholderResourceRelativePath = @"Resources\No Mugshot.png";
        private static readonly string FullPlaceholderPath = Path.Combine(AppContext.BaseDirectory, PlaceholderResourceRelativePath);
        

        public VM_SummaryMugshot(
            string imagePath,
            FormKey targetNpcFormKey,
            FormKey sourceNpcFormKey,
            string npcDisplayName,
            string modDisplayName,
            string sourceNpcDisplayName,
            bool isGuest, bool isAmbiguous, bool hasIssue, string issueText, bool hasNoData, string noDataText, bool hasMugshot,
            Lazy<VM_MainWindow> lazyMainWindowVm,
            VM_Mods modsViewModel,
            VM_ModSetting? associatedModSetting,
            Settings settings,                   
            FaceFinderClient faceFinderClient,
            PortraitCreator portraitCreator,
            InternalMugshotGenerator internalMugshotGenerator,
            MugshotStalenessChecker stalenessChecker)
        {
            _lazyMainWindowVm = lazyMainWindowVm;
            _associatedModSetting = associatedModSetting;
            _settings = settings;
            _faceFinderClient = faceFinderClient;
            _portraitCreator = portraitCreator;
            _internalMugshotGenerator = internalMugshotGenerator;
            _stalenessChecker = stalenessChecker;

            ImagePath = imagePath;
            TargetNpcFormKey = targetNpcFormKey;
            NpcDisplayName = npcDisplayName;
            ModDisplayName = modDisplayName;
            SourceNpcDisplayName = sourceNpcDisplayName;
            SourceNpcFormKey = sourceNpcFormKey;

            IsGuestAppearance = isGuest;
            IsAmbiguousSource = isAmbiguous;
            HasIssueNotification = hasIssue;
            IssueNotificationText = issueText;
            HasNoData = hasNoData;
            NoDataNotificationText = noDataText;
            HasMugshot = hasMugshot;

            // Asynchronously load the initial image (placeholder or real) without blocking the constructor.
            _ = LoadInitialImageAsync(); 
            
            WatchForFullImage();

            this.WhenAnyValue(x => x.ModPageUrls.Count).Select(count => count > 0).ToPropertyEx(this, x => x.CanVisitModPage).DisposeWith(_disposables);
            this.WhenAnyValue(x => x.ModPageUrls.Count).Select(count => count == 1).ToPropertyEx(this, x => x.HasSingleModPage).DisposeWith(_disposables);
            VisitModPageCommand = ReactiveCommand.Create<string>(Auxilliary.OpenUrl).DisposeWith(_disposables);;

            if (_associatedModSetting != null)
            {
                foreach (var modPath in _associatedModSetting.CorrespondingFolderPaths)
                {
                    var metaPath = Path.Combine(modPath, "meta.ini");
                    if (File.Exists(metaPath))
                    {
                        // (This assumes you have a helper method to parse the ini file)
                        var (gameName, modId) = Auxilliary.ParseMetaIni(metaPath);
                        if (!string.IsNullOrWhiteSpace(gameName) && !string.IsNullOrWhiteSpace(modId))
                        {
                            var url = $"https://www.nexusmods.com/{gameName}/mods/{modId}";
                            var folderName = Path.GetFileName(modPath.TrimEnd(Path.DirectorySeparatorChar));
                            ModPageUrls.Add(new ModPageInfo(folderName, url));
                        }
                    }
                }
            }

            // Command Implementations
            ToggleFullScreenCommand = ReactiveCommand.Create(() =>
            {
                // Prioritize the in-memory source if it exists, otherwise fall back to the path
                // (always for a reduced decode).
                bool isThumbnail = MugshotSource != null && ReferenceEquals(MugshotSource, _thumbnail) && File.Exists(ImagePath);
                var fullScreenVM = MugshotSource != null && !isThumbnail
                    ? new VM_FullScreenImage(MugshotSource) 
                    : new VM_FullScreenImage(ImagePath);

                var fullScreenView = Locator.Current.GetService<IViewFor<VM_FullScreenImage>>() as Window;
                if (fullScreenView != null)
                {
                    fullScreenView.DataContext = fullScreenVM;
                    fullScreenView.ShowDialog();
                }
            }, this.WhenAnyValue(x => x.HasMugshot)).DisposeWith(_disposables);

            JumpToNpcCommand = ReactiveCommand.Create(() =>
            {
                modsViewModel.NavigateToNpc(TargetNpcFormKey);
            }).DisposeWith(_disposables);

            JumpToModCommand = ReactiveCommand.Create(() =>
            {
                var targetMod = modsViewModel.AllModSettings.FirstOrDefault(m => m.DisplayName.Equals(ModDisplayName, StringComparison.OrdinalIgnoreCase));
                if (targetMod != null)
                {
                    _lazyMainWindowVm.Value.IsModsTabSelected = true;
                    // Give the UI time to switch tabs before signaling the scroll
                    RxApp.MainThreadScheduler.Schedule(TimeSpan.FromMilliseconds(100), () =>
                    {
                        modsViewModel.ShowMugshotsCommand.Execute(targetMod).Subscribe();
                    });
                }
            }).DisposeWith(_disposables);
        }
        
        private async Task LoadInitialImageCoreAsync()
        {
            if (MugshotSource != null) return; // Already loaded

            string pathToLoad = (!string.IsNullOrWhiteSpace(ImagePath) && File.Exists(ImagePath))
                ? ImagePath
                : FullPlaceholderPath;

            if (!File.Exists(pathToLoad))
            {
                HasMugshot = false; // Cannot display anything
                return;
            }

            try
            {
                // Load bitmap and dimensions on a background thread
                var (bitmap, dims, reduced) = await Task.Run(() =>
                {
                    // From the header: packing still sees the full size.
                    var dimensions = ImagePacker.GetImageDimensions(pathToLoad);
                    bool reduce = dimensions.PixelWidth > ThumbnailDecodeWidth;
                    var bmp = new BitmapImage();
                    using (var stream = new FileStream(pathToLoad, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = stream;
                        if (reduce) bmp.DecodePixelWidth = ThumbnailDecodeWidth;
                        bmp.EndInit();
                    }
                    bmp.Freeze();
                    return (bmp, dimensions, reduce);
                });

                // A real image landed while this decoded: keep it, not the placeholder.
                if (MugshotSource != null) return;
                
                // Assign results back on the UI thread
                MugshotSource = bitmap;
                OriginalPixelWidth = dims.PixelWidth;
                OriginalPixelHeight = dims.PixelHeight;
                OriginalDipWidth = dims.DipWidth;
                OriginalDipHeight = dims.DipHeight;
                OriginalDipDiagonal = Math.Sqrt(dims.DipWidth * dims.DipWidth + dims.DipHeight * dims.DipHeight);
                ImageWidth = OriginalDipWidth;
                ImageHeight = OriginalDipHeight;
                // After the width above, so only a wider packed or zoomed tile loads the full image.
                _thumbnail = reduced && pathToLoad == ImagePath ? bitmap : null;
                IsInitialImageLoaded = true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error in LoadInitialImageAsync for '{ImagePath}': {ExceptionLogger.GetExceptionStack(ex)}");
                HasMugshot = false;
            }
        }
        
        // --- RENAMED METHOD ---
        public async Task LoadRealImageAsync(CancellationToken token)
    {
        // This method's purpose is to generate a real image if one doesn't already exist.
        if (HasMugshot) return;
        
        IsLoading = true;

        try
        {
            if (token.IsCancellationRequested) return;

            // --- FaceFinder Fallback ---
            if (_settings.UseFaceFinderFallback)
            {
                var faceData = await _faceFinderClient.GetFaceDataAsync(SourceNpcFormKey, this.ModDisplayName);
                if (faceData != null && !string.IsNullOrWhiteSpace(faceData.ImageUrl))
                {
                    using var client = new HttpClient();
                    var imageData = await client.GetByteArrayAsync(faceData.ImageUrl, token);
                    SetImageSourceFromMemory(imageData);
                    // (Optionally add logic here to cache the downloaded image)
                    if (!string.IsNullOrWhiteSpace(faceData.ExternalUrl) && ModPageUrls.All(p => p.Url != faceData.ExternalUrl))
                    {
                        ModPageUrls.Add(new ModPageInfo("FaceFinder", faceData.ExternalUrl));
                    }
                    return;
                }
            }
            
            if (token.IsCancellationRequested) return;

            // --- Internal renderer / Legacy PortraitCreator Fallback ---
            if (_settings.UsePortraitCreatorFallback)
            {
                var baseAutoGenFolder = Settings.GetEffectiveAutogenMugshotsFolder(_settings);
                var saveFolder = Path.Combine(baseAutoGenFolder, this.ModDisplayName);
                var savePath = Path.Combine(saveFolder, SourceNpcFormKey.ModKey.ToString(), $"{SourceNpcFormKey.ID:X8}.png");

                if (_settings.SelectedRenderer == MugshotRenderer.Internal)
                {
                    if (_stalenessChecker.NeedsRegeneration(savePath, SourceNpcFormKey))
                    {
                        // Tile's source mod — every tile must render its own
                        // mod's appearance (not the user's currently-selected
                        // mod).
                        var sourceMod = _settings.ModSettings.FirstOrDefault(m => m.DisplayName == ModDisplayName);
                        if (await _internalMugshotGenerator.GenerateAsync(SourceNpcFormKey, sourceMod, savePath, token))
                        {
                            SetImageSource(savePath);
                        }
                    }
                    else if (File.Exists(savePath))
                    {
                        SetImageSource(savePath);
                    }
                }
                else if (_associatedModSetting != null)
                {
                    string nifPath = await _portraitCreator.FindNpcNifPath(this.SourceNpcFormKey, _associatedModSetting);
                    bool autoGenerated =
                        ModDisplayName == VM_Mods.BaseGameModSettingName || ModDisplayName == VM_Mods.CreationClubModsettingName;
                    if (!string.IsNullOrWhiteSpace(nifPath) &&
                        _stalenessChecker.NeedsRegeneration(savePath, SourceNpcFormKey, nifPath,
                            _associatedModSetting.CorrespondingFolderPaths, autoGenerated))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
                        if (await _portraitCreator.GeneratePortraitAsync(nifPath, _associatedModSetting.CorrespondingFolderPaths, savePath, token))
                        {
                            SetImageSource(savePath);
                        }
                    }
                }
            }
        }
        catch (TaskCanceledException)
        {
            /* Swallow cancellation */
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error generating summary image for {SourceNpcFormKey}: {ExceptionLogger.GetExceptionStack(ex)}");
        }
        finally
        {
            IsLoading = false;
        }
    }
        
        private void SetImageSource(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

            var bitmap = new BitmapImage();
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
            }
            bitmap.Freeze();

            // Update this VM's properties to reflect the new image
            this.MugshotSource = bitmap;
            this.ImagePath = path;
            this.HasMugshot = true;

            SizeFromFileIfUnsized(path);
        }
    
        private void SetImageSourceFromMemory(byte[] imageData)
        {
            if (imageData == null || imageData.Length == 0) return;

            var bitmap = new BitmapImage();
            using (var stream = new MemoryStream(imageData))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad; // Read fully into memory
                bitmap.StreamSource = stream;
                bitmap.EndInit();
            }
            bitmap.Freeze(); // Make it thread-safe for the UI

            // Update the UI properties
            this.MugshotSource = bitmap;
            this.ImagePath = "in-memory"; // A non-file path to indicate it's not saved
            this.HasMugshot = true;

            // We also need to update the dimensions from the in-memory data
            // Header dimensions; the bitmap decoded above from the same bytes is the fallback.
            if (!ImageHeaderReader.TryGetDimensions(imageData, out int width, out int height))
            {
                width = bitmap.PixelWidth;
                height = bitmap.PixelHeight;
            }
            OriginalPixelWidth = width;
            OriginalPixelHeight = height;
            OriginalDipWidth = width;
            OriginalDipHeight = height;
            OriginalDipDiagonal = Math.Sqrt(OriginalDipWidth * OriginalDipWidth + OriginalDipHeight * OriginalDipHeight);
            ShowAtNativeSizeIfUnsized();
        }

        private volatile bool _disposed;

        public void Dispose()
        {
            _disposed = true;
            _disposables.Dispose();
        }
    }


    public class VM_SummaryListItem : ReactiveObject
    {
        public FormKey TargetNpcFormKey { get; } // <-- ADD THIS
        public string NpcDisplayName { get; }
        public string SelectedModName { get; }
        public string SourceNpcDisplayName { get; }
        public bool IsGuestAppearance { get; }
        public string SourceNpcForDisplay => IsGuestAppearance ? SourceNpcDisplayName : string.Empty;

        public VM_SummaryListItem(FormKey targetNpcKey, string npcName, string modName, string sourceNpcName, bool isGuest) // <-- MODIFY SIGNATURE
        {
            TargetNpcFormKey = targetNpcKey; // <-- ADD THIS
            NpcDisplayName = npcName;
            SelectedModName = modName;
            SourceNpcDisplayName = sourceNpcName;
            IsGuestAppearance = isGuest;
        }
    }