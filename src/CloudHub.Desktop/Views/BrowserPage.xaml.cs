using System.Collections.Specialized;
using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Services;
using CloudHub.Core.ViewModels;
using CloudHub.Desktop.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;

namespace CloudHub.Desktop.Views;

/// <summary>Column widths, shared by the headers and every row. Columns go when the window gets narrow.</summary>
public sealed partial class ColumnWidths : ObservableObject
{
    [ObservableProperty] public partial GridLength Modified { get; set; } = new(150);
    [ObservableProperty] public partial GridLength Type { get; set; } = new(130);
    [ObservableProperty] public partial GridLength Size { get; set; } = new(84);
}

public sealed partial class BrowserPage : Page, IRefreshable
{
    private bool _restoring, _keepFocus;

    public BrowserPage()
    {
        ViewModel = App.Get<BrowserViewModel>();
        InitializeComponent();
        // Before a list gets hold of the items, so this one is told first.
        ViewModel.Items.CollectionChanged += OnItemsChanged;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(BrowserViewModel.View)) ShowView();
            if (e.PropertyName is nameof(BrowserViewModel.ShowDetails)) Arrange();
            if (e.PropertyName is nameof(BrowserViewModel.ShowContent)) UpdateLists();
            // Before the rows of the old folder go, and the focus with them.
            if (e.PropertyName is nameof(BrowserViewModel.Path)) _keepFocus = XamlRoot is not null && IsInList(FocusManager.GetFocusedElement(XamlRoot));
            if (e.PropertyName is nameof(BrowserViewModel.Path) or nameof(BrowserViewModel.ShowContent)) DispatcherQueue.Run(KeepFocus, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
        };
        ViewModel.Reveal += Reveal;
        ShowView();
    }

    public BrowserViewModel ViewModel { get; }
    public static ColumnWidths Columns { get; } = new();
    private ListViewBase Files => ViewModel.View == ViewMode.Grid ? FileGrid : FileList;

    public void Refresh() => ViewModel.RefreshCommand.Execute(null);
    public void FocusSearch() { SearchBox.Focus(FocusState.Keyboard); }
    public void FocusList() => Files.Focus(FocusState.Programmatic);

    private bool IsInList(object? element) => ReferenceEquals(element, Files) || (element is SelectorItem item && Files.IndexFromContainer(item) >= 0);

    /// <summary>Somebody who opened a folder with the keyboard goes on with it in the new one.</summary>
    private void KeepFocus()
    {
        if (!_keepFocus || !ViewModel.ShowContent || XamlRoot is null) return;
        if (FocusManager.GetFocusedElement(XamlRoot) is var now && (now is TextBox || IsInList(now))) { _keepFocus = false; return; }
        // A list without rows doesn't take it, and those of a large folder come a moment later.
        Files.UpdateLayout();
        _keepFocus = !Files.Focus(FocusState.Programmatic);
    }

    // ---- Looks ----

    public bool? IsGrid(ViewMode view) => view == ViewMode.Grid;
    public bool? Checked(bool value) => value;
    public string FilterText(KindFilter filter) => filter == KindFilter.All ? "Filter" : filter.ToString();

    private void ShowView()
    {
        var other = ViewModel.View == ViewMode.Grid ? (ListViewBase)FileList : FileGrid;
        var selected = ViewModel.Selection;
        _restoring = true;
        // Only one of them holds the rows; the other would build its containers for nothing.
        other.ItemsSource = null;
        Files.ItemsSource = ViewModel.Items;
        Headers.Visibility = ViewModel.View == ViewMode.Grid ? Visibility.Collapsed : Visibility.Visible;
        UpdateLists();
        Restore(selected);
    }

    private void UpdateLists()
    {
        FileList.Visibility = ViewModel.ShowContent && ViewModel.View == ViewMode.Details ? Visibility.Visible : Visibility.Collapsed;
        FileGrid.Visibility = ViewModel.ShowContent && ViewModel.View == ViewMode.Grid ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Arrange();

    private void Arrange()
    {
        var details = ViewModel.ShowDetails && ActualWidth >= 760;
        DetailsPane.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        var width = ActualWidth - (details ? 280 : 0);
        Columns.Type = new GridLength(width >= 720 ? 130 : 0);
        Columns.Modified = new GridLength(width >= 540 ? 150 : 0);
        SearchColumn.Width = new GridLength(ActualWidth >= 760 ? 280 : 180);
    }

    /// <summary>Thumbnails are asked for once their row is on screen.</summary>
    private void OnContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not FileRow row) return;
        if (args.Phase == 0) args.RegisterUpdateCallback(1, OnContainerChanging);
        else row.ShowThumbnail();
        if (_keepFocus && args.Phase == 1) DispatcherQueue.Run(KeepFocus);
    }

    // ---- Selection ----

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_restoring && ReferenceEquals(sender, Files)) ViewModel.Selection = [.. Files.SelectedItems.OfType<FileRow>()];
    }

    /// <summary>A list forgets its selection when it is told that everything changed; put back what is still there.</summary>
    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Reset || _restoring) return;
        _restoring = true;
        var selected = ViewModel.Selection;
        DispatcherQueue.Run(() => Restore(selected));
    }

    private void Restore(IReadOnlyList<FileRow> selected)
    {
        var wanted = selected.Select(r => r.Path).ToHashSet();
        // Many at once are selected as ranges by the list itself; one by one takes seconds.
        if (wanted.Count > 0 && wanted.Count == ViewModel.Items.Count) Files.SelectAll();
        else if (wanted.Count > 0) foreach (var row in ViewModel.Items.Where(r => wanted.Contains(r.Path))) if (!Files.SelectedItems.Contains(row)) Files.SelectedItems.Add(row);
        _restoring = false;
        ViewModel.Selection = [.. Files.SelectedItems.OfType<FileRow>()];
    }

    private void Reveal(FileRow row) => DispatcherQueue.Run(() =>
    {
        if (!ViewModel.Items.Contains(row)) return;
        Files.SelectedItem = row;
        Files.UpdateLayout();
        Files.ScrollIntoView(row, ScrollIntoViewAlignment.Default);
        if (FocusManager.GetFocusedElement(XamlRoot) is not TextBox) (Files.ContainerFromItem(row) as Control)?.Focus(FocusState.Programmatic);
    }, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);

    private void OnSelectAll(object sender, RoutedEventArgs e) => Files.SelectAll();

    private void OnBackgroundTapped(object sender, TappedRoutedEventArgs e)
    {
        if (RowAt(e.OriginalSource) is null && e.OriginalSource is not (TextBlock or ButtonBase)) Files.SelectedItems.Clear();
    }

    private static FileRow? RowAt(object? source) => (source as FrameworkElement)?.DataContext as FileRow ?? (source as SelectorItem)?.Content as FileRow;

    // ---- Opening and menus ----

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (RowAt(e.OriginalSource) is { } row) _ = ViewModel.OpenRowAsync(row);
    }

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        // The menu key has no position; it is about what has the focus.
        var row = RowAt(e.OriginalSource) ?? (e.TryGetPosition(Listing, out _) ? null : ViewModel.Selection.FirstOrDefault());
        if (row is not null && !ViewModel.Selection.Contains(row)) Files.SelectedItem = row;
        if (row is null) Files.SelectedItems.Clear();
        var menu = row is null ? FolderMenu : ItemMenu;
        if (e.TryGetPosition(Listing, out var at)) menu.ShowAt(Listing, new FlyoutShowOptions { Position = at });
        else menu.ShowAt(row is not null && Files.ContainerFromItem(row) is FrameworkElement container ? container : Listing);
        e.Handled = true;
    }

    private void OnHeaderClick(object sender, RoutedEventArgs e) => ViewModel.SortByCommand.Execute(Enum.Parse<SortKey>((string)((FrameworkElement)sender).Tag));
    private void OnGridToggle(object sender, RoutedEventArgs e) => ViewModel.View = GridToggle.IsChecked == true ? ViewMode.Grid : ViewMode.Details;
    private void OnDetailsToggle(object sender, RoutedEventArgs e) => ViewModel.ShowDetails = DetailsToggle.IsChecked == true;
    private void OnCrumbClick(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args) => _ = ViewModel.GoAsync(((Crumb)args.Item).Path);

    private void OnSortMenuOpening(object? sender, object e)
    {
        SortMenu.Items.Clear();
        foreach (var (key, text) in new[] { (SortKey.Name, "Name"), (SortKey.Modified, "Changed"), (SortKey.Type, "Type"), (SortKey.Size, "Size") })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "sort", IsChecked = ViewModel.Sort == key };
            item.Click += (_, _) => ViewModel.Sort = key;
            SortMenu.Items.Add(item);
        }
        SortMenu.Items.Add(new MenuFlyoutSeparator());
        foreach (var (down, text) in new[] { (false, "Ascending"), (true, "Descending") })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "order", IsChecked = ViewModel.Descending == down };
            item.Click += (_, _) => ViewModel.Descending = down;
            SortMenu.Items.Add(item);
        }
    }

    private void OnFilterMenuOpening(object? sender, object e)
    {
        FilterMenu.Items.Clear();
        foreach (var filter in Enum.GetValues<KindFilter>())
        {
            var item = new RadioMenuFlyoutItem { Text = filter == KindFilter.All ? "Everything" : filter.ToString(), GroupName = "filter", IsChecked = ViewModel.Filter == filter };
            item.Click += (_, _) => ViewModel.Filter = filter;
            FilterMenu.Items.Add(item);
        }
    }

    // ---- Search ----

    private void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) => ViewModel.StartSearchCommand.Execute(null);

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && ViewModel.Query.Length > 0) { ViewModel.Query = ""; FocusList(); e.Handled = true; }
        else if (e.Key == VirtualKey.Down && ViewModel.Items.Count > 0) { FocusList(); e.Handled = true; }
    }

    // ---- Keys ----

    /// <summary>Keys that act on the selection, wherever on the page the focus is.</summary>
    public bool HandleKey(VirtualKey key)
    {
        var control = MainWindow.IsDown(VirtualKey.Control);
        if (MainWindow.IsDown(VirtualKey.Menu)) return false;
        var command = (control, key) switch
        {
            (false, VirtualKey.Delete) => ViewModel.DeleteCommand,
            (false, VirtualKey.F2) => ViewModel.RenameCommand,
            (false, VirtualKey.Enter) => ViewModel.OpenCommand,
            (false, VirtualKey.Back) => ViewModel.BackCommand,
            (true, VirtualKey.X) => ViewModel.CutCommand,
            (true, VirtualKey.C) => ViewModel.CopyCommand,
            (true, VirtualKey.V) => ViewModel.PasteCommand,
            _ => (System.Windows.Input.ICommand?)null,
        };
        if (control && key == VirtualKey.A) { Files.SelectAll(); return true; }
        if (!control && key == VirtualKey.Escape) { Files.SelectedItems.Clear(); return true; }
        // Enter on a button presses the button.
        if (command is null || (key == VirtualKey.Enter && FocusManager.GetFocusedElement(XamlRoot) is ButtonBase)) return false;
        if (command.CanExecute(null)) command.Execute(null);
        return true;
    }

    /// <summary>A list keeps Enter to itself, although it has no use for it here.</summary>
    private void OnListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && e.OriginalSource is SelectorItem) e.Handled = HandleKey(e.Key);
    }

    // ---- Drag and drop ----

    private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var rows = e.Items.OfType<FileRow>().Select(r => r.Entry).ToList();
        if (DragOut.CanLeave(rows))
        {
            // Files may be dropped in other programs too, which takes the drag and drop of Windows itself.
            e.Cancel = true;
            _ = DragOut.RunAsync(rows);
            return;
        }
        if (Environment.IsPrivilegedProcess)
        {
            // WinUI fails at this when it runs as administrator: github.com/microsoft/microsoft-ui-xaml/issues/7690
            e.Cancel = true;
            App.Get<INotices>().Show("Folders can't be dragged while CloudHub Desktop runs as administrator. Use cut and paste, or start it normally.", NoticeKind.Warning);
            return;
        }
        e.Data.Properties[DragOut.RowsFormat] = string.Join('\n', rows.Select(r => r.Path));
        e.Data.RequestedOperation = DataPackageOperation.Copy | DataPackageOperation.Move;
    }

    /// <summary>What is dragged when it comes from this window, or null.</summary>
    private static IReadOnlyList<string>? DraggedRows(DragEventArgs e) =>
        e.DataView.Properties.TryGetValue(DragOut.RowsFormat, out var rows) && rows is string text ? text.Split('\n') : e.DataView.Contains(DragOut.RowsFormat) ? DragOut.Current : null;

    /// <summary>The folder under the pointer, or null for the folder that is shown.</summary>
    private string? FolderUnder(DragEventArgs e)
    {
        var at = e.GetPosition(null);
        foreach (var element in VisualTreeHelper.FindElementsInHostCoordinates(at, Files))
            if (element is SelectorItem { Content: FileRow row }) return row.Entry.IsDirectory ? row.Path : null;
        return null;
    }

    private void OnDragOver(object sender, DragEventArgs e) => Offer(e, FolderUnder(e));

    private void Offer(DragEventArgs e, string? folder)
    {
        var rows = DraggedRows(e);
        var target = folder ?? ViewModel.Path;
        var name = target == "/" ? "Files" : VirtualPath.NameOf(target);
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        DropMark.Visibility = Visibility.Collapsed;
        if (!ViewModel.CanWrite || (folder is null && !ViewModel.CanAdd)) return;
        if (rows is not null)
        {
            var copy = e.Modifiers.HasFlag(Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers.Control);
            // Dropping rows where they are already does nothing, and says so by the cursor.
            if (rows.Any(p => VirtualPath.IsSameOrUnder(target, p)) || (!copy && rows.All(p => VirtualPath.Parent(p) == target))) return;
            e.AcceptedOperation = copy ? DataPackageOperation.Copy : DataPackageOperation.Move;
            e.DragUIOverride.Caption = $"{(copy ? "Copy" : "Move")} to {name}";
        }
        else if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = $"Upload to {name}";
            DropMark.Visibility = folder is null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnDragLeave(object sender, DragEventArgs e) => DropMark.Visibility = Visibility.Collapsed;
    private void OnDrop(object sender, DragEventArgs e) => _ = TakeAsync(e, FolderUnder(e));

    private async Task TakeAsync(DragEventArgs e, string? folder)
    {
        e.Handled = true;
        DropMark.Visibility = Visibility.Collapsed;
        if (DraggedRows(e) is { } rows)
        {
            await ViewModel.DropRowsAsync(rows, folder ?? ViewModel.Path, e.Modifiers.HasFlag(Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers.Control));
            return;
        }
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        IReadOnlyList<string> files;
        try { files = DesktopShell.PathsOf(await e.DataView.GetStorageItemsAsync()); }
        // Explorer waits for this, so it is let go before the upload begins.
        finally { deferral.Complete(); }
        // Attachments out of a mail program are not files yet.
        if (files.Count == 0) App.Get<INotices>().Show("These have no place on this PC yet. Save them in a folder first, and upload them from there.", NoticeKind.Warning);
        else await ViewModel.DropFilesAsync(files, folder);
    }

    private void OnCrumbDragOver(object sender, DragEventArgs e) => Offer(e, (((FrameworkElement)sender).DataContext as Crumb)?.Path);
    private void OnCrumbDrop(object sender, DragEventArgs e) => _ = TakeAsync(e, (((FrameworkElement)sender).DataContext as Crumb)?.Path);
}
