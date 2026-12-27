using System.Diagnostics.CodeAnalysis;
using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CloudHub.Core.ViewModels;

/// <summary>Work on the server that takes a while, such as moving many files: what it is and how to stop it.</summary>
public sealed partial class Activity : ObservableObject
{
    private CancellationTokenSource? _stop;
    private int _running;

    [ObservableProperty] public partial string Text { get; private set; } = "";
    [ObservableProperty] public partial bool IsActive { get; private set; }

    public async Task RunAsync(string text, Func<IProgress<string>, CancellationToken, Task> work)
    {
        _stop ??= new CancellationTokenSource();
        var stop = _stop.Token;
        _running++;
        (Text, IsActive) = (text, true);
        try { await work(new Progress<string>(t => { if (IsActive) Text = t; }), stop); }
        finally
        {
            if (--_running == 0)
            {
                (Text, IsActive) = ("", false);
                _stop?.Dispose();
                _stop = null;
            }
        }
    }

    [RelayCommand] private void Stop() => _stop?.Cancel();
}

/// <summary>One file or folder in a list.</summary>
public sealed partial class FileRow(FileEntry entry, IPreviewService previews) : ObservableObject
{
    private bool _asked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(SizeText), nameof(ModifiedText), nameof(TypeText))]
    public partial FileEntry Entry { get; private set; } = entry;
    [ObservableProperty] public partial bool IsFavorite { get; set; }
    /// <summary>Being moved: shown faded until it is pasted.</summary>
    [ObservableProperty] public partial bool IsCut { get; set; }
    /// <summary>The path of a picture on this PC, once there is one.</summary>
    [ObservableProperty] public partial string? Thumbnail { get; private set; }

    public string Path => Entry.Path;
    public string Name => Entry.Name;
    public string SizeText => Entry.IsDirectory ? "" : Format.Bytes(Entry.Size);
    public string ModifiedText => Format.Date(Entry.Modified);
    public string TypeText => FileTypes.Describe(Entry);
    public string Location => Entry.ParentPath;
    /// <summary>Read out by a screen reader.</summary>
    public override string ToString() => Entry.IsDirectory ? $"{Name}, folder" : $"{Name}, {TypeText}, {SizeText}";

    internal void Update(FileEntry entry)
    {
        if (entry == Entry) return;
        if (entry.Modified != Entry.Modified || entry.Size != Entry.Size) { _asked = false; Thumbnail = null; }
        Entry = entry;
    }

    /// <summary>Called when the row comes into view, and not before.</summary>
    public async void ShowThumbnail()
    {
        if (_asked || !Entry.CanHaveThumbnail) return;
        _asked = true;
        Thumbnail = await previews.ThumbnailAsync(Entry);
    }
}

/// <summary>A page that loads something: loading, failed, empty or there.</summary>
public abstract partial class PageViewModel : ObservableObject
{
    private CancellationTokenSource? _loading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowContent))]
    public partial bool IsLoading { get; protected set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(ShowContent))]
    public partial string? Error { get; protected set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowContent))]
    public partial bool IsEmpty { get; protected set; }

    public bool HasError => Error is not null;
    public bool ShowContent => !IsLoading && !HasError && !IsEmpty;

    protected abstract Task FetchAsync(CancellationToken ct);

    [RelayCommand] public Task RefreshAsync() => LoadAsync(quiet: false);

    /// <param name="quiet">Keep showing what is there while the new state is fetched, also when that fails.</param>
    public async Task LoadAsync(bool quiet)
    {
        _loading?.Cancel();
        using var mine = _loading = new CancellationTokenSource();
        if (!quiet) (IsLoading, Error, IsEmpty) = (true, null, false);
        try
        {
            await FetchAsync(mine.Token);
            if (_loading == mine) Error = null;
        }
        catch (OperationCanceledException) { }
        catch (CloudHubException e) { if (_loading == mine && !quiet) Error = e.Message; }
        finally
        {
            if (_loading == mine) { _loading = null; IsLoading = false; }
        }
    }

    /// <summary>The page is no longer shown.</summary>
    public virtual void Leave() { _loading?.Cancel(); _loading = null; IsLoading = false; }
}

