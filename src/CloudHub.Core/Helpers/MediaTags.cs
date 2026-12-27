using System.Buffers.Binary;
using System.Text;

namespace CloudHub.Core.Helpers;

/// <summary>What a song says about itself. Empty where it says nothing.</summary>
public sealed record TrackInfo(string Title, string Artist, string Album);

/// <summary>
/// Reads title, artist and album out of ID3 (mp3), Vorbis comments (flac, ogg, opus) and MP4 (m4a). Windows only
/// reads those from files on a disk, and downloading a whole song to learn its name would be a waste.
/// </summary>
public static class MediaTags
{
    public delegate ValueTask<int> Reader(long position, Memory<byte> into, CancellationToken ct);

    /// <summary>More than this belongs to pictures, not names.</summary>
    private const int Longest = 256 << 10;

    /// <returns>Null when there are no tags, or none this understands.</returns>
    public static async Task<TrackInfo?> ReadAsync(Reader read, long size, CancellationToken ct = default)
    {
        var file = new Source(read, size, ct);
        try
        {
            var head = await file.At(0, 12);
            if (head.Length < 12) return null;
            var tags = head.AsSpan().StartsWith("ID3"u8) ? await Id3Async(file, head)
                : head.AsSpan().StartsWith("fLaC"u8) ? await FlacAsync(file)
                : head.AsSpan().StartsWith("OggS"u8) ? await OggAsync(file)
                : head.AsSpan(4).StartsWith("ftyp"u8) ? await Mp4Async(file, 0, size, 0, [])
                : [];
            if (tags.Count == 0) tags = await Id3OldAsync(file);
            string Get(string name) => tags.TryGetValue(name, out var value) ? value.Trim('\0', ' ') : "";
            var info = new TrackInfo(Get("title"), Get("artist"), Get("album"));
            return info is { Title: "", Artist: "", Album: "" } ? null : info;
        }
        // A damaged tag is no reason not to play the song.
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException) { return null; }
    }

    private sealed class Source(Reader read, long size, CancellationToken ct)
    {
        public long Size => size;
        public async ValueTask<byte[]> At(long position, long count)
        {
            var data = new byte[(int)Math.Clamp(Math.Min(count, size - position), 0, Longest)];
            var have = 0;
            while (have < data.Length && await read(position + have, data.AsMemory(have), ct).ConfigureAwait(false) is > 0 and var n) have += n;
            return have == data.Length ? data : data[..have];
        }
    }

    private static int Safe(ReadOnlySpan<byte> b) => (b[0] & 0x7F) << 21 | (b[1] & 0x7F) << 14 | (b[2] & 0x7F) << 7 | (b[3] & 0x7F);

    private static async Task<Dictionary<string, string>> Id3Async(Source file, byte[] head)
    {
        var tags = new Dictionary<string, string>();
        var version = head[3];
        long at = 10, end = 10 + Safe(head.AsSpan(6));
        var brief = version == 2;
        if ((head[5] & 0x40) != 0 && !brief)
        {
            var extended = await file.At(at, 4);
            at += version == 4 ? Safe(extended) : 4 + BinaryPrimitives.ReadInt32BigEndian(extended);
        }
        for (var frames = 0; at + 10 < end && tags.Count < 3 && frames < 200; frames++)
        {
            var h = await file.At(at, brief ? 6 : 10);
            if (h.Length < 6 || h[0] == 0) break;
            var id = Encoding.ASCII.GetString(h, 0, brief ? 3 : 4);
            var length = brief ? h[3] << 16 | h[4] << 8 | h[5] : version == 4 ? Safe(h.AsSpan(4)) : BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(4));
            at += h.Length;
            if (length <= 0) break;
            var name = id switch { "TIT2" or "TT2" => "title", "TPE1" or "TP1" => "artist", "TALB" or "TAL" => "album", _ => null };
            if (name is not null && await file.At(at, length) is { Length: > 1 } text) tags.TryAdd(name, Id3Text(text));
            at += length;
        }
        return tags;
    }

    private static string Id3Text(byte[] data)
    {
        var body = data.AsSpan(1);
        var text = data[0] switch
        {
            1 when body.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) => Encoding.BigEndianUnicode.GetString(body[2..]),
            1 => Encoding.Unicode.GetString(body.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) ? body[2..] : body),
            2 => Encoding.BigEndianUnicode.GetString(body),
            3 => Encoding.UTF8.GetString(body),
            _ => Encoding.Latin1.GetString(body),
        };
        // Several artists are separated by a zero.
        return text.Trim('\0').Replace("\0", ", ");
    }

    /// <summary>ID3v1: the last 128 bytes, 30 characters each.</summary>
    private static async Task<Dictionary<string, string>> Id3OldAsync(Source file)
    {
        if (file.Size < 128 || await file.At(file.Size - 128, 128) is not { Length: 128 } t || !t.AsSpan().StartsWith("TAG"u8)) return [];
        string Part(int from) => Encoding.Latin1.GetString(t, from, 30).Split('\0')[0];
        return new() { ["title"] = Part(3), ["artist"] = Part(33), ["album"] = Part(63) };
    }

    private static async Task<Dictionary<string, string>> FlacAsync(Source file)
    {
        long at = 4;
        for (var last = false; !last;)
        {
            var h = await file.At(at, 4);
            if (h.Length < 4) break;
            last = (h[0] & 0x80) != 0;
            var length = h[1] << 16 | h[2] << 8 | h[3];
            if ((h[0] & 0x7F) == 4) return Comments(await file.At(at + 4, length));
            at += 4 + length;
        }
        return [];
    }

    private static async Task<Dictionary<string, string>> OggAsync(Source file)
    {
        // The comments are the second packet; packets are cut up over pages.
        var packet = new List<byte>();
        var number = 0;
        for (long at = 0; packet.Count < Longest;)
        {
            var h = await file.At(at, 27);
            if (h.Length < 27 || !h.AsSpan().StartsWith("OggS"u8)) return [];
            var sizes = await file.At(at + 27, h[26]);
            var body = await file.At(at + 27 + sizes.Length, sizes.Sum(s => s));
            var offset = 0;
            foreach (var part in sizes)
            {
                if (number == 1) packet.AddRange(body.AsSpan(offset, part));
                offset += part;
                if (part == 255) continue;
                if (++number == 2) break;
            }
            if (number >= 2) break;
            at += 27 + sizes.Length + body.Length;
        }
        var data = packet.ToArray();
        return data.AsSpan().StartsWith("\u0003vorbis"u8) ? Comments(data[7..]) : data.AsSpan().StartsWith("OpusTags"u8) ? Comments(data[8..]) : [];
    }

    private static Dictionary<string, string> Comments(byte[] data)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var at = 4 + BinaryPrimitives.ReadInt32LittleEndian(data);
        var count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));
        at += 4;
        for (var i = 0; i < count && at + 4 <= data.Length; i++)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));
            at += 4;
            if (length < 0 || at + length > data.Length) break;
            var pair = Encoding.UTF8.GetString(data, at, length).Split('=', 2);
            if (pair.Length == 2 && !tags.TryAdd(pair[0], pair[1]) && pair[0].Equals("artist", StringComparison.OrdinalIgnoreCase)) tags[pair[0]] += ", " + pair[1];
            at += length;
        }
        return tags;
    }

    private static async Task<Dictionary<string, string>> Mp4Async(Source file, long at, long end, int depth, Dictionary<string, string> tags)
    {
        while (at + 8 <= end && tags.Count < 3)
        {
            var h = await file.At(at, 16);
            if (h.Length < 8) break;
            long length = BinaryPrimitives.ReadUInt32BigEndian(h), header = 8;
            if (length == 1 && h.Length == 16) (length, header) = (BinaryPrimitives.ReadInt64BigEndian(h.AsSpan(8)), 16);
            else if (length == 0) length = end - at;
            if (length < header || at + length > end) break;
            var kind = Encoding.Latin1.GetString(h, 4, 4);
            // "meta" has four bytes before its contents.
            if (depth < 4 && kind is "moov" or "udta" or "ilst" or "meta") await Mp4Async(file, at + header + (kind == "meta" ? 4 : 0), at + length, depth + 1, tags);
            else if (kind switch { "©nam" => "title", "©ART" => "artist", "©alb" => "album", _ => null } is { } name && length is > 24 and < Longest)
                tags.TryAdd(name, Encoding.UTF8.GetString(await file.At(at + 24, length - 24)));
            at += length;
        }
        return tags;
    }
}
