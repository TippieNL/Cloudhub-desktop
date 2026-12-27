using System.Text.Json.Serialization;
using CloudHub.Core.Helpers;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CloudHub.Core.Services.Transfers;

public enum TransferKind { Upload, Download, Zip, Version }

public enum TransferState
{
    Queued, Running,
    /// <summary>Running, but waiting to try again after a problem.</summary>
    Retrying,
    Paused,
    /// <summary>Waits for its server to be signed in to.</summary>
    Held,
    Completed, Failed, Cancelled,
}

/// <summary>What is written to disk, so that an unfinished transfer survives a restart.</summary>
public sealed record TransferRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public TransferKind Kind { get; init; }
    public string ProfileId { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>Upload: the file being sent. Otherwise: where the result goes.</summary>
    public string LocalPath { get; init; } = "";
    /// <summary>Upload: the folder it goes to. Otherwise: the file being fetched.</summary>
    public string RemotePath { get; init; } = "";
    /// <summary>What goes into a ZIP.</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];
    public string? VersionId { get; init; }
    public long Size { get; init; }
    public long Transferred { get; init; }
    /// <summary>When the source last changed: a resumed transfer continues only with the same content.</summary>
    public DateTimeOffset Modified { get; init; }
    /// <summary>Upload: rename or overwrite, as the server's API calls it.</summary>
    public string Conflict { get; init; } = "rename";
    /// <summary>Upload: the server's name for this upload. Download: the unfinished file.</summary>
    public string? Session { get; init; }
    public TransferState State { get; init; }
}

/// <summary>
/// One transfer. The engine writes to it from any thread; <see cref="Publish"/> announces what changed,
/// a few times a second and on the UI thread.
/// </summary>
public sealed class TransferItem(TransferRecord record) : ObservableObject
{
    private long _transferred = record.Transferred;
    private double _rate;
    private long _sampled = record.Transferred;
    private (TransferState, string?, string?, long, long, double, string, string) _shown;

    public string Id => record.Id;
    public TransferKind Kind => record.Kind;
    public string ProfileId => record.ProfileId;
    public string RemotePath => record.RemotePath;
    public IReadOnlyList<string> Paths => record.Paths;
    public string? VersionId => record.VersionId;

    public string Name { get; internal set; } = record.Name;
    public string LocalPath { get; internal set; } = record.LocalPath;
    public long Size { get; internal set; } = record.Size;
    public DateTimeOffset Modified { get; internal set; } = record.Modified;
    public string Conflict { get; internal set; } = record.Conflict;
    public string? Session { get; internal set; } = record.Session;
    public TransferState State { get; internal set; } = record.State;
    public string? Error { get; internal set; }
    /// <summary>What it is doing or waiting for, when that is not plain from its progress.</summary>
    public string? Note { get; internal set; }
    /// <summary>Upload: where the file ended up on the server.</summary>
    public string? ResultPath { get; internal set; }
    public double Speed => _rate;

    public long Transferred => Interlocked.Read(ref _transferred);
    internal void Report(long transferred) => Interlocked.Exchange(ref _transferred, transferred);
    internal void Advance(long bytes) => Interlocked.Add(ref _transferred, bytes);

    internal CancellationTokenSource? Running { get; set; }
    internal Action<TransferItem>? WhenDone { get; init; }
    /// <summary>What to become once the work in progress has stopped.</summary>
    internal TransferState StopAs { get; set; } = TransferState.Paused;

    public bool IsUpload => Kind == TransferKind.Upload;
    public bool IsActive => State is TransferState.Running or TransferState.Retrying;
    public bool IsUnfinished => State is not (TransferState.Completed or TransferState.Failed or TransferState.Cancelled);
    public bool IsFinished => State == TransferState.Completed;
    public bool HasFailed => State == TransferState.Failed;
    /// <summary>Nothing will happen to it any more, and nobody has to do anything about it.</summary>
    internal bool IsOver => State is TransferState.Completed or TransferState.Cancelled;
    public bool CanPause => State is TransferState.Queued or TransferState.Running or TransferState.Retrying;
    public bool CanResume => State == TransferState.Paused;
    public bool CanRetry => State is TransferState.Failed or TransferState.Cancelled;
    public bool CanCancel => IsUnfinished;
    /// <summary>The size is unknown until the server has built the archive.</summary>
    public bool IsIndeterminate => State == TransferState.Running && Size <= 0 && Transferred == 0;
    public double Percent => IsFinished ? 100 : Size > 0 ? Math.Clamp(100.0 * Transferred / Size, 0, 100) : 0;
    public TimeSpan? Remaining => State == TransferState.Running && _rate > 1 && Size > Transferred ? TimeSpan.FromSeconds((Size - Transferred) / _rate) : null;

