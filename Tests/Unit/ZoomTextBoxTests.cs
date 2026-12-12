using System;
using System.Collections.Generic;
using System.Reactive.Concurrency;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FluentAssertions;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Views;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// The zoom an automatic fit writes into the box is not a manual zoom; typed text is.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class ZoomTextBoxTests
{
    private readonly WpfStaFixture _sta;
    public ZoomTextBoxTests(WpfStaFixture sta) => _sta = sta;

    private static (Window Window, TextBox Box, TextBox Other) MakeWindow()
    {
        var box = new TextBox();
        var other = new TextBox();
        var panel = new StackPanel();
        panel.Children.Add(box);
        panel.Children.Add(other);
        var window = new Window { Content = panel, Width = 200, Height = 100, ShowActivated = true };
        window.Show();
        window.Activate();
        return (window, box, other);
    }

    [Fact]
    public Task TextWrittenByAnAutomaticFit_IsNotAUserEdit() => _sta.RunOnStaAsync(() =>
    {
        var (window, box, other) = MakeWindow();
        try
        {
            var time = new HistoricalScheduler();
            var edits = new List<string>();
            using var _ = ZoomTextBox.UserEdits(box, time).Subscribe(edits.Add);

            Keyboard.Focus(other);
            box.Text = "80.12"; // the fitted zoom, written by the binding
            time.AdvanceBy(TimeSpan.FromMilliseconds(400));

            edits.Should().BeEmpty();
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TextTheUserTyped_IsAUserEdit() => _sta.RunOnStaAsync(() =>
    {
        var (window, box, _) = MakeWindow();
        try
        {
            var time = new HistoricalScheduler();
            var edits = new List<string>();
            using var sub = ZoomTextBox.UserEdits(box, time).Subscribe(edits.Add);

            Keyboard.Focus(box);
            box.IsKeyboardFocusWithin.Should().BeTrue("the test needs a focused box");
            box.Text = "1";
            box.Text = "120.00"; // the binding rewrites each keystroke to the formatted value
            time.AdvanceBy(TimeSpan.FromMilliseconds(400));

            edits.Should().Equal("120.00");
        }
        finally { window.Close(); }
    });
}
