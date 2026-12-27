using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CloudHub.Core.ViewModels;

/// <summary>The viewer: one file at a time out of a list, with the next and previous within reach.</summary>
public sealed partial class ViewerViewModel(IPreviewService previews, IFavoritesService favorites, IRecentService recent, ISettingsService settings, IAuthenticationService auth,
    PlaybackPositions positions, IUploadService uploads, FileActions actions) : ObservableObject
{
    private CancellationTokenSource _open = new();
    private RangedFile? _file;
    private IReadOnlyList<SubtitleCue> _cues = [];

    [ObservableProperty] public partial IReadOnlyList<FileEntry> Files { get; private set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Place), nameof(IsImage), nameof(IsVideo), nameof(IsAudio), nameof(IsMedia), nameof(IsPdf), nameof(IsText), nameof(Details), nameof(IsFavorite), nameof(FavoriteText))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(PreviousCommand))]
    public partial FileEntry? Current { get; private set; }

    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasError))] public partial string? Error { get; set; }
    [ObservableProperty] public partial string Text { get; private set; } = "";
    [ObservableProperty] public partial bool IsTextCut { get; private set; }
    /// <summary>Width and height, a duration, or the number of pages; known once the file is open.</summary>
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Details))] public partial string Measure { get; set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasSubtitles))] public partial IReadOnlyList<SubtitleTrack> Subtitles { get; private set; } = [];
    [ObservableProperty] public partial SubtitleTrack? Subtitle { get; private set; }
    [ObservableProperty] public partial string SubtitleLine { get; private set; } = "";
    /// <summary>What a song says about itself; its file name until that is known.</summary>
    [ObservableProperty] public partial TrackInfo Track { get; private set; } = new("", "", "");

    /// <summary>Another file is to be shown. The page opens it with <see cref="OpenFile"/>.</summary>
    public event Action? Changed;

    public string Title => Current?.Name ?? "";
    private int Index => Current is { } c ? Files.ToList().FindIndex(f => f.Path == c.Path) : -1;
    public string Place => Files.Count > 1 ? $"{Index + 1} of {Files.Count}" : "";
    public bool IsImage => Current?.Kind == FileKind.Image;
    public bool IsVideo => Current?.Kind == FileKind.Video;
    public bool IsAudio => Current?.Kind == FileKind.Audio;
    public bool IsMedia => IsVideo || IsAudio;
    public bool IsPdf => Current?.Kind == FileKind.Pdf;
    public bool IsText => Current?.Kind == FileKind.Text;
    public bool HasError => Error is not null;
    public bool HasSubtitles => Subtitles.Count > 0;
    public bool IsFavorite => Current is { } c && favorites.IsFavorite(c.Path);
    public string FavoriteText => IsFavorite ? "Remove from favorites" : "Add to favorites";
    public bool CanWrite => actions.CanWrite;
    public CancellationToken Closing => _open.Token;

    public string Details => Current is not { } c ? "" : string.Join(Environment.NewLine, new[]
    {
        c.Name, $"{FileTypes.Describe(c)} · {Format.Bytes(c.Size)}", Measure, c.Modified == default ? "" : $"Changed {Format.Date(c.Modified)}", $"In {c.ParentPath}",
    }.Where(l => l.Length > 0));

    public void Start(IReadOnlyList<FileEntry> files, FileEntry current)
    {
        Files = files.Any(f => f.Path == current.Path) ? files : [current];
        Show(current);
    }

    private bool HasNext => Index >= 0 && Index < Files.Count - 1;
    private bool HasPrevious => Index > 0;
    [RelayCommand(CanExecute = nameof(HasNext))] private void Next() { if (HasNext) Show(Files[Index + 1]); }
    [RelayCommand(CanExecute = nameof(HasPrevious))] private void Previous() { if (HasPrevious) Show(Files[Index - 1]); }

    /// <summary>The next song, after one has ended.</summary>
    public bool NextOfKind()
    {
        if (Current is not { } c || Files.Skip(Index + 1).FirstOrDefault(f => f.Kind == c.Kind) is not { } next) return false;
        Show(next);
        return true;
    }

    private void Show(FileEntry entry)
    {
        Release();
        (Error, Text, IsTextCut, Measure, Subtitles, Subtitle, SubtitleLine, _cues) = (null, "", false, "", [], null, "", []);
        IsLoading = true;
        Current = entry;
        Track = new TrackInfo(entry.Name, "", "");
        recent.Add(entry);
        Changed?.Invoke();
    }

    /// <summary>The file as something to read from at any point. Closed when another file is shown.</summary>
    public RangedFile OpenFile(int blockSize = 1 << 20) => _file = previews.Open(Current!, blockSize);

    /// <summary>What went wrong, for the person: the server's words, or that Windows can't show it.</summary>
    public void Fail(Exception e, string otherwise)
    {
        if (e is OperationCanceledException || _open.IsCancellationRequested) return;
        IsLoading = false;
        for (var inner = e; inner is not null; inner = inner.InnerException)
            if (inner is CloudHubException or InvalidDataException) { Error = inner.Message; return; }
        Error = otherwise;
    }

    public async Task LoadTextAsync()
    {
        var closing = Closing;
        try
        {
            var preview = await previews.TextAsync(Current!, closing);
            closing.ThrowIfCancellationRequested();
            (Text, IsTextCut, IsLoading) = (preview.Text, preview.Truncated, false);
            Measure = $"{Format.Count(preview.Text.Count(c => c == '\n') + (preview.Text.Length > 0 ? 1 : 0), "line")}{(preview.Truncated ? " shown" : "")}";
        }
        catch (Exception e) when (e is CloudHubException or InvalidDataException or IOException or HttpRequestException or OperationCanceledException) { Fail(e, "This file can't be read."); }
    }

    // ---- Films and music ----

    public TimeSpan? ResumeAt => Current is { } c ? positions.Find(auth.Profile?.Id ?? "", c.Path) : null;
    public void KeepPosition(TimeSpan at, TimeSpan duration)
    {
        // Songs are short enough to start from the beginning.
        if (Current is { } c && (c.Kind == FileKind.Video || duration > TimeSpan.FromMinutes(20))) positions.Keep(auth.Profile?.Id ?? "", c.Path, at, duration);
    }

    public double Volume { get => settings.Current.Volume; set => settings.Update(s => s with { Volume = Math.Clamp(value, 0, 1) }); }
    /// <summary>Uploads leave the server some room while something is playing.</summary>
    public void Playing(bool playing) => uploads.Gentle = playing;

    /// <summary>Read the names in a song, out of the same blocks the player uses.</summary>
    public async Task LoadTrackAsync()
    {
        if (_file is not { } file || Current is not { } entry) return;
        try
        {
            if (await MediaTags.ReadAsync(file.ReadAsync, file.Size, Closing) is { } tags && Current == entry) Track = tags with { Title = tags.Title.Length > 0 ? tags.Title : entry.Name };
        }
        // The player meets the same problem and reports it.
        catch (Exception e) when (e is CloudHubException or InvalidDataException or IOException or HttpRequestException or OperationCanceledException) { }
    }

    public async Task LoadSubtitlesAsync()
    {
        var closing = Closing;
        try
        {
            var tracks = await previews.SubtitlesAsync(Current!, closing);
            closing.ThrowIfCancellationRequested();
            Subtitles = tracks;
            if (settings.Current.SubtitleLanguage is { } wanted && (tracks.FirstOrDefault(t => t.Language == wanted && !t.Forced) ?? tracks.FirstOrDefault(t => t.Language == wanted)) is { } track)
                await ChooseSubtitleAsync(track, remember: false);
        }
        // A film without its subtitles is still a film.
        catch (Exception e) when (e is CloudHubException or OperationCanceledException) { }
    }

    public async Task ChooseSubtitleAsync(SubtitleTrack? track, bool remember = true)
    {
        var closing = Closing;
        (Subtitle, _cues, SubtitleLine) = (track, [], "");
        if (remember) settings.Update(s => s with { SubtitleLanguage = track?.Language });
        if (track is null) return;
        await actions.TryAsync(async () =>
        {
            var cues = await previews.SubtitleAsync(track, closing);
            if (Subtitle == track) _cues = cues;
        });
    }

    public void ShowSubtitleAt(TimeSpan at) => SubtitleLine = _cues.Count == 0 ? "" : WebVtt.TextAt(_cues, at);

    // ---- With the file ----

    [RelayCommand] private Task DownloadAsync() => Current is { } c ? actions.DownloadAsync([c]) : Task.CompletedTask;
    [RelayCommand] private Task ShareAsync() => Current is { } c ? actions.ShareAsync(c) : Task.CompletedTask;
    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        if (Current is not { } c) return;
        await actions.ToggleFavoriteAsync(c);
        OnPropertyChanged(nameof(IsFavorite));
        OnPropertyChanged(nameof(FavoriteText));
    }

    private void Release()
    {
        _open.Cancel();
        _open = new CancellationTokenSource();
        _file?.Dispose();
        _file = null;
    }

    public void Close()
    {
        Release();
        Playing(false);
        Current = null;
        Files = [];
    }
}
