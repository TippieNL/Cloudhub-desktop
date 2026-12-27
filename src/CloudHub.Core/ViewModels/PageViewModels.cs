using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CloudHub.Core.ViewModels;

/// <summary>A flat list of files from anywhere on the server: favorites and recent files.</summary>
public abstract partial class FileListViewModel(FileActions actions, IPreviewService previews, IFavoritesService favorites) : PageViewModel
{
    public RangeCollection<FileRow> Items { get; } = [];
    public bool CanWrite => actions.CanWrite;

    protected void Show(IEnumerable<FileEntry> entries)
    {
        var known = Items.ToDictionary(r => r.Path);
        Items.SyncTo([.. entries.DistinctBy(e => e.Path).Select(e =>
        {
            if (known.TryGetValue(e.Path, out var row)) row.Update(e); else row = new FileRow(e, previews);
            row.IsFavorite = favorites.IsFavorite(e.Path);
            return row;
        })]);
        IsEmpty = Items.Count == 0;
    }

    [RelayCommand] private Task OpenAsync(FileRow row) => actions.OpenAsync(row.Entry, [.. Items.Select(r => r.Entry)]);
    [RelayCommand] private Task DownloadAsync(FileRow row) => actions.DownloadAsync([row.Entry]);
    [RelayCommand] private Task ShareAsync(FileRow row) => actions.ShareAsync(row.Entry);
    [RelayCommand] private void ShowInFolder(FileRow row) => actions.ShowInFolder(row.Entry);
    [RelayCommand] private Task ToggleFavoriteAsync(FileRow row) => actions.ToggleFavoriteAsync(row.Entry);
}

public sealed class FavoritesViewModel : FileListViewModel
{
    private readonly IFavoritesService _favorites;
    private bool _shown;

    public FavoritesViewModel(FileActions actions, IPreviewService previews, IFavoritesService favorites, IUiDispatcher ui) : base(actions, previews, favorites)
    {
        _favorites = favorites;
        favorites.Changed += () => ui.Post(() => { if (_shown && !IsLoading) _ = LoadAsync(quiet: true); });
    }

    protected override async Task FetchAsync(CancellationToken ct)
    {
        _shown = true;
        var listing = await _favorites.ListAsync(ct);
        ct.ThrowIfCancellationRequested();
        Show(listing.Favorites.OrderByDescending(f => f.FavoritedAt));
    }

    public override void Leave() { _shown = false; base.Leave(); }
}

public sealed partial class RecentViewModel : FileListViewModel
{
    private readonly IRecentService _recent;
    private readonly IFavoritesService _favorites;
    private readonly FileActions _actions;

    public RecentViewModel(FileActions actions, IPreviewService previews, IFavoritesService favorites, IRecentService recent, IUiDispatcher ui) : base(actions, previews, favorites)
    {
        (_recent, _favorites, _actions) = (recent, favorites, actions);
        recent.Changed += () => ui.Post(() => Show(_recent.List().Select(r => r.ToEntry())));
    }

    protected override async Task FetchAsync(CancellationToken ct)
    {
        await _actions.TryAsync(() => _favorites.EnsureLoadedAsync(ct));
        Show(_recent.List().Select(r => r.ToEntry()));
    }

    [RelayCommand] private void Forget(FileRow row) => _recent.Remove(row.Path);
    [RelayCommand] private void Clear() => _recent.Clear();
}

public sealed partial class HomeViewModel(IRecentService recent, IFavoritesService favorites, IStorageService storage, IPreviewService previews, IAuthenticationService auth,
    FileActions actions, INavigator navigator, ITransferManager transfers) : PageViewModel
{
    public RangeCollection<FileRow> Recent { get; } = [];
    public RangeCollection<FileRow> Favorites { get; } = [];
    public TransferSummary Transfers => transfers.Summary;
    [ObservableProperty] public partial string Greeting { get; private set; } = "";
    [ObservableProperty] public partial string Server { get; private set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasStorage))] public partial StorageMeter? Storage { get; private set; }
    [ObservableProperty] public partial bool HasRecent { get; private set; }
    [ObservableProperty] public partial bool HasFavorites { get; private set; }
    public bool HasStorage => Storage is not null;
    public bool CanWrite => actions.CanWrite;

    protected override async Task FetchAsync(CancellationToken ct)
    {
        Greeting = $"Welcome, {auth.User?.Username}";
        Server = auth.Profile is { } p ? SignInViewModel.Display(p) : "";
        OnPropertyChanged(nameof(CanWrite));
        Recent.SyncTo(Rows(Recent, recent.List().Take(12).Select(r => r.ToEntry())));
        HasRecent = Recent.Count > 0;
        var figures = storage.MineAsync(ct);
        var listing = await favorites.ListAsync(ct);
        ct.ThrowIfCancellationRequested();
        Favorites.SyncTo(Rows(Favorites, listing.Favorites.OrderByDescending(f => f.FavoritedAt).Take(12)));
        HasFavorites = Favorites.Count > 0;
        Storage = StorageMeter.Of(await figures);
    }

    private List<FileRow> Rows(IEnumerable<FileRow> present, IEnumerable<FileEntry> entries)
    {
        var known = present.ToDictionary(r => r.Path);
        return [.. entries.Select(e => known.TryGetValue(e.Path, out var row) ? row : new FileRow(e, previews))];
    }

    [RelayCommand] private Task OpenAsync(FileRow row) => actions.OpenAsync(row.Entry, [row.Entry]);
    [RelayCommand] private void Go(PageKey page) => navigator.Go(page);
}

