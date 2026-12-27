using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CloudHub.Core.Services.Transfers;

public sealed record ConflictQuestion(string Name, string Folder, long LocalSize, DateTimeOffset LocalModified, FileEntry Existing, int Remaining, bool CanReplace);
public sealed record ConflictAnswer(ConflictChoice Choice, bool ForAll);

/// <summary>Asks what to do about a file that exists already. Called from any thread, not only that of the window.</summary>
public interface IConflictPrompt
{
    /// <returns>Null to stop the whole upload.</returns>
    Task<ConflictAnswer?> AskAsync(ConflictQuestion question);
}

/// <summary>What came of a group of transfers, once nothing is left to do.</summary>
public sealed record BatchResult(int Uploaded, int Downloaded, int Failed, string? LastName, string? LastPath);

/// <summary>What was started, and what was left out and why.</summary>
public sealed record QueueResult(int Queued, int Skipped, IReadOnlyList<ItemFailure> Failed);

/// <summary>Everything in progress taken together, for the status bar and the taskbar.</summary>
public sealed class TransferSummary : ObservableObject
{
    public int Uploading { get; internal set; }
    public int Downloading { get; internal set; }
    public int Waiting { get; internal set; }
    public int Paused { get; internal set; }
    public int Failed { get; internal set; }
    public long Bytes { get; internal set; }
    public long Transferred { get; internal set; }
    public double Speed { get; internal set; }
    public bool HasTrouble { get; internal set; }

    public int Unfinished => Uploading + Downloading + Waiting;
    public bool IsBusy => Unfinished > 0;
    public double Percent => Bytes > 0 ? Math.Clamp(100.0 * Transferred / Bytes, 0, 100) : 0;
    public TimeSpan? Remaining => Speed > 1 && Bytes > Transferred ? TimeSpan.FromSeconds((Bytes - Transferred) / Speed) : null;

    public string Text
    {
        get
        {
            if (!IsBusy) return Failed > 0 ? Format.Count(Failed, "transfer") + " failed" : Paused > 0 ? Format.Count(Paused, "transfer") + " paused" : "No active transfers";
            var parts = new List<string> { Format.Count(Unfinished, "transfer"), $"{Percent:0}%" };
            if (Format.Speed(Speed) is { Length: > 0 } speed) parts.Add(speed);
            if (Format.Remaining(Remaining) is { Length: > 0 } left) parts.Add(left);
            return string.Join(" · ", parts);
        }
    }

    internal void Publish() => OnPropertyChanged(string.Empty);
}

public interface ITransferManager : IDisposable
{
    /// <summary>Every transfer of this run and what was left of the last one. Changes on the UI thread only.</summary>
    ReadOnlyObservableCollection<TransferItem> Items { get; }
    TransferSummary Summary { get; }
    event Action<BatchResult>? BatchFinished;

    /// <summary>Queue files and whole folders. Folders are created and name conflicts settled before the first byte is sent.</summary>
    Task<QueueResult?> UploadAsync(IReadOnlyList<string> localPaths, string targetFolder, IProgress<string>? progress = null, CancellationToken ct = default);
    /// <summary>Queue files and, file by file, everything in folders.</summary>
    Task<QueueResult> DownloadAsync(IReadOnlyList<FileEntry> entries, string localFolder, IProgress<string>? progress = null, CancellationToken ct = default);
    /// <param name="whenDone">Runs on the UI thread once the file is there; not when the download is cancelled.</param>
    TransferItem DownloadTo(FileEntry entry, string localPath, Action<TransferItem>? whenDone = null);
    TransferItem DownloadZip(IReadOnlyList<FileEntry> entries, string localPath);
    TransferItem DownloadVersion(string path, FileVersion version, string localPath);

    void Pause(TransferItem item);
    void Resume(TransferItem item);
    void Cancel(TransferItem item);
    void PauseAll();
    void ResumeAll();
    void RetryFailed();
    void CancelAll();
    void ClearFinished();
    /// <summary>Stop what is running and write down where it was, before the app closes.</summary>
    Task ShutdownAsync();
}

