namespace CloudHub.Core.Helpers;

/// <summary>Names in the order a person counts them: "File 2" before "File 10", without regard to case.</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        // The part before the extension decides first, so "photo.jpg" comes before "photo 2.jpg".
        var (stemX, stemY) = (Stem(x), Stem(y));
        var order = CompareRuns(x.AsSpan(0, stemX), y.AsSpan(0, stemY));
        if (order == 0) order = CompareRuns(x.AsSpan(stemX), y.AsSpan(stemY));
        // Never equal unless they are the same name, so the order cannot depend on what the server sent first.
        return order != 0 ? order : string.CompareOrdinal(x, y);
    }

    private static int Stem(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1) return name.Length;
        var extension = name.AsSpan(dot + 1);
        var letter = false;
        foreach (var c in extension)
        {
            if (!char.IsLetterOrDigit(c)) return name.Length;
            letter |= char.IsLetter(c);
        }
        return letter ? dot : name.Length;
    }

    private static int CompareRuns(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                var (startA, startB) = (i, j);
                while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                // Compared as text of any length, so a long serial number cannot overflow.
                var x = a[startA..i].TrimStart('0');
                var y = b[startB..j].TrimStart('0');
                var order = x.Length != y.Length ? x.Length.CompareTo(y.Length) : x.SequenceCompareTo(y);
                if (order != 0) return order;
            }
            else
            {
                var order = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
                if (order != 0) return order;
                i++;
                j++;
            }
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }
}
