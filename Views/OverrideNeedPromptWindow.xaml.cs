using System.Windows;

namespace NPC_Plugin_Chooser_2.Views;

/// <summary>
/// One prompt per startup or refresh listing appearance mods whose NPCs need the mod's non-NPC
/// overrides (see BackEnd/OverrideNeedDetector). Pure view: the caller
/// (VM_Mods.OfferOverrideHandlingForNewFindings) applies the choices when ShowDialog returns true;
/// "Ask Me Later" changes nothing, so the same mods are offered again next time.
/// </summary>
public partial class OverrideNeedPromptWindow : Window
{
    public OverrideNeedPromptWindow()
    {
        InitializeComponent();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
