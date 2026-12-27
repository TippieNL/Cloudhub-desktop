using System.Text.Json.Serialization;

namespace CloudHub.Core.Models;

public enum FileKind { Folder, Image, Video, Audio, Pdf, Text, Archive, Document, Other }

/// <summary>One row of a folder listing, a search or the favorites, as FileService::entry() on the server builds it.</summary>
public sealed record FileEntry
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool IsDirectory { get; init; }
    public long Size { get; init; }
    public DateTimeOffset Modified { get; init; }
    /// <summary>For a video: whether the server already holds a frame to show as its thumbnail.</summary>
    public bool HasThumbnail { get; init; }
    public DateTimeOffset? FavoritedAt { get; init; }

    [JsonIgnore] public string Extension => IsDirectory ? "" : FileTypes.ExtensionOf(Name);
    [JsonIgnore] public FileKind Kind => IsDirectory ? FileKind.Folder : FileTypes.KindOf(Name);
    [JsonIgnore] public string ParentPath => Helpers.VirtualPath.Parent(Path);
    /// <summary>Whether asking for a thumbnail can succeed; asking for one that cannot costs a request and a server log line.</summary>
    [JsonIgnore] public bool CanHaveThumbnail => !IsDirectory && (HasThumbnail || FileTypes.HasServerThumbnail(Extension));
}

/// <summary>What a file is, judged by its extension the way the server and its other clients judge it.</summary>
public static class FileTypes
{
    private static readonly HashSet<string> Images = Set("jpg jpeg png gif webp bmp avif svg heic tif tiff ico");
    private static readonly HashSet<string> Thumbnailed = Set("jpg jpeg png gif webp bmp");
    // The server streams .ogg as video/ogg, but people keep music in it, so it opens as audio here.
    private static readonly HashSet<string> Videos = Set("mp4 webm mov m4v ogv avi mkv mpeg mpg 3gp 3g2 ts m2ts mts");
    private static readonly HashSet<string> Audios = Set("mp3 wav flac ogg oga m4a aac opus");
    private static readonly HashSet<string> Archives = Set("zip rar 7z tar gz bz2 xz iso");
    private static readonly HashSet<string> Documents = Set("doc docx odt rtf xls xlsx ods ppt pptx odp epub");
    private static readonly HashSet<string> Texts = Set(
        "txt md markdown log csv tsv json jsonl xml yml yaml toml ini conf cfg env properties sql " +
        "html htm css scss less js mjs cjs ts tsx jsx vue svelte php py rb rs go java kt kts cs csproj sln vb fs " +
        "c h cpp hpp cc hh m mm swift sh bash zsh ps1 psm1 bat cmd lua pl r dart gradle dockerfile makefile " +
        "gitignore gitattributes editorconfig srt vtt ass nfo diff patch tex reg");

