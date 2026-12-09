// ViewModels/VM_SplashScreen.cs

using System.Collections.Concurrent;
using System.Reactive;
using System.Reactive.Threading.Tasks;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;
using System.Windows.Threading;
using NPC_Plugin_Chooser_2.Views; // Required for Dispatcher
using System.Windows; // Required for Application
using System.Diagnostics; // Required for Stopwatch
using System;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using System.Threading; // Required for TimeSpan

namespace NPC_Plugin_Chooser_2.View_Models;

public class VM_SplashScreen : ReactiveObject, IDisposable
{
    [Reactive] public string ProgramVersion { get; private set; }
    [Reactive] public double ProgressValue { get; private set; }
    [Reactive] public string OperationText { get; private set; }
    [Reactive] public string? FooterMessage { get; private set; }
    [Reactive] public string? StepText { get; private set; }
    [Reactive] public string ElapsedTimeString { get; private set; } // New property for the timer

    private readonly ConcurrentBag<(int Seq, InitializationWarning Warning)> _pendingWarnings = new();
    private int _warningSeq;

    public ReactiveCommand<Unit, Unit> OkCommand { get; }

    public string ImagePath => "pack://application:,,,/Resources/SplashScreenImage.png";

    private readonly System.Reactive.Disposables.CompositeDisposable _disposables = new();

    private readonly Subject<string> _progressSubject = new();

    private readonly Dispatcher _dispatcher;
    private Window? _window; // Reference to the window
    private readonly DispatcherTimer _timer; // New timer
    private readonly Stopwatch _stopwatch; // New stopwatch

    private int _itemsProcessedInStep;
    private int _totalItemsInStep = 1; // Default to 1 to avoid division by zero

    public Interaction<Unit, Unit> RequestOpen { get; } = new();
    public Interaction<Unit, Unit> RequestClose { get; } = new();

    public VM_SplashScreen(string programVersion)
    {
        ProgramVersion = programVersion;
        OperationText = L.T("Main.Splash.Initializing");
        ProgressValue = 0;
        ElapsedTimeString = L.F("Main.Splash.Elapsed", TimeSpan.Zero); // Initial value
        _dispatcher = Dispatcher.CurrentDispatcher;

        // --- Start of new code ---
        _stopwatch = Stopwatch.StartNew();
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += (sender, args) => { ElapsedTimeString = L.F("Main.Splash.Elapsed", _stopwatch.Elapsed); };
        _timer.Start();
        // --- End of new code ---

        // --- OPTIMIZATION: Set up the throttled subscription ---
        _progressSubject
            .Throttle(TimeSpan.FromMilliseconds(100)) // Only push an update at most every 100ms
            .ObserveOn(RxApp.MainThreadScheduler) // Ensure the final update runs on the UI thread
            .Subscribe(message =>
            {
                // This code now runs on the UI thread, at most 10 times per second
                double newPercentage = ((double)_itemsProcessedInStep / _totalItemsInStep) * 100.0;
                ProgressValue = Math.Min(100, newPercentage); // Clamp to 100%
                OperationText = message;
            }).DisposeWith(_disposables);
        ;

        _progressSubject.DisposeWith(_disposables);
        // ---

        OkCommand = ReactiveCommand.CreateFromTask(async () => { await CloseSplashScreenAsync(); })
            .DisposeWith(_disposables);
        ;
    }

    public void UpdateProgress(double percent, string message)
    {
        if (_dispatcher.CheckAccess())
        {
            ProgressValue = percent;
            OperationText = message;
        }
        else
        {
            _dispatcher.Invoke(() =>
            {
                ProgressValue = percent;
                OperationText = message;
            }, DispatcherPriority.Send);
        }
    }

    /// <summary>
    /// A thread-safe, throttled method to report progress.
    /// </summary>
    public void IncrementProgress(string message)
    {
        // This part is now super fast. It just increments a number
        // and pushes a message into a queue. No UI work is done here.
        System.Threading.Interlocked.Increment(ref _itemsProcessedInStep);
        _progressSubject.OnNext(message);
    }

