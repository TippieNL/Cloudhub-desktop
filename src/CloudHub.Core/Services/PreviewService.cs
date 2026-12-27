using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;

namespace CloudHub.Core.Services;

public sealed record TextPreview(string Text, bool Truncated);

public interface IPreviewService
{
    /// <summary>Read a file piece by piece, without downloading it whole.</summary>
    /// <param name="blockSize">How much one request fetches. The server gives at most 8 MiB.</param>
    RangedFile Open(FileEntry entry, int blockSize = 1 << 20);
    Task<TextPreview> TextAsync(FileEntry entry, CancellationToken ct = default);
    /// <summary>The path of the cached thumbnail, or null when the file has none.</summary>
    Task<string?> ThumbnailAsync(FileEntry entry, CancellationToken ct = default);
    Task<IReadOnlyList<SubtitleTrack>> SubtitlesAsync(FileEntry video, CancellationToken ct = default);
    Task<IReadOnlyList<SubtitleCue>> SubtitleAsync(SubtitleTrack track, CancellationToken ct = default);
    long CacheSize();
    void ClearCache();
}

public sealed class PreviewService(IApiService api, AppPaths paths) : IPreviewService
{
    public const int TextLimit = 512 * 1024;
    private const long CacheLimit = 256L * 1024 * 1024;
    private readonly SemaphoreSlim _thumbnails = new(4, 4);
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _loading = new();
    private int _sinceTrim;

    public RangedFile Open(FileEntry entry, int blockSize = 1 << 20) => new(api, RouteFor(entry), entry.Path, entry.Size, blockSize);

    /// <summary>/stream serves video and audio by extension; /preview everything else that may be shown inline.</summary>
    public static string RouteFor(FileEntry entry) => entry.Kind is FileKind.Video or FileKind.Audio ? "/api/files/stream" : "/api/files/preview";

