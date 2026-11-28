using System.IO;
using System.Reactive.Linq;
using System.Text;
using Microsoft.Win32;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.Views;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace NPC_Plugin_Chooser_2.View_Models;

public partial class VM_Validate
{
    private readonly NpcIssueReport _issueReport;
    [Reactive] public bool IsGeneratingIssueReport { get; private set; }

    public async Task GenerateIssueReportAsync(FormKey npcKey, string displayName, Action synchronizeSettings)
    {
        if (IsGeneratingIssueReport || await ValidateOutputCommand.IsExecuting.FirstAsync() || _lazyRunVm.Value.IsRunning)
        {
            ScrollableMessageBox.ShowWarning("Wait for the current patch run or validation to finish, then generate the issue report.", "Generate Issue Report");
            return;
        }

        var save = new SaveFileDialog
        {
            Title = "Save NPC Issue Report",
            Filter = "Text report (*.txt)|*.txt",
            DefaultExt = ".txt",
            AddExtension = true,
            FileName = NpcIssueReport.SuggestFileName(displayName, npcKey)
        };
        if (save.ShowDialog() != true) return;

        IsGeneratingIssueReport = true;
        try
        {
            // Sync only after the busy guard; a report must not alter the model during patching.
            synchronizeSettings();
            using var cts = new CancellationTokenSource();
            using var progressVm = new VM_ProgressWindow
            {
                Title = "Generating Issue Report",
                StatusMessage = "Collecting NPC details...",
                IsIndeterminate = true
            };
            var window = new ProgressWindow { ViewModel = progressVm };
            TrySetOwner(window);
            using var cancel = progressVm.WhenAnyValue(x => x.IsCancellationRequested)
                .Where(requested => requested).Subscribe(_ => cts.Cancel());
            var progress = new Progress<(int current, int total, string message)>(p =>
            {
                if (cts.IsCancellationRequested) return;
                progressVm.StatusMessage = p.message;
                progressVm.IsIndeterminate = p.total <= 0;
                progressVm.ProgressMaximum = Math.Max(1, p.total);
                progressVm.ProgressValue = p.current;
            });

            NpcIssueReportResult? report = null;
            Exception? failure = null;
            bool finished = false;
            // Closing requests cancellation but stays modal until readers are released.
            window.Closing += (_, e) =>
            {
                if (finished) return;
                e.Cancel = true;
                cts.Cancel();
                progressVm.StatusMessage = "Cancelling...";
                progressVm.CanCancel = false;
            };
            window.Loaded += async (_, _) =>
            {
                try
                {
                    report = await Task.Run(() => _issueReport.Generate(npcKey, displayName,
                        _outputWrittenThisSession, progress, cts.Token), cts.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { failure = ex; }
                finally { finished = true; window.Close(); }
            };
            window.ShowDialog();
            if (failure != null) throw failure;
            if (report == null || cts.IsCancellationRequested) return;

            await File.WriteAllTextAsync(save.FileName, report.Text, new UTF8Encoding(false));
            var message = $"Issue report saved to:\n{save.FileName}";
            if (report.Recommendations.Count > 0)
                message += "\n\nAutomatic fix recommendation\n\n" + string.Join("\n\n", report.Recommendations);
            // Full results stay in the file; do not open the validator's findings table.
            ScrollableMessageBox.Show(message, "NPC Issue Report");
        }
        catch (Exception ex)
        {
            ScrollableMessageBox.ShowError("The issue report could not be saved.\n" + ex.Message, "Generate Issue Report");
        }
        finally { IsGeneratingIssueReport = false; }
    }
}
