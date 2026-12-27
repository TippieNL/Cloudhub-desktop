namespace CloudHub.Core.Helpers;

/// <summary>Paths on the server: rooted at "/", separated by "/", no trailing slash.</summary>
public static class VirtualPath
{
    public const string Root = "/";

    public static string Normalize(string? path)
    {
        var parts = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? Root : "/" + string.Join('/', parts);
    }

    public static string Combine(string folder, string name) => folder is Root or "" ? "/" + name : folder.TrimEnd('/') + "/" + name;

    public static string Parent(string path)
    {
        var slash = path.TrimEnd('/').LastIndexOf('/');
        return slash <= 0 ? Root : path[..slash];
    }

    public static string NameOf(string path) => path.TrimEnd('/') is var p && p.Length == 0 ? "" : p[(p.LastIndexOf('/') + 1)..];

    public static bool IsSameOrUnder(string path, string folder) =>
        folder == Root || path == folder || path.StartsWith(folder + "/", StringComparison.Ordinal);

    /// <summary>The folders from the root down to a path, for the breadcrumb.</summary>
    public static IReadOnlyList<(string Name, string Path)> Crumbs(string path)
    {
        var crumbs = new List<(string, string)> { ("Files", Root) };
        var current = "";
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + part;
            crumbs.Add((part, current));
        }
        return crumbs;
    }

    /// <summary>
    /// Why a name cannot be used for a new or renamed item, or null when it can. The server would also
    /// accept names Windows cannot store; those are refused here so that a later download keeps its name.
    /// </summary>
    public static string? ProblemWithName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Enter a name.";
        if (name is "." or "..") return "That name is not allowed.";
        if (name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0) return "A name can't contain any of these: \\ / : * ? \" < > |";
        if (name.Any(char.IsControl)) return "A name can't contain control characters.";
        if (name.EndsWith('.') || name.EndsWith(' ')) return "A name can't end with a dot or a space.";
        return System.Text.Encoding.UTF8.GetByteCount(name) > 255 ? "That name is too long." : null;
    }
}
