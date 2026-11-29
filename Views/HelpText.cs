using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using NPC_Plugin_Chooser_2.View_Models.Help;

namespace NPC_Plugin_Chooser_2.Views;

/// <summary>
/// <c>local:HelpText.Runs="{Binding Runs}"</c> fills a TextBlock with a help paragraph's styled
/// runs (TextBlock.Inlines cannot be bound directly).
/// </summary>
public static class HelpText
{
    public static readonly DependencyProperty RunsProperty = DependencyProperty.RegisterAttached(
        "Runs", typeof(IReadOnlyList<HelpRun>), typeof(HelpText),
        new PropertyMetadata(null, OnRunsChanged));

    public static IReadOnlyList<HelpRun>? GetRuns(DependencyObject d) => (IReadOnlyList<HelpRun>?)d.GetValue(RunsProperty);
    public static void SetRuns(DependencyObject d, IReadOnlyList<HelpRun>? value) => d.SetValue(RunsProperty, value);

    private static readonly FontFamily Monospace = new("Consolas");

    private static void OnRunsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock block) return;
        block.Inlines.Clear();
        if (e.NewValue is not IReadOnlyList<HelpRun> runs) return;
        foreach (var r in runs)
        {
            var run = new Run(r.Text);
            switch (r.Style)
            {
                case HelpRunStyle.Bold: run.FontWeight = FontWeights.SemiBold; break;
                case HelpRunStyle.Italic: run.FontStyle = FontStyles.Italic; break;
                case HelpRunStyle.Code: run.FontFamily = Monospace; break;
            }
            block.Inlines.Add(run);
        }
    }
}
