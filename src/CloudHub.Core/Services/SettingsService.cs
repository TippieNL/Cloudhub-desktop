using System.Text.Json;
using System.Text.Json.Serialization;
using CloudHub.Core.Abstractions;

namespace CloudHub.Core.Services;

public enum ThemeChoice { System, Light, Dark }
public enum ViewMode { Details, Grid }
public enum SortKey { Name, Size, Modified, Type }
public enum ConflictChoice { Ask, KeepBoth, Replace, Skip }

/// <summary>A saved server. Holds no secret: the password and session are in the Credential Manager under its Id.</summary>
public sealed record ServerProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public string Url { get; init; } = "";
    public string Username { get; init; } = "";
    public bool RememberPassword { get; init; }
    public string LastFolder { get; init; } = "/";
    [JsonIgnore] public Uri? Address => ServerAddress.Parse(Url);
}

public sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized);

public sealed record AppSettings
{
    public IReadOnlyList<ServerProfile> Profiles { get; init; } = [];
    public string? ActiveProfileId { get; init; }
    public ThemeChoice Theme { get; init; }
    public ViewMode View { get; init; }
    public SortKey Sort { get; init; }
    public bool SortDescending { get; init; }
    public bool ShowDetailsPane { get; init; } = true;
    public bool SidebarOpen { get; init; } = true;
    public string? DownloadFolder { get; init; }
    public bool AskWhereToSave { get; init; }
    public ConflictChoice Conflict { get; init; }
    public int ParallelUploads { get; init; } = 2;
    public int ParallelDownloads { get; init; } = 2;
    public bool Notifications { get; init; } = true;
    public bool CloseToTray { get; init; } = true;
    /// <summary>Said once that closing the window doesn't close the app.</summary>
    public bool TrayExplained { get; init; }
    public bool StartMinimized { get; init; }
    public bool ReopenLastFolder { get; init; } = true;
    public bool ConfirmDelete { get; init; } = true;
    public double Volume { get; init; } = 0.8;
    /// <summary>The subtitle language last chosen, or null for none; the next film's file has another name but the same language.</summary>
    public string? SubtitleLanguage { get; init; }
    public WindowPlacement? Window { get; init; }

    [JsonIgnore] public ServerProfile? ActiveProfile => Profiles.FirstOrDefault(p => p.Id == ActiveProfileId);
}

public interface ISettingsService
{
    AppSettings Current { get; }
    event Action<AppSettings>? Changed;
    void Update(Func<AppSettings, AppSettings> change);
    void SaveProfile(ServerProfile profile);
}

/// <summary>Settings in one JSON file, replaced whole so that a crash cannot leave half of one.</summary>
public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } };
    private readonly Lock _lock = new();
    private readonly string _file;
    private AppSettings _current;

    public SettingsService(AppPaths paths)
    {
        _file = paths.Settings;
        _current = JsonFile.Read<AppSettings>(_file, Json) ?? new AppSettings();
    }

    public AppSettings Current { get { lock (_lock) return _current; } }
    public event Action<AppSettings>? Changed;

    public void Update(Func<AppSettings, AppSettings> change)
    {
        AppSettings next;
        lock (_lock)
        {
            next = change(_current);
            if (next == _current) return;
            _current = next;
            JsonFile.Write(_file, next, Json);
        }
        Changed?.Invoke(next);
    }

    public void SaveProfile(ServerProfile profile) => Update(s => s with
    {
        Profiles = s.Profiles.Any(p => p.Id == profile.Id)
            ? [.. s.Profiles.Select(p => p.Id == profile.Id ? profile : p)]
            : [.. s.Profiles, profile],
    });
}

/// <summary>Small JSON files, written beside themselves and renamed into place.</summary>
public static class JsonFile
{
    public static T? Read<T>(string path, JsonSerializerOptions? options = null) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), options) : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Unreadable is treated as absent, but kept: it may be the only copy of somebody's server list.
            try { File.Copy(path, path + ".unreadable", overwrite: true); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            return null;
        }
    }

    public static bool Write<T>(string path, T value, JsonSerializerOptions? options = null) =>
        WriteBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, options));

    public static bool WriteBytes(string path, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var draft = path + ".new";
            File.WriteAllBytes(draft, bytes);
            File.Move(draft, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
