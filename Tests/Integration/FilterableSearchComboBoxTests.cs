using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Threading;
using FluentAssertions;
using NPC_Plugin_Chooser_2.Views;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

[Collection(NpcChooserIntegrationCollection.Name)]
public class FilterableSearchComboBoxTests(WpfStaFixture sta)
{
    [Theory]
    [InlineData(null)]
    [InlineData("Dark")]
    [InlineData("Light")]
    [InlineData("Tokyo Night")]
    [InlineData("GitHub Light")]
    public Task TypingAfterAPickPreservesTheBoundTextAndNarrowsSuggestions(string? theme) => sta.RunOnStaAsync(async () =>
    {
        string[] options = ["Expressive NPCs", "Pandorable NPCs", "Bijin AIO", "BIJIN AIO"];
        var searchText = new TextBox();
        var combo = new FilterableSearchComboBox { OptionsProvider = () => options };
        combo.SetBinding(ComboBox.TextProperty, new Binding(nameof(TextBox.Text))
        {
            Source = searchText,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });

        var window = new Window { Content = combo, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        if (theme != null)
        {
            using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Themes", theme + ".xaml"));
            window.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(stream));
            combo.SetResourceReference(FrameworkElement.StyleProperty, typeof(ComboBox));
        }

        window.Show();
        try
        {
            await combo.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            combo.IsDropDownOpen = true;
            combo.Items.Cast<string>().Should().Equal("Bijin AIO", "Expressive NPCs", "Pandorable NPCs");

            combo.SelectedItem = "Bijin AIO";
            searchText.Text.Should().Be("Bijin AIO");

            var editor = (TextBox)combo.Template.FindName("PART_EditableTextBox", combo);
            editor.SetCurrentValue(TextBox.TextProperty, "npcs");
            editor.Select(4, 0);
            await combo.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);

            combo.SelectedItem.Should().BeNull();
            combo.Items.Cast<string>().Should().Equal("Expressive NPCs", "Pandorable NPCs");
            searchText.Text.Should().Be("npcs");
            editor.SelectionStart.Should().Be(4);

            searchText.Text = string.Empty;
            await combo.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            combo.Text.Should().BeEmpty();
            combo.Items.Cast<string>().Should().Equal("Bijin AIO", "Expressive NPCs", "Pandorable NPCs");

            combo.IsDropDownOpen = false;
            options = ["Fresh Faces"];
            combo.IsDropDownOpen = true;
            combo.Items.Cast<string>().Should().Equal("Fresh Faces");
        }
        finally
        {
            combo.IsDropDownOpen = false;
            window.Close();
        }
    });
}
