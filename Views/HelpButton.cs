using System.Linq;
using System.Windows;
using System.Windows.Controls;
using NPC_Plugin_Chooser_2.View_Models.Help;

namespace NPC_Plugin_Chooser_2.Views;

/// <summary>
/// The "?" that opens a help topic: <c>&lt;local:HelpButton TopicId="{x:Static help:HelpTopicIds.WigHandling}"/&gt;</c>.
/// Looks like the app's other "?" buttons (<c>Padding="6,2" Margin="5,0,0,0"</c>); both can be
/// set in XAML as on any button.
/// </summary>
public class HelpButton : Button
{
    public static readonly DependencyProperty TopicIdProperty = DependencyProperty.Register(
        nameof(TopicId), typeof(string), typeof(HelpButton),
        new PropertyMetadata(null, (d, _) => ((HelpButton)d).UpdateToolTip()));

    public string? TopicId
    {
        get => (string?)GetValue(TopicIdProperty);
        set => SetValue(TopicIdProperty, value);
    }

    public HelpButton()
    {
        // An implicit theme style for Button does not reach a subclass by itself.
        SetResourceReference(StyleProperty, typeof(Button));
        Content = "?";
        Padding = new Thickness(6, 2, 6, 2);
        Margin = new Thickness(5, 0, 0, 0);
        VerticalAlignment = VerticalAlignment.Center;
    }

    private void UpdateToolTip()
    {
        var topic = TopicId == null ? null : HelpTopicCatalog.All.FirstOrDefault(t => t.Id == TopicId);
        ToolTip = topic == null ? null : L.F("Help.ButtonToolTip", Localization.LocalizationCatalog.HelpTitle(topic));
    }

    protected override void OnClick()
    {
        base.OnClick();
        if (string.IsNullOrEmpty(TopicId)) return;
        HelpWindow.ShowTopic(TopicId, Window.GetWindow(this));
    }
}
