using CloudHub.Core.Abstractions;
using CloudHub.Core.Models;

namespace CloudHub.Core.Services.Transfers;

/// <summary>
/// Any file on the server as something to read from front to back, for programs that take a file straight out
/// of this app. The download route can't start halfway, so after a lost connection, or a step back, it is read
/// from the start again and what was already had is skipped.
/// </summary>
public sealed class DownloadReader(IApiService api, FileEntry entry) : IDisposable
{
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(60);
    private readonly SemaphoreSlim _one = new(1);
    private HttpResponseMessage? _response;
    private Stream? _body;
    private long _at;

    public long Size => entry.Size;

    /// <returns>0 at the end of the file, and only there: a file that ends early is an error.</returns>
    public async Task<int> ReadAsync(long position, Memory<byte> into, CancellationToken ct = default)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (into.Length == 0 || position >= Size) return 0;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (_body is null || position < _at) await OpenAsync(ct).ConfigureAwait(false);
                    while (_at < position)
                    {
                        var skipped = await TakeAsync(new byte[(int)Math.Min(128 << 10, position - _at)], ct).ConfigureAwait(false);
                        if (skipped == 0) break;
                    }
                    var n = await TakeAsync(into, ct).ConfigureAwait(false);
                    return n > 0 ? n : throw new IOException("The server sent less than it announced.");
                }
                catch (Exception e) when (e is IOException or HttpRequestException or ConnectionException { IsTransient: true } or ApiException { IsTransient: true })
                {
                    Close();
                    if (attempt == 4) throw;
                    await Task.Delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
                }
            }
        }
        finally { _one.Release(); }
    }

    private async Task OpenAsync(CancellationToken ct)
    {
        Close();
        _response = await api.OpenAsync(() => new HttpRequestMessage(HttpMethod.Get, api.UrlFor("/api/files/download", new Dictionary<string, string?> { ["path"] = entry.Path })), ct: ct).ConfigureAwait(false);
        if (_response.Content.Headers.ContentLength is { } length && length != Size) throw new InvalidDataException("The file changed on the server. Refresh the folder and try again.");
        _body = await _response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        _at = 0;
    }

    private async Task<int> TakeAsync(Memory<byte> into, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(Stall);
        try
        {
            var n = await _body!.ReadAsync(into, stall.Token).ConfigureAwait(false);
            _at += n;
            return n;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The server stopped sending."); }
    }

    private void Close()
    {
        _body?.Dispose();
        _response?.Dispose();
        (_body, _response) = (null, null);
    }

    public void Dispose() => Close();
}
