using CloudHub.Core.Abstractions;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;

namespace CloudHub.Core.Tests;

public sealed class MemoryCredentials : ICredentialStore
{
    public readonly Dictionary<string, (string Account, string Secret)> All = [];
    public string? Read(string key) { lock (All) return All.TryGetValue(key, out var c) ? c.Secret : null; }
    public void Write(string key, string account, string secret) { lock (All) All[key] = (account, secret); }
    public void Delete(string key) { lock (All) All.Remove(key); }
}

/// <summary>Turns the bytes around: enough to see that nothing is written in the clear.</summary>
public sealed class ReversingProtector : ISecretProtector
{
    public byte[] Protect(byte[] data) => [.. data.Select(b => (byte)~b)];
    public byte[] Unprotect(byte[] data) => Protect(data);
}

public sealed class FakeConnectivity : IConnectivity
{
    public bool IsOnline => true;
    public event Action? CameOnline;
    public void Announce() => CameOnline?.Invoke();
}

/// <summary>Runs posted work one after another, as a UI thread does.</summary>
public sealed class TestDispatcher : IUiDispatcher
{
    private readonly Lock _lock = new();
    public void Post(Action action) { lock (_lock) action(); }
}

public sealed class ScriptedPrompt : IConflictPrompt
{
    public readonly List<ConflictQuestion> Asked = [];
    public Func<ConflictQuestion, ConflictAnswer?> Answer = _ => throw new InvalidOperationException("Nobody expected a question.");
    public Task<ConflictAnswer?> AskAsync(ConflictQuestion question) { Asked.Add(question); return Task.FromResult(Answer(question)); }
}

/// <summary>The app's services on top of the server in memory, in a folder of their own.</summary>
public sealed class Rig : IDisposable
{
    public readonly FakeCloudHub Server = new();
    public readonly string Folder = Directory.CreateTempSubdirectory("cloudhub-test-").FullName;
    public readonly MemoryCredentials Credentials = new();
    public readonly FakeConnectivity Connectivity = new();
    public readonly ScriptedPrompt Prompt = new();
    public readonly AppPaths Paths;
    public ApiService Api = null!;
    public SettingsService Settings = null!;
    public AuthenticationService Auth = null!;
    public FileService Files = null!;
    public UploadService Uploads = null!;
    public DownloadService Downloads = null!;
    public TransferManager Transfers = null!;

    public Rig()
    {
        Paths = new AppPaths(Path.Combine(Folder, "data"), Path.Combine(Folder, "cache"));
        Start();
    }

    /// <summary>Also what a restart of the app amounts to: everything new, on the same files.</summary>
    public void Start()
    {
        Api = new ApiService(Server.Handler);
        Settings = new SettingsService(Paths);
        Auth = new AuthenticationService(Api, Credentials, Settings);
        Files = new FileService(Api, Auth);
        var retry = new RetryPolicy(Connectivity) { Scale = 0.002, MaxConnectionErrors = 6, MaxServerErrors = 4 };
        Uploads = new UploadService(Api, Files, retry);
        Downloads = new DownloadService(Api, retry);
        Transfers = new TransferManager(Uploads, Downloads, Files, Auth, Settings, Prompt, new TestDispatcher(), Paths);
    }

    public ServerProfile Profile(string user = "editor", bool remember = false) => new() { Url = "http://192.168.1.20:8000", Username = user, RememberPassword = remember };

    public async Task<Rig> SignInAsync(string user = "editor", bool remember = false)
    {
        await Auth.SignInAsync(Profile(user, remember), Server.Users[user].Password);
        return this;
    }

    public string LocalFile(string name, byte[] bytes)
    {
        var path = Path.Combine(Folder, "local", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static byte[] Noise(int length, int seed = 1)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    public static async Task Until(Func<bool> done, string what = "it", int seconds = 15)
    {
        for (var i = 0; i < seconds * 100; i++) { if (done()) return; await Task.Delay(10); }
        Assert.Fail($"Waited {seconds} s for {what}.");
    }

    public void Dispose()
    {
        Transfers.Dispose();
        try { Directory.Delete(Folder, true); } catch (IOException) { }
    }
}
