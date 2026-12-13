using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace NPC_Plugin_Chooser_2.Views;

/// <summary>An editable filter whose suggestions are snapshotted each time the dropdown opens.</summary>
public sealed class FilterableSearchComboBox : ComboBox
{
    public static readonly DependencyProperty OptionsProviderProperty = DependencyProperty.Register(
        nameof(OptionsProvider), typeof(Func<IEnumerable<string>>), typeof(FilterableSearchComboBox),
        new PropertyMetadata(null, (d, _) => d.SetCurrentValue(IsDropDownOpenProperty, false)));

    public Func<IEnumerable<string?>>? OptionsProvider
    {
        get => (Func<IEnumerable<string?>>?)GetValue(OptionsProviderProperty);
        set => SetValue(OptionsProviderProperty, value);
    }

    private string[] _options = [];
    private bool _updatingItems;
    private bool _refreshPending;

    public FilterableSearchComboBox()
    {
        IsEditable = true;
        IsTextSearchEnabled = false;
        IsSynchronizedWithCurrentItem = false;
        StaysOpenOnEdit = true;
    }

    protected override void OnDropDownOpened(EventArgs e)
    {
        _options = OptionsProvider?.Invoke()
            .OfType<string>()
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];

        // Reopening with a complete name offers the full list again.
        string query = Text?.Trim() ?? string.Empty;
        UpdateSuggestions(_options.Contains(query, StringComparer.OrdinalIgnoreCase) ? string.Empty : query);
        base.OnDropDownOpened(e);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property != TextProperty || _updatingItems || _refreshPending ||
            (!IsDropDownOpen && !IsKeyboardFocusWithin))
        {
            return;
        }

        // Wait until WPF has finished processing the edit or committing a selection.
        bool wasOpen = IsDropDownOpen;
        _refreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            _refreshPending = false;
            if (OptionsProvider == null || Equals(SelectedItem, Text)) return;

            if (IsDropDownOpen)
            {
                UpdateSuggestions(Text?.Trim() ?? string.Empty);
            }
            else if (!wasOpen && IsKeyboardFocusWithin && !string.IsNullOrWhiteSpace(Text))
            {
                // Opening an editable ComboBox selects all text by default.
                var editor = GetTemplateChild("PART_EditableTextBox") as TextBox;
                int selectionStart = editor?.SelectionStart ?? 0;
                int selectionLength = editor?.SelectionLength ?? 0;
                SetCurrentValue(IsDropDownOpenProperty, true);
                editor?.Select(selectionStart, selectionLength);
            }
        }));
    }

    private void UpdateSuggestions(string query)
    {
        string[] matches = query.Length == 0
            ? _options
            : _options.Where(name => name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        // WPF clears Text when a previous selection is removed. Keep the search text
        // and caret when editing a pick or replacing the suggestions.
        string text = Text;
        var editor = GetTemplateChild("PART_EditableTextBox") as TextBox;
        int selectionStart = editor?.SelectionStart ?? 0;
        int selectionLength = editor?.SelectionLength ?? 0;

        _updatingItems = true;
        try
        {
            if (SelectedItem != null && !Equals(SelectedItem, text))
            {
                SetCurrentValue(SelectedIndexProperty, -1);
            }

            if (!Items.Cast<string>().SequenceEqual(matches))
            {
                SetCurrentValue(ItemsSourceProperty, matches);
            }

            if (Text != text)
            {
                SetCurrentValue(TextProperty, text);
                editor?.Select(selectionStart, selectionLength);
            }
        }
        finally
        {
            _updatingItems = false;
        }
    }
}
