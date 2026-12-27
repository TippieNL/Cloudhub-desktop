using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CloudHub.Core.ViewModels;

/// <summary>Making a link to one file.</summary>
public sealed partial class ShareViewModel(ISharingService sharing, IDesktop desktop, IAuthenticationService auth) : ObservableObject
{
    public static readonly IReadOnlyList<(string Text, TimeSpan? Time)> Lifetimes =
        [("1 hour", TimeSpan.FromHours(1)), ("1 day", TimeSpan.FromDays(1)), ("7 days", TimeSpan.FromDays(7)), ("30 days", TimeSpan.FromDays(30)), ("1 year", TimeSpan.FromDays(365)), ("Never", null)];
    public IReadOnlyList<string> Choices { get; } = [.. Lifetimes.Select(l => l.Text)];

    public FileEntry File { get; set; } = new();
    [ObservableProperty] public partial int Lifetime { get; set; } = 2;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasLink), nameof(Url), nameof(Expiry))] public partial ShareLink? Link { get; private set; }
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasError))] public partial string? Error { get; private set; }
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(CreateCommand))] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string CopyText { get; private set; } = "Copy";
    public bool HasLink => Link is not null;
    public bool HasError => Error is not null;
    public string Url => Link?.Url ?? "";
    public string Expiry => Link is null ? "" : Link.ExpiresAt is { } at ? $"Works until {Format.Date(at)}." : "Works until you revoke it.";
    /// <summary>The server builds a link from the address it was reached at.</summary>
    public string Reach => auth.Profile?.Address is { } a && ServerAddress.IsLocal(a.Host) ? $"You are connected over the local network ({a.Host}), so this link only works there." : "";
    public bool HasReach => Reach.Length > 0;

    private bool Idle => !IsBusy;
    [RelayCommand(CanExecute = nameof(Idle))]
    private async Task CreateAsync()
    {
        (IsBusy, Error) = (true, null);
        try { Link = await sharing.CreateAsync(File.Path, Lifetimes[Math.Clamp(Lifetime, 0, Lifetimes.Count - 1)].Time); Copy(); }
        catch (CloudHubException e) { Error = e.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand] private void Copy() => CopyText = desktop.SetClipboardText(Url) ? "Copied" : "Try again";

    [RelayCommand]
    private async Task RevokeAsync()
    {
        if (Link is not { } link) return;
        try { await sharing.RevokeAsync(link); Link = null; CopyText = "Copy"; }
        catch (CloudHubException e) { Error = e.Message; }
    }
}

public sealed record VersionRow(FileVersion Version)
{
    public string When => Format.Date(Version.KeptAt);
    public string Details => Format.Bytes(Version.Bytes) + (Version.KeptBy is { Length: > 0 } by ? $" · replaced by {by}" : "");
    public override string ToString() => $"{When}, {Details}";
}

/// <summary>Earlier versions of one file.</summary>
public sealed partial class VersionsViewModel(IVersionService versions, IFilePickers pickers, ITransferManager transfers, IAuthenticationService auth) : PageViewModel
{
    public FileEntry File { get; set; } = new();
    public RangeCollection<VersionRow> Items { get; } = [];
    [ObservableProperty] public partial string Info { get; private set; } = "";
    [ObservableProperty] public partial string Note { get; private set; } = "";
    public bool CanWrite => auth.User?.CanWrite ?? false;

    protected override async Task FetchAsync(CancellationToken ct)
    {
        var listing = await versions.ListAsync(File.Path, ct);
        Items.ReplaceAll(listing.Versions.OrderByDescending(v => v.KeptAt).Select(v => new VersionRow(v)));
        IsEmpty = Items.Count == 0;
        Info = !listing.Enabled ? "This server doesn't keep earlier versions."
            : $"When a file is replaced, the server keeps the old one{(listing.RetentionDays > 0 ? $" for {Format.Count(listing.RetentionDays, "day")}" : "")}{(listing.MaxPerFile > 0 ? $", up to {listing.MaxPerFile} per file" : "")}.";
    }

    [RelayCommand]
    private async Task DownloadAsync(VersionRow row)
    {
        var name = $"{Path.GetFileNameWithoutExtension(File.Name)} {row.Version.KeptAt.LocalDateTime:yyyy-MM-dd HH.mm}{Path.GetExtension(File.Name)}";
        if (await pickers.PickSaveAsync(LocalNames.Safe(name)) is not { } path) return;
        transfers.DownloadVersion(File.Path, row.Version, path);
        Note = "Downloading. See Transfers for progress.";
    }

    [RelayCommand] private Task RestoreAsync(VersionRow row) => ChangeAsync(() => versions.RestoreAsync(File.Path, row.Version), $"The version of {row.When} is back. What it replaced is kept as a version too.");
    [RelayCommand] private Task DeleteAsync(VersionRow row) => ChangeAsync(() => versions.DeleteAsync(File.Path, row.Version), $"The version of {row.When} is deleted.");

    private async Task ChangeAsync(Func<Task> change, string done)
    {
        try { await change(); Note = done; }
        catch (CloudHubException e) { Note = e.Message; return; }
        await LoadAsync(quiet: true);
    }
}

/// <summary>Choosing a folder on the server, to move or copy into.</summary>
public sealed partial class FolderPickerViewModel(IFileService files) : PageViewModel
{
    public IReadOnlyList<string> NotThese { get; set; } = [];
    [ObservableProperty][NotifyPropertyChangedFor(nameof(CanGoUp), nameof(Place))] public partial string Path { get; private set; } = "/";
    public string Place => Path == "/" ? "Files" : Path;
    public bool CanGoUp => Path != "/";
    public RangeCollection<FileEntry> Items { get; } = [];
    [ObservableProperty] public partial string NewName { get; set; } = "";
    [ObservableProperty] public partial string? Problem { get; private set; }

    public Task GoAsync(string path) { Path = path; Problem = null; return LoadAsync(quiet: false); }
    [RelayCommand] private Task UpAsync() => GoAsync(VirtualPath.Parent(Path));
    [RelayCommand] private Task OpenAsync(FileEntry folder) => GoAsync(folder.Path);

    protected override async Task FetchAsync(CancellationToken ct)
    {
        Items.ReplaceAll([]);
        var entries = await files.ListAsync(Path, ct);
        ct.ThrowIfCancellationRequested();
        // Not into itself.
        Items.ReplaceAll(BrowserViewModel.Order(entries.Where(e => e.IsDirectory && !NotThese.Contains(e.Path)), SortKey.Name, false));
        IsEmpty = Items.Count == 0;
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        var name = NewName.Trim();
        if (VirtualPath.ProblemWithName(name) is { } wrong) { Problem = wrong; return; }
        var path = VirtualPath.Combine(Path, name);
        try { await files.CreateFolderAsync(path); NewName = ""; await GoAsync(path); }
        catch (CloudHubException e) { Problem = e.Message; }
    }
}
