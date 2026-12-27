using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CloudHub.Core.ViewModels;

public enum KindFilter { All, Folders, Images, Videos, Audio, Documents, Other }

public sealed record Crumb(string Name, string Path);

/// <summary>The file browser: one folder, or the results of a search in it.</summary>
public sealed partial class BrowserViewModel : PageViewModel
{
    private const string SearchResults = "Search results";
    private static readonly TimeSpan SearchPause = TimeSpan.FromMilliseconds(400);
    private readonly IFileService _files;
    private readonly IFavoritesService _favorites;
    private readonly IPreviewService _previews;
    private readonly ISettingsService _settings;
    private readonly IAuthenticationService _auth;
    private readonly IDialogs _dialogs;
    private readonly IFilePickers _pickers;
    private readonly IDesktop _desktop;
    private readonly INotices _notices;
    private readonly IUiDispatcher _ui;
    private readonly FileActions _actions;
    private readonly List<string> _history = ["/"];
    private readonly Dictionary<string, IReadOnlyList<FileEntry>> _seen = [];
    private int _at;
    private IReadOnlyList<FileEntry> _entries = [];
    private ServerConfig _config = new();
    private string? _select;
    private bool _refreshDue, _starting;
    private CancellationTokenSource? _typing;

    public BrowserViewModel(IFileService files, IFavoritesService favorites, IPreviewService previews, ISettingsService settings, IAuthenticationService auth,
        IDialogs dialogs, IFilePickers pickers, IDesktop desktop, INotices notices, IUiDispatcher ui, FileActions actions)
    {
        (_files, _favorites, _previews, _settings, _auth, _dialogs, _pickers, _desktop, _notices, _ui, _actions) =
            (files, favorites, previews, settings, auth, dialogs, pickers, desktop, notices, ui, actions);
        View = settings.Current.View;
        Sort = settings.Current.Sort;
        Descending = settings.Current.SortDescending;
        ShowDetails = settings.Current.ShowDetailsPane;
        files.FolderChanged += folder => ui.Post(() => OnFolderChanged(folder));
        favorites.Changed += () => ui.Post(MarkFavorites);
        auth.Changed += () => ui.Post(Rights);
    }

    // ---- What is shown ----