/// <summary>How full something is.</summary>
public sealed record StorageMeter(string Title, string Text, double Percent, bool IsTight)
{
    /// <summary>The account's own quota if it has one, else the limit of the store, else the disk.</summary>
    public static StorageMeter Of(MyStorage s)
    {
        if (s.QuotaBytes > 0) return Make("Your storage", s.UsedBytes, s.QuotaBytes);
        if (s.StorageLimitBytes > 0) return Make("Storage", s.StoreUsedBytes, s.StorageLimitBytes);
        return Make("Server disk", s.DiskTotalBytes - s.DiskFreeBytes, s.DiskTotalBytes);
    }

    public static StorageMeter Make(string title, long used, long total)
    {
        var percent = total > 0 ? Math.Clamp(100.0 * used / total, 0, 100) : 0;
        return new StorageMeter(title, $"{Format.Bytes(used)} of {Format.Bytes(total)} used", percent, percent >= 90);
    }
}

public sealed record ShareRow(ShareLink Link)
{
    public string Name => Link.Name;
    public string Location => VirtualPath.Parent(Link.FilePath);
    public string Url => Link.Url;
    public string By => Link.CreatedBy ?? "";
    public string Created => Link.CreatedAt is { } at ? Format.Date(at) : "";
    public string Expires => Link.ExpiresAt is { } at ? Format.Date(at) : "Never";
    public override string ToString() => $"Link to {Name}, expires {Expires}";
}

public sealed partial class SharedViewModel(ISharingService sharing, IDialogs dialogs, IDesktop desktop, INotices notices, INavigator navigator, FileActions actions) : PageViewModel
{
    public RangeCollection<ShareRow> Items { get; } = [];
    [ObservableProperty] public partial string Scope { get; private set; } = "";
    public bool CanRevoke => actions.CanWrite;

    protected override async Task FetchAsync(CancellationToken ct)
    {
        Scope = sharing.ListsEverything ? "All links on this server that are still valid." : "Links you made with this app on this PC. The server only shows the full list to administrators.";
        var links = await sharing.ListAsync(ct);
        ct.ThrowIfCancellationRequested();
        Items.ReplaceAll(links.Select(l => new ShareRow(l)));
        IsEmpty = Items.Count == 0;
        OnPropertyChanged(nameof(CanRevoke));
    }

    [RelayCommand]
    private void CopyLink(ShareRow row)
    {
        if (desktop.SetClipboardText(row.Url)) notices.Show("Link copied.", NoticeKind.Success);
        else notices.Show("Another program is using the clipboard. Try again.", NoticeKind.Warning);
    }
    [RelayCommand] private void ShowInFolder(ShareRow row) => navigator.ShowFolder(row.Location, row.Name);

    [RelayCommand]
    private async Task RevokeAsync(ShareRow row)
    {
        if (!await dialogs.ConfirmAsync("Stop sharing?", $"The link to “{row.Name}” stops working at once. The file itself stays.", "Stop sharing", destructive: true)) return;
        await actions.TryAsync(async () => { await sharing.RevokeAsync(row.Link); Items.Remove(row); IsEmpty = Items.Count == 0; });
    }
}

public sealed record TrashRow(TrashEntry Entry)
{
    public string Name => Entry.Name;
    public string Location => VirtualPath.Parent(Entry.OriginalPath);
    public string Size => Format.Bytes(Entry.Bytes);
    public string Deleted => Format.Date(Entry.DeletedAt) + (Entry.DeletedBy is { Length: > 0 } by ? $" by {by}" : "");
    public FileKind Kind => Entry.IsDirectory ? FileKind.Folder : FileTypes.KindOf(Entry.Name);
    public override string ToString() => $"{Name}, deleted {Deleted}";
}

