// NpcsView.xaml.cs (Full Code)
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Threading.Tasks; // Added this
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data; // For PlacementMode
using System.Windows.Input;
using System.Windows.Threading;
using NPC_Plugin_Chooser_2.View_Models;
using ReactiveUI;
using Splat;


namespace NPC_Plugin_Chooser_2.Views
{
    public partial class NpcsView : ReactiveUserControl<VM_NpcSelectionBar>
    {
        private readonly CompositeDisposable _viewBindings = new CompositeDisposable();
        private const double _minZoomPercentage = 1.0;
        private const double _maxZoomPercentage = 1000.0;
        private const double _zoomStepPercentage = 2.5; // For +/- buttons and scroll wheel
        private static int _mugshotBorderThickness = 3;
        private static int _mugshotMargin = 2;
        private static int MugshotMarginTotal => _mugshotBorderThickness + _mugshotMargin;
        public Thickness MugshotBorderThickness { get; } = new Thickness(_mugshotBorderThickness); // 3 on all sides
        public Thickness MugshotMargin { get; } = new Thickness(_mugshotMargin); // uniform 2-px margin

        public NpcsView()
        {
            InitializeComponent();

            // Set the DataContext for the proxy resource
            if (this.Resources["DataContextProxy"] is FrameworkElement proxy)
            {
                // Bind the proxy's DataContext to the UserControl's DataContext.
                // This binding will ensure that if the UserControl's DataContext changes,
                // the proxy's DataContext also changes.
                var binding = new Binding("DataContext") { Source = this };
                BindingOperations.SetBinding(proxy, FrameworkElement.DataContextProperty, binding);
                // For immediate check during debugging:
                // proxy.DataContext = this.DataContext; // This would also work if DC doesn't change after this point
            }
            else
            {
                Debug.WriteLine("!!!!!!!!!!!!!!!! CRITICAL: DataContextProxy RESOURCE NOT FOUND !!!!!!!!!!!!!!!!");
            }

            this.PreviewKeyDown += NpcsView_PreviewKeyDown;

            // TEMP (memory profiling): Ctrl+Shift+A toggles auto-advance through NPCs, Escape stops it.
            // Hooked at the WINDOW level (not this UserControl) so it fires regardless of which control
            // currently has keyboard focus — a UserControl-level PreviewKeyDown only tunnels through when
            // focus is already inside the NPCs view, which is the likely reason a control-level binding
            // "did nothing". Attached on Loaded / detached on Unloaded to avoid dangling handlers.
            this.Loaded += AttachAutoAdvanceHotkey;
            this.Unloaded += DetachAutoAdvanceHotkey;
            // Ctrl+A toggles all/none mugshot checks. Window-level for the same focus reason as
            // above (clicking a tile doesn't move keyboard focus into this view).
            this.Loaded += AttachSelectAllHotkey;
            this.Unloaded += DetachSelectAllHotkey;
            this.Loaded += NpcsView_Loaded;

            this.Loaded += (s, e) =>
            {
                if (this.DataContext is VM_NpcSelectionBar vm)
                {
                    Debug.WriteLine("NpcsView DataContext is VM_NpcSelectionBar - OK");
                    if (vm.HideAllSelectedCommand == null)
                    {
                        Debug.WriteLine("!!!!!!!!!!!!!!!! VM.HideAllSelectedCommand IS NULL !!!!!!!!!!!!!!!!");
                    }
                    else
                    {
                        Debug.WriteLine("VM.HideAllSelectedCommand is NOT NULL - OK");
                    }
                }
                else
                {
                    Debug.WriteLine(
                        $"!!!!!!!!!!!!!!!! NpcsView DataContext IS UNEXPECTED: {this.DataContext?.GetType().Name ?? "null"} !!!!!!!!!!!!!!!!");
                }

                if (this.Resources["DataContextProxy"] is FrameworkElement proxy)
                {
                    if (proxy.DataContext is VM_NpcSelectionBar proxyVm)
                    {
                        Debug.WriteLine("Proxy DataContext is VM_NpcSelectionBar - OK");
                    }
                    else
                    {
                        Debug.WriteLine(
                            $"!!!!!!!!!!!!!!!! Proxy DataContext IS UNEXPECTED: {proxy.DataContext?.GetType().Name ?? "null"} !!!!!!!!!!!!!!!!");
                    }
                }
                else
                {
                    Debug.WriteLine(
                        "!!!!!!!!!!!!!!!! DataContextProxy RESOURCE NOT FOUND OR NOT FRAMEWORKELEMENT !!!!!!!!!!!!!!!!");
                }
            };

            if (this.DataContext == null)
            {
                try
                {
                    var vm = Locator.Current.GetService<VM_NpcSelectionBar>();
                    if (vm != null)
                    {
                        this.DataContext = vm;
                        this.ViewModel = vm;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"DEBUG: Error manually resolving/setting DataContext in NpcsView: {ex.Message}");
                }
            }

            this.WhenActivated((CompositeDisposable d) => // Explicitly type 'disposables'
            {
                // d.DisposeWith(_viewBindings); // This was potentially causing issues if _viewBindings was used elsewhere.
                // 'd' itself is the disposable for WhenActivated subscriptions.

                if (ViewModel == null) return;

                this.OneWayBind(ViewModel, vm => vm.FilteredNpcs, v => v.NpcListBox.ItemsSource).DisposeWith(d);
                this.Bind(ViewModel, vm => vm.SelectedNpc, v => v.NpcListBox.SelectedItem).DisposeWith(d);
                this.OneWayBind(ViewModel, vm => vm.CurrentNpcAppearanceMods,
                    v => v.AppearanceModsItemsControl.ItemsSource).DisposeWith(d);

                this.WhenAnyValue(x => x.ViewModel.NpcsViewZoomLevel)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Select(val => val.ToString("F2", CultureInfo.InvariantCulture))
                    .BindTo(this, v => v.ZoomPercentageTextBox.Text)
                    .DisposeWith(d);

                ZoomTextBox.UserEdits(ZoomPercentageTextBox, RxApp.MainThreadScheduler)
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(text =>
                    {
                        Debug.WriteLine($"NpcsView: ZoomPercentageTextBox TextChanged to '{text}' (throttled)");
                        if (ViewModel != null)
                        {
                            if (double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture,
                                    out double result))
                            {
                                ViewModel.NpcsViewHasUserManuallyZoomed = true;
                                double clampedResult = Math.Max(_minZoomPercentage,
                                    Math.Min(_maxZoomPercentage, result));
                                if (Math.Abs(ViewModel.NpcsViewZoomLevel - clampedResult) > 0.001)
                                {
                                    Debug.WriteLine(
                                        $"NpcsView: Textbox updating VM.NpcsViewZoomLevel to {clampedResult}");
                                    ViewModel.NpcsViewZoomLevel = clampedResult;
                                }
                            }
                            else if (!string.IsNullOrWhiteSpace(text))
                            {
                                Debug.WriteLine($"NpcsView: Textbox parse failed for '{text}', resetting to VM value.");
                                ZoomPercentageTextBox.Text =
                                    ViewModel.NpcsViewZoomLevel.ToString("F2", CultureInfo.InvariantCulture);
                            }
                        }
                    })
                    .DisposeWith(d);

                this.BindCommand(ViewModel, vm => vm.ZoomInNpcsCommand, v => v.ZoomInButton).DisposeWith(d);
                this.BindCommand(ViewModel, vm => vm.ZoomOutNpcsCommand, v => v.ZoomOutButton).DisposeWith(d);
                this.Bind(ViewModel, vm => vm.NpcsViewIsZoomLocked, v => v.LockZoomCheckBox.IsChecked).DisposeWith(d);
                this.BindCommand(ViewModel, vm => vm.ResetZoomNpcsCommand, v => v.ResetZoomNpcsButton).DisposeWith(d);


                ViewModel.RefreshImageSizesObservable
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ => RefreshImageSizes())
                    .DisposeWith(d);


                ViewModel.RequestScrollToNpcObservable
                    .Where(npcToScrollTo => npcToScrollTo != null) // Already good
                    .ObserveOn(RxApp.MainThreadScheduler) // Already good
                    .SelectMany(async npcToScrollTo => // npcToScrollTo is the value from the observable stream
                    {
                        Debug.WriteLine(
                            $"NpcsView.WhenActivated: Received scroll request for {npcToScrollTo.DisplayName}");
                        try
                        {
                            // It's crucial to allow the ViewModel's SelectedNpc to update and bind to the ListBox
                            // BEFORE we try to evaluate the ListBox's state or scroll.
                            // A small delay helps ensure UI thread operations (like binding updates) can complete.
                            await Task.Delay(5); // Delay to let VM and bindings settle. Adjust if needed.
                            NpcListBox.UpdateLayout(); // Ensure ListBox layout is current

                            // Get the *current* truth from the ViewModel
                            var currentVmSelectedNpc = ViewModel.SelectedNpc;

                            // *** THE FIX: Check if the incoming scroll request is stale ***
                            if (npcToScrollTo != currentVmSelectedNpc)
                            {
                                Debug.WriteLine(
                                    $"NpcsView: Scroll request for '{npcToScrollTo.DisplayName}' (from observable) " +
                                    $"does not match current VM selection '{currentVmSelectedNpc?.DisplayName ?? "null"}'. " +
                                    "This is likely a stale request (e.g., from BehaviorSubject replay). Ignoring.");
                                return Unit.Default; // Abort this scroll operation
                            }

                            // If we reach here, npcToScrollTo == currentVmSelectedNpc.
                            // This means the scroll request is for the NPC that the ViewModel currently has selected.

                            var currentListBoxSelection = NpcListBox.SelectedItem as VM_NpcsMenuSelection;

                            if (NpcListBox.Items.Contains(npcToScrollTo))
                            {
                                // If ListBox.SelectedItem is already the target, ScrollIntoView is often a no-op but safe.
                                // If it's not, ScrollIntoView will change it and scroll.
                                if (currentListBoxSelection == npcToScrollTo)
                                {
                                    NpcListBox.ScrollIntoView(npcToScrollTo);
                                    Debug.WriteLine(
                                        $"NpcsView: Scrolled to {npcToScrollTo.DisplayName} (SelectedItem matched VM and ListBox).");
                                }
                                else
                                {
                                    // This case means ViewModel.SelectedNpc is npcToScrollTo, but ListBox.SelectedItem might lag
                                    // or there's a brief inconsistency. We trust the VM.
                                    Debug.WriteLine(
                                        $"NpcsView: ListBox.SelectedItem ('{currentListBoxSelection?.DisplayName ?? "null"}') " +
                                        $"might differ from VM.SelectedNpc ('{npcToScrollTo.DisplayName}'). " +
                                        $"Scrolling to '{npcToScrollTo.DisplayName}' based on VM truth.");
                                    NpcListBox.ScrollIntoView(npcToScrollTo);
                                }

                                // For ListBox, ScrollIntoView usually works well.
                                // If items are virtualized and ScrollIntoView isn't enough to guarantee the container is generated,
                                // an additional step to get the container and call BringIntoView can be more robust.
                                await Task.Delay(5); // Short delay for ScrollIntoView to take effect
                                NpcListBox.UpdateLayout();
                                if (NpcListBox.ItemContainerGenerator.ContainerFromItem(npcToScrollTo) is ListBoxItem
                                    item)
                                {
                                    item.BringIntoView();
                                    Debug.WriteLine(
                                        $"NpcsView: Ensured visibility using BringIntoView on ListBoxItem for {npcToScrollTo.DisplayName}.");
                                }
                                else
                                {
                                    Debug.WriteLine(
                                        $"NpcsView: ListBoxItem container still not found for {npcToScrollTo.DisplayName} after scroll and potential BringIntoView attempt. Item might be filtered out or list is empty.");
                                }
                            }
                            else
                            {
                                Debug.WriteLine(
                                    $"NpcsView: NPC {npcToScrollTo.DisplayName} not in ListBox.Items when scroll requested (and confirmed by VM).");
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine(
                                $"NpcsView: Error during scroll attempt for '{npcToScrollTo?.DisplayName ?? "null"}': {ex.Message}");
                        }

                        return Unit.Default;
                    })
                    .Subscribe()
                    .DisposeWith(d);

                if (ViewModel.CurrentNpcAppearanceMods != null && ViewModel.CurrentNpcAppearanceMods.Any())
                {
                    RefreshImageSizes();
                }

                // Add other view-specific subscriptions to 'd'
                _viewBindings.Add(d); // If you want to manage 'd' within _viewBindings
                
                // Animate Add button on successful execution
                ViewModel.AddCurrentNpcToGroupCommand
                    .Where(wasSuccessful => wasSuccessful) // Only trigger if the command returned true
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ => AnimateButtonConfirmation(AddCurrentNpcButton, L.T("Common.Add")))
                    .DisposeWith(d);

                // Animate Remove button on successful execution
                ViewModel.RemoveCurrentNpcFromGroupCommand
                    .Where(wasSuccessful => wasSuccessful) // Only trigger if the command returned true
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ => AnimateButtonConfirmation(RemoveCurrentNpcButton, L.T("Common.Remove")))
                    .DisposeWith(d);
                
