// Views/SummaryView.xaml.cs
using DynamicData;
using DynamicData.Binding;
using NPC_Plugin_Chooser_2.View_Models;
using ReactiveUI;
using Splat;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace NPC_Plugin_Chooser_2.Views
{
    public partial class SummaryView : ReactiveUserControl<VM_Summary>
    {
        private const double _minZoomPercentage = 1.0;
        private const double _maxZoomPercentage = 1000.0;
        private const double _zoomStepPercentage = 2.5;
        private DispatcherOperation? _pendingResize;

        public SummaryView()
        {
            InitializeComponent();

            // This manual ViewModel resolution is acceptable if you're not using a navigation framework.
            if (this.DataContext == null)
            {
                ViewModel = Locator.Current.GetService<VM_Summary>();
                DataContext = ViewModel;
            }

            // WhenActivated is the central place for all bindings and subscriptions
            // that should live and die with the View's visibility.
            this.WhenActivated(d =>
            {
                if (ViewModel == null) return;

                this.Bind(ViewModel,
                        vm => vm.SummaryViewZoomLevel,
                        v => v.ZoomPercentageTextBox.Text)
                    .DisposeWith(d);

                // Decodes can finish after the page's first fit. Watch only the current
                // tiles' readiness, since fitting can itself replace the bitmap.
                var imageReady = ViewModel.GalleryItems.ToObservableChangeSet()
                    .WhenValueChanged(tile => tile.IsInitialImageLoaded, notifyOnInitialValue: true)
                    .Where(loaded => loaded)
                    .Select(_ => Unit.Default);
                ViewModel.RefreshImageSizesObservable
                    .Merge(imageReady)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ => RefreshMugshotImageSizes())
                    .DisposeWith(d);
            });
        }

        private void MugshotScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (ViewModel != null && !ViewModel.SummaryViewIsZoomLocked)
            {
                ViewModel.SummaryViewHasUserManuallyZoomed = false;
            }

            RefreshMugshotImageSizes();
        }

        private void MugshotScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (ViewModel == null) return;
            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                double change = (e.Delta > 0 ? 1 : -1) * _zoomStepPercentage;
                ViewModel.SummaryViewHasUserManuallyZoomed = true;
                ViewModel.SummaryViewZoomLevel = Math.Max(_minZoomPercentage,
                    Math.Min(_maxZoomPercentage, ViewModel.SummaryViewZoomLevel + change));
                e.Handled = true;
            }
        }

        private void ZoomPercentageTextBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (ViewModel == null || !(sender is TextBox textBox)) return;

            double change = (e.Delta > 0 ? 1 : -1) * _zoomStepPercentage;
            ViewModel.SummaryViewHasUserManuallyZoomed = true;
            ViewModel.SummaryViewZoomLevel = Math.Max(_minZoomPercentage,
                Math.Min(_maxZoomPercentage, ViewModel.SummaryViewZoomLevel + change));

            textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            textBox.CaretIndex = textBox.Text.Length;
            textBox.SelectAll();
            e.Handled = true;
        }

        private void RefreshMugshotImageSizes()
        {
            // Coalesce a burst of decodes and read the current page when the fit runs.
            if (_pendingResize?.Status == DispatcherOperationStatus.Pending) return;
            _pendingResize = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ViewModel?.ViewMode != VM_Summary.SummaryViewMode.Gallery || !MugshotScrollViewer.IsLoaded) return;

                var imagesToProcess = ViewModel.GalleryItems
                    .Where(i => i.IsInitialImageLoaded && i.OriginalDipDiagonal > 0)
                    .ToList();
                if (imagesToProcess.Count == 0) return;

                if (ViewModel.SummaryViewIsZoomLocked || ViewModel.SummaryViewHasUserManuallyZoomed)
                {
                    double averageDiagonal = imagesToProcess.Average(i => i.OriginalDipDiagonal);
                    double userZoomFactor = ViewModel.SummaryViewZoomLevel / 100.0;

                    foreach (var img in imagesToProcess)
                    {
                        double scale = (averageDiagonal / img.OriginalDipDiagonal) * userZoomFactor;
                        img.ImageWidth = img.OriginalDipWidth * scale;
                        img.ImageHeight = img.OriginalDipHeight * scale;
                    }
                }
                else
                {
                    var packer = Locator.Current.GetService<ImagePacker>();
                    if (packer != null && MugshotScrollViewer.ViewportWidth > 0 && MugshotScrollViewer.ViewportHeight > 0)
                    {
                        double scaleFactor = packer.FitOriginalImagesToContainer(
                            new ObservableCollection<IHasMugshotImage>(imagesToProcess),
                            MugshotScrollViewer.ViewportHeight,
                            MugshotScrollViewer.ViewportWidth,
                            5,
                            true,
                            ViewModel.MaxMugshotsToFit);

                        ViewModel.SummaryViewZoomLevel = scaleFactor * 100.0;
                    }
                }
            }), DispatcherPriority.Render);
        }
    }
}
