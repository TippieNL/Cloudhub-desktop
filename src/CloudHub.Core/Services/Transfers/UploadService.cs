using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace CloudHub.Core.Services.Transfers;

public interface IUploadService
{
    /// <summary>Send one file, from wherever the server says it stopped. Returns where the file ended up.</summary>
    Task<string> RunAsync(TransferItem item, CancellationToken ct);
    /// <summary>Tell the server to drop what it holds of an upload that will not be finished.</summary>
    Task AbandonAsync(TransferItem item);
    /// <summary>Something is being played from the same server: leave it room.</summary>
    bool Gentle { get; set; }
}

public sealed partial class UploadService(IApiService api, IFileService files, RetryPolicy retry) : IUploadService
{
    private const int SmallestChunk = 256 << 10, FirstChunk = 1 << 20;
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AnswerTime = TimeSpan.FromMinutes(5);

    public bool Gentle { get; set; }

    public async Task<string> RunAsync(TransferItem item, CancellationToken ct)
    {
        using var source = OpenSource(item);
        var failures = 0;
        var chunk = FirstChunk;
        var finishing = false;
        UploadStatus? status = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (finishing)
                {
                    // The answer to "complete" got lost. If the server no longer knows the upload, it finished.
                    try { status = await StatusAsync(item, ct).ConfigureAwait(false); }
                    catch (ApiException e) when (e.IsNotFound)
                    {
                        if (await FindFinishedAsync(item, ct).ConfigureAwait(false) is { } path) return path;
                        status = null;
                    }
                    finishing = false;
                }
                // Asking to start an upload that exists says how much of it has arrived.
                status ??= await StartAsync(item, ct).ConfigureAwait(false);
                item.Report(status.Received);
                if (status.Received < item.Size)
                {
                    var limit = (int)Math.Clamp(status.ChunkBytes, 1, 64 << 20);
                    var length = (int)Math.Min(Math.Min(Gentle ? SmallestChunk : chunk, limit), item.Size - status.Received);
                    var clock = Stopwatch.StartNew();
                    var next = await SendChunkAsync(item, source, status.Received, length, ct).ConfigureAwait(false);
                    chunk = NextChunk(chunk, length, clock.Elapsed, limit);
                    if (next.Received > status.Received) Recovered(item, ref failures);
                    status = next;
                    item.Report(next.Received);
                    if (Gentle && next.Received < item.Size) await Task.Delay(1500, ct).ConfigureAwait(false);
                    continue;
                }

                if (HasChanged(item)) throw new LocalFileException("The file changed while it was being uploaded. Upload it again.");
                finishing = true;
                var done = await api.SendAsync<UploadComplete>(HttpMethod.Post, "/api/uploads/complete", new { id = item.Session }, AnswerTime, ct).ConfigureAwait(false);
                return done.Path.Length > 0 ? done.Path : VirtualPath.Combine(item.RemotePath, done.Name.Length > 0 ? done.Name : item.Name);
            }
            // 404: the server forgot the upload. 409: it holds another amount than we thought. Both are settled by asking again.
            catch (ApiException e) when (e.IsNotFound || (e.IsConflict && !finishing))
            {
                if (++failures > retry.MaxServerErrors) throw;
                // Asking to start was refused: the id stands for a different file.
                if (e.IsConflict && status is null) item.Session = NewId();
                status = null;
            }
            catch (Exception e) when (retry.ShouldRetry(e, ++failures) && !ct.IsCancellationRequested)
            {
                status = null;
                item.Note = $"{e.Message} Trying again…";
                item.State = TransferState.Retrying;
                await retry.WaitAsync(failures, e, ct).ConfigureAwait(false);
            }
        }
    }

    private static void Recovered(TransferItem item, ref int failures)
    {
        failures = 0;
        if (item.State != TransferState.Retrying) return;
        item.Note = null;
        item.State = TransferState.Running;
    }

    /// <summary>Aim for a chunk every two seconds: small enough to lose little, large enough to go fast.</summary>
    internal static int NextChunk(int current, int sent, TimeSpan took, int limit)
    {
        // A last, short chunk says nothing about the speed of a full one.
        if (sent < current && sent < limit) return current;
        var factor = Math.Clamp(2.0 / Math.Max(0.05, took.TotalSeconds), 0.5, 2);
        return (int)Math.Clamp(current * factor, Math.Min(SmallestChunk, limit), limit);
    }

    internal static string NewId() => "desktop-" + Guid.NewGuid().ToString("N");

    private static SafeFileHandle OpenSource(TransferItem item)
    {
        try
        {
            var handle = File.OpenHandle(item.LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (HasChanged(item) || item.Session is null)
            {
                // Different content must not be appended to what was sent of the old.
                var info = new FileInfo(item.LocalPath);
                (item.Size, item.Modified, item.Session) = (info.Length, info.LastWriteTimeUtc, NewId());
                item.Report(0);
            }
            return handle;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { throw new LocalFileException("The file is no longer on this PC.", e); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new LocalFileException($"The file can't be read: {e.Message}", e); }
    }

    private static bool HasChanged(TransferItem item)
    {
        var info = new FileInfo(item.LocalPath);
        return !info.Exists || info.Length != item.Size || Math.Abs((info.LastWriteTimeUtc - item.Modified.UtcDateTime).TotalSeconds) > 2;
    }

    private Task<UploadStatus> StartAsync(TransferItem item, CancellationToken ct) =>
        api.SendAsync<UploadStatus>(HttpMethod.Post, "/api/uploads/init",
            new { uploadId = item.Session, targetPath = item.RemotePath, name = item.Name, size = item.Size, conflict = item.Conflict }, ct: ct);

    private Task<UploadStatus> StatusAsync(TransferItem item, CancellationToken ct) =>
        api.GetAsync<UploadStatus>("/api/uploads/status", new Dictionary<string, string?> { ["id"] = item.Session }, ct);

    private async Task<UploadStatus> SendChunkAsync(TransferItem item, SafeFileHandle source, long offset, int length, CancellationToken ct)
    {
        // Given up on only when nothing moves; a slow line may take as long as it needs.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        FileSlice? slice = null;
        try
        {
            using var response = await api.OpenAsync(() =>
            {
                item.Report(offset);
                stall.CancelAfter(Stall);
                var request = new HttpRequestMessage(HttpMethod.Put, api.UrlFor("/api/uploads/chunk", new Dictionary<string, string?> { ["id"] = item.Session }))
                {
                    Content = slice = new FileSlice(source, offset, length, sent => { item.Advance(sent); stall.CancelAfter(Stall); }),
                };
                request.Headers.Add("X-Upload-Offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return request;
            }, Timeout.InfiniteTimeSpan, stall.Token).ConfigureAwait(false);
            await using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync<UploadStatus>(body, CloudHubJson.Options, stall.Token).ConfigureAwait(false) ?? throw new IOException("Empty answer.");
        }
        catch (Exception e) when (slice?.Problem is { } problem && e is not OperationCanceledException) { throw new LocalFileException($"The file can't be read any further: {problem.Message}", problem); }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { throw ConnectionException.From(e, api.BaseAddress); }
        catch (JsonException e) { throw ConnectionException.From(new IOException("Unreadable answer.", e), api.BaseAddress); }
    }

    [GeneratedRegex(@"^ \(\d+\)$")]
    private static partial Regex Numbered();

    private async Task<string?> FindFinishedAsync(TransferItem item, CancellationToken ct)
    {
        var stem = Path.GetFileNameWithoutExtension(item.Name);
        var ext = Path.GetExtension(item.Name);
        return (await files.ListAsync(item.RemotePath, ct).ConfigureAwait(false))
            .Where(f => !f.IsDirectory && f.Size == item.Size && (f.Name == item.Name
                || (f.Name.StartsWith(stem, StringComparison.Ordinal) && f.Name.EndsWith(ext, StringComparison.Ordinal)
                    && f.Name.Length > stem.Length + ext.Length && Numbered().IsMatch(f.Name[stem.Length..^ext.Length]))))
            .OrderByDescending(f => f.Modified).FirstOrDefault()?.Path;
    }

    public async Task AbandonAsync(TransferItem item)
    {
        if (item.Session is not { } id) return;
        item.Session = null;
        try { await api.SendAsync<JsonElement>(HttpMethod.Delete, "/api/uploads/cancel", new { id }).ConfigureAwait(false); }
        // Left alone, the server drops it after its upload_abandon_hours.
        catch (Exception e) when (e is CloudHubException or InvalidOperationException) { item.Error = "The server didn't answer and removes the part it has by itself, later"; }
    }

    /// <summary>Part of a file as a request body, read while it is sent.</summary>
    private sealed class FileSlice : HttpContent
    {
        private const int Block = 64 << 10;
        private readonly SafeFileHandle _file;
        private readonly long _offset;
        private readonly int _length;
        private readonly Action<int> _sent;

        public FileSlice(SafeFileHandle file, long offset, int length, Action<int> sent)
        {
            (_file, _offset, _length, _sent) = (file, offset, length, sent);
            Headers.ContentType = new("application/octet-stream");
        }

        public Exception? Problem { get; private set; }

        protected override bool TryComputeLength(out long length) { length = _length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(Block);
            try
            {
                for (var done = 0; done < _length;)
                {
                    int read;
                    try
                    {
                        read = await RandomAccess.ReadAsync(_file, buffer.AsMemory(0, Math.Min(Block, _length - done)), _offset + done, ct).ConfigureAwait(false);
                        if (read == 0) throw new EndOfStreamException("it became shorter while it was being sent");
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Problem = e; throw; }
                    await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    _sent(read);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }
}
