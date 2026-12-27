namespace CloudHub.Core.Helpers;

/// <summary>Names for files saved on this PC. The server runs on Android or Linux and allows names Windows does not.</summary>
public static class LocalNames
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string Safe(string name)
    {
        var chars = name.Select(c => c < 32 || "\\/:*?\"<>|".Contains(c) ? '_' : c).ToArray();
        var safe = new string(chars).TrimEnd('.', ' ');
        if (safe.Length == 0) return "_";
        var stem = safe.Split('.')[0];
        if (Reserved.Contains(stem.TrimEnd())) safe = "_" + safe;
        if (safe.Length <= 240) return safe;
        var ext = Path.GetExtension(safe);
        return ext.Length is > 0 and < 20 ? safe[..(240 - ext.Length)] + ext : safe[..240];
    }

    /// <summary>The path itself if nothing is there, else the first free "name (1).ext".</summary>
    public static string Free(string path, Func<string, bool>? taken = null)
    {
        taken ??= p => File.Exists(p) || Directory.Exists(p);
        if (!taken(path)) return path;
        var folder = Path.GetDirectoryName(path) ?? "";
        var ext = Path.GetExtension(path);
        var stem = Path.GetFileNameWithoutExtension(path);
        if (stem.Length == 0) (stem, ext) = (ext, "");
        for (var n = 1; ; n++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({n}){ext}");
            if (!taken(candidate)) return candidate;
        }
    }
}