public sealed class TransferManager : ITransferManager
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(400);

    private readonly IUploadService _uploads;
    private readonly IDownloadService _downloads;
    private readonly IFileService _files;
    private readonly IAuthenticationService _auth;
    private readonly ISettingsService _settings;
    private readonly IConflictPrompt _conflicts;
    private readonly IUiDispatcher _ui;
    private readonly AppPaths _paths;
    private readonly Lock _lock = new();
    private readonly List<TransferItem> _all = [];
    private readonly RangeCollection<TransferItem> _items = [];
    private readonly Timer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly HashSet<TransferItem> _batch = [];
    private readonly HashSet<Task> _tasks = [];
    private bool _ticking, _dirty, _closing;
    private TimeSpan _lastSave;

    public TransferManager(IUploadService uploads, IDownloadService downloads, IFileService files, IAuthenticationService auth,
        ISettingsService settings, IConflictPrompt conflicts, IUiDispatcher ui, AppPaths paths)
    {
        (_uploads, _downloads, _files, _auth, _settings, _conflicts, _ui, _paths) = (uploads, downloads, files, auth, settings, conflicts, ui, paths);
        Items = new ReadOnlyObservableCollection<TransferItem>(_items);
        _timer = new Timer(_ => OnTick());
        foreach (var record in JsonFile.Read<List<TransferRecord>>(paths.Transfers, Json) ?? [])
            _all.Add(new TransferItem(record with { State = record.State == TransferState.Paused ? TransferState.Paused : TransferState.Held }));
        _items.AddRange(_all);
        _auth.Changed += FollowSignIn;
        _settings.Changed += _ => Pump();
        FollowSignIn();
    }

    public ReadOnlyObservableCollection<TransferItem> Items { get; }
    public TransferSummary Summary { get; } = new();
    public event Action<BatchResult>? BatchFinished;

    // ---- Queueing ----

    private sealed record LocalFile(string Path, string Name, string Folder, long Size, DateTimeOffset Modified);

    public async Task<QueueResult?> UploadAsync(IReadOnlyList<string> localPaths, string targetFolder, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var profile = _auth.Profile?.Id ?? "";
        var config = await _files.ConfigAsync(ct).ConfigureAwait(false);
        var failed = new List<ItemFailure>();
        progress?.Report("Looking through the files…");
        var (folders, found) = await Task.Run(() => Scan(localPaths, targetFolder, failed, ct), ct).ConfigureAwait(false);

        // What is there already, folder by folder. A folder that has yet to be made has nothing in it.
        var listings = new Dictionary<string, Dictionary<string, FileEntry>>();
        listings[targetFolder] = Index(await _files.ListAsync(targetFolder, ct).ConfigureAwait(false));
        foreach (var folder in folders)
        {
            ct.ThrowIfCancellationRequested();
            var parent = VirtualPath.Parent(folder);
            var name = VirtualPath.NameOf(folder);
            if (listings[parent].TryGetValue(name, out var existing))
            {
                if (!existing.IsDirectory) throw new LocalFileException($"“{folder}” can't be created: a file with that name is in the way.");
                listings[folder] = Index(await _files.ListAsync(folder, ct).ConfigureAwait(false));
                continue;
            }
            progress?.Report($"Creating {folder}");
            try { await _files.CreateFolderAsync(folder, ct).ConfigureAwait(false); }
            catch (ApiException e) when (e.IsConflict) { }
            listings[folder] = [];
        }

        var records = new List<TransferRecord>();
        var skipped = 0;
        var canReplace = config.AllowOverwrite;
        ConflictChoice? forAll = _settings.Current.Conflict is var preset && preset != ConflictChoice.Ask && (preset != ConflictChoice.Replace || canReplace) ? preset : null;
        var clashes = found.Count(f => listings[f.Folder].ContainsKey(f.Name));
        foreach (var file in found)
        {
            ct.ThrowIfCancellationRequested();
            if (file.Size > config.MaxUploadBytes)
            {
                failed.Add(new ItemFailure { Path = file.Path, Message = $"Larger than the {Format.Bytes(config.MaxUploadBytes)} this server accepts." });
                continue;
            }
            var conflict = "rename";
            if (listings[file.Folder].TryGetValue(file.Name, out var existing))
            {
                clashes--;
                var choice = forAll;
                if (choice is null)
                {
                    var answer = await _conflicts.AskAsync(new ConflictQuestion(file.Name, file.Folder, file.Size, file.Modified, existing, clashes, canReplace && !existing.IsDirectory)).ConfigureAwait(false);
                    if (answer is null) return null;
                    choice = answer.Choice;
                    if (answer.ForAll) forAll = choice;
                }
                if (choice == ConflictChoice.Skip) { skipped++; continue; }
                // A folder is never replaced by a file.
                if (choice == ConflictChoice.Replace && canReplace && !existing.IsDirectory) conflict = "overwrite";
            }
            records.Add(new TransferRecord
            {
                Kind = TransferKind.Upload, ProfileId = profile, Name = file.Name, LocalPath = file.Path, RemotePath = file.Folder,
                Size = file.Size, Modified = file.Modified, Conflict = conflict,
            });
        }
        Enqueue(records);
        return new QueueResult(records.Count, skipped, failed);

        // The store of a phone ignores case, so names that differ only in that do collide.
        static Dictionary<string, FileEntry> Index(IReadOnlyList<FileEntry> entries)
        {
            var index = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries) index[entry.Name] = entry;
            return index;
        }
    }

    private static (List<string> Folders, List<LocalFile> Files) Scan(IReadOnlyList<string> localPaths, string target, List<ItemFailure> failed, CancellationToken ct)
    {
        var folders = new List<string>();
        var files = new List<LocalFile>();
        foreach (var path in localPaths) Add(path, target, top: true);
        return (folders, files);

        void Add(string path, string folder, bool top)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var attributes = File.GetAttributes(path);
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                if (name.Length == 0) name = path.Replace(":", "").Trim('\\', '/');
                if (!attributes.HasFlag(FileAttributes.Directory))
                {
                    // desktop.ini and Thumbs.db, which nobody means to upload along with a folder.
                    if (!top && attributes.HasFlag(FileAttributes.System) && attributes.HasFlag(FileAttributes.Hidden)) return;
                    var info = new FileInfo(path);
                    files.Add(new LocalFile(path, name, folder, info.Length, info.LastWriteTimeUtc));
                    return;
                }
                // A link to a folder can lead back to where it came from.
                if (!top && attributes.HasFlag(FileAttributes.ReparsePoint) && new DirectoryInfo(path).LinkTarget is not null) return;
                var remote = VirtualPath.Combine(folder, name);
                if (!folders.Contains(remote)) folders.Add(remote);
                foreach (var child in Directory.EnumerateFileSystemEntries(path)) Add(child, remote, top: false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed.Add(new ItemFailure { Path = path, Message = e.Message });
            }
        }
    }

    public async Task<QueueResult> DownloadAsync(IReadOnlyList<FileEntry> entries, string localFolder, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var profile = _auth.Profile?.Id ?? "";
        var records = new List<TransferRecord>();
        var failed = new List<ItemFailure>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
            if (entry.IsDirectory) await AddFolderAsync(entry.Path, Claim(localFolder, entry.Name)).ConfigureAwait(false);
            else AddFile(entry, localFolder);
        Enqueue(records);
        return new QueueResult(records.Count, 0, failed);

        string Claim(string folder, string name)
        {
            var path = LocalNames.Free(Path.Combine(folder, LocalNames.Safe(name)), p => taken.Contains(p) || File.Exists(p) || Directory.Exists(p));
            taken.Add(path);
            return path;
        }

        void AddFile(FileEntry file, string folder) => records.Add(FileRecord(file, Claim(folder, file.Name), profile));

        async Task AddFolderAsync(string remote, string local)
        {
            progress?.Report($"Looking through {remote}");
            IReadOnlyList<FileEntry> children;
            try
            {
                children = await _files.ListAsync(remote, ct).ConfigureAwait(false);
                Directory.CreateDirectory(local);
            }
            catch (Exception e) when (e is ApiException { IsUnauthorized: false } or IOException or UnauthorizedAccessException)
            {
                failed.Add(new ItemFailure { Path = remote, Message = e.Message });
                return;
            }
            foreach (var child in children)
                if (child.IsDirectory) await AddFolderAsync(child.Path, Claim(local, child.Name)).ConfigureAwait(false);
                else AddFile(child, local);
        }
    }

    private static TransferRecord FileRecord(FileEntry file, string localPath, string profile) => new()
    {
        Kind = TransferKind.Download, ProfileId = profile, Name = Path.GetFileName(localPath), LocalPath = localPath,
        RemotePath = file.Path, Size = file.Size, Modified = file.Modified,
    };

    public TransferItem DownloadTo(FileEntry entry, string localPath, Action<TransferItem>? whenDone = null) => Enqueue([FileRecord(entry, localPath, _auth.Profile?.Id ?? "")], whenDone)[0];

    public TransferItem DownloadZip(IReadOnlyList<FileEntry> entries, string localPath) => Enqueue([new TransferRecord
    {
        Kind = TransferKind.Zip, ProfileId = _auth.Profile?.Id ?? "", Name = Path.GetFileName(localPath), LocalPath = localPath, Paths = [.. entries.Select(e => e.Path)],
    }])[0];

    public TransferItem DownloadVersion(string path, FileVersion version, string localPath) => Enqueue([new TransferRecord
    {
        Kind = TransferKind.Version, ProfileId = _auth.Profile?.Id ?? "", Name = Path.GetFileName(localPath), LocalPath = localPath,
        RemotePath = path, VersionId = version.Id, Size = version.Bytes,
    }])[0];

    private List<TransferItem> Enqueue(IReadOnlyList<TransferRecord> records, Action<TransferItem>? whenDone = null)
    {
        var items = records.Select(r => new TransferItem(r) { WhenDone = whenDone }).ToList();
        lock (_lock)
        {
            _all.AddRange(items);
            foreach (var item in items) _batch.Add(item);
            _dirty = true;
        }
        _ui.Post(() => _items.InsertRange(_items.TakeWhile(i => !i.IsOver).Count(), items));
        Pump();
        return items;
    }

    // ---- Running ----

    /// <summary>Start what may start. Called whenever something changed that could make room.</summary>
    private void Pump()
    {
        lock (_lock)
        {
            if (!_closing && _auth.State == SignInState.SignedIn)
            {
                Fill(uploads: true, _settings.Current.ParallelUploads);
                Fill(uploads: false, _settings.Current.ParallelDownloads);
            }
            if (!_ticking && _all.Any(i => i.IsActive || i.State == TransferState.Queued)) { _ticking = true; _timer.Change(Tick, Tick); }
        }
        _ui.Post(Publish);
    }

    private void Fill(bool uploads, int limit)
    {
        var free = Math.Clamp(limit, 1, 6) - _all.Count(i => i.IsUpload == uploads && i.Running is not null);
        if (free <= 0) return;
        foreach (var item in _all.Where(i => i.IsUpload == uploads && i.State == TransferState.Queued && i.Running is null).Take(free).ToList())
        {
            item.State = TransferState.Running;
            item.Error = item.Note = null;
            item.Running = new CancellationTokenSource();
            var stop = item.Running.Token;
            var task = Task.Run(() => RunAsync(item, stop), CancellationToken.None);
            _tasks.Add(task);
            _ = task.ContinueWith(t => { lock (_lock) _tasks.Remove(t); }, TaskScheduler.Default);
        }
    }

    private async Task RunAsync(TransferItem item, CancellationToken stop)
    {
        var end = TransferState.Failed;
        string? note = null;
        try
        {
            if (item.IsUpload) item.ResultPath = await _uploads.RunAsync(item, stop).ConfigureAwait(false);
            else await _downloads.RunAsync(item, stop).ConfigureAwait(false);
            end = TransferState.Completed;
        }
        catch (Exception) when (stop.IsCancellationRequested) { end = item.StopAs; }
        catch (ApiException e) when (e.IsUnauthorized) { end = TransferState.Held; }
        catch (CloudHubException e) { item.Error = e.Message; }
        catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException) { item.Error = e.Message; }
        catch (Exception e)
        {
            // A fault in this app. The transfer fails visibly instead of taking the queue with it.
            item.Error = $"Something went wrong: {e.Message}";
        }
        lock (_lock)
        {
            item.Running?.Dispose();
            item.Running = null;
            // Signed in again while it was stopping: straight back into the queue.
            if (end == TransferState.Held && !_closing && _auth.State == SignInState.SignedIn && _auth.Profile?.Id == item.ProfileId && stop.IsCancellationRequested) end = TransferState.Queued;
            item.Note = note;
            item.State = end;
            if (end == TransferState.Completed) item.Report(item.Size);
            _dirty = true;
        }
        if (end == TransferState.Cancelled) await DiscardAsync(item).ConfigureAwait(false);
        if (end == TransferState.Completed)
        {
            if (item.IsUpload) _files.NotifyChanged(item.RemotePath);
            if (item.WhenDone is { } whenDone) _ui.Post(() => whenDone(item));
        }
        Pump();
        CloseBatch();
    }

    private async Task DiscardAsync(TransferItem item)
    {
        if (!item.IsUpload) _downloads.Abandon(item);
        else if (_auth.State == SignInState.SignedIn && _auth.Profile?.Id == item.ProfileId) await _uploads.AbandonAsync(item).ConfigureAwait(false);
        else item.Session = null;
        item.Report(0);
        _ui.Post(Publish);
    }

    private void CloseBatch()
    {
        BatchResult? result = null;
        lock (_lock)
        {
            if (_batch.Count == 0 || _batch.Any(i => i.IsUnfinished)) return;
            var done = _batch.Where(i => i.IsFinished).ToList();
            var last = done.LastOrDefault();
            result = new BatchResult(done.Count(i => i.IsUpload), done.Count(i => !i.IsUpload), _batch.Count(i => i.HasFailed), last?.Name, last is { IsUpload: false } ? last.LocalPath : last?.ResultPath);
            _batch.Clear();
        }
        if (result.Uploaded + result.Downloaded + result.Failed > 0) _ui.Post(() => BatchFinished?.Invoke(result));
    }

    /// <summary>Transfers run only for the server that is signed in to; the others wait their turn.</summary>
    private void FollowSignIn()
    {
        lock (_lock)
        {
            var active = _auth.State == SignInState.SignedIn ? _auth.Profile?.Id : null;
            foreach (var item in _all)
                if (item.ProfileId == active) { if (item.State == TransferState.Held && item.Running is null) { item.State = TransferState.Queued; _batch.Add(item); } }
                else if (item.CanPause) Stop(item, TransferState.Held);
        }
        Pump();
    }

    // ---- Steering ----

    /// <summary>Call with the lock held.</summary>
    private void Stop(TransferItem item, TransferState becomes)
    {
        _dirty = true;
        if (item.Running is { } running) { item.StopAs = becomes; running.Cancel(); }
        else item.State = becomes;
    }

    public void Pause(TransferItem item) => Each([item], i => { if (i.CanPause) Stop(i, TransferState.Paused); });
    public void PauseAll() => Each(null, i => { if (i.CanPause) Stop(i, TransferState.Paused); });
    public void Resume(TransferItem item) => Each([item], Requeue);
    public void ResumeAll() => Each(null, i => { if (i.CanResume) Requeue(i); });
    public void RetryFailed() => Each(null, i => { if (i.HasFailed) Requeue(i); });
    public void Cancel(TransferItem item) => Each([item], Drop);
    public void CancelAll() => Each(null, Drop);

    private void Requeue(TransferItem item)
    {
        // Resumed before it has quite stopped: it goes back into the queue as soon as it has.
        if (item.Running is not null) { if (item.Running.IsCancellationRequested && item.StopAs == TransferState.Paused) item.StopAs = TransferState.Queued; return; }
        if (!item.CanResume && !item.CanRetry) return;
        item.Error = item.Note = null;
        item.State = _auth.State == SignInState.SignedIn && _auth.Profile?.Id == item.ProfileId ? TransferState.Queued : TransferState.Held;
        _batch.Add(item);
        _dirty = true;
    }

    private void Drop(TransferItem item)
    {
        if (!item.CanCancel) return;
        var idle = item.Running is null;
        Stop(item, TransferState.Cancelled);
        if (idle) _ = DiscardAsync(item);
    }

    private void Each(IReadOnlyList<TransferItem>? items, Action<TransferItem> act)
    {
        lock (_lock) foreach (var item in items ?? [.. _all]) act(item);
        Pump();
        CloseBatch();
    }

    public void ClearFinished()
    {
        lock (_lock) _all.RemoveAll(i => !i.IsUnfinished);
        _dirty = true;
        _ui.Post(() => { _items.RemoveWhere(i => !i.IsUnfinished); Publish(); });
    }

    // ---- Keeping up appearances ----

    private TimeSpan _sampled;

    private void OnTick()
    {
        lock (_lock)
        {
            if (!_ticking) return;
            var now = _clock.Elapsed;
            foreach (var item in _all) if (item.IsActive) item.Sample(now - _sampled);
            _sampled = now;
            if (!_all.Any(i => i.IsActive || i.State == TransferState.Queued)) { _ticking = false; _timer.Change(Timeout.Infinite, Timeout.Infinite); }
            if (_dirty || _all.Any(i => i.IsActive)) if (now - _lastSave > TimeSpan.FromSeconds(3 + _all.Count / 100.0) || !_ticking) Save();
        }
        _ui.Post(Publish);
    }

    /// <summary>What is over goes below everything that still matters, the latest first. One move for each, also among thousands.</summary>
    private void Arrange()
    {
        var last = _items.Count - 1;
        while (last >= 0 && _items[last].IsOver) last--;
        for (var i = 0; i < last;)
            if (_items[i].IsOver) _items.Move(i, last--);
            else i++;
    }

    private void Publish()
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var item in _all) changed |= item.Publish();
            if (changed) Arrange();
            var s = Summary;
            var before = (s.Uploading, s.Downloading, s.Waiting, s.Paused, s.Failed);
            s.Uploading = _all.Count(i => i.IsUpload && i.IsActive);
            s.Downloading = _all.Count(i => !i.IsUpload && i.IsActive);
            s.Waiting = _all.Count(i => i.State == TransferState.Queued);
            s.Paused = _all.Count(i => i.State is TransferState.Paused or TransferState.Held);
            s.Failed = _all.Count(i => i.HasFailed);
            s.HasTrouble = _all.Any(i => i.State == TransferState.Retrying);
            // Paused and finished ones count towards the whole only as part of the batch they belong to.
            var counted = _batch.Where(i => i.State is not (TransferState.Cancelled or TransferState.Failed or TransferState.Paused or TransferState.Held)).ToList();
            s.Bytes = counted.Sum(i => i.Size);
            s.Transferred = counted.Sum(i => Math.Min(i.Transferred, i.Size));
            s.Speed = _all.Sum(i => i.IsActive ? i.Speed : 0);
            if (changed || before != (s.Uploading, s.Downloading, s.Waiting, s.Paused, s.Failed)) s.Publish();
        }
    }

    /// <summary>Call with the lock held.</summary>
    private void Save()
    {
        _dirty = false;
        _lastSave = _clock.Elapsed;
        JsonFile.Write(_paths.Transfers, _all.Where(i => i.IsUnfinished).Select(i => i.Record).ToList(), Json);
    }

    public async Task ShutdownAsync()
    {
        Task[] running;
        lock (_lock)
        {
            _closing = true;
            foreach (var item in _all) if (item.Running is not null) Stop(item, TransferState.Held);
            running = [.. _tasks];
        }
        await Task.WhenAny(Task.WhenAll(running), Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
        lock (_lock) Save();
    }

    public void Dispose()
    {
        _auth.Changed -= FollowSignIn;
        _timer.Dispose();
    }
}
