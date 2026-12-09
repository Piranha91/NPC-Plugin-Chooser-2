using System.Windows;
using System.Windows.Controls;

namespace NPC_Plugin_Chooser_2.Localization;

/// <summary>
/// Right-to-left layout for Arabic and Hebrew. WPF mirrors a whole element tree when its root has
/// FlowDirection RightToLeft, so it is set on each window, tooltip and context menu as it loads
/// (each is its own tree). Pictures are pinned back to left-to-right, since WPF would otherwise
/// mirror them too and show every mugshot flipped.
/// </summary>
public static class InterfaceDirection
{
    public static bool IsRightToLeft { get; private set; }

    /// <summary>Call once at startup, after the interface language is loaded and before any window opens.</summary>
    public static void Apply(bool rightToLeft)
    {
        if (!rightToLeft || IsRightToLeft) return;
        IsRightToLeft = true;
        // Loaded is raised after layout but before the first render, so nothing shows unmirrored.
        foreach (var type in new[] { typeof(Window), typeof(ToolTip), typeof(ContextMenu) })
            EventManager.RegisterClassHandler(type, FrameworkElement.LoadedEvent,
                new RoutedEventHandler((s, _) => ((FrameworkElement)s).FlowDirection = FlowDirection.RightToLeft));
        EventManager.RegisterClassHandler(typeof(Image), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((s, _) => ((FrameworkElement)s).FlowDirection = FlowDirection.LeftToRight));
    }
}