    public RangeCollection<FileRow> Items { get; } = [];
    [ObservableProperty][NotifyPropertyChangedFor(nameof(FolderName), nameof(Heading))] public partial string Path { get; private set; } = "/";
    [ObservableProperty] public partial IReadOnlyList<Crumb> Crumbs { get; private set; } = [new("Files", "/")];
    [ObservableProperty] public partial ViewMode View { get; set; }
    [ObservableProperty] public partial SortKey Sort { get; set; }
    [ObservableProperty] public partial bool Descending { get; set; }
    [ObservableProperty] public partial KindFilter Filter { get; set; }
    [ObservableProperty] public partial bool ShowDetails { get; set; }
    /// <summary>What is typed in the search box.</summary>
    [ObservableProperty] public partial string Query { get; set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Heading))] public partial bool IsSearching { get; private set; }
    [ObservableProperty] public partial string Counts { get; private set; } = "";
    [ObservableProperty] public partial string EmptyTitle { get; private set; } = "";
    [ObservableProperty] public partial string EmptyText { get; private set; } = "";
    /// <summary>A row to scroll to and select, after going to a file rather than a folder.</summary>
    public event Action<FileRow>? Reveal;

    public string Heading => IsSearching ? SearchResults : FolderName;
    public string FolderName => Path == "/" ? "Files" : VirtualPath.NameOf(Path);
    public bool CanGoBack => _at > 0 || IsSearching;
    public bool CanGoForward => _at < _history.Count - 1;
    public bool CanGoUp => Path != "/" || IsSearching;

    // ---- What may be done ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Single), nameof(HasSelection), nameof(HasOne), nameof(SelectionText), nameof(CanChangeSelection), nameof(CanRename), nameof(CanDelete),
        nameof(CanShare), nameof(IsFile), nameof(FavoriteText), nameof(CanShowVersions), nameof(NothingSelected))]
    [NotifyCanExecuteChangedFor(nameof(RenameCommand), nameof(DeleteCommand), nameof(CutCommand), nameof(CopyCommand), nameof(DownloadCommand), nameof(DownloadZipCommand),
        nameof(ShareCommand), nameof(MoveToCommand), nameof(CopyToCommand), nameof(ToggleFavoriteCommand), nameof(OpenCommand), nameof(ShowVersionsCommand))]
    public partial IReadOnlyList<FileRow> Selection { get; set; } = [];

    public FileRow? Single => Selection.Count == 1 ? Selection[0] : null;
    public bool HasSelection => Selection.Count > 0;
    public bool NothingSelected => Selection.Count == 0;
    public bool HasOne => Selection.Count == 1;
    public bool IsFile => Single is { Entry.IsDirectory: false };
    /// <summary>Uploading and creating: an editor, on a server that is not read-only.</summary>
    public bool CanWrite => (_auth.User?.CanWrite ?? false) && !_config.ReadOnly;
    public bool CanChangeSelection => CanWrite && HasSelection;
    public bool CanRename => CanWrite && HasOne;
    public bool CanDelete => CanWrite && _config.AllowDelete && HasSelection;
    public bool CanShare => CanWrite && IsFile;
    public bool CanShowVersions => IsFile;
    public bool CanPaste => CanWrite && !IsSearching;
    public bool CanAdd => CanWrite && !IsSearching;
    public string FavoriteText => Single?.IsFavorite == true ? "Remove from favorites" : "Add to favorites";

    public string SelectionText => Selection.Count == 0 ? "" : Selection.Any(r => r.Entry.IsDirectory)
        ? $"{Format.Count(Selection.Count, "item")} selected"
        : $"{Format.Count(Selection.Count, "item")} selected · {Format.Bytes(Selection.Sum(r => r.Entry.Size))}";

    private void Rights()
    {
        foreach (var name in new[] { nameof(CanWrite), nameof(CanChangeSelection), nameof(CanRename), nameof(CanDelete), nameof(CanShare), nameof(CanPaste), nameof(CanAdd) }) OnPropertyChanged(name);
        foreach (var command in new IRelayCommand[] { RenameCommand, DeleteCommand, CutCommand, CopyCommand, PasteCommand, ShareCommand, MoveToCommand, CopyToCommand, NewFolderCommand, UploadFilesCommand, UploadFolderCommand })
            command.NotifyCanExecuteChanged();
    }

    // ---- Getting around ----

    /// <summary>Start afresh after signing in.</summary>
    public async Task StartAsync(string folder)
    {
        _history.Clear();
        _history.Add(VirtualPath.Normalize(folder));
        _at = 0;
        _seen.Clear();
        _entries = [];
        Items.ReplaceAll([]);
        Selection = [];
        _clipboard = null;
        _starting = true;
        try { await ShowAsync(_history[0]); }
        finally { _starting = false; }
    }

    public Task GoAsync(string path, string? select = null)
    {
        path = VirtualPath.Normalize(path);
        _select = select;
        if (_history[_at] != path)
        {
            _history.RemoveRange(_at + 1, _history.Count - _at - 1);
            _history.Add(path);
            _at++;
        }
        return ShowAsync(path);
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private Task BackAsync()
    {
        if (IsSearching) { Query = ""; return ShowAsync(Path); }
        if (_at == 0) return Task.CompletedTask;
        // The folder that was left is selected, so that the eye finds where it was.
        _select = VirtualPath.Parent(_history[_at]) == _history[_at - 1] ? VirtualPath.NameOf(_history[_at]) : null;
        return ShowAsync(_history[--_at]);
    }

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private Task ForwardAsync() => CanGoForward ? ShowAsync(_history[++_at]) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private Task UpAsync() => IsSearching ? BackAsync() : Path == "/" ? Task.CompletedTask : GoAsync(VirtualPath.Parent(Path), VirtualPath.NameOf(Path));

    private async Task ShowAsync(string path)
    {
        _typing?.Cancel();
        IsSearching = false;
        if (Query.Length > 0) Query = "";
        Path = path;
        ShowCrumbs();
        Selection = [];
        Moved();
        // A folder seen before appears at once and is brought up to date behind the scenes.
        var known = _seen.TryGetValue(path, out var entries);
        if (known) { _entries = entries!; Error = null; Arrange(fresh: true); }
        else { _entries = []; Items.ReplaceAll([]); Counts = ""; }
        await LoadAsync(quiet: known);
        if (known && Error is null && _select is not null) SelectWanted();
    }

    /// <summary>The results of a search stand below the folder that was searched, so that a click on that folder leaves them.</summary>
    private void ShowCrumbs()
    {
        var crumbs = VirtualPath.Crumbs(Path).Select(c => new Crumb(c.Name, c.Path));
        Crumbs = [.. IsSearching ? crumbs.Append(new Crumb(SearchResults, Path)) : crumbs];
    }

    private void Moved()
    {
        foreach (var name in new[] { nameof(CanGoBack), nameof(CanGoForward), nameof(CanGoUp), nameof(CanPaste), nameof(CanAdd) }) OnPropertyChanged(name);
        BackCommand.NotifyCanExecuteChanged();
        ForwardCommand.NotifyCanExecuteChanged();
        UpCommand.NotifyCanExecuteChanged();
        PasteCommand.NotifyCanExecuteChanged();
        NewFolderCommand.NotifyCanExecuteChanged();
        UploadFilesCommand.NotifyCanExecuteChanged();
        UploadFolderCommand.NotifyCanExecuteChanged();
    }

    protected override async Task FetchAsync(CancellationToken ct)
    {
        if (IsSearching) { await SearchAsync(Query.Trim(), ct); return; }
        var path = Path;
        var config = _files.ConfigAsync(ct);
        IReadOnlyList<FileEntry> entries;
        try { entries = await _files.ListAsync(path, ct); }
        catch (ApiException e) when (e.IsNotFound && path != "/" && (_seen.Remove(path) || _starting))
        {
            // Deleted elsewhere since it was last seen: back to the nearest folder that is still there.
            _notices.Show($"“{VirtualPath.NameOf(path)}” no longer exists.", NoticeKind.Warning);
            _ui.Post(() => _ = GoAsync(VirtualPath.Parent(path)));
            return;
        }
        ct.ThrowIfCancellationRequested();
        if (_seen.Count > 60) _seen.Clear();
        _seen[path] = entries;
        _entries = entries;
        try { _config = await config; } catch (CloudHubException) { /* the defaults do; the server has the last word anyway */ }
        Rights();
        Arrange();
        Remember(path);
        _ = _actions.TryAsync(() => _favorites.EnsureLoadedAsync(ct));
        SelectWanted();
    }

    private void Remember(string path)
    {
        if (_settings.Current.ActiveProfile is { } profile && profile.LastFolder != path) _settings.SaveProfile(profile with { LastFolder = path });
    }

    private void SelectWanted()
    {
        if (_select is not { } name) return;
        _select = null;
        if (Items.FirstOrDefault(r => r.Name == name) is { } row) Reveal?.Invoke(row);
    }

    private void OnFolderChanged(string folder)
    {
        if (folder != Path || IsSearching) { _seen.Remove(folder); if (!IsSearching) return; }
        // Many files finishing one after another make one refresh, not many.
        if (_refreshDue) return;
        _refreshDue = true;
        _ = Later();

        async Task Later()
        {
            await Task.Delay(300);
            _ui.Post(() => { _refreshDue = false; if (!IsLoading) _ = LoadAsync(quiet: true); });
        }
    }

    // ---- Searching ----

    partial void OnQueryChanged(string value)
    {
        _typing?.Cancel();
        var text = value.Trim();
        if (text.Length < 2)
        {
            if (IsSearching) _ = ShowAsync(Path);
            return;
        }
        _typing = new CancellationTokenSource();
        _ = Wait(_typing.Token);

        async Task Wait(CancellationToken ct)
        {
            try { await Task.Delay(SearchPause, ct); }
            catch (OperationCanceledException) { return; }
            await StartSearchAsync();
        }
    }

    /// <summary>Search now, on Enter, without waiting for the pause.</summary>
    [RelayCommand]
    private Task StartSearchAsync()
    {
        _typing?.Cancel();
        if (Query.Trim().Length < 2) return Task.CompletedTask;
        IsSearching = true;
        ShowCrumbs();
        Selection = [];
        Items.ReplaceAll([]);
        Moved();
        return LoadAsync(quiet: false);
    }

    private async Task SearchAsync(string query, CancellationToken ct)
    {
        var result = await _files.SearchAsync(query, Path, ct);
        ct.ThrowIfCancellationRequested();
        _entries = result.Results;
        Arrange();
        if (result.Truncated) Counts += " · not everything was searched, refine the words or start in a subfolder";
    }

    // ---- Order ----

    partial void OnViewChanged(ViewMode value) => _settings.Update(s => s with { View = value });
    partial void OnShowDetailsChanged(bool value) => _settings.Update(s => s with { ShowDetailsPane = value });
    partial void OnFilterChanged(KindFilter value) => Arrange();
    partial void OnSortChanged(SortKey value) { _settings.Update(s => s with { Sort = value }); Arrange(); }
    partial void OnDescendingChanged(bool value) { _settings.Update(s => s with { SortDescending = value }); Arrange(); }

    /// <summary>Clicking a column sorts by it; clicking it again turns the order around.</summary>
    [RelayCommand]
    private void SortBy(SortKey key)
    {
        if (Sort == key) Descending = !Descending;
        else { Descending = false; Sort = key; }
    }

    private static bool Matches(FileEntry e, KindFilter filter) => filter switch
    {
        KindFilter.All => true,
        KindFilter.Folders => e.IsDirectory,
        KindFilter.Images => e.Kind == FileKind.Image,
        KindFilter.Videos => e.Kind == FileKind.Video,
        KindFilter.Audio => e.Kind == FileKind.Audio,
        KindFilter.Documents => e.Kind is FileKind.Pdf or FileKind.Document or FileKind.Text,
        _ => e.Kind is FileKind.Archive or FileKind.Other,
    };

    public static IReadOnlyList<FileEntry> Order(IEnumerable<FileEntry> entries, SortKey sort, bool descending)
    {
        var foldersFirst = entries.OrderBy(e => e.IsDirectory ? 0 : 1);
        IOrderedEnumerable<FileEntry> By<T>(Func<FileEntry, T> key, IComparer<T>? comparer = null) =>
            descending ? foldersFirst.ThenByDescending(key, comparer) : foldersFirst.ThenBy(key, comparer);
        var ordered = sort switch
        {
            SortKey.Size => By(e => e.Size),
            SortKey.Modified => By(e => e.Modified),
            SortKey.Type => By(FileTypes.Describe, StringComparer.CurrentCultureIgnoreCase),
            _ => By(e => e.Name, NaturalComparer.Instance),
        };
        return [.. ordered.ThenBy(e => e.Name, NaturalComparer.Instance).ThenBy(e => e.Path, StringComparer.Ordinal)];
    }

    private void Arrange(bool fresh = false)
    {
        var shown = Order(_entries.Where(e => Matches(e, Filter)), Sort, Descending);
        var rows = new Dictionary<string, FileRow>(Items.Count);
        if (!fresh) foreach (var row in Items) rows[row.Path] = row;
        Items.SyncTo([.. shown.Select(e =>
        {
            if (rows.TryGetValue(e.Path, out var row)) row.Update(e);
            else row = new FileRow(e, _previews) { Place = IsSearching ? e.ParentPath : "", IsFavorite = _favorites.IsFavorite(e.Path), IsCut = _clipboard is { Cut: true } c && c.Paths.Contains(e.Path) };
            return row;
        })]);
        var folders = shown.Count(e => e.IsDirectory);
        Counts = (folders, shown.Count - folders) switch
        {
            (0, 0) => "Nothing here",
            (0, var f) => Format.Count(f, "file"),
            (var d, 0) => Format.Count(d, "folder"),
            var (d, f) => $"{Format.Count(d, "folder")}, {Format.Count(f, "file")}",
        };
        (EmptyTitle, EmptyText) = IsSearching ? ("Nothing found", $"No name in {FolderName} contains “{Query.Trim()}”.")
            : _entries.Count > 0 ? ("Nothing of this kind", "The filter hides everything in this folder.")
            : ("This folder is empty", CanWrite ? "Drop files here, or use Upload." : "There is nothing to see here yet.");
        IsEmpty = shown.Count == 0;
    }

    private void MarkFavorites()
    {
        foreach (var row in Items) row.IsFavorite = _favorites.IsFavorite(row.Path);
        OnPropertyChanged(nameof(FavoriteText));
    }

    // ---- Doing things ----

    private IReadOnlyList<FileEntry> Selected => [.. Selection.Select(r => r.Entry)];

    [RelayCommand(CanExecute = nameof(HasOne))]
    private Task OpenAsync() => Single is { } row ? OpenRowAsync(row) : Task.CompletedTask;

    public Task OpenRowAsync(FileRow row) => row.Entry.IsDirectory ? GoAsync(row.Path) : _actions.OpenAsync(row.Entry, [.. Items.Select(r => r.Entry)]);

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task NewFolderAsync()
    {
        var taken = _entries.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = await _dialogs.AskTextAsync("New folder", "Name", "", "Create",
            n => VirtualPath.ProblemWithName(n) ?? (taken.Contains(n) ? "That name is taken." : null));
        if (name is null) return;
        _select = name;
        await _actions.TryAsync(() => _files.CreateFolderAsync(VirtualPath.Combine(Path, name)));
    }

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task UploadFilesAsync() => await _actions.UploadAsync(await _pickers.PickFilesAsync(), Path);

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task UploadFolderAsync()
    {
        if (await _pickers.PickFolderAsync() is { } folder) await _actions.UploadAsync([folder], Path);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))] private Task DownloadAsync() => _actions.DownloadAsync(Selected);
    [RelayCommand(CanExecute = nameof(HasSelection))] private Task DownloadZipAsync() => _actions.DownloadZipAsync(Selected);
    [RelayCommand(CanExecute = nameof(CanRename))] private Task RenameAsync() => Single is { } row ? _actions.RenameAsync(row.Entry) : Task.CompletedTask;
    [RelayCommand(CanExecute = nameof(CanDelete))] private Task DeleteAsync() => _actions.DeleteAsync(Selected);
    [RelayCommand(CanExecute = nameof(CanShare))] private Task ShareAsync() => Single is { } row ? _actions.ShareAsync(row.Entry) : Task.CompletedTask;
    [RelayCommand(CanExecute = nameof(CanShowVersions))] private Task ShowVersionsAsync() => Single is { } row ? _actions.ShowVersionsAsync(row.Entry) : Task.CompletedTask;
    [RelayCommand(CanExecute = nameof(IsFile))] private Task ToggleFavoriteAsync() => Single is { } row ? _actions.ToggleFavoriteAsync(row.Entry) : Task.CompletedTask;
    [RelayCommand(CanExecute = nameof(CanChangeSelection))] private Task MoveToAsync() => _actions.ChooseAndRelocateAsync(Selected, copy: false);
    [RelayCommand(CanExecute = nameof(CanChangeSelection))] private Task CopyToAsync() => _actions.ChooseAndRelocateAsync(Selected, copy: true);
    [RelayCommand] private void ShowInFolder() { if (Single is { } row) _actions.ShowInFolder(row.Entry); }

    /// <summary>Files dropped from Explorer, on the folder itself or on one in it.</summary>
    public Task DropFilesAsync(IReadOnlyList<string> localPaths, string? folder = null) => CanWrite ? _actions.UploadAsync(localPaths, folder ?? Path) : Task.CompletedTask;
    /// <summary>Rows dragged onto a folder or a part of the breadcrumb.</summary>
    public Task DropRowsAsync(IReadOnlyList<string> paths, string folder, bool copy) => CanWrite ? _actions.RelocateAsync(paths, folder, copy) : Task.CompletedTask;

    private sealed record ClipboardContent(IReadOnlyList<string> Paths, bool Cut);
    private ClipboardContent? _clipboard;

    [RelayCommand(CanExecute = nameof(CanChangeSelection))] private void Cut() => Hold(cut: true);
    [RelayCommand(CanExecute = nameof(CanChangeSelection))] private void Copy() => Hold(cut: false);

    private void Hold(bool cut)
    {
        _clipboard = new ClipboardContent([.. Selection.Select(r => r.Path)], cut);
        // Also as text: this makes the app's own clipboard give way as soon as something else is copied.
        _desktop.SetClipboardText(string.Join(Environment.NewLine, _clipboard.Paths));
        var held = _clipboard.Paths.ToHashSet();
        foreach (var row in Items) row.IsCut = cut && held.Contains(row.Path);
    }

    [RelayCommand(CanExecute = nameof(CanPaste))]
    private async Task PasteAsync()
    {
        // Files copied in Explorer after the last copy here win.
        if (await _desktop.ClipboardFilesAsync() is { Count: > 0 } local) { _clipboard = null; await _actions.UploadAsync(local, Path); return; }
        if (_clipboard is not { } held) return;
        if (held.Cut)
        {
            _clipboard = null;
            foreach (var row in Items) row.IsCut = false;
        }
        await _actions.RelocateAsync(held.Paths, Path, copy: !held.Cut);
    }
}
