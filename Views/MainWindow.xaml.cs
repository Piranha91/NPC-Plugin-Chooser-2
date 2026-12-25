// MainWindow.xaml.cs
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using NPC_Plugin_Chooser_2.BackEnd.CharacterViewerHost;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Themes;
using ReactiveUI;
using Splat;

namespace NPC_Plugin_Chooser_2.Views
{
    public partial class MainWindow : ReactiveWindow<VM_MainWindow>
    {
        private Settings _appSettings; // Store a reference to the settings
        public MainWindow()
        {
            InitializeComponent();

            // Resolve ViewModel via Splat/Autofac
            ViewModel = Locator.Current.GetService<VM_MainWindow>();
            if (ViewModel == null)
            {
                MessageBox.Show(
                    L.T("Main.ViewModelMissing.Message"),
                    L.T("Main.ViewModelMissing.Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }
            
            _appSettings = Locator.Current.GetService<Settings>(); // Resolve settings instance

            // --- Apply Stored Window Settings on Load ---
            ApplyWindowSettings();

            // Window-wide Back/Forward navigation (Alt+Left/Right, mouse XButton1/XButton2)
            // and the hidden diagnostic shortcut (Ctrl+Alt+Shift+M).
            PreviewKeyDown += OnMainWindowPreviewKeyDown;
            PreviewMouseDown += OnMainWindowPreviewMouseDown;

            // All bindings & subscriptions live here
            this.WhenActivated(disposables =>
            {
                // Ctrl+Shift+C clears the search filters of whichever tab is on screen.
                // Resolved per keypress off CurrentViewModel, so it follows the active tab
                // without any per-view wiring; tabs whose VM has no search menu ignore it.
                SearchFilterHotkey.Attach(this, () => ViewModel?.CurrentViewModel as ISearchFilterHost)
                    .DisposeWith(disposables);

                // 1) Host your inner view
                this.OneWayBind(ViewModel,
                                vm => vm.CurrentViewModel,
                                v  => v.ViewModelViewHost.ViewModel)
                    .DisposeWith(disposables);

                // 2) Tab-selection bindings
                this.Bind(ViewModel,
                          vm => vm.IsNpcsTabSelected,
                          v  => v.NpcsRadioButton.IsChecked)
                    .DisposeWith(disposables);
                this.Bind(ViewModel,
                          vm => vm.IsModsTabSelected,
                          v  => v.ModsRadioButton.IsChecked)
                    .DisposeWith(disposables);
                this.Bind(ViewModel,
                          vm => vm.IsModIssuesTabSelected,
                          v  => v.ModIssuesRadioButton.IsChecked)
                    .DisposeWith(disposables);
                this.Bind(ViewModel,
                        vm => vm.IsSummaryTabSelected,
                        v  => v.SummaryRadioButton.IsChecked)
                    .DisposeWith(disposables);
                this.Bind(ViewModel,
                          vm => vm.IsSettingsTabSelected,
                          v  => v.SettingsRadioButton.IsChecked)
                    .DisposeWith(disposables);
                this.Bind(ViewModel,
                          vm => vm.IsRunTabSelected,
                          v  => v.RunRadioButton.IsChecked)
                    .DisposeWith(disposables);
                this.Bind(ViewModel,
                          vm => vm.IsValidateTabSelected,
                          v  => v.ValidateRadioButton.IsChecked)
                    .DisposeWith(disposables);

                // 3) Enable/disable the “other” tabs
                this.WhenAnyValue(x => x.ViewModel.AreOtherTabsEnabled)
                    .Do(enabled =>
                    {
                        NpcsRadioButton.IsEnabled      = enabled;
                        ModsRadioButton.IsEnabled      = enabled;
                        ModIssuesRadioButton.IsEnabled = enabled;
                        SummaryRadioButton.IsEnabled   = enabled;
                        RunRadioButton.IsEnabled       = enabled;
                        ValidateRadioButton.IsEnabled  = enabled;
                        // Settings remains always enabled
                    })
                    .Subscribe()
                    .DisposeWith(disposables);

                // 4) Grey-out the text when they go disabled
                this.WhenAnyValue(x => x.ViewModel.AreOtherTabsEnabled)
                    .Subscribe(enabled =>
                    {
                        if (enabled)
                        {
                            // Clear to let your style/template restore normal look
                            NpcsRadioButton.ClearValue(Control.ForegroundProperty);
                            ModsRadioButton.ClearValue(Control.ForegroundProperty);
                            ModIssuesRadioButton.ClearValue(Control.ForegroundProperty);
                            SummaryRadioButton.ClearValue(Control.ForegroundProperty);
                            RunRadioButton.ClearValue(Control.ForegroundProperty);
                            ValidateRadioButton.ClearValue(Control.ForegroundProperty);
                        }
                        else
                        {
                            // Use the system’s gray‐text brush
                            NpcsRadioButton.SetResourceReference(
                                Control.ForegroundProperty,
                                SystemColors.GrayTextBrushKey);
                            ModsRadioButton.SetResourceReference(
                                Control.ForegroundProperty,
                                SystemColors.GrayTextBrushKey);
                            ModIssuesRadioButton.SetResourceReference(
                                Control.ForegroundProperty,
                                SystemColors.GrayTextBrushKey);
                            SummaryRadioButton.SetResourceReference(
                                Control.ForegroundProperty,
                                SystemColors.GrayTextBrushKey);
                            RunRadioButton.SetResourceReference(
                                Control.ForegroundProperty,
                                SystemColors.GrayTextBrushKey);
                            ValidateRadioButton.SetResourceReference(
                                Control.ForegroundProperty,
                                SystemColors.GrayTextBrushKey);
                        }
                    })
                    .DisposeWith(disposables);
                
                // --- Save Window Settings on Close ---
                // Handle the Window.Closing event
                Observable.FromEventPattern<CancelEventArgs>(this, nameof(Closing))
                    .Subscribe(args => SaveWindowSettings())
                    .DisposeWith(disposables);

                // Tab style switching
                this.WhenAnyValue(x => x.ViewModel.TabStyle)
                    .Where(style => style != null)
                    .Subscribe(style => ApplyTabStyle(style))
                    .DisposeWith(disposables);
            });
        }
        
        private void ApplyTabStyle(string style)
        {
            var templateKey = style == "Underline" ? "UnderlineTabTemplate" : "BoxTabTemplate";
            if (Resources[templateKey] is ControlTemplate template)
            {
                NpcsRadioButton.Template = template;
                ModsRadioButton.Template = template;
                ModIssuesRadioButton.Template = template;
                SummaryRadioButton.Template = template;
                SettingsRadioButton.Template = template;
                RunRadioButton.Template = template;
                ValidateRadioButton.Template = template;
            }
        }

        private void ApplyWindowSettings()
        {
            if (_appSettings == null) return;

            // Restore window state first, then size/position
            // Important: Set state AFTER size/position if restoring from maximized/minimized
            // to avoid issues where size doesn't apply correctly.
            // Or, set size/pos, then state. Let's try size/pos then state.

            this.Width = _appSettings.MainWindowWidth;
            this.Height = _appSettings.MainWindowHeight;
            this.Top = _appSettings.MainWindowTop;
            this.Left = _appSettings.MainWindowLeft;

            // Ensure the window is on a visible screen
            Rect windowRect = new Rect(this.Left, this.Top, this.Width, this.Height);
            bool onScreen = false;
            foreach (var screen in System.Windows.Forms.Screen.AllScreens) // Requires reference to System.Windows.Forms
            {
                System.Drawing.Rectangle screenRect = screen.WorkingArea;
                if (screenRect.IntersectsWith(new System.Drawing.Rectangle((int)windowRect.X, (int)windowRect.Y, (int)windowRect.Width, (int)windowRect.Height)))
                {
                    onScreen = true;
                    break;
                }
            }

            if (!onScreen)
            {
                // Window is off-screen, reset to default or center
                this.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                // Or reset to your defaults from Settings model if preferred
                // this.Width = _appSettings.MainWindowWidth; // (assuming defaults are sensible)
                // this.Height = _appSettings.MainWindowHeight;
            }


            // Restore state (Normal, Maximized). Avoid Minimized on startup.
            if (_appSettings.MainWindowState == WindowState.Minimized)
            {
                this.WindowState = WindowState.Normal; // Or restore previous non-minimized state if you store that too
            }
            else
            {
                this.WindowState = _appSettings.MainWindowState;
            }
            Debug.WriteLine($"Applied Window Settings: L:{Left} T:{Top} W:{Width} H:{Height} S:{WindowState}");
        }
        
        private void OnMainWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (TryHandleNavigationKey(e.Key, e.SystemKey, e.KeyboardDevice.Modifiers, ViewModel?.Navigation))
            {
                e.Handled = true;
                return;
            }

            // Ctrl+Alt+Shift+M — using all three modifiers + a non-prominent
            // letter to avoid clashing with platform / IME shortcuts.
            if (e.Key != Key.M) return;
            const ModifierKeys required = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;
            if ((Keyboard.Modifiers & required) != required) return;

            e.Handled = true;
            var runner = Locator.Current.GetService<MeshSurveyRunner>();
            if (runner == null)
            {
                MessageBox.Show(this,
                    "MeshSurveyRunner is not registered in the container.",
                    "Mesh Survey", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            var dlg = new MeshSurveyDialog(runner) { Owner = this };
            dlg.ShowDialog();
        }

        private void OnMainWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (TryHandleNavigationMouseButton(e.ChangedButton, ViewModel?.Navigation))
            {
                e.Handled = true;
            }
        }

        internal static bool TryHandleNavigationKey(
            Key key,
            Key systemKey,
            ModifierKeys modifiers,
            VM_NavigationHistory? history)
        {
            if (history == null || modifiers != ModifierKeys.Alt) return false;

            // When Alt is held, WPF reports e.Key as Key.System; the actual key is in e.SystemKey.
            var effectiveKey = key == Key.System ? systemKey : key;
            ICommand? command = effectiveKey switch
            {
                Key.Left => history.BackCommand,
                Key.Right => history.ForwardCommand,
                _ => null
            };

            return TryExecuteNavigationCommand(command);
        }

        internal static bool TryHandleNavigationMouseButton(
            MouseButton changedButton,
            VM_NavigationHistory? history)
        {
            if (history == null) return false;

            ICommand? command = changedButton switch
            {
                MouseButton.XButton1 => history.BackCommand,
                MouseButton.XButton2 => history.ForwardCommand,
                _ => null
            };

            return TryExecuteNavigationCommand(command);
        }

        private static bool TryExecuteNavigationCommand(ICommand? command)
        {
            if (command == null || !command.CanExecute(null)) return false;
            command.Execute(null);
            return true;
        }

        private void SaveWindowSettings()
        {
            if (_appSettings == null) return;

            // Save current state, size, and position
            // Important: If window is maximized or minimized, RestoreBounds gives the 'normal' dimensions.
            if (this.WindowState == WindowState.Normal)
            {
                _appSettings.MainWindowLeft = this.Left;
                _appSettings.MainWindowTop = this.Top;
                _appSettings.MainWindowWidth = this.Width;
                _appSettings.MainWindowHeight = this.Height;
            }
            else // Maximized or Minimized
            {
                // RestoreBounds contains the size and position of the window before it was maximized or minimized.
                _appSettings.MainWindowLeft = this.RestoreBounds.Left;
                _appSettings.MainWindowTop = this.RestoreBounds.Top;
                _appSettings.MainWindowWidth = this.RestoreBounds.Width;
                _appSettings.MainWindowHeight = this.RestoreBounds.Height;
            }
            _appSettings.MainWindowState = this.WindowState;
            Debug.WriteLine($"Saved Window Settings: L:{_appSettings.MainWindowLeft} T:{_appSettings.MainWindowTop} W:{_appSettings.MainWindowWidth} H:{_appSettings.MainWindowHeight} S:{_appSettings.MainWindowState}");

            // The actual saving to disk will be handled by VM_Settings.SaveAllSettings() on App.Exit
            // or if you have a dedicated save call here.
            // For now, we're just updating the in-memory _appSettings instance.
        }
    }
}
