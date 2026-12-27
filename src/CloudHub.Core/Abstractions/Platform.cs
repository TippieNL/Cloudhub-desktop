namespace CloudHub.Core.Abstractions;

/// <summary>Where passwords and session cookies are kept. On Windows this is the Credential Manager.</summary>
public interface ICredentialStore
{
    string? Read(string key);
    void Write(string key, string account, string secret);
    void Delete(string key);
}

/// <summary>Encrypts small files for the signed-in Windows account. On Windows this is DPAPI.</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

/// <summary>Whether the PC has a network, and when that changes.</summary>
public interface IConnectivity
{
    bool IsOnline { get; }
    event Action? CameOnline;
}

/// <summary>Runs things on the UI thread.</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

/// <summary>Where this app keeps its own files.</summary>
public sealed record AppPaths(string DataFolder, string CacheFolder)
{
    public string Settings => Path.Combine(DataFolder, "settings.json");
    public string Transfers => Path.Combine(DataFolder, "transfers.json");
    public string Recent => Path.Combine(DataFolder, "recent.json");
    public string Links => Path.Combine(DataFolder, "links.dat");
    public string Thumbnails => Path.Combine(CacheFolder, "thumbnails");
}