    public string Status => State switch
    {
        TransferState.Queued => "Waiting for its turn",
        TransferState.Running => Note ?? Progress(),
        TransferState.Retrying => Note ?? "Trying again…",
        TransferState.Paused => $"Paused at {Percent:0}%",
        TransferState.Held => Note ?? "Continues after you sign in",
        TransferState.Completed => $"{(IsUpload ? "Uploaded" : "Downloaded")} · {Format.Bytes(Size)}",
        TransferState.Cancelled => Error is null ? "Cancelled" : $"Cancelled · {Error}",
        _ => Error ?? "Failed",
    };

    private string Progress()
    {
        var parts = new List<string> { Size > 0 ? $"{Format.Bytes(Transferred)} of {Format.Bytes(Size)}" : Format.Bytes(Transferred) };
        if (Format.Speed(_rate) is { Length: > 0 } speed) parts.Add(speed);
        if (Format.Remaining(Remaining) is { Length: > 0 } left) parts.Add(left);
        return string.Join(" · ", parts);
    }

    /// <summary>Measure the speed over the time since the last call, smoothed so that the number can be read.</summary>
    internal void Sample(TimeSpan elapsed)
    {
        var now = Transferred;
        if (State != TransferState.Running) { _rate = 0; _sampled = now; return; }
        if (elapsed.TotalSeconds < 0.05) return;
        var rate = Math.Max(0, now - _sampled) / elapsed.TotalSeconds;
        _rate = _rate <= 0 ? rate : _rate * 0.8 + rate * 0.2;
        _sampled = now;
    }

    internal bool Publish()
    {
        var now = (State, Error, Note, Size, Transferred, _rate, Name, LocalPath);
        if (now == _shown) return false;
        _shown = now;
        // One announcement for all: every bound value depends on several of these.
        OnPropertyChanged(string.Empty);
        return true;
    }

    [JsonIgnore]
    internal TransferRecord Record => record with
    {
        Name = Name, LocalPath = LocalPath, Size = Size, Modified = Modified, Conflict = Conflict, Session = Session,
        Transferred = Transferred, State = State,
    };
}

/// <summary>A problem with a file on this PC. Trying again by itself will not help.</summary>
public sealed class LocalFileException(string message, Exception? inner = null) : CloudHubException(message, inner);

/// <summary>When to try again, and when to stop trying.</summary>
public sealed class RetryPolicy(Abstractions.IConnectivity connectivity)
{
    /// <summary>A server that keeps answering with errors is broken, not busy.</summary>
    public int MaxServerErrors { get; init; } = 8;
    /// <summary>A phone that is out of reach may come home later; at half a minute each this is about an hour.</summary>
    public int MaxConnectionErrors { get; init; } = 120;
    /// <summary>Shortens the waits in tests.</summary>
    public double Scale { get; init; } = 1;

    public bool ShouldRetry(Exception e, int failures) => e switch
    {
        ApiException { IsTransient: true } => failures < MaxServerErrors,
        ConnectionException { IsTransient: true } => failures < MaxConnectionErrors,
        IOException or HttpRequestException => failures < MaxConnectionErrors,
        _ => false,
    };

    /// <summary>Wait before attempt number <paramref name="failures"/> + 1, or until the network comes back.</summary>
    public async Task WaitAsync(int failures, Exception? cause, CancellationToken ct)
    {
        var seconds = Math.Min(30, Math.Pow(2, Math.Min(failures, 6) - 1));
        if (cause is ApiException { RetryAfter: { } asked }) seconds = Math.Clamp(asked, seconds, 300);
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Online() => wake.TrySetResult();
        connectivity.CameOnline += Online;
        try
        {
            using var enough = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(seconds * Scale), enough.Token), wake.Task).ConfigureAwait(false);
            enough.Cancel();
            ct.ThrowIfCancellationRequested();
        }
        finally { connectivity.CameOnline -= Online; }
    }
}
