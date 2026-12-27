using System.Globalization;

namespace CloudHub.Core.Helpers;

/// <summary>Numbers and times as people read them.</summary>
public static class Format
{
    private static readonly string[] Units = ["bytes", "KB", "MB", "GB", "TB", "PB"];

    public static string Bytes(long bytes)
    {
        if (bytes < 1024) return bytes == 1 ? "1 byte" : $"{Math.Max(0, bytes)} bytes";
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1) { value /= 1024; unit++; }
        return $"{value.ToString(value >= 100 ? "0" : value >= 10 ? "0.#" : "0.##", CultureInfo.CurrentCulture)} {Units[unit]}";
    }

    public static string Speed(double bytesPerSecond) => bytesPerSecond < 1 ? "" : $"{Bytes((long)bytesPerSecond)}/s";

    public static string Remaining(TimeSpan? time) => time switch
    {
        null => "",
        { TotalSeconds: < 5 } => "a few seconds left",
        { TotalSeconds: < 60 } t => $"{(int)Math.Ceiling(t.TotalSeconds / 5) * 5} seconds left",
        { TotalMinutes: < 60 } t => Count((int)Math.Round(t.TotalMinutes), "minute") + " left",
        { TotalHours: < 24 } t => $"{(int)t.TotalHours} h {t.Minutes} min left",
        _ => "more than a day left",
    };

    public static string Count(long n, string noun) => $"{n.ToString("N0", CultureInfo.CurrentCulture)} {noun}{(n == 1 ? "" : "s")}";

    public static string Date(DateTimeOffset at) => at == default ? "" : at.LocalDateTime.ToString("g", CultureInfo.CurrentCulture);

    public static string Ago(DateTimeOffset at, DateTimeOffset now) => (now - at) switch
    {
        { TotalSeconds: < 60 } => "just now",
        { TotalMinutes: < 60 } t => Count((int)t.TotalMinutes, "minute") + " ago",
        { TotalHours: < 24 } t => Count((int)t.TotalHours, "hour") + " ago",
        { TotalDays: < 7 } t => Count((int)t.TotalDays, "day") + " ago",
        _ => Date(at),
    };

    public static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
}
