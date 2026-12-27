using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace CloudHub.Core.Helpers;

public sealed record SubtitleCue(TimeSpan Start, TimeSpan End, string Text);

/// <summary>Reads the WebVTT the server sends for every subtitle, whatever format its file has.</summary>
public static partial class WebVtt
{
    [GeneratedRegex(@"^\s*(?:(\d+):)?(\d{1,2}):(\d{2})[.,](\d{1,3})\s+-->\s+(?:(\d+):)?(\d{1,2}):(\d{2})[.,](\d{1,3})")]
    private static partial Regex Timing();
    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tag();

    public static IReadOnlyList<SubtitleCue> Parse(string text)
    {
        var cues = new List<SubtitleCue>();
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (Timing().Match(lines[i]) is not { Success: true } m) continue;
            var body = new List<string>();
            while (i + 1 < lines.Length && lines[i + 1].Trim().Length > 0) body.Add(lines[++i].Trim());
            var (start, end) = (At(m, 1), At(m, 5));
            var words = WebUtility.HtmlDecode(Tag().Replace(string.Join('\n', body), "")).Trim();
            if (words.Length > 0 && end > start) cues.Add(new SubtitleCue(start, end, words));
        }
        cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        return cues;

        static TimeSpan At(Match m, int first)
        {
            int Part(int n) => m.Groups[n].Success ? int.Parse(m.Groups[n].Value, CultureInfo.InvariantCulture) : 0;
            return new TimeSpan(0, Part(first), Part(first + 1), Part(first + 2), int.Parse(m.Groups[first + 3].Value.PadRight(3, '0'), CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Everything to show at a moment; two people can speak at once.</summary>
    public static string TextAt(IReadOnlyList<SubtitleCue> cues, TimeSpan at)
    {
        // The last cue that has started, then back over the few that may still be on screen.
        int low = 0, high = cues.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (cues[middle].Start <= at) low = middle + 1; else high = middle;
        }
        var showing = new List<string>();
        for (var i = low - 1; i >= 0 && i > low - 12; i--)
            if (cues[i].End > at) showing.Insert(0, cues[i].Text);
        return string.Join('\n', showing);
    }
}
