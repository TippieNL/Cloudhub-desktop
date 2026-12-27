using CloudHub.Core.Abstractions;

namespace CloudHub.Core.Services;

/// <summary>Where films and long recordings were left. The same rules as the Android app: not the first seconds, not the credits.</summary>
public sealed class PlaybackPositions(AppPaths paths)
{
    private const int Limit = 200;
    private static readonly TimeSpan Start = TimeSpan.FromSeconds(10), End = TimeSpan.FromSeconds(15);
    public sealed record Mark(string Key, double Seconds);
    private List<Mark>? _marks;
    private string File => Path.Combine(paths.DataFolder, "positions.json");
    private List<Mark> Marks => _marks ??= JsonFile.Read<List<Mark>>(File) ?? [];

    public TimeSpan? Find(string profile, string path) => Marks.FirstOrDefault(m => m.Key == profile + path) is { } m ? TimeSpan.FromSeconds(m.Seconds) : null;

    public void Keep(string profile, string path, TimeSpan at, TimeSpan duration)
    {
        var marks = Marks;
        var removed = marks.RemoveAll(m => m.Key == profile + path) > 0;
        var worthIt = at >= Start && duration - at >= End;
        if (worthIt) marks.Insert(0, new Mark(profile + path, Math.Round(at.TotalSeconds, 1)));
        if (marks.Count > Limit) marks.RemoveRange(Limit, marks.Count - Limit);
        if (removed || worthIt) JsonFile.Write(File, marks);
    }
}
