using System.Runtime.InteropServices.WindowsRuntime;
using CloudHub.Core.Services;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace CloudHub.Desktop.Platform;

/// <summary>
/// A file on the server as the kind of stream Windows' players and decoders read from. They seek at will;
/// only the parts they ask for are fetched. Copies share one set of blocks.
/// </summary>
internal sealed partial class RangedStream(RangedFile file, string contentType, Action<Exception>? failed = null) : IRandomAccessStreamWithContentType
{
    private long _position;

    public string ContentType => contentType;
    public bool CanRead => true;
    public bool CanWrite => false;
    public ulong Position => (ulong)_position;
    public ulong Size { get => (ulong)file.Size; set => throw new NotSupportedException(); }
    public void Seek(ulong position) => _position = (long)position;
    public IRandomAccessStream CloneStream() => new RangedStream(file, contentType, failed);
    public IInputStream GetInputStreamAt(ulong position) => new RangedStream(file, contentType, failed) { _position = (long)position };
    public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();
    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException();
    public IAsyncOperation<bool> FlushAsync() => throw new NotSupportedException();

    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options) => AsyncInfo.Run<IBuffer, uint>(async (ct, _) =>
    {
        try
        {
            var wanted = (int)Math.Min(count, buffer.Capacity);
            var data = new byte[(int)Math.Min(wanted, Math.Max(0, file.Size - _position))];
            var read = 0;
            // Filled completely unless the file ends: some decoders take a short read for the end.
            while (read < data.Length)
            {
                var n = await file.ReadAsync(_position + read, data.AsMemory(read), ct).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }
            data.AsSpan(0, read).ToArray().CopyTo(buffer);
            buffer.Length = (uint)read;
            _position += read;
            return buffer;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The player only reports "source not supported"; this keeps the real reason.
            failed?.Invoke(e);
            throw;
        }
    });

    public void Dispose() { /* the file belongs to the viewer */ }
}