    public async Task<TextPreview> TextAsync(FileEntry entry, CancellationToken ct = default)
    {
        if (entry.Size == 0) return new TextPreview("", false);
        using var file = Open(entry, TextLimit);
        var buffer = new byte[Math.Min(entry.Size, TextLimit)];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await file.ReadAsync(read, buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) break;
            read += n;
        }
        return new TextPreview(Decode(buffer.AsSpan(0, read), entry.Size > read), entry.Size > read);
    }

    /// <summary>UTF-8 or UTF-16 by its mark, UTF-8 when it is valid, and otherwise the Western Windows code page.</summary>
    internal static string Decode(ReadOnlySpan<byte> bytes, bool cut = false)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return Encoding.UTF8.GetString(bytes[3..]);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        // A cut in the middle of a character must not make the whole text look like something else.
        if (cut)
        {
            var lead = bytes.Length - 1;
            while (lead > 0 && lead > bytes.Length - 4 && (bytes[lead] & 0xC0) == 0x80) lead--;
            var needs = lead < 0 ? 0 : bytes[lead] switch { >= 0xF0 => 4, >= 0xE0 => 3, >= 0xC0 => 2, _ => 1 };
            if (lead + needs > bytes.Length) bytes = bytes[..lead];
        }
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }

    public async Task<string?> ThumbnailAsync(FileEntry entry, CancellationToken ct = default)
    {
        if (!entry.CanHaveThumbnail) return null;
        // The date is part of the name, so a replaced picture gets a new thumbnail and the old one ages out.
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{api.BaseAddress}\n{entry.Path}\n{entry.Modified.ToUnixTimeSeconds()}\n{entry.Size}")))[..40];
        var file = Path.Combine(paths.Thumbnails, key[..2], key + ".webp");
        if (File.Exists(file)) return file;
        // Shared between callers and not cancelled with one of them; a cell scrolled away is often back at once.
        var load = _loading.GetOrAdd(key, _ => new Lazy<Task<string?>>(() => FetchThumbnailAsync(entry, file)));
        try { return await load.Value.WaitAsync(ct).ConfigureAwait(false); }
        finally { if (load.Value.IsCompleted) _loading.TryRemove(key, out _); }
    }

    private async Task<string?> FetchThumbnailAsync(FileEntry entry, string file)
    {
        await _thumbnails.WaitAsync().ConfigureAwait(false);
        try
        {
            using var response = await api.OpenAsync(() => new HttpRequestMessage(HttpMethod.Get,
                api.UrlFor("/api/thumbnail", new Dictionary<string, string?> { ["path"] = entry.Path }))).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (bytes.Length == 0 || !JsonFile.WriteBytes(file, bytes)) return null;
            if (Interlocked.Increment(ref _sinceTrim) % 200 == 1) _ = Task.Run(() => Trim(CacheLimit));
            return file;
        }
        // A missing thumbnail is an icon instead, not an error to put in front of anybody.
        catch (Exception e) when (e is CloudHubException or HttpRequestException or IOException) { return null; }
        finally { _thumbnails.Release(); }
    }

    public async Task<IReadOnlyList<SubtitleTrack>> SubtitlesAsync(FileEntry video, CancellationToken ct = default) =>
        (await api.GetAsync<SubtitleListing>("/api/files/subtitles", new Dictionary<string, string?> { ["path"] = video.Path }, ct).ConfigureAwait(false)).Tracks;

    public async Task<IReadOnlyList<SubtitleCue>> SubtitleAsync(SubtitleTrack track, CancellationToken ct = default)
    {
        using var response = await api.OpenAsync(() => new HttpRequestMessage(HttpMethod.Get,
            api.UrlFor("/api/files/subtitle", new Dictionary<string, string?> { ["path"] = track.Path })), ct: ct).ConfigureAwait(false);
        return WebVtt.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    public long CacheSize()
    {
        try { return new DirectoryInfo(paths.Thumbnails).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    public void ClearCache() => Trim(0);

    private void Trim(long limit)
    {
        try
        {
            var files = new DirectoryInfo(paths.Thumbnails).EnumerateFiles("*", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            long kept = 0;
            foreach (var file in files)
                if ((kept += file.Length) > limit)
                    try { file.Delete(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* being shown right now */ }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// A file on the server that is read at random, in blocks fetched with range requests. Blocks are kept for
/// a while, because players and PDF readers jump back and forth, and the next ones are fetched ahead of
/// time. No connection stays open between blocks: a paused film must not hold one of the few PHP workers
/// a phone has.
/// </summary>
public sealed class RangedFile : IDisposable
{
    private const int KeptBytes = 24 << 20;
    private readonly IApiService _api;
    private readonly string _route, _path;
    private readonly int _block, _kept;
    private readonly Lock _lock = new();
    private readonly LinkedList<(long Index, Task<byte[]> Data)> _blocks = new();
    private readonly CancellationTokenSource _closed = new();
    private long _lastIndex = -2;

    internal RangedFile(IApiService api, string route, string path, long size, int blockSize)
    {
        (_api, _route, _path, Size, _block) = (api, route, path, size, Math.Clamp(blockSize, 64 << 10, 8 << 20));
        _kept = Math.Max(3, KeptBytes / _block);
    }

    public long Size { get; }
    /// <summary>Range requests made, for tests and diagnostics.</summary>
    public int Requests { get; private set; }

    /// <summary>Read up to the end of the block that holds the position. 0 at the end of the file.</summary>
    public async ValueTask<int> ReadAsync(long position, Memory<byte> into, CancellationToken ct = default)
    {
        if (position >= Size || into.Length == 0) return 0;
        var index = position / _block;
        var data = await Fetch(index).WaitAsync(ct).ConfigureAwait(false);
        lock (_lock)
        {
            // Only when reading on, not for every jump of somebody dragging the position.
            if (index == _lastIndex + 1 || index == _lastIndex)
                for (var ahead = 1; ahead <= 2 && (index + ahead) * _block < Size && ahead * (long)_block <= 4 << 20; ahead++) _ = Fetch(index + ahead);
            _lastIndex = index;
        }
        var offset = (int)(position - index * _block);
        var count = Math.Min(into.Length, data.Length - offset);
        if (count <= 0) return 0;
        data.AsMemory(offset, count).CopyTo(into);
        return count;
    }

    private Task<byte[]> Fetch(long index)
    {
        lock (_lock)
        {
            for (var node = _blocks.First; node is not null; node = node.Next)
                if (node.Value.Index == index)
                {
                    _blocks.Remove(node);
                    if (node.Value.Data is { IsFaulted: true } or { IsCanceled: true }) break;
                    _blocks.AddFirst(node);
                    return node.Value.Data;
                }
            Requests++;
            var data = Task.Run(() => LoadAsync(index * _block, (int)Math.Min(_block, Size - index * _block)));
            _ = data.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _blocks.AddFirst((index, data));
            while (_blocks.Count > _kept) _blocks.RemoveLast();
            return data;
        }
    }

    private async Task<byte[]> LoadAsync(long offset, int count)
    {
        var data = new byte[count];
        var have = 0;
        for (var attempt = 0; ; )
        {
            try
            {
                var from = offset + have;
                using var response = await _api.OpenAsync(() =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, _api.UrlFor(_route, new Dictionary<string, string?> { ["path"] = _path }));
                    request.Headers.Range = new RangeHeaderValue(from, offset + count - 1);
                    return request;
                }, TimeSpan.FromSeconds(30), _closed.Token).ConfigureAwait(false);
                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode == HttpStatusCode.PartialContent ? range?.From != from || range.Length != Size : from != 0 || response.Content.Headers.ContentLength != Size)
                    throw new InvalidDataException("The file changed on the server while it was open. Open it again.");
                await using var body = await response.Content.ReadAsStreamAsync(_closed.Token).ConfigureAwait(false);
                while (have < count)
                {
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                    stall.CancelAfter(TimeSpan.FromSeconds(30));
                    var n = await body.ReadAsync(data.AsMemory(have), stall.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    have += n;
                    attempt = 0;
                }
                if (have == count) return data;
                throw new IOException("The server sent less than it announced.");
            }
            catch (Exception e) when (!_closed.IsCancellationRequested && ++attempt < 4
                && e is IOException or HttpRequestException or OperationCanceledException or ConnectionException { IsTransient: true } or ApiException { IsTransient: true })
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), _closed.Token).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        _closed.Cancel();
        lock (_lock) _blocks.Clear();
    }
}
