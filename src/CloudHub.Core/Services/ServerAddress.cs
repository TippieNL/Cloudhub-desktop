using System.Net;
using System.Net.Sockets;

namespace CloudHub.Core.Services;

/// <summary>Turns what somebody types into the address of a server.</summary>
public static class ServerAddress
{
    /// <summary>
    /// "files.example.com", "https://files.example.com/index.php" and "192.168.1.20:8000" all work.
    /// Without a scheme, an address on the local network means http and anything else https.
    /// Null when nothing usable is left.
    /// </summary>
    public static Uri? Parse(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate("http://" + text, UriKind.Absolute, out var guess)) return null;
            text = (IsLocal(guess.Host) ? "http://" : "https://") + text;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0) return null;
        // Somebody's password typed into the address does not belong in a settings file.
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/index.php", StringComparison.OrdinalIgnoreCase)) path = path[..^"/index.php".Length];
        return new UriBuilder(uri.Scheme, uri.Host.Trim('[', ']'), uri.Port, path + "/").Uri;
    }

    /// <summary>Whether a password sent to this address would cross the internet unencrypted.</summary>
    public static bool IsExposed(Uri uri) => uri.Scheme == Uri.UriSchemeHttp && !IsLocal(uri.Host);

    public static bool IsLocal(string host)
    {
        host = host.Trim('[', ']');
        if (!IPAddress.TryParse(host, out var ip))
            return !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6) return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
        var b = ip.GetAddressBytes();
        // 100.64/10 is what Tailscale and similar private networks hand out.
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and < 128);
    }
}