public sealed partial class TrashViewModel(ITrashService trash, IDialogs dialogs, INotices notices, INavigator navigator, FileActions actions) : PageViewModel
{
    public RangeCollection<TrashRow> Items { get; } = [];
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    [ObservableProperty] public partial string EmptyText { get; private set; } = "";
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(RestoreCommand), nameof(PurgeCommand))] public partial IReadOnlyList<TrashRow> Selection { get; set; } = [];
    public bool CanChange => actions.CanWrite && Selection.Count > 0;
    public bool CanEmpty => actions.CanWrite && Items.Count > 0;

    protected override async Task FetchAsync(CancellationToken ct)
    {
        var listing = await trash.ListAsync(ct);
        ct.ThrowIfCancellationRequested();
        Items.ReplaceAll(listing.Entries.OrderByDescending(e => e.DeletedAt).Select(e => new TrashRow(e)));
        Counted(listing);
    }

    private void Counted(TrashListing listing)
    {
        EmptyText = listing.Enabled ? "Deleted files and folders appear here." : "This server keeps no trash. What is deleted is gone at once.";
        Summary = $"{Format.Count(Items.Count, "item")} · {Format.Bytes(Items.Sum(i => i.Entry.Bytes))}"
            + (listing.RetentionDays > 0 ? $" · removed for good after {Format.Count(listing.RetentionDays, "day")}" : "");
        IsEmpty = Items.Count == 0;
        EmptyCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task RestoreAsync()
    {
        var rows = Selection;
        string? last = null;
        await actions.TryAsync(async () => { foreach (var row in rows) last = await trash.RestoreAsync(row.Entry); });
        if (last is not null)
            notices.Show(rows.Count == 1 ? $"“{rows[0].Name}” is back in {VirtualPath.Parent(last)}." : $"{Format.Count(rows.Count, "item")} restored.", NoticeKind.Success,
                "Show", () => { navigator.ShowFolder(VirtualPath.Parent(last), VirtualPath.NameOf(last)); return Task.CompletedTask; });
        await LoadAsync(quiet: true);
    }

    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task PurgeAsync()
    {
        var rows = Selection;
        var what = rows.Count == 1 ? $"“{rows[0].Name}”" : Format.Count(rows.Count, "item");
        if (!await dialogs.ConfirmAsync($"Delete {what} for good?", "This can't be undone.", "Delete", destructive: true)) return;
        await actions.TryAsync(async () => { foreach (var row in rows) await trash.PurgeAsync(row.Entry); });
        await LoadAsync(quiet: true);
    }

    [RelayCommand(CanExecute = nameof(CanEmpty))]
    private async Task EmptyAsync()
    {
        if (!await dialogs.ConfirmAsync("Empty the trash?", $"All {Format.Count(Items.Count, "item")} are deleted for good, also what others put there. This can't be undone.", "Empty trash", destructive: true)) return;
        await actions.TryAsync(async () => notices.Show($"{Format.Count(await trash.EmptyAsync(), "item")} deleted for good.", NoticeKind.Success));
        await LoadAsync(quiet: true);
    }
}

public sealed record UsageRow(string Name, string Detail, string Size, double Percent, string? Path)
{
    public bool CanShow => Path is not null;
    public override string ToString() => $"{Name}, {Size}";
}

public sealed partial class StorageViewModel(IStorageService storage, IAuthenticationService auth, INavigator navigator) : PageViewModel
{
    private bool _measure;
    public RangeCollection<StorageMeter> Meters { get; } = [];
    public RangeCollection<UsageRow> Folders { get; } = [];
    public RangeCollection<UsageRow> Largest { get; } = [];
    public RangeCollection<UsageRow> Types { get; } = [];
    public RangeCollection<UsageRow> Accounts { get; } = [];
    [ObservableProperty] public partial string Extra { get; private set; } = "";
    [ObservableProperty] public partial string Measured { get; private set; } = "";
    [ObservableProperty] public partial bool HasDetails { get; private set; }
    public bool IsAdmin => auth.User?.IsAdmin ?? false;

