using System;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Windows.Controls;

namespace NPC_Plugin_Chooser_2.Views;

/// <summary>
/// Every automatic fit rewrites the zoom box, and its change handler took that for a manual zoom,
/// so the next NPC kept the old zoom. Only keyboard focus tells the user's typing apart.
/// </summary>
internal static class ZoomTextBox
{
    /// <summary>The text 300 ms after the last change, when the box had keyboard focus.</summary>
    internal static IObservable<string> UserEdits(TextBox box, IScheduler scheduler) =>
        Observable.FromEventPattern<TextChangedEventArgs>(box, nameof(TextBox.TextChanged))
            .Select(_ => (box.Text, Typed: box.IsKeyboardFocusWithin))
            .Throttle(TimeSpan.FromMilliseconds(300), scheduler)
            .Where(change => change.Typed)
            .Select(change => change.Text);
}
