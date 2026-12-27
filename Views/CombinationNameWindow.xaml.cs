using System.Windows;
using System.Windows.Controls;

namespace NPC_Plugin_Chooser_2.Views;

/// <summary>Asks for the name a filter is saved under.</summary>
public partial class CombinationNameWindow : Window
{
    public CombinationNameWindow(string initialName)
    {
        InitializeComponent();
        NameBox.Text = initialName;
        NameBox.SelectAll();
    }

    /// <summary>The name entered, or null when the user cancelled.</summary>
    public static string? Ask(string initialName)
    {
        var window = new CombinationNameWindow(initialName);
        if (Application.Current?.MainWindow is { IsVisible: true } owner) window.Owner = owner;
        return window.ShowDialog() == true ? window.NameBox.Text : null;
    }

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e) =>
        SaveButton.IsEnabled = !string.IsNullOrWhiteSpace(NameBox.Text);

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
