using System.Windows;
using NPC_Plugin_Chooser_2.View_Models.Help;

namespace NPC_Plugin_Chooser_2.Views;

/// <summary>
/// The in-app help window. Non-modal and one at a time: pressing another "?" shows that topic in
/// the open window. A window owned by one dialog is not reused from another, because a modal
/// dialog disables every window that existed before it opened.
/// </summary>
public partial class HelpWindow : Window
{
    private static HelpWindow? _current;

    public HelpWindow()
    {
        InitializeComponent();
        Closed += (_, _) => { if (_current == this) _current = null; };
    }

    /// <summary>Shows the topic with this id, beside <paramref name="owner"/> when given.</summary>
    public static HelpWindow ShowTopic(string topicId, Window? owner)
    {
        var vm = new VM_HelpWindow(HelpTopicCatalog.Get(topicId));

        if (_current != null && (_current.Owner != owner || !_current.IsEnabled))
        {
            _current.Close();
            _current = null;
        }

        if (_current == null)
        {
            _current = new HelpWindow();
            if (owner != null && owner.IsLoaded && !ReferenceEquals(owner, _current))
            {
                _current.Owner = owner;
                _current.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                _current.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            _current.DataContext = vm;
            _current.Show();
        }
        else
        {
            _current.DataContext = vm;
            _current.ContentScroller.ScrollToTop();
            if (_current.WindowState == WindowState.Minimized) _current.WindowState = WindowState.Normal;
            _current.Activate();
        }
        return _current;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
