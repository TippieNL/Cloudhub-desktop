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

    public void AddRange(IReadOnlyCollection<T> items) => InsertRange(Count, items);

    public void InsertRange(int index, IReadOnlyCollection<T> items)
    {
        if (items.Count < 20) { foreach (var item in items) Insert(index++, item); return; }
        foreach (var item in items) Items.Insert(index++, item);
        Announce();
    }

    public void RemoveWhere(Predicate<T> match)
    {
        var gone = Items.Where(i => match(i)).ToList();
        if (gone.Count == 0) return;
        if (gone.Count < 20) { foreach (var item in gone) Remove(item); return; }
        ReplaceAll(Items.Where(i => !match(i)).ToList());
    }

    /// <summary>
    /// Become the given list. A few rows that came or went are inserted and removed one by one, which keeps
    /// the scroll position and the selection; anything bigger is announced as a new list.
    /// </summary>
    public void SyncTo(IReadOnlyList<T> target)
    {
        var wanted = new HashSet<T>(target);
        var present = new HashSet<T>(Items);
        var changes = Items.Count(i => !wanted.Contains(i)) + target.Count(t => !present.Contains(t));
        if (changes > 60 || !Items.Where(wanted.Contains).SequenceEqual(target.Where(present.Contains))) { ReplaceAll(target); return; }
        if (changes == 0) return;
        for (var i = Count - 1; i >= 0; i--) if (!wanted.Contains(Items[i])) RemoveAt(i);
        for (var i = 0; i < target.Count; i++) if (i >= Count || !EqualityComparer<T>.Default.Equals(Items[i], target[i])) Insert(i, target[i]);
    }

    private void Announce()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
