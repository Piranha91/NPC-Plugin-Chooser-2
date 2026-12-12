using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace NPC_Plugin_Chooser_2.BackEnd;

/// <summary>An ObservableCollection that swaps its contents with one Reset instead of one
/// notification (and one layout pass of a bound list) per item.</summary>
public class BulkObservableCollection<T> : ObservableCollection<T>
{
    /// <summary>Raises nothing when the items are unchanged, otherwise one Reset.</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        var newItems = new List<T>(items);
        if (newItems.Count == Items.Count)
        {
            bool same = true;
            for (int i = 0; i < newItems.Count && same; i++)
                same = ReferenceEquals(newItems[i], Items[i]);
            if (same) return;
        }

        Items.Clear();
        foreach (var item in newItems) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
