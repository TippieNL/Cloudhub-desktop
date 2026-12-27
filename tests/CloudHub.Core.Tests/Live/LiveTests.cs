using System.Net;
using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;

namespace CloudHub.Core.Tests.Live;

/// <summary>
/// Runs against a real CloudHub, and only against a throwaway one: the address must be this very
/// computer. A CloudHub on a phone or in production can never be reached by these tests.
/// See docs/BUILDING.md for how to start one.
/// </summary>
public sealed class LiveFact : FactAttribute
{
    public const string Url = "CLOUDHUB_TEST_URL", TwoFactorUrl = "CLOUDHUB_TEST_2FA_URL", SmsLog = "CLOUDHUB_TEST_SMS_LOG";

    public LiveFact(bool twoFactor = false)
    {
        var url = Environment.GetEnvironmentVariable(twoFactor ? TwoFactorUrl : Url);
        if (string.IsNullOrEmpty(url)) Skip = $"Set {(twoFactor ? TwoFactorUrl : Url)} to a disposable CloudHub on this computer.";
        else if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsLoopback)
            throw new InvalidOperationException("These tests write and delete. They only run against 127.0.0.1.");
    }
}

public sealed class LiveTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cloudhub-live-").FullName;
    private readonly string _remote = "/live-" + Guid.NewGuid().ToString("N")[..8];
    private readonly ScriptedPrompt _prompt = new();
    private readonly MemoryCredentials _credentials = new();
    private ApiService _api = null!;
    private SettingsService _settings = null!;
    private AuthenticationService _auth = null!;
    private FileService _files = null!;
    private TransferManager _transfers = null!;
    private AppPaths _paths = null!;

    private static readonly Dictionary<string, string> Passwords = new()
    {
        ["admin"] = Environment.GetEnvironmentVariable("CLOUDHUB_TEST_ADMIN_PASSWORD") ?? "smoke-test-pass-123",
        ["editor"] = "editor-test-pass-123", ["viewer"] = "viewer-test-pass-123",
    };

    private async Task Start(string user, string variable = LiveFact.Url)
    {
        _paths = new AppPaths(Path.Combine(_folder, "data"), Path.Combine(_folder, "cache"));
        _api = new ApiService();
        _settings = new SettingsService(_paths);
        _auth = new AuthenticationService(_api, _credentials, _settings);
        _files = new FileService(_api, _auth);
        var retry = new RetryPolicy(new FakeConnectivity()) { Scale = 0.02 };
        _transfers = new TransferManager(new UploadService(_api, _files, retry), new DownloadService(_api, retry), _files, _auth, _settings, _prompt, new TestDispatcher(), _paths);
        var profile = new ServerProfile { Url = Environment.GetEnvironmentVariable(variable)!, Username = user, RememberPassword = true };
        await _auth.SignInAsync(profile, Passwords[user]);
    }

    private string Local(string name, byte[] bytes)
    {
        var path = Path.Combine(_folder, "up", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private async Task Settled(int seconds = 20)
    {
        for (var i = 0; i < seconds * 100 && !(_transfers.Items.Count > 0 && _transfers.Items.All(t => !t.IsUnfinished)); i++) await Task.Delay(10);
        Assert.All(_transfers.Items, i => Assert.True(i.IsFinished, $"{i.Name}: {i.Status}"));
    }

    private async Task<FileEntry> Entry(string name) => (await _files.ListAsync(_remote)).Single(f => f.Name == name);

    [LiveFact]
    public async Task Files_through_their_whole_life()
    {
        await Start("editor");
        await _files.CreateFolderAsync(_remote);
        await _files.CreateFolderAsync(_remote + "/sub");
        var again = await Assert.ThrowsAsync<ApiException>(() => _files.CreateFolderAsync(_remote));
        Assert.True(again.IsConflict);

        var bytes = Rig.Noise(3_500_000);
        await _transfers.UploadAsync([Local("ünï & co.bin", bytes), Local("note.txt", "héllo"u8.ToArray())], _remote);
        await Settled();
        Assert.Equal(bytes.Length, (await Entry("ünï & co.bin")).Size);

        // Copy into the same folder gets another name; rename onto a taken one as well.
        await _files.CopyAsync([_remote + "/note.txt"], _remote);
        var copy = (await _files.ListAsync(_remote)).Single(f => f.Name.StartsWith("note") && f.Name != "note.txt");
        var renamed = await _files.RenameAsync(copy.Path, "ünï & co.bin");
        Assert.NotEqual(_remote + "/ünï & co.bin", renamed);
        var moved = await _files.MoveAsync([renamed, _remote + "/missing"], _remote + "/sub");
        Assert.Equal((1, 1), (moved.Done, moved.Failed.Count));

        var found = await _files.SearchAsync("note", _remote);
        Assert.Contains(found.Results, f => f.Path == _remote + "/note.txt");

        // Favorites, links, trash.
        var favorites = new FavoritesService(_api, _auth);
        await favorites.SetAsync(_remote + "/note.txt", true);
        Assert.Contains((await favorites.ListAsync()).Favorites, f => f.Path == _remote + "/note.txt" && f.FavoritedAt is not null);
        await favorites.SetAsync(_remote + "/note.txt", false);

        var sharing = new SharingService(_api, _auth, _paths, new ReversingProtector());
        var link = await sharing.CreateAsync(_remote + "/note.txt", TimeSpan.FromHours(1));
        using (var anonymous = new HttpClient())
        {
            Assert.Equal("héllo", await anonymous.GetStringAsync(link.Url));
            await sharing.RevokeAsync(link);
            Assert.False((await anonymous.GetAsync(link.Url)).IsSuccessStatusCode);
        }

        var trash = new TrashService(_api, _files);
        var deleted = await _files.DeleteAsync([_remote + "/note.txt"]);
        Assert.True(deleted is { Ok: true, AllTrashed: true });
        var entry = (await trash.ListAsync()).Entries.First(e => e.OriginalPath == _remote + "/note.txt");
        Assert.Equal(_remote + "/note.txt", await trash.RestoreAsync(entry));
        await _files.DeleteAsync([_remote]);
        entry = (await trash.ListAsync()).Entries.First(e => e.OriginalPath == _remote);
        await trash.PurgeAsync(entry);
        Assert.DoesNotContain((await trash.ListAsync()).Entries, e => e.Id == entry.Id);
    }

    [LiveFact]
    public async Task Replacing_keeps_a_version_that_can_be_fetched_and_restored()
    {
        await Start("editor");
        await _files.CreateFolderAsync(_remote);
        _prompt.Answer = q => { Assert.True(q.CanReplace); return new ConflictAnswer(ConflictChoice.Replace, false); };
        await _transfers.UploadAsync([Local("v.txt", "one"u8.ToArray())], _remote);
        await Settled();
        await _transfers.UploadAsync([Local("v.txt", "second"u8.ToArray())], _remote);
        await Settled();
        Assert.Single(_prompt.Asked);
        var versions = new VersionService(_api, _files);
        var old = Assert.Single((await versions.ListAsync(_remote + "/v.txt")).Versions);
        Assert.Equal(3, old.Bytes);
        _transfers.DownloadVersion(_remote + "/v.txt", old, Path.Combine(_folder, "old.txt"));
        await Settled();
        Assert.Equal("one", File.ReadAllText(Path.Combine(_folder, "old.txt")));
        await versions.RestoreAsync(_remote + "/v.txt", old);
        Assert.Equal("one", (await new PreviewService(_api, _paths).TextAsync(await Entry("v.txt"))).Text);
    }

    [LiveFact]
    public async Task Large_files_go_up_in_chunks_survive_a_restart_and_come_back_the_same()
    {
        await Start("editor");
        await _files.CreateFolderAsync(_remote);
        var bytes = Rig.Noise(60_000_000);
        await _transfers.UploadAsync([Local("film.mp4", bytes)], _remote);
        await Rig.Until(() => _transfers.Items.Count > 0 && _transfers.Items[0].Transferred > 5_000_000, "some progress");
        await _transfers.ShutdownAsync();
        Assert.Equal(TransferState.Held, _transfers.Items[0].State);
        var profile = _settings.Current.ActiveProfile!;

        await Start("editor");
        await Settled();
        Assert.Single(_transfers.Items);
        var entry = await Entry("film.mp4");
        Assert.Equal(bytes.Length, entry.Size);

        // Down: broken off halfway, then finished by ranges.
        await _transfers.DownloadAsync([entry], Path.Combine(_folder, "down"));
        await Rig.Until(() => _transfers.Items.Count == 2 && _transfers.Items[1].Transferred > 10_000_000, "a part");
        _transfers.Pause(_transfers.Items[1]);
        await Rig.Until(() => _transfers.Items[1].State is TransferState.Paused or TransferState.Completed, "the pause");
        _transfers.Resume(_transfers.Items[1]);
        await Settled();
        var saved = new FileInfo(Path.Combine(_folder, "down", "film.mp4"));
        Assert.True(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(saved.FullName)));
        Assert.Equal(entry.Modified.UtcDateTime, saved.LastWriteTimeUtc);
        Assert.Single(Directory.GetFiles(saved.DirectoryName!));

        using var ranged = new PreviewService(_api, _paths).Open(entry);
        var buffer = new byte[1000];
        await ranged.ReadExactlyAsync(59_999_000, buffer);
        Assert.True(bytes.AsSpan(59_999_000).SequenceEqual(buffer));
    }

    [LiveFact]
    public async Task A_folder_goes_up_and_comes_back_as_files_and_as_a_zip()
    {
        await Start("editor");
        await _files.CreateFolderAsync(_remote);
        for (var i = 0; i < 12; i++) Local($"Trip/day {i % 3}/p{i}.jpg", Rig.Noise(20_000 + i, i));
        Directory.CreateDirectory(Path.Combine(_folder, "up", "Trip", "empty"));
        await _transfers.UploadAsync([Path.Combine(_folder, "up", "Trip")], _remote);
        await Settled();
        var trip = await Entry("Trip");
        await _transfers.DownloadAsync([trip], Path.Combine(_folder, "down"));
        _transfers.DownloadZip([trip], Path.Combine(_folder, "trip.zip"));
        await Settled();
        string[] Tree(string root) => [.. Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f)).Order()];
        Assert.Equal(Tree(Path.Combine(_folder, "up", "Trip")), Tree(Path.Combine(_folder, "down", "Trip")));
        using var zip = System.IO.Compression.ZipFile.OpenRead(Path.Combine(_folder, "trip.zip"));
        Assert.Equal(12, zip.Entries.Count(e => e.Length > 0));
    }

    [LiveFact]
    public async Task A_viewer_can_look_and_download_but_not_change()
    {
        await Start("viewer");
        Assert.False(_auth.User!.CanWrite);
        await _files.ListAsync("/");
        Assert.True((await Assert.ThrowsAsync<ApiException>(() => _files.CreateFolderAsync(_remote))).IsForbidden);
        Assert.True((await Assert.ThrowsAsync<ApiException>(() => new AdminService(_api).UsersAsync())).IsForbidden);
        Assert.True((await new StorageService(_api).MineAsync()).DiskTotalBytes > 0);
        await _auth.SignOutAsync();
        Assert.True((await Assert.ThrowsAsync<ApiException>(() => _files.ListAsync("/"))).IsUnauthorized);
    }

    [LiveFact]
    public async Task An_administrator_manages_accounts()
    {
        await Start("admin");
        var admin = new AdminService(_api);
        var name = "t" + Guid.NewGuid().ToString("N")[..8];
        var weak = await Assert.ThrowsAsync<ApiException>(() => admin.CreateUserAsync(name, "short", Roles.Viewer));
        Assert.InRange(weak.Status, 400, 422);
        await admin.CreateUserAsync(name, "long-enough-pass-1", Roles.Viewer);
        var user = (await admin.UsersAsync()).Single(u => u.Username == name);
        await admin.UpdateUserAsync(user.Id, role: Roles.Editor, isActive: false);
        user = (await admin.UsersAsync()).Single(u => u.Username == name);
        Assert.Equal((Roles.Editor, false), (user.Role, user.IsActive));
        await admin.DeleteUserAsync(user.Id);
        Assert.DoesNotContain(await admin.UsersAsync(), u => u.Username == name);
        var events = await admin.EventsAsync(50);
        Assert.NotEmpty(events);
        Assert.InRange((DateTimeOffset.UtcNow - events[0].CreatedAt).TotalMinutes, -1, 10);
        Assert.True((await new StorageService(_api).UsageAsync(true)).DiskTotal > 0);
        Assert.NotNull(await new SharingService(_api, _auth, _paths, new ReversingProtector()).ListAsync());
    }

    [LiveFact]
    public async Task A_session_that_ended_is_renewed_in_the_middle_of_things()
    {
        await Start("editor");
        // What the server sees after its own time-out: a cookie it does not know.
        _api.Use(new Uri(Environment.GetEnvironmentVariable(LiveFact.Url)!), "gone0000000000000000000000");
        await _files.ListAsync("/");
        Assert.Equal(SignInState.SignedIn, _auth.State);
        await _files.CreateFolderAsync(_remote);
    }

    [LiveFact(twoFactor: true)]
    public async Task Two_factor_by_text_message_from_enrolment_to_sign_in()
    {
        string LastCode()
        {
            var log = File.ReadAllText(Environment.GetEnvironmentVariable(LiveFact.SmsLog)!);
            return System.Text.RegularExpressions.Regex.Matches(log, @"\b\d{6}\b").Last().Value;
        }

        await Start("admin", LiveFact.TwoFactorUrl);
        var admin = new AdminService(_api);
        var name = "f" + Guid.NewGuid().ToString("N")[..8];
        await admin.CreateUserAsync(name, "long-enough-pass-1", Roles.Viewer);
        Passwords[name] = "long-enough-pass-1";
        try
        {
            await Start(name, LiveFact.TwoFactorUrl);
            var account = new AccountService(_api);
            Assert.True((await account.TwoFactorAsync()).Available);
            var stage = await account.StartAsync("phone", Passwords[name], $"+316{Random.Shared.Next(100000, 999999)}78", false);
            Assert.Null(stage.Error);
            stage = await account.ConfirmAsync(LastCode(), false);
            Assert.True(stage.Done);
            Assert.NotEmpty(stage.RecoveryCodes!);

            // Signing in now takes a code, and a recovery code does as well.
            await Start(name, LiveFact.TwoFactorUrl);
            Assert.Equal(SignInState.NeedsCode, _auth.State);
            var sent = await _auth.SendCodeAsync();
            Assert.Equal("78", sent.PhoneEnding);
            await Assert.ThrowsAsync<ApiException>(() => _auth.VerifyAsync(LastCode() == "000000" ? "111111" : "000000", false));
            await _auth.VerifyAsync(LastCode(), false);
            Assert.Equal(SignInState.SignedIn, _auth.State);
            await _files.ListAsync("/");

            await Start(name, LiveFact.TwoFactorUrl);
            Assert.Equal(stage.RecoveryCodes!.Count - 1, await _auth.VerifyAsync(stage.RecoveryCodes[0], true));
        }
        finally
        {
            await Start("admin", LiveFact.TwoFactorUrl);
            await new AdminService(_api).DeleteUserAsync((await new AdminService(_api).UsersAsync()).Single(u => u.Username == name).Id);
        }
    }

    public void Dispose()
    {
        _transfers?.Dispose();
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }
}

internal static class RangedFileExtensions
{
    public static async Task ReadExactlyAsync(this RangedFile file, long position, Memory<byte> into)
    {
        for (var done = 0; done < into.Length;)
        {
            var n = await file.ReadAsync(position + done, into[done..]);
            Assert.True(n > 0);
            done += n;
        }
    }
}
