using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using NPC_Plugin_Chooser_2.BackEnd;
using NPC_Plugin_Chooser_2.View_Models;

namespace NPC_Plugin_Chooser_2.Views;

/// <summary>
/// The third pre-run window (item N15 c): valid selections whose wig is carried in an outfit
/// that an installed SPID or SkyPatcher outfit line replaces. It removes no selection; it asks
/// what to do with the wig for the NPCs listed, or cancels the run.
/// </summary>
public partial class RuntimeOutfitWigWindow : Window
{
    public RuntimeOutfitWigWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Shows the window modally and returns the user's answer. Closing it with Esc or the title
    /// bar cancels the run. Call on the UI thread.
    /// </summary>
    public static RuntimeOutfitWigDecision Ask(IReadOnlyList<RuntimeOutfitWigCase> cases, bool canConvert)
    {
        var vm = new VM_RuntimeOutfitWigWindow(cases, canConvert);
        var window = new RuntimeOutfitWigWindow { DataContext = vm };
        TrySetOwner(window);

        void Close() => window.Close();
        vm.CloseRequested += Close;
        try
        {
            window.ShowDialog();
            return vm.Decision;
        }
        finally
        {
            vm.CloseRequested -= Close;
            vm.Dispose();
        }
    }

    private static void TrySetOwner(Window window)
    {
        try
        {
            var owner = Application.Current?.MainWindow
                        ?? Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
            if (owner != null && owner != window && owner.IsLoaded)
            {
                window.Owner = owner;
            }
        }
        catch (System.Exception ex)
        {
            Debug.WriteLine($"Could not set window owner: {ex.Message}");
        }
    }
}
