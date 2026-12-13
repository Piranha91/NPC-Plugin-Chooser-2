// View Models/VM_SummaryMugshot.ImageLoading.cs
using System;
using System.Diagnostics;
using System.IO;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace NPC_Plugin_Chooser_2.View_Models;

    // Reduced-size decoding and the decode queue: Favorites holds a tile for every favorite.
    public partial class VM_SummaryMugshot
    {
        /// <summary>Set once the image and its size are in, so a window can fit again.</summary>
        [Reactive] public bool IsInitialImageLoaded { get; private set; }
        /// <summary>False while the Favorites filter hides this tile.</summary>
        [Reactive] public bool IsFilteredIn { get; set; } = true;

        /// <summary>Tiles show at about 250 px; a full 750 px mugshot costs 2.25 MB.</summary>
        internal const int ThumbnailDecodeWidth = 384;
        private ImageSource? _thumbnail; // MugshotSource while it is a reduced decode of ImagePath
        private (int Width, int Height)? _thumbnailCrop;
        private ImageSource? _pendingThumbnail;

        // The packer replaces the bitmap. Only transfer the thumbnail identity if the
        // source is still the reduced file decode, never a generated or downloaded face.
        internal void TrackCroppedThumbnail(ImageSource? source, BitmapSource crop, int width, int height)
        {
            if (source == null || !ReferenceEquals(source, _thumbnail)) return;
            _thumbnail = crop;
            _thumbnailCrop = (width, height);
        }

        internal VM_FullScreenImage CreateFullScreenImage()
        {
            var source = MugshotSource;
            return source == null || (ReferenceEquals(source, _thumbnail) && File.Exists(ImagePath))
                ? new VM_FullScreenImage(ImagePath)
                : new VM_FullScreenImage(source);
        }

        /// <summary>Decodes at once: 1,500 favorites starting 1,500 decodes starved the thread pool.</summary>
        private static readonly SemaphoreSlim DecodeSlots = new(Math.Max(2, Environment.ProcessorCount / 2));

        public async Task LoadInitialImageAsync()
        {
            if (MugshotSource != null) return; // Already loaded
            // No ConfigureAwait(false): the core assigns the results on the caller's context.
            await DecodeSlots.WaitAsync();
            try
            {
                if (_disposed) return; // its window closed while it waited
                await LoadInitialImageCoreAsync();
            }
            finally
            {
                DecodeSlots.Release();
            }
        }

        /// <summary>A tile drawn wider than its reduced decode gets the full image.</summary>
        private void WatchForFullImage()
        {
            this.WhenAnyValue(x => x.ImageWidth)
                .Where(w => _thumbnail != null && ReferenceEquals(MugshotSource, _thumbnail) &&
                            w * DisplayScale() > ThumbnailDecodeWidth)
                .Subscribe(w => { _ = LoadFullImageAsync(); })
                .DisposeWith(_disposables);
        }

        // For an image set before the placeholder decode finished, which leaves the tile unsized.
        private void SizeFromFileIfUnsized(string path)
        {
            if (OriginalDipDiagonal > 0) return;
            var dims = ImagePacker.GetImageDimensions(path);
            OriginalPixelWidth = dims.PixelWidth;
            OriginalPixelHeight = dims.PixelHeight;
            OriginalDipWidth = dims.DipWidth;
            OriginalDipHeight = dims.DipHeight;
            OriginalDipDiagonal = Math.Sqrt(dims.DipWidth * dims.DipWidth + dims.DipHeight * dims.DipHeight);
            ImageWidth = OriginalDipWidth;
            ImageHeight = OriginalDipHeight;
            IsInitialImageLoaded = true;
        }

        private void ShowAtNativeSizeIfUnsized()
        {
            if (ImageWidth > 0) return;
            ImageWidth = OriginalDipWidth;
            ImageHeight = OriginalDipHeight;
            IsInitialImageLoaded = true;
        }

        private static double DisplayScale()
        {
            try
            {
                var window = Application.Current?.MainWindow;
                return window != null ? VisualTreeHelper.GetDpi(window).DpiScaleX : 1.0;
            }
            catch (InvalidOperationException)
            {
                return 1.0; // asked off the UI thread
            }
        }

        private async Task LoadFullImageAsync()
        {
            var thumbnail = _thumbnail;
            if (thumbnail == null || ReferenceEquals(_pendingThumbnail, thumbnail)) return;
            _pendingThumbnail = thumbnail;
            var crop = _thumbnailCrop;
            string path = ImagePath;
            await DecodeSlots.WaitAsync();
            try
            {
                if (_disposed || !ReferenceEquals(MugshotSource, thumbnail)) return;
                var full = await Task.Run(() =>
                {
                    var bmp = new BitmapImage();
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = stream;
                    bmp.EndInit();
                    bmp.Freeze();
                    return crop is { } size ? ImagePacker.CenterCrop(bmp, size.Width, size.Height) : bmp;
                });
                if (_disposed || !ReferenceEquals(MugshotSource, thumbnail)) return;
                _thumbnail = null;
                _thumbnailCrop = null;
                MugshotSource = full;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error loading full image {path}: {ex.Message}"); // the thumbnail stays
            }
            finally
            {
                if (ReferenceEquals(_pendingThumbnail, thumbnail)) _pendingThumbnail = null;
                DecodeSlots.Release();
            }
        }
    }
