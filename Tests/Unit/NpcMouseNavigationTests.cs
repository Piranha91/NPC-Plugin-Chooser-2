using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using NPC_Plugin_Chooser_2.Models;
using NPC_Plugin_Chooser_2.Tests.Integration;
using NPC_Plugin_Chooser_2.Tests.TestSupport;
using NPC_Plugin_Chooser_2.View_Models;
using NPC_Plugin_Chooser_2.Views;
using Splat;
using Xunit;

namespace NPC_Plugin_Chooser_2.Tests.Unit;

/// <summary>
/// Window-wide Back/Forward input handling on <see cref="MainWindow"/>: mouse XButton1/XButton2
/// via the real <c>PreviewMouseDown</c> handler and Alt+Left/Alt+Right via the key handler helper.
/// </summary>
[Collection(NpcChooserIntegrationCollection.Name)]
public class NpcMouseNavigationTests(WpfStaFixture sta)
{
    private static readonly ModKey Skyrim = ModKey.FromFileName("Skyrim.esm");

    [Fact]
    public Task MainWindow_SideMouseButtons_RunBackAndForward_OnlyWhenHistoryAllows() => sta.RunOnStaAsync(() =>
    {
        using var guard = new StaticStateGuard();
        using var theme = new WigHeadgearUiRenderTests.AppliedTheme("Dark");

        var a = new NavigationPlace(AppTab.Npcs, Npc: new FormKey(Skyrim, 0x801));
        var b = new NavigationPlace(AppTab.Mods, Mod: "Alpha");
        var opened = new List<NavigationPlace>();

        using var history = new VM_NavigationHistory();
        history.SetOpener(place =>
        {
            opened.Add(place);
            return true;
        });
        history.Observe(a);
        history.Observe(b);

        var vmMain = Reflect.Uninitialized<VM_MainWindow>();
        Reflect.SetField(vmMain, "_navigationHistory", history);
        var settings = new Settings();

        Locator.CurrentMutable.Register(() => vmMain, typeof(VM_MainWindow));
        Locator.CurrentMutable.Register(() => settings, typeof(Settings));
        try
        {
            var window = new MainWindow();

            Press(window, MouseButton.XButton1).Should().BeTrue("Back can run, so the click is handled");
            opened.Should().Equal(a);

            Press(window, MouseButton.XButton1).Should().BeFalse("already at start of history");
            Press(window, MouseButton.Left).Should().BeFalse("other mouse buttons keep normal behaviour");
            opened.Should().Equal(a);

            Press(window, MouseButton.XButton2).Should().BeTrue("Forward can run after going back");
            opened.Should().Equal(a, b);

            Press(window, MouseButton.XButton2).Should().BeFalse("already at end of history");
            opened.Should().Equal(a, b);
        }
        finally
        {
            Locator.CurrentMutable.UnregisterCurrent(typeof(VM_MainWindow));
            Locator.CurrentMutable.UnregisterCurrent(typeof(Settings));
        }
    });

    [Fact]
    public void MainWindow_AltLeftAndAltRight_RunBackAndForward_OnlyWhenHistoryAllows()
    {
        using var guard = new StaticStateGuard();

        var a = new NavigationPlace(AppTab.Npcs, Npc: new FormKey(Skyrim, 0x801));
        var b = new NavigationPlace(AppTab.Mods, Mod: "Alpha");
        var opened = new List<NavigationPlace>();

        using var history = new VM_NavigationHistory();
        history.SetOpener(place =>
        {
            opened.Add(place);
            return true;
        });
        history.Observe(a);
        history.Observe(b);

        // Without Alt, or with extra modifiers, or with Up/Down -> not handled here.
        MainWindow.TryHandleNavigationKey(Key.Left, Key.None, ModifierKeys.None, history).Should().BeFalse();
        MainWindow.TryHandleNavigationKey(Key.System, Key.Left, ModifierKeys.Alt | ModifierKeys.Control, history).Should().BeFalse();
        MainWindow.TryHandleNavigationKey(Key.System, Key.Up, ModifierKeys.Alt, history).Should().BeFalse();
        opened.Should().BeEmpty();

        // Alt+Left runs Back (WPF reports Key.System + SystemKey = Key.Left when Alt is held).
        MainWindow.TryHandleNavigationKey(Key.System, Key.Left, ModifierKeys.Alt, history).Should().BeTrue();
        opened.Should().Equal(a);

        // At start of history, Alt+Left is not handled.
        MainWindow.TryHandleNavigationKey(Key.System, Key.Left, ModifierKeys.Alt, history).Should().BeFalse();

        // Alt+Right runs Forward.
        MainWindow.TryHandleNavigationKey(Key.System, Key.Right, ModifierKeys.Alt, history).Should().BeTrue();
        opened.Should().Equal(a, b);

        // At end of history, Alt+Right is not handled.
        MainWindow.TryHandleNavigationKey(Key.System, Key.Right, ModifierKeys.Alt, history).Should().BeFalse();
        opened.Should().Equal(a, b);
    }

    [Fact]
    public Task NpcsView_NoLongerHandlesMouseSideButtons() => sta.RunOnStaAsync(() =>
    {
        using var guard = new StaticStateGuard();
        bool hadLockStyle = Application.Current.Resources.Contains("Lock3DViewToggleStyle");
        if (!hadLockStyle)
            Application.Current.Resources["Lock3DViewToggleStyle"] = new Style(typeof(ToggleButton));

        try
        {
            using var theme = new WigHeadgearUiRenderTests.AppliedTheme("Dark");
            var opened = new List<NavigationPlace>();
            using var history = new VM_NavigationHistory();
            history.SetOpener(place =>
            {
                opened.Add(place);
                return true;
            });
            history.Observe(new NavigationPlace(AppTab.Npcs, Npc: new FormKey(Skyrim, 0x801)));
            history.Observe(new NavigationPlace(AppTab.Npcs, Npc: new FormKey(Skyrim, 0x802)));

            var bar = Reflect.Uninitialized<VM_NpcSelectionBar>();
            Reflect.SetField(bar, "_navigationHistory", history);
            var view = new NpcsView { ViewModel = bar };

            Press(view, MouseButton.XButton1).Should().BeFalse("side buttons are handled at MainWindow, not NpcsView");
            opened.Should().BeEmpty();
        }
        finally
        {
            if (!hadLockStyle) Application.Current.Resources.Remove("Lock3DViewToggleStyle");
        }
    });

    private static bool Press(UIElement element, MouseButton button)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent
        };
        element.RaiseEvent(args);
        return args.Handled;
    }
}