    private static HashSet<string> Set(string names) => new(names.Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>The extension without its dot, lower case; "" when there is none.</summary>
    public static string ExtensionOf(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 || dot == name.Length - 1 ? "" : name[(dot + 1)..].ToLowerInvariant();
    }

    public static FileKind KindOf(string name)
    {
        var ext = ExtensionOf(name);
        if (ext.Length == 0) return Texts.Contains(name) ? FileKind.Text : FileKind.Other;
        // ".ts" is both TypeScript and an MPEG transport stream; the server only ever treats it as video.
        if (Videos.Contains(ext)) return FileKind.Video;
        if (Images.Contains(ext)) return FileKind.Image;
        if (Audios.Contains(ext)) return FileKind.Audio;
        if (ext == "pdf") return FileKind.Pdf;
        if (Texts.Contains(ext)) return FileKind.Text;
        if (Archives.Contains(ext)) return FileKind.Archive;
        return Documents.Contains(ext) ? FileKind.Document : FileKind.Other;
    }

    public static bool HasServerThumbnail(string extension) => Thumbnailed.Contains(extension);

    /// <summary>Kinds this app can show itself.</summary>
    public static bool CanPreview(FileKind kind) =>
        kind is FileKind.Image or FileKind.Video or FileKind.Audio or FileKind.Pdf or FileKind.Text;

    private static readonly HashSet<string> Programs = Set(
        "exe msi msix appx com scr pif bat cmd ps1 psm1 vbs vbe js jse wsf wsh hta cpl msc reg lnk url jar scf inf chm iso img vhd vhdx");

    /// <summary>Things that run rather than open. Those are saved, but never started by this app.</summary>
    public static bool IsProgram(string name) => Programs.Contains(ExtensionOf(name));

    /// <summary>The MIME type handed to the Windows media stack.</summary>
    public static string MediaType(string name) => ExtensionOf(name) switch
    {
        "mp4" or "m4v" => "video/mp4",
        "webm" => "video/webm",
        "mov" => "video/quicktime",
        "ogv" => "video/ogg",
        "avi" => "video/x-msvideo",
        "mkv" => "video/x-matroska",
        "mpeg" or "mpg" => "video/mpeg",
        "3gp" => "video/3gpp",
        "3g2" => "video/3gpp2",
        "ts" or "m2ts" or "mts" => "video/mp2t",
        "mp3" => "audio/mpeg",
        "wav" => "audio/wav",
        "flac" => "audio/flac",
        "ogg" or "oga" or "opus" => "audio/ogg",
        "m4a" => "audio/mp4",
        "aac" => "audio/aac",
        _ => "application/octet-stream",
    };

    /// <summary>What the Type column says.</summary>
    public static string Describe(FileEntry entry)
    {
        if (entry.IsDirectory) return "File folder";
        var ext = entry.Extension.ToUpperInvariant();
        var what = entry.Kind switch
        {
            FileKind.Image => "image", FileKind.Video => "video", FileKind.Audio => "audio", FileKind.Pdf => "document",
            FileKind.Archive => "archive", FileKind.Document => "document", _ => "file",
        };
        return ext.Length == 0 ? "File" : $"{ext} {what}";
    }
}

public sealed record ServerConfig
{
    public bool ReadOnly { get; init; }
    public bool AllowDelete { get; init; } = true;
    public bool AllowOverwrite { get; init; } = true;
    public long MaxUploadMb { get; init; } = 2048;
    public int ChunkMb { get; init; } = 8;
    public int RetryCount { get; init; } = 3;
    public string Conflict { get; init; } = "rename";
    [JsonIgnore] public long MaxUploadBytes => Math.Max(1, MaxUploadMb) * 1024 * 1024;
}

public sealed record SearchResult
{
    public string Query { get; init; } = "";
    public IReadOnlyList<FileEntry> Results { get; init; } = [];
    public bool Truncated { get; init; }
    public int Scanned { get; init; }
}

public sealed record OperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    /// <summary>A delete: the item is in the trash rather than gone.</summary>
    public bool Trashed { get; init; }
    /// <summary>A delete into the trash: the entry that restores it.</summary>
    public string? Id { get; init; }
    /// <summary>A rename or restore: where the item is now, which is not always where it was asked to go.</summary>
    public string? Path { get; init; }
    public string? Name { get; init; }
    public int Purged { get; init; }
}

public sealed record RelocateResult
{
    public bool Success { get; init; }
    public int Completed { get; init; }
    public IReadOnlyList<ItemFailure> Failed { get; init; } = [];
}

public sealed record ItemFailure
{
    public string Path { get; init; } = "";
    public string Message { get; init; } = "";
}

public sealed record FavoritesListing
{
    public IReadOnlyList<FileEntry> Favorites { get; init; } = [];
    public int Limit { get; init; }
}

public sealed record TrashEntry
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string OriginalPath { get; init; } = "";
    public bool IsDirectory { get; init; }
    public long Bytes { get; init; }
    public int Files { get; init; }
    public DateTimeOffset DeletedAt { get; init; }
    public string? DeletedBy { get; init; }
}

public sealed record TrashListing
{
    public bool Enabled { get; init; }
    public int RetentionDays { get; init; }
    public IReadOnlyList<TrashEntry> Entries { get; init; } = [];
}

public sealed record FileVersion
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public long Bytes { get; init; }
    public DateTimeOffset KeptAt { get; init; }
    public string? KeptBy { get; init; }
}

public sealed record VersionListing
{
    public bool Enabled { get; init; }
    public int RetentionDays { get; init; }
    public int MaxPerFile { get; init; }
    public IReadOnlyList<FileVersion> Versions { get; init; } = [];
}

public sealed record ShareLink
{
    public string Token { get; init; } = "";
    /// <summary>The link to hand out; it ends in the file's own name.</summary>
    public string Url { get; init; } = "";
    /// <summary>The viewer page, for someone who would rather get a page than a file.</summary>
    public string PageUrl { get; init; } = "";
    public string Name { get; init; } = "";
    public string FilePath { get; init; } = "";
    public DateTimeOffset? CreatedAt { get; init; }
    public string? CreatedBy { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed record SubtitleTrack
{
    public string Id { get; init; } = "";
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string Label { get; init; } = "";
    public string Language { get; init; } = "";
    public bool Forced { get; init; }
}

public sealed record SubtitleListing
{
    public string Path { get; init; } = "";
    public IReadOnlyList<SubtitleTrack> Tracks { get; init; } = [];
}

public sealed record UploadStatus
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public long Size { get; init; }
    /// <summary>What the server holds. A resume continues from here, whatever the client believes it sent.</summary>
    public long Received { get; init; }
    public bool Complete { get; init; }
    public long ChunkBytes { get; init; }
}

public sealed record UploadComplete
{
    public bool Success { get; init; }
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
}
