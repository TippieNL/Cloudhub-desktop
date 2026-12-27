using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;

namespace CloudHub.Core.Services.Transfers;

public interface IDownloadService
{
    /// <summary>Fetch one file, archive or version to disk. Returns the path it was saved under.</summary>
    Task<string> RunAsync(TransferItem item, CancellationToken ct);
    /// <summary>Delete what was saved of a download that will not be finished.</summary>
    void Abandon(TransferItem item);
}

/// <summary>
/// Streams to a file beside the destination and renames it when it is whole. The server's download route
/// ignores ranges, so an interrupted film, picture or document continues through the preview routes,
/// which honour them; other files have to start again.
/// </summary>
public sealed class DownloadService(IApiService api, RetryPolicy retry) : IDownloadService
{
    public const string PartSuffix = ".cloudhub-part";
    private const int BufferSize = 128 << 10;
    private const int DiskFull = unchecked((int)0x80070070), HandleDiskFull = unchecked((int)0x80070027);
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(60);
    /// <summary>The server builds the whole archive before it sends the first byte.</summary>
    private static readonly TimeSpan ZipTime = TimeSpan.FromMinutes(30);

    public async Task<string> RunAsync(TransferItem item, CancellationToken ct)
    {
        var failures = 0;
        var route = item.Kind == TransferKind.Download ? RangeRoute(item.Name) : null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var part = PreparePart(item);
                await using (var file = OpenPart(part))
                {
                    var from = route is null ? 0 : Math.Min(file.Length, item.Transferred);
                    if (item.Size > 0 && from > item.Size) from = 0;
                    file.SetLength(from);
                    file.Position = from;
                    item.Report(from);
                    var whole = from > 0 && from == item.Size;
                    while (!whole)
                    {
                        using var response = await RequestAsync(item, route, from, ct).ConfigureAwait(false);
                        var ranged = response.StatusCode == HttpStatusCode.PartialContent;
                        if (from > 0 && (!ranged || response.Content.Headers.ContentRange is not { } range || range.From != from || range.Length != item.Size))
                        {
                            // Changed on the server since: a mix of old and new would be worthless.
                            from = 0;
                            file.SetLength(0);
                            file.Position = 0;
                            item.Report(0);
                            if (ranged) { item.Size = response.Content.Headers.ContentRange?.Length ?? 0; continue; }
                        }
                        if (from == 0)
                        {
                            if (response.Content.Headers.ContentLength is { } length && !ranged) item.Size = length;
                            CheckRoom(item, part);
                        }
                        item.Note = null;
                        if (item.State == TransferState.Retrying) item.State = TransferState.Running;
                        var expected = response.Content.Headers.ContentLength;
                        var got = await CopyAsync(response, file, item, () => failures = 0, ct).ConfigureAwait(false);
                        from += got;
                        if (expected is { } e && got < e) throw new IOException("The connection was cut.");
                        whole = !ranged || from >= item.Size;
                    }
                    if (item.Size <= 0) item.Size = from;
                }
                return Finish(item, part);
            }
            catch (ApiException e) when (e.Status == 415 && route is not null)
            {
                // The server judges by content and won't show this one; the plain route always works.
                route = null;
                item.Report(0);
            }
            catch (Exception e) when (retry.ShouldRetry(e, ++failures) && !ct.IsCancellationRequested)
            {
                item.Note = $"{(e is CloudHubException ? e.Message : "The connection was interrupted.")} Trying again…";
                item.State = TransferState.Retrying;
                await retry.WaitAsync(failures, e, ct).ConfigureAwait(false);
            }
        }
    }

    private static string? RangeRoute(string name) => FileTypes.KindOf(name) switch
    {
        FileKind.Video or FileKind.Audio => "/api/files/stream",
        FileKind.Image or FileKind.Pdf or FileKind.Text => "/api/files/preview",
        _ => null,
    };

    private Task<HttpResponseMessage> RequestAsync(TransferItem item, string? route, long from, CancellationToken ct)
    {
        switch (item.Kind)
        {
            case TransferKind.Zip:
                item.Note = "The server is building the archive…";
                return api.OpenAsync(() => new HttpRequestMessage(HttpMethod.Post, api.UrlFor("/api/files/download-zip"))
                {
                    Content = new ByteArrayContent(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { files = item.Paths }, CloudHubJson.Options))
                    {
                        Headers = { ContentType = new MediaTypeHeaderValue("application/json") },
                    },
                }, ZipTime, ct);
            case TransferKind.Version:
                return api.OpenAsync(() => new HttpRequestMessage(HttpMethod.Get, api.UrlFor("/api/files/versions/download",
                    new Dictionary<string, string?> { ["path"] = item.RemotePath, ["id"] = item.VersionId })), ct: ct);
            default:
                return api.OpenAsync(() =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, api.UrlFor(from > 0 ? route! : "/api/files/download",
                        new Dictionary<string, string?> { ["path"] = item.RemotePath }));
                    if (from > 0)
                    {
                        request.Headers.Range = new RangeHeaderValue(from, null);
                        if (item.Modified != default)
                            request.Headers.IfRange = new RangeConditionHeaderValue(DateTimeOffset.FromUnixTimeSeconds(item.Modified.ToUnixTimeSeconds()));
                    }
                    return request;
                }, ct: ct);
        }
    }

    private static async Task<long> CopyAsync(HttpResponseMessage response, FileStream file, TransferItem item, Action progressed, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        long total = 0;
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                stall.CancelAfter(Stall);
                int read;
                try { read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The server stopped sending."); }
                if (read == 0) break;
                try { await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false); }
                catch (IOException e) { throw Local(e); }
                total += read;
                item.Advance(read);
                progressed();
            }
            try { await file.FlushAsync(ct).ConfigureAwait(false); }
            catch (IOException e) { throw Local(e); }
            return total;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static LocalFileException Local(Exception e) => new(e.HResult is DiskFull or HandleDiskFull
        ? "There isn't enough space left on this disk."
        : $"The file can't be saved: {e.Message}", e);

    private static string PreparePart(TransferItem item)
    {
        if (item.Session is { } known && Path.GetDirectoryName(known) == Path.GetDirectoryName(item.LocalPath)) return known;
        item.Report(0);
        return item.Session = Path.Combine(Path.GetDirectoryName(item.LocalPath)!, $"{Path.GetFileName(item.LocalPath)}.{item.Id[..6]}{PartSuffix}");
    }

    private static FileStream OpenPart(string part)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(part)!);
            return new FileStream(part, new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.Read, Options = FileOptions.Asynchronous, BufferSize = 0 });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Local(e); }
    }

    private static void CheckRoom(TransferItem item, string part)
    {
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(part))!).AvailableFreeSpace; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return; /* a network folder; writing will tell */ }
        if (item.Size > free) throw new LocalFileException($"There isn't enough space on this disk: {Format.Bytes(item.Size)} needed, {Format.Bytes(free)} free.");
    }

    private static string Finish(TransferItem item, string part)
    {
        try
        {
            if (item.Modified != default) File.SetLastWriteTimeUtc(part, item.Modified.UtcDateTime);
            while (true)
            {
                var path = LocalNames.Free(item.LocalPath);
                try { File.Move(part, path, overwrite: false); }
                catch (IOException) when (File.Exists(path)) { continue; /* taken in the meantime */ }
                item.LocalPath = path;
                item.Name = Path.GetFileName(path);
                item.Session = null;
                return path;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Local(e); }
    }

    public void Abandon(TransferItem item)
    {
        if (item.Session is not { } part) return;
        item.Session = null;
        try { File.Delete(part); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