    /// <summary>
    /// Creates a fresh splash‐screen VM + window, shows it, and returns the VM.
    /// Can be shown as a modal window that disables the main window.
    /// </summary>
    public static VM_SplashScreen InitializeAndShow(string programVersion, string? footerMessage = null,
        bool isModal = false, bool keepTopMost = false)
    {
        var vm = new VM_SplashScreen(programVersion)
        {
            FooterMessage = footerMessage,
        };
        var window = new SplashScreenWindow { DataContext = vm };

        vm._window = window;

        // Set owner and handle modal behavior
        Window? owner = Application.Current?.MainWindow;
        if (owner != null && owner.IsVisible)
        {
            window.Owner = owner;
            if (isModal)
            {
                // Disable owner to block input, but don't block the UI thread
                owner.IsEnabled = false;
            }
        }

        if (!isModal)
        {
            window.Topmost = true;
            window.Activated += (sender, args) =>
            {
                if (sender is SplashScreenWindow activatedWindow && !keepTopMost)
                {
                    activatedWindow.Topmost = false;
                }
            };
        }

        // Always use Show() so the UI thread is not blocked
        window.Show();

        return vm;
    }

    public async Task OpenSplashScreenAsync()
    {
        await RequestOpen.Handle(Unit.Default).ToTask();
        await Task.Yield();
    }

    public void UpdateStep(string stepMessage, int totalItemsInStep = 1)
    {
        Action updateAction = () =>
        {
            StepText = stepMessage;
            ProgressValue = 0; // Reset progress for the new step
            OperationText = L.T("Main.Splash.PleaseWait"); // Reset operation text

            // --- ADD THESE LINES ---
            _itemsProcessedInStep = 0;
            _totalItemsInStep =
                totalItemsInStep > 0 ? totalItemsInStep : 1; // Ensure at least 1 to avoid division by zero
            // --- END ---
        };

        if (_dispatcher.CheckAccess())
        {
            updateAction();
        }
        else
        {
            _dispatcher.Invoke(updateAction, DispatcherPriority.Send);
        }
    }

    /// <summary>
    /// Closes the splash screen window and re-enables the owner if it was disabled.
    /// </summary>
    public async Task CloseSplashScreenAsync()
    {
        var rendered = RenderPendingWarnings();
        if (!string.IsNullOrEmpty(rendered))
        {
            ScrollableMessageBox.Show(rendered, L.T("Main.Splash.InitializationWarningTitle"));
        }

        Dispose();

        Action closeAction = () =>
        {
            // --- Start of modified code ---
            _timer.Stop();
            _stopwatch.Stop();
            // --- End of modified code ---

            if (_window != null)
            {
                // Re-enable the owner if it exists and was disabled
                if (_window.Owner != null && !_window.Owner.IsEnabled)
                {
                    _window.Owner.IsEnabled = true;
                }

                _window.Close();
            }
        };

        if (_dispatcher.CheckAccess())
        {
            closeAction();
        }
        else
        {
            await _dispatcher.InvokeAsync(closeAction);
        }

        await Task.Yield();
    }

    /// <summary>
    /// Queues a structured warning to be displayed (grouped by root cause) when the splash closes.
    /// </summary>
    public void ReportWarning(InitializationWarning warning)
    {
        if (warning == null) return;
        int seq = Interlocked.Increment(ref _warningSeq);
        _pendingWarnings.Add((seq, warning));
    }

    /// <summary>
    /// Keeps the splash screen open and displays the provided messages. Each message is
    /// wrapped as a <see cref="GenericWarning"/> (which never pools with anything else).
    /// </summary>
    public void ShowMessagesOnClose(IEnumerable<string> messages)
    {
        foreach (var message in messages)
        {
            if (string.IsNullOrEmpty(message)) continue;
            ReportWarning(new GenericWarning(message));
        }
    }

    /// <summary>
    /// Keeps the splash screen open and displays a single message.
    /// </summary>
    public void ShowMessagesOnClose(string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        ReportWarning(new GenericWarning(message));
    }

    /// <summary>
    /// Groups pending warnings by (concrete type, GroupKey) and renders each group through
    /// its type-specific renderer. Group order is first-arrival (min seq within group).
    /// </summary>
    private string RenderPendingWarnings()
    {
        if (_pendingWarnings.IsEmpty) return string.Empty;

        var snapshot = _pendingWarnings.ToList();
        var groups = snapshot
            .GroupBy(x => (x.Warning.GetType(), x.Warning.GroupKey))
            .Select(g =>
            {
                var ordered = g.OrderBy(x => x.Seq).ToList();
                var warnings = ordered.Select(x => x.Warning).ToList();
                var rendered = warnings[0].Render(warnings);
                return (MinSeq: ordered[0].Seq, Rendered: rendered);
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Rendered))
            .OrderBy(x => x.MinSeq)
            .Select(x => x.Rendered);

        return string.Join(Environment.NewLine + Environment.NewLine, groups);
    }

    /// <summary>
    /// Cleans up the Rx subscription.
    /// </summary>
    public void Dispose()
    {
        _disposables.Dispose();
    }
}