                // Animate Add button on successful execution
                ViewModel.AddAllVisibleNpcsToGroupCommand
                    .Where(wasSuccessful => wasSuccessful) // Only trigger if the command returned true
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ => AnimateButtonConfirmation(AddVisibleNpcsButton, L.T("Common.Add")))
                    .DisposeWith(d);

                // Animate Remove button on successful execution
                ViewModel.RemoveAllVisibleNpcsFromGroupCommand
                    .Where(wasSuccessful => wasSuccessful) // Only trigger if the command returned true
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ => AnimateButtonConfirmation(RemoveVisibleNpcsButton, L.T("Common.Remove")))
                    .DisposeWith(d);

                // Remember the splitter position across sessions. ActualWidth is the
                // settled post-drag width; the ColumnDefinition is pixel-sized (the XAML
                // starts it at 250), and GridSplitter preserves that unit type.
                Observable.FromEventPattern<DragCompletedEventArgs>(ColumnSplitter, nameof(GridSplitter.DragCompleted))
                    .ObserveOn(RxApp.MainThreadScheduler)
                    .Subscribe(_ =>
                    {
                        if (ViewModel != null) ViewModel.LeftPanelWidth = NpcListColumn.ActualWidth;
                    })
                    .DisposeWith(d);
            });
        }

        // Runs on every Loaded (the TabControl unloads/reloads this view on tab switch),
        // which is harmless — restoring is idempotent, and re-running it re-clamps the
        // saved width if the window has since been made narrower.
        private void NpcsView_Loaded(object sender, RoutedEventArgs e)
        {
            // Deferred to Loaded priority so MainContentGridForSplitter.ActualWidth is
            // settled — the clamp below needs a real available width to work with.
            Dispatcher.BeginInvoke(new Action(RestoreSplitterPosition), DispatcherPriority.Loaded);
        }

        private void RestoreSplitterPosition()
        {
            double saved = ViewModel?.LeftPanelWidth ?? 0;
            if (saved <= 0) return; // Never dragged — keep the XAML's 250px default.

            // Re-clamp: a width saved on a wider window must not squeeze the mugshot
            // panel below its MinWidth, and must still honour the list's own MinWidth.
            double available = MainContentGridForSplitter.ActualWidth;
            if (available > 0)
            {
                double max = available - NpcDisplayColumn.MinWidth - ColumnSplitter.ActualWidth;
                if (max > NpcListColumn.MinWidth) saved = Math.Min(saved, max);
            }

            saved = Math.Max(saved, NpcListColumn.MinWidth);
            NpcListColumn.Width = new GridLength(saved, GridUnitType.Pixel);
        }
        
        private async void AnimateButtonConfirmation(Button button, string originalContent)
        {
            // Store the original background brush
            var originalBackground = button.Background;

            // Set the "Done" state
            button.Background = System.Windows.Media.Brushes.LawnGreen;
            button.Content = L.T("Common.Done");

            // Wait for 2 seconds
            await Task.Delay(TimeSpan.FromSeconds(2));

            // Revert to the original state
            button.Background = originalBackground;
            button.Content = originalContent;
        }

        // Built on each click, because its entries are the files in the NPCFilters folder.
        private void CombinationsButton_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } bar || sender is not Button button) return;
            bar.ReloadCombinations();

            var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
            MenuItem Add(ItemsControl parent, string text, Action? run, string? toolTip = null, bool enabled = true)
            {
                // A TextBlock, because a plain string header treats "_" in a name as an access key.
                var item = new MenuItem { Header = new TextBlock { Text = text }, ToolTip = toolTip, IsEnabled = enabled };
                if (run != null) item.Click += (_, _) => run();
                parent.Items.Add(item);
                return item;
            }

            Add(menu, L.T("Npcs.Combinations.Save"), bar.SaveCombination, L.T("Npcs.Combinations.SaveTooltip"),
                bar.CanSaveCombination);
            var load = Add(menu, L.T("Npcs.Combinations.Load"), null, enabled: bar.Combinations.Count > 0);
            var delete = Add(menu, L.T("Npcs.Combinations.Delete"), null, enabled: bar.Combinations.Count > 0);
            foreach (var combination in bar.Combinations)
            {
                var summary = NpcFilterText.Describe(combination.Query);
                Add(load, combination.Name, () => bar.LoadCombination(combination), summary);
                Add(delete, combination.Name, () => bar.DeleteCombination(combination), summary);
            }
            menu.Items.Add(new Separator());
            Add(menu, L.T("Npcs.Combinations.OpenFolder"), bar.OpenCombinationsFolder, L.T("Npcs.Combinations.OpenFolderTooltip"));
            menu.IsOpen = true;
        }

        private void HideUnhideButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.ContextMenu != null)
            {
                // Crucial: This sets the PlacementTarget that the MenuItem bindings rely on
                button.ContextMenu.PlacementTarget = button;
                button.ContextMenu.Placement = PlacementMode.Bottom;
                button.ContextMenu.IsOpen = true;
            }
        }

        // Re-sync the per-NPC Render checkboxes with the live global defaults each
        // time the submenu opens (with the override off they mirror the globals;
        // the row VM is long-lived so a global change after the last bind would
        // otherwise show stale).
        private void RenderSubmenu_OnSubmenuOpened(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is VM_NpcsMenuSelection vm)
                vm.RefreshRenderMenuFromGlobal();
        }

        private void ScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (ViewModel == null) return;
            if (sender is ScrollViewer scrollViewer && scrollViewer.Name == "ImageDisplayScrollViewer" &&
                Keyboard.Modifiers == ModifierKeys.Control)
            {
                double change = (e.Delta > 0 ? 1 : -1) * _zoomStepPercentage;
                ViewModel.NpcsViewHasUserManuallyZoomed = true;
                ViewModel.NpcsViewZoomLevel = Math.Max(_minZoomPercentage,
                    Math.Min(_maxZoomPercentage, ViewModel.NpcsViewZoomLevel + change));
                e.Handled = true;
            }
        }

        private void ImageDisplayScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (ViewModel != null && !ViewModel.NpcsViewIsZoomLocked)
            {
                ViewModel.NpcsViewHasUserManuallyZoomed = false;
            }

            RefreshImageSizes();
        }

        // --- TEMP: auto-advance hotkey (memory profiling); remove with the VM's auto-advance members ---
        private Window? _autoAdvanceHostWindow;

        private void AttachAutoAdvanceHotkey(object sender, RoutedEventArgs e)
        {
            var window = Window.GetWindow(this);
            if (window == null || ReferenceEquals(window, _autoAdvanceHostWindow)) return;
            if (_autoAdvanceHostWindow != null)
                _autoAdvanceHostWindow.PreviewKeyDown -= AutoAdvanceHotkey_PreviewKeyDown;
            _autoAdvanceHostWindow = window;
            _autoAdvanceHostWindow.PreviewKeyDown += AutoAdvanceHotkey_PreviewKeyDown;
        }

        private void DetachAutoAdvanceHotkey(object sender, RoutedEventArgs e)
        {
            if (_autoAdvanceHostWindow != null)
                _autoAdvanceHostWindow.PreviewKeyDown -= AutoAdvanceHotkey_PreviewKeyDown;
            _autoAdvanceHostWindow = null;
        }

        private void AutoAdvanceHotkey_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var vm = ViewModel ?? DataContext as VM_NpcSelectionBar;
            if (vm == null) return;

            if (e.Key == Key.A &&
                (e.KeyboardDevice.Modifiers & ModifierKeys.Control) != 0 &&
                (e.KeyboardDevice.Modifiers & ModifierKeys.Shift) != 0)
            {
                vm.ToggleAutoAdvance();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && vm.IsAutoAdvancing)
            {
                vm.StopAutoAdvance();
                e.Handled = true;
            }
        }

        private Window? _selectAllHostWindow;

        private void AttachSelectAllHotkey(object sender, RoutedEventArgs e)
        {
            var window = Window.GetWindow(this);
            if (window == null || ReferenceEquals(window, _selectAllHostWindow)) return;
            if (_selectAllHostWindow != null)
                _selectAllHostWindow.PreviewKeyDown -= SelectAllHotkey_PreviewKeyDown;
            _selectAllHostWindow = window;
            _selectAllHostWindow.PreviewKeyDown += SelectAllHotkey_PreviewKeyDown;
        }

        private void DetachSelectAllHotkey(object sender, RoutedEventArgs e)
        {
            if (_selectAllHostWindow != null)
                _selectAllHostWindow.PreviewKeyDown -= SelectAllHotkey_PreviewKeyDown;
            _selectAllHostWindow = null;
        }

        private void SelectAllHotkey_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Exact Ctrl only, so Ctrl+Shift+A (auto-advance) is unaffected.
            if (e.Key != Key.A || e.KeyboardDevice.Modifiers != ModifierKeys.Control) return;
            // Leave Ctrl+A as select-all-text in the search/filter boxes.
            if (e.OriginalSource is TextBoxBase or PasswordBox) return;

            var vm = ViewModel ?? DataContext as VM_NpcSelectionBar;
            if (vm == null) return;

            vm.ToggleCheckAllVisibleMugshots();
            e.Handled = true;
        }

        private void NpcsView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyboardDevice.Modifiers != ModifierKeys.Alt) return;

            // When Alt is held, WPF reports e.Key as Key.System; the actual key is in e.SystemKey
            var key = e.Key == Key.System ? e.SystemKey : e.Key;

            ICommand? command = key switch
            {
                Key.Up => ViewModel?.NavigatePreviousNpcCommand,
                Key.Down => ViewModel?.NavigateNextNpcCommand,
                Key.Left => ViewModel?.NavigateBackNpcCommand,
                Key.Right => ViewModel?.NavigateForwardNpcCommand,
                _ => null
            };

            if (command != null && command.CanExecute(null))
            {
                command.Execute(null);
                e.Handled = true;
            }
        }

        private void NpcListBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Logic handled by VM
        }

        private void RefreshImageSizes()
        {
            if (ViewModel?.CurrentNpcAppearanceMods == null) return;

            var imagesToProcess = ViewModel.CurrentNpcAppearanceMods;
            var layout = ViewModel.GalleryTiming?.Fork();
            if (!imagesToProcess.Any())
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                layout?.Mark("Wait for gallery layout dispatcher");
                if (ViewModel == null || ViewModel.CurrentNpcAppearanceMods == null ||
                    !ImageDisplayScrollViewer.IsLoaded)
                {
                    layout?.Mark("Gallery not loaded");
                    return;
                }

                var visibleImages = imagesToProcess
                    .Where(img => img.IsVisible && img.OriginalDipDiagonal > 0)
                    .ToList<IHasMugshotImage>();

                if (!visibleImages.Any())
                {
                    foreach (var img in imagesToProcess)
                    {
                        img.ImageWidth = 0;
                        img.ImageHeight = 0;
                    }

                    layout?.Mark("No visible images with dimensions");
                    return;
                }

                if (ViewModel.NpcsViewIsZoomLocked || ViewModel.NpcsViewHasUserManuallyZoomed)
                {
                    double sumOfDiagonals = visibleImages.Sum(img => img.OriginalDipDiagonal);
                    double averageOriginalDipDiagonal = sumOfDiagonals / visibleImages.Count;
                    if (averageOriginalDipDiagonal <= 0) averageOriginalDipDiagonal = 100.0;

                    double userZoomFactor = ViewModel.NpcsViewZoomLevel / 100.0;

                    foreach (var img in imagesToProcess)
                    {
                        if (img.IsVisible && img.OriginalDipDiagonal > 0)
                        {
                            double individualScaleFactor =
                                (averageOriginalDipDiagonal / img.OriginalDipDiagonal) * userZoomFactor;
                            img.ImageWidth = img.OriginalDipWidth * individualScaleFactor;
                            img.ImageHeight = img.OriginalDipHeight * individualScaleFactor;
                        }
                        else
                        {
                            img.ImageWidth = 0;
                            img.ImageHeight = 0;
                        }
                    }
                }
                else
                {
                    var availableHeight = ImageDisplayScrollViewer.ViewportHeight;
                    var availableWidth = ImageDisplayScrollViewer.ViewportWidth;

                    if (availableHeight > 0 && availableWidth > 0)
                    {
                        // Get the singleton ImagePacker instance from the service locator.
                        var imagePacker = Locator.Current.GetService<ImagePacker>();
                        if (imagePacker == null)
                        {
                            layout?.Mark("Image packer unavailable", error: true);
                            Debug.WriteLine("NpcsView.RefreshImageSizes: ImagePacker service could not be resolved.");
                            return;
                        }

                        var imagesForPacker =
                            new ObservableCollection<IHasMugshotImage>(imagesToProcess.Cast<IHasMugshotImage>());

                        // Call the instance method on the retrieved service.
                        double packerScaleFactor = imagePacker.FitOriginalImagesToContainer(
                            imagesForPacker,
                            availableHeight,
                            availableWidth,
                            _mugshotMargin,
                            ViewModel.NormalizeImageDimensions,
                            ViewModel.MaxMugshotsToFit
                        );
                        ViewModel.NpcsViewZoomLevel = packerScaleFactor * 100.0;
                    }
                }

                if (layout == null) return;
                layout.Mark("Size gallery images", $"With dimensions={visibleImages.Count}");
                // Loaded runs after pending binding and layout. Check a real item container
                // without forcing a synchronous layout pass or assuming it reached the monitor.
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (!ReferenceEquals(ViewModel?.CurrentNpcAppearanceMods, imagesToProcess))
                    {
                        layout.Mark("Gallery replaced before layout check");
                        return;
                    }
                    var first = imagesToProcess.FirstOrDefault(m => m.IsVisible && m.ImageWidth > 0 && m.ImageHeight > 0);
                    var item = first == null ? null :
                        AppearanceModsItemsControl.ItemContainerGenerator.ContainerFromItem(first) as FrameworkElement;
                    layout.Mark("Gallery layout check",
                        $"First tile visible and sized={item is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 }}, " +
                        $"loading={imagesToProcess.Count(m => m.IsVisible && m.IsLoading)}");
                }));
            }), DispatcherPriority.Loaded);
        }

        private void Image_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not VM_NpcsMenuMugshot vm)
                return;

            // Ctrl+Shift+RClick → 3D preview popup. Checked first so the
            // more specific shortcut wins over plain Ctrl+RClick (the
            // modifier check is equality, not bitwise containment).
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                vm.Show3DPreviewCommand.CanExecute.Take(1).Subscribe(canExecute =>
                {
                    if (canExecute)
                    {
                        vm.Show3DPreviewCommand.Execute(Unit.Default).Subscribe()
                            .DisposeWith(_viewBindings);
                    }
                }).DisposeWith(_viewBindings);
                e.Handled = true;
                return;
            }

            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                vm.ToggleFullScreenCommand.CanExecute.Take(1).Subscribe(canExecute =>
                {
                    if (canExecute)
                    {
                        vm.ToggleFullScreenCommand.Execute(Unit.Default).Subscribe()
                            .DisposeWith(_viewBindings);
                    }
                }).DisposeWith(_viewBindings);
                e.Handled = true;
            }
        }

        /// <summary>Ctrl+LClick or Shift+LClick anywhere on a tile toggles its compare
        /// checkbox instead of selecting the appearance — a much larger target than the
        /// corner checkbox. Bubbling (not Preview) so clicks the checkbox itself or a
        /// Live Tile orbit-drag already handled are left alone; marking the event handled
        /// keeps the Border's SelectCommand trigger from firing.</summary>
        private void MugshotGrid_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement { DataContext: VM_NpcsMenuMugshot vm })
                return;

            var modifiers = Keyboard.Modifiers;
            if (modifiers != ModifierKeys.Control && modifiers != ModifierKeys.Shift)
                return;

            vm.IsCheckedForCompare = !vm.IsCheckedForCompare;
            e.Handled = true;
        }

        /// <summary>Classifies the tile's displayed image (curated / FaceFinder /
        /// auto-generated) just before its context menu is built, so the Delete
        /// Mugshot entry can name and target the right one. Done here rather than
        /// reactively in the VM because the auto-generated test reads the PNG's
        /// metadata chunk — cheap once per right-click, expensive across a gallery
        /// of tiles reloading their images.</summary>
        private void MugshotBorder_OnContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: VM_NpcsMenuMugshot vm })
            {
                vm.RefreshVisibleMugshotSource();
            }
        }


        private void ZoomPercentageTextBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (ViewModel == null || !(sender is TextBox textBox)) return;
            double currentValue = ViewModel.NpcsViewZoomLevel;
            double change = (e.Delta > 0 ? 1 : -1) * _zoomStepPercentage;

            ViewModel.NpcsViewHasUserManuallyZoomed = true;
            ViewModel.NpcsViewZoomLevel =
                Math.Max(_minZoomPercentage, Math.Min(_maxZoomPercentage, currentValue + change));

            var binding = textBox.GetBindingExpression(TextBox.TextProperty);
            binding?.UpdateSource();
            textBox.CaretIndex = textBox.Text.Length;
            textBox.SelectAll();
            e.Handled = true;
        }

        // Make sure to dispose _viewBindings if the UserControl is unloaded or disposed
        // For ReactiveUserControl, WhenActivated handles many cases, but if you have subscriptions
        // outside of it, you might need an explicit Dispose pattern or Unloaded event.
        // For simplicity, I'm assuming WhenActivated covers most UI-related subscriptions.
    }
}