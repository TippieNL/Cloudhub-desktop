using System.Globalization;
using System.Xml;

namespace CloudHub.Core.Helpers;

/// <summary>How large an SVG picture says it is. Windows draws one at any size, but doesn't tell its proportions.</summary>
public static class SvgSize
{
    /// <returns>Width and height in pixels; 512 by 512 when the file doesn't say.</returns>
    public static (double Width, double Height) Of(Stream svg)
    {
        try
        {
            using var xml = XmlReader.Create(svg, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            if (xml.MoveToContent() == XmlNodeType.Element && xml.LocalName == "svg")
            {
                var (width, height) = (Pixels(xml["width"]), Pixels(xml["height"]));
                var box = (xml["viewBox"] ?? "").Split([' ', ',', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(n => Pixels(n)).ToArray();
                if (width > 0 && height > 0) return (width, height);
                if (box is [_, _, > 0, > 0]) return width > 0 ? (width, width * box[3] / box[2]) : height > 0 ? (height * box[2] / box[3], height) : (box[2], box[3]);
            }
        }
        catch (XmlException) { /* the decoder will say what is wrong with it */ }
        return (512, 512);
    }

    private static double Pixels(string? length)
    {
        var text = (length ?? "").Trim();
        var digits = text.TakeWhile(c => char.IsAsciiDigit(c) || c is '.' or '-' or '+').Count();
        if (!double.TryParse(text.AsSpan(0, digits), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return 0;
        return text[digits..].Trim().ToLowerInvariant() switch { "" or "px" => value, "pt" => value * 96 / 72, "pc" => value * 16, "mm" => value * 96 / 25.4, "cm" => value * 96 / 2.54, "in" => value * 96, _ => 0 };
    }
}
