using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace CloudHub.Core.Helpers;

/// <summary>An observable list that can change many rows and announce it once, so thousands of files don't mean thousands of layouts.</summary>
public sealed class RangeCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        Announce();
    }

    public void AddRange(IReadOnlyCollection<T> items)
    {
        if (items.Count < 20) { foreach (var item in items) Add(item); return; }
        foreach (var item in items) Items.Add(item);
        Announce();
    }

    public void RemoveWhere(Predicate<T> match)
    {
        var gone = Items.Where(i => match(i)).ToList();
        if (gone.Count == 0) return;
        if (gone.Count < 20) { foreach (var item in gone) Remove(item); return; }
        ReplaceAll(Items.Where(i => !match(i)).ToList());
    }

    private void Announce()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
