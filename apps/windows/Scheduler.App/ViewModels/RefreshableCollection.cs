using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Scheduler.App.ViewModels;

/// <summary>Keep the collection bound to ListView and publish a complete result in one reset.</summary>
public sealed class RefreshableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> source)
    {
        // Materialize before changing the collection, including for deferred queries over this instance.
        var rows = source as List<T> ?? source.ToList();
        if (Count == 0 && rows.Count == 0) return;
        CheckReentrancy();
        var previous = Count;
        Items.Clear();
        foreach (var row in rows) Items.Add(row);
        if (previous != Count) OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