    protected override async Task FetchAsync(CancellationToken ct)
    {
        OnPropertyChanged(nameof(IsAdmin));
        // Counting everything anew takes a phone a while, so only when asked for.
        var fresh = _measure;
        _measure = false;
        var usage = IsAdmin ? await storage.UsageAsync(fresh, ct) : null;
        var mine = await storage.MineAsync(ct);
        ct.ThrowIfCancellationRequested();
        var meters = new List<StorageMeter>();
        if (mine.QuotaBytes > 0) meters.Add(StorageMeter.Make("Your storage", mine.UsedBytes, mine.QuotaBytes));
        if (mine.StorageLimitBytes > 0) meters.Add(StorageMeter.Make("CloudHub storage", mine.StoreUsedBytes, mine.StorageLimitBytes));
        if (mine.DiskTotalBytes > 0) meters.Add(StorageMeter.Make("Server disk", mine.DiskTotalBytes - mine.DiskFreeBytes, mine.DiskTotalBytes));
        Meters.ReplaceAll(meters);
        Extra = $"{Format.Count(mine.Files, "file")} in {Format.Count(mine.Folders, "folder")} take {Format.Bytes(mine.StoreUsedBytes)}. You added {Format.Bytes(mine.UsedBytes)}."
            + $" The trash holds {Format.Bytes(mine.Trash.Bytes)}, earlier versions {Format.Bytes(mine.Versions.Bytes)}.";
        Measured = mine.MeasuredAt is { } at ? $"Measured {Format.Ago(at, DateTimeOffset.UtcNow)}" : "";
        HasDetails = usage is not null;
        if (usage is null) return;
        Folders.ReplaceAll(Rows(usage.Folders, i => i.Path));
        Largest.ReplaceAll(Rows(usage.Largest, i => i.Path, count: false));
        var most = Math.Max(1, usage.ByType.Values.DefaultIfEmpty().Max());
        Types.ReplaceAll(usage.ByType.OrderByDescending(t => t.Value).Select(t => new UsageRow(char.ToUpperInvariant(t.Key[0]) + t.Key[1..], "", Format.Bytes(t.Value), 100.0 * t.Value / most, null)));
        most = Math.Max(1, usage.ByUser.Select(u => u.Bytes).DefaultIfEmpty().Max());
        Accounts.ReplaceAll(usage.ByUser.OrderByDescending(u => u.Bytes).Select(u => new UsageRow(u.Username ?? "Not known", Format.Count(u.Files, "file"), Format.Bytes(u.Bytes), 100.0 * u.Bytes / most, null)));
    }

    private static IEnumerable<UsageRow> Rows(IReadOnlyList<StorageItem> items, Func<StorageItem, string> path, bool count = true)
    {
        var most = Math.Max(1, items.Select(i => i.Bytes).DefaultIfEmpty().Max());
        return items.OrderByDescending(i => i.Bytes).Select(i => new UsageRow(i.Name, count ? Format.Count(i.Files, "file") : VirtualPath.Parent(i.Path), Format.Bytes(i.Bytes), 100.0 * i.Bytes / most, path(i)));
    }

    [RelayCommand] private Task MeasureAsync() { _measure = true; return LoadAsync(quiet: false); }

    [RelayCommand]
    private void ShowItem(UsageRow row)
    {
        if (row.Path is not { } path) return;
        if (Folders.Contains(row)) navigator.ShowFolder(path); else navigator.ShowFolder(VirtualPath.Parent(path), VirtualPath.NameOf(path));
    }
}

public sealed partial class TransfersViewModel(ITransferManager transfers, IDesktop desktop, INavigator navigator, IDialogs dialogs) : ObservableObject
{
    public System.Collections.ObjectModel.ReadOnlyObservableCollection<TransferItem> Items => transfers.Items;
    public TransferSummary Summary => transfers.Summary;

    [RelayCommand] private void Pause(TransferItem item) => transfers.Pause(item);
    [RelayCommand] private void Resume(TransferItem item) => transfers.Resume(item);
    [RelayCommand] private void Cancel(TransferItem item) => transfers.Cancel(item);
    [RelayCommand] private void PauseAll() => transfers.PauseAll();
    [RelayCommand] private void ResumeAll() => transfers.ResumeAll();
    [RelayCommand] private void RetryFailed() => transfers.RetryFailed();
    [RelayCommand] private void ClearFinished() => transfers.ClearFinished();

    [RelayCommand]
    private async Task CancelAllAsync()
    {
        if (Items.Any(i => i.IsUnfinished) && await dialogs.ConfirmAsync("Cancel all transfers?", "What was sent or received of unfinished files is thrown away.", "Cancel transfers", destructive: true)) transfers.CancelAll();
    }

    [RelayCommand]
    private void Show(TransferItem item)
    {
        if (!item.IsFinished) return;
        if (!item.IsUpload) desktop.ShowInExplorer(item.LocalPath);
        else if (item.ResultPath is { } path) navigator.ShowFolder(VirtualPath.Parent(path), VirtualPath.NameOf(path));
    }
}
