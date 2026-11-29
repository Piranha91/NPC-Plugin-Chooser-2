using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using FluentAssertions;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.Views;
using ReactiveUI;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Integration;

[Collection(NpcChooserIntegrationCollection.Name)]
public class NpcIssueReportMenuTests
{
    private readonly WpfStaFixture _sta;
    public NpcIssueReportMenuTests(WpfStaFixture sta) => _sta = sta;

    // Loads compiled XAML on an STA thread, without launching the app or opening report dialogs.
    [Fact]
    public Task ContextMenu_BindsParentCommandAndPassesItsOwnNpcRow() => _sta.RunOnStaAsync(async () =>
    {
        using var guard = new StaticStateGuard();
        // App/theme resources unrelated to this menu are absent in the lightweight WPF host.
        var resources = new ResourceDictionary
        {
            ["Lock3DViewToggleStyle"] = new Style(typeof(ToggleButton)),
            [typeof(MenuItem)] = new Style(typeof(MenuItem))
        };
        Application.Current.Resources.MergedDictionaries.Add(resources);
        try
        {
            object clickedRow = new();
            object? received = null;
            using var command = ReactiveCommand.Create<object>(row => { received = row; });
            var view = new NpcsView();
            var proxy = (FrameworkElement)view.Resources["DataContextProxy"];
            proxy.DataContext = new MenuCommands(command);
            var list = (ListBox)view.FindName("NpcListBox");
            var rowBorder = (Border)list.ItemTemplate.LoadContent();
            rowBorder.DataContext = clickedRow;
            var menu = rowBorder.ContextMenu;
            menu.PlacementTarget = rowBorder;
            menu.DataContext = clickedRow;
            menu.ApplyTemplate();
            menu.Measure(new Size(400, 400));
            menu.Arrange(new Rect(0, 0, 400, 400));
            menu.Opacity = 0;
            menu.IsOpen = true;
            try
            {
                await menu.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                var item = menu.Items.OfType<MenuItem>().Single(x => Equals(x.Header, "Generate Issue Report"));
                item.GetBindingExpression(MenuItem.CommandProperty)!.UpdateTarget();
                item.GetBindingExpression(MenuItem.CommandParameterProperty)!.UpdateTarget();

                menu.Items[menu.Items.Count - 1].Should().BeSameAs(item);
                item.Command.Should().BeSameAs(command);
                item.CommandParameter.Should().BeSameAs(clickedRow);
                item.Command.Execute(item.CommandParameter);
                received.Should().BeSameAs(clickedRow);
                // Recycled containers must use the current row, not stale menu data.
                object nextRow = new();
                rowBorder.DataContext = nextRow;
                item.GetBindingExpression(MenuItem.CommandParameterProperty)!.UpdateTarget();
                item.Command.Execute(item.CommandParameter);
                received.Should().BeSameAs(nextRow);
            }
            finally { menu.IsOpen = false; }
        }
        finally { Application.Current.Resources.MergedDictionaries.Remove(resources); }
    });

    public sealed record MenuCommands(ICommand GenerateIssueReportCommand);
}