/// <summary>What can be done with files wherever they are listed. Talks to the person about it, too.</summary>
public sealed class FileActions(
    IFileService files, IFavoritesService favorites, ITrashService trash, IRecentService recent, Services.Transfers.ITransferManager transfers,
    ISettingsService settings, IAuthenticationService auth, IDialogs dialogs, IFilePickers pickers, IDesktop desktop, INavigator navigator, INotices notices, Activity activity)
{
    public const int ZipLimit = 500;

    public Activity Activity => activity;

    /// <summary>Run something and show what went wrong, if anything did.</summary>
    public async Task<bool> TryAsync(Func<Task> work)
    {
        try { await work(); return true; }
        catch (OperationCanceledException) { return false; }
        // The sign-in page is already on its way.
        catch (ApiException e) when (e.IsUnauthorized) { return false; }
        catch (CloudHubException e) { notices.Show(e.Message, NoticeKind.Error); return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { notices.Show(e.Message, NoticeKind.Error); return false; }
    }

    /// <summary>Folders in the browser, what can be shown in the viewer, and anything else with its own program.</summary>
    public async Task OpenAsync(FileEntry entry, IReadOnlyList<FileEntry> among)
    {
        if (entry.IsDirectory) { navigator.ShowFolder(entry.Path); return; }
        if (FileTypes.CanPreview(entry.Kind))
        {
            recent.Add(entry);
            navigator.View([.. among.Where(e => !e.IsDirectory && FileTypes.CanPreview(e.Kind))], entry);
            return;
        }
        if (FileTypes.IsProgram(entry.Name))
        {
            if (await dialogs.ConfirmAsync($"Download {entry.Name}?", "This is a program. CloudHub Desktop saves it but doesn't start it.", "Download")) await DownloadAsync([entry]);
            return;
        }
        if (!await dialogs.ConfirmAsync($"Open {entry.Name}?", "CloudHub Desktop can't show this kind of file. It can download it and open it with the program Windows has for it.", "Download and open")) return;
        await TryAsync(() =>
        {
            var folder = settings.Current.DownloadFolder ?? desktop.DownloadsFolder;
            Directory.CreateDirectory(folder);
            var item = transfers.DownloadTo(entry, Path.Combine(folder, LocalNames.Safe(entry.Name)));
            void Done(Services.Transfers.TransferItem finished)
            {
                if (finished != item) return;
                transfers.Completed -= Done;
                desktop.Open(finished.LocalPath);
            }
            transfers.Completed += Done;
            recent.Add(entry);
            return Task.CompletedTask;
        });
    }

    private async Task<string?> TargetFolderAsync()
    {
        if (settings.Current.AskWhereToSave) return await pickers.PickFolderAsync();
        return settings.Current.DownloadFolder ?? desktop.DownloadsFolder;
    }

    public async Task DownloadAsync(IReadOnlyList<FileEntry> entries, string? folder = null)
    {
        if (entries.Count == 0 || (folder ?? await TargetFolderAsync()) is not { } target) return;
        await TryAsync(() => activity.RunAsync("Preparing the download…", async (progress, ct) =>
        {
            Directory.CreateDirectory(target);
            var result = await transfers.DownloadAsync(entries, target, progress, ct);
            foreach (var entry in entries) recent.Add(entry);
            if (result.Failed.Count > 0) await dialogs.ShowFailuresAsync("Some folders could not be read", result.Failed);
            else if (result.Queued == 0) notices.Show("There are no files in there.");
        }));
    }

    public async Task DownloadZipAsync(IReadOnlyList<FileEntry> entries)
    {
        if (entries.Count == 0) return;
        if (entries.Count > ZipLimit) { notices.Show($"The server puts at most {ZipLimit} items in one ZIP. Select fewer, or a folder that holds them.", NoticeKind.Warning); return; }
        var name = (entries.Count == 1 ? Path.GetFileNameWithoutExtension(entries[0].Name) : VirtualPath.NameOf(entries[0].ParentPath)) is { Length: > 0 } n ? n : "CloudHub";
        if (await pickers.PickSaveAsync(LocalNames.Safe(name) + ".zip") is not { } path) return;
        await TryAsync(() => { transfers.DownloadZip(entries, path); return Task.CompletedTask; });
    }

    public async Task UploadAsync(IReadOnlyList<string> localPaths, string folder)
    {
        if (localPaths.Count == 0) return;
        await TryAsync(() => activity.RunAsync("Preparing the upload…", async (progress, ct) =>
        {
            var result = await transfers.UploadAsync(localPaths, folder, progress, ct);
            if (result is null) return;
            if (result.Failed.Count > 0) await dialogs.ShowFailuresAsync("Some files are not being uploaded", result.Failed);
            else if (result.Queued == 0 && result.Skipped > 0) notices.Show("Everything was skipped, so nothing is being uploaded.");
        }));
    }

    public async Task RenameAsync(FileEntry entry)
    {
        var name = await dialogs.AskTextAsync("Rename", "New name", entry.Name, "Rename",
            n => n == entry.Name ? "" : VirtualPath.ProblemWithName(n), selectStem: !entry.IsDirectory);
        if (name is null || name == entry.Name) return;
        await TryAsync(async () =>
        {
            var path = await files.RenameAsync(entry.Path, name);
            recent.Remove(entry.Path);
            if (VirtualPath.NameOf(path) != name) notices.Show($"“{name}” was taken, so it is now called “{VirtualPath.NameOf(path)}”.");
        });
    }

    public async Task DeleteAsync(IReadOnlyList<FileEntry> entries)
    {
        if (entries.Count == 0) return;
        var what = entries.Count == 1 ? $"“{entries[0].Name}”" : Format.Count(entries.Count, "item");
        if (settings.Current.ConfirmDelete && !await dialogs.ConfirmAsync($"Delete {what}?", "It moves to the trash of the server, if that is switched on.", "Delete", destructive: true)) return;
        await TryAsync(() => activity.RunAsync($"Deleting {what}…", async (progress, ct) =>
        {
            var result = await files.DeleteAsync([.. entries.Select(e => e.Path)], Counter(progress, "Deleting", entries.Count), ct);
            foreach (var entry in entries.Where(e => result.Failed.All(f => f.Path != e.Path))) recent.Remove(entry.Path);
            if (!result.Ok) { await dialogs.ShowFailuresAsync("Some items could not be deleted", result.Failed); return; }
            if (result.Trashed.Count > 0) notices.Show($"Moved {what} to the trash.", NoticeKind.Success, "Undo", () => RestoreAsync(result.Trashed));
            else notices.Show($"Deleted {what}. This server keeps no trash.", NoticeKind.Success);
        }));
    }

    private Task RestoreAsync(IReadOnlyList<TrashEntry> entries) => TryAsync(async () =>
    {
        foreach (var entry in entries) await trash.RestoreAsync(entry);
        notices.Show(entries.Count == 1 ? $"“{entries[0].Name}” is back." : $"{Format.Count(entries.Count, "item")} are back.", NoticeKind.Success);
    });

    public async Task RelocateAsync(IReadOnlyList<string> paths, string destination, bool copy)
    {
        // Moving into the folder it is in already does nothing, and the server would report it as a failure.
        if (!copy) paths = [.. paths.Where(p => VirtualPath.Parent(p) != destination)];
        if (paths.Count == 0) return;
        if (paths.FirstOrDefault(p => VirtualPath.IsSameOrUnder(destination, p)) is { } inside)
        {
            notices.Show($"“{VirtualPath.NameOf(inside)}” can't go into itself.", NoticeKind.Warning);
            return;
        }
        var verb = copy ? "Copying" : "Moving";
        await TryAsync(() => activity.RunAsync($"{verb} {Format.Count(paths.Count, "item")}…", async (progress, ct) =>
        {
            var counter = Counter(progress, verb, paths.Count);
            var result = copy ? await files.CopyAsync(paths, destination, counter, ct) : await files.MoveAsync(paths, destination, counter, ct);
            var where = destination == "/" ? "Files" : VirtualPath.NameOf(destination);
            if (!result.Ok) await dialogs.ShowFailuresAsync($"Some items could not be {(copy ? "copied" : "moved")}", result.Failed);
            else notices.Show($"{(copy ? "Copied" : "Moved")} {Format.Count(result.Done, "item")} to {where}.", NoticeKind.Success);
        }));
    }

    public async Task ChooseAndRelocateAsync(IReadOnlyList<FileEntry> entries, bool copy)
    {
        if (entries.Count == 0) return;
        var folder = await dialogs.ChooseFolderAsync(copy ? "Copy to" : "Move to", copy ? "Copy here" : "Move here", entries[0].ParentPath,
            [.. entries.Where(e => e.IsDirectory).Select(e => e.Path)]);
        if (folder is not null) await RelocateAsync([.. entries.Select(e => e.Path)], folder, copy);
    }

    private static Progress<int> Counter(IProgress<string> progress, string verb, int total) => new(n => progress.Report($"{verb} {n} of {total}…"));

    public Task ToggleFavoriteAsync(FileEntry entry) => TryAsync(() => favorites.SetAsync(entry.Path, !favorites.IsFavorite(entry.Path)));
    public Task ShareAsync(FileEntry entry) => dialogs.ShareAsync(entry);
    public Task ShowVersionsAsync(FileEntry entry) => dialogs.ShowVersionsAsync(entry);
    public void ShowInFolder(FileEntry entry) => navigator.ShowFolder(entry.ParentPath, entry.Name);
    public void CopyPath(FileEntry entry) => desktop.SetClipboardText(entry.Path);

    public bool CanWrite => auth.User?.CanWrite ?? false;
}
