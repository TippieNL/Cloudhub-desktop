using System.Text.Json;
using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;

namespace CloudHub.Core.Services;

public interface IFavoritesService
{
    event Action? Changed;
    /// <summary>Whether a path is a favorite, as far as is known; false until the list was read once.</summary>
    bool IsFavorite(string path);
    Task<FavoritesListing> ListAsync(CancellationToken ct = default);
    /// <summary>Read the list unless that was done already, so that stars can be shown in a folder.</summary>
    Task EnsureLoadedAsync(CancellationToken ct = default);
    Task SetAsync(string path, bool favorite, CancellationToken ct = default);
}

public sealed class FavoritesService : IFavoritesService
{
    private readonly IApiService _api;
    private volatile HashSet<string>? _paths;

    public FavoritesService(IApiService api, IAuthenticationService auth)
    {
        _api = api;
        auth.Changed += () => _paths = null;
    }

    public event Action? Changed;
    public bool IsFavorite(string path) => _paths?.Contains(path) ?? false;

    public async Task<FavoritesListing> ListAsync(CancellationToken ct = default)
    {
        var listing = await _api.GetAsync<FavoritesListing>("/api/favorites", ct: ct).ConfigureAwait(false);
        var fresh = listing.Favorites.Select(f => f.Path).ToHashSet();
        var same = _paths is { } old && old.SetEquals(fresh);
        _paths = fresh;
        if (!same) Changed?.Invoke();
        return listing;
    }

    public async Task EnsureLoadedAsync(CancellationToken ct = default)
    {
        if (_paths is null) await ListAsync(ct).ConfigureAwait(false);
    }

    public async Task SetAsync(string path, bool favorite, CancellationToken ct = default)
    {
        await _api.SendAsync<JsonElement>(favorite ? HttpMethod.Post : HttpMethod.Delete, "/api/favorites", new { path }, ct: ct).ConfigureAwait(false);
        var paths = new HashSet<string>(_paths ?? []);
        if (favorite) paths.Add(path); else paths.Remove(path);
        _paths = paths;
        Changed?.Invoke();
    }
}

public interface ITrashService
{
    Task<TrashListing> ListAsync(CancellationToken ct = default);
    /// <returns>Where the item is now.</returns>
    Task<string> RestoreAsync(TrashEntry entry, CancellationToken ct = default);
    Task PurgeAsync(TrashEntry entry, CancellationToken ct = default);
    Task<int> EmptyAsync(CancellationToken ct = default);
}

public sealed class TrashService(IApiService api, IFileService files) : ITrashService
{
    private static readonly TimeSpan LongWork = TimeSpan.FromMinutes(10);

    public Task<TrashListing> ListAsync(CancellationToken ct = default) => api.GetAsync<TrashListing>("/api/trash", ct: ct);

    public async Task<string> RestoreAsync(TrashEntry entry, CancellationToken ct = default)
    {
        var result = await api.SendAsync<OperationResult>(HttpMethod.Post, "/api/trash/restore", new { id = entry.Id }, LongWork, ct).ConfigureAwait(false);
        var path = result.Path ?? entry.OriginalPath;
        files.NotifyChanged(VirtualPath.Parent(path));
        return path;
    }

    public Task PurgeAsync(TrashEntry entry, CancellationToken ct = default) =>
        api.SendAsync<OperationResult>(HttpMethod.Post, "/api/trash/purge", new { id = entry.Id }, LongWork, ct);

    public async Task<int> EmptyAsync(CancellationToken ct = default) =>
        (await api.SendAsync<OperationResult>(HttpMethod.Post, "/api/trash/purge", new { all = true }, LongWork, ct).ConfigureAwait(false)).Purged;
}

public interface IVersionService
{
    Task<VersionListing> ListAsync(string path, CancellationToken ct = default);
    Task RestoreAsync(string path, FileVersion version, CancellationToken ct = default);
    Task DeleteAsync(string path, FileVersion version, CancellationToken ct = default);
}

public sealed class VersionService(IApiService api, IFileService files) : IVersionService
{
    public Task<VersionListing> ListAsync(string path, CancellationToken ct = default) =>
        api.GetAsync<VersionListing>("/api/files/versions", new Dictionary<string, string?> { ["path"] = path }, ct);

    public async Task RestoreAsync(string path, FileVersion version, CancellationToken ct = default)
    {
        await api.SendAsync<JsonElement>(HttpMethod.Post, "/api/files/versions/restore", new { path, id = version.Id }, TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
        files.NotifyChanged(VirtualPath.Parent(path));
    }

    public Task DeleteAsync(string path, FileVersion version, CancellationToken ct = default) =>
        api.SendAsync<JsonElement>(HttpMethod.Delete, "/api/files/versions", new { path, id = version.Id }, ct: ct);
}

public interface ISharingService
{
    /// <param name="lifetime">Null for a link that never expires. The server's longest is a year.</param>
    Task<ShareLink> CreateAsync(string path, TimeSpan? lifetime, CancellationToken ct = default);
    Task RevokeAsync(ShareLink link, CancellationToken ct = default);
    /// <summary>
    /// Every live link for an administrator. The server doesn't list links to anyone else, so an editor
    /// sees the ones made with this app on this PC.
    /// </summary>
    Task<IReadOnlyList<ShareLink>> ListAsync(CancellationToken ct = default);
    bool ListsEverything { get; }
}

public sealed class SharingService(IApiService api, IAuthenticationService auth, AppPaths paths, ISecretProtector protector) : ISharingService
{
    private readonly Lock _lock = new();
    public const int LongestHours = 8760;

    public bool ListsEverything => auth.User?.IsAdmin ?? false;

    public async Task<ShareLink> CreateAsync(string path, TimeSpan? lifetime, CancellationToken ct = default)
    {
        var expiresInHours = lifetime is { } t ? Math.Clamp((int)Math.Ceiling(t.TotalHours), 1, LongestHours) : 0;
        var link = await api.SendAsync<ShareLink>(HttpMethod.Post, "/api/shares/create", new { filePath = path, expiresInHours }, ct: ct).ConfigureAwait(false);
        link = link with { FilePath = path, CreatedAt = link.CreatedAt ?? DateTimeOffset.UtcNow, CreatedBy = auth.User?.Username };
        Remember(all => { all.RemoveAll(l => l.Token == link.Token); all.Insert(0, link); });
        return link;
    }

    public async Task RevokeAsync(ShareLink link, CancellationToken ct = default)
    {
        try { await api.SendAsync<JsonElement>(HttpMethod.Delete, "/api/shares/revoke", new { token = link.Token }, ct: ct).ConfigureAwait(false); }
        catch (ApiException e) when (e.IsNotFound) { /* expired or revoked elsewhere */ }
        Remember(all => all.RemoveAll(l => l.Token == link.Token));
    }

    public async Task<IReadOnlyList<ShareLink>> ListAsync(CancellationToken ct = default)
    {
        if (ListsEverything) return await api.GetAsync<List<ShareLink>>("/api/shares/list", ct: ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        return Remember(all => all.RemoveAll(l => l.ExpiresAt <= now));
    }

    /// <summary>A link is a key to a file, so the list is encrypted for this Windows account.</summary>
    private List<ShareLink> Remember(Action<List<ShareLink>> change)
    {
        var profile = auth.Profile?.Id ?? "";
        lock (_lock)
        {
            Dictionary<string, List<ShareLink>> all = [];
            try
            {
                if (File.Exists(paths.Links))
                    all = JsonSerializer.Deserialize<Dictionary<string, List<ShareLink>>>(protector.Unprotect(File.ReadAllBytes(paths.Links))) ?? [];
            }
            catch (Exception e) when (e is IOException or JsonException or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException) { }
            var mine = all.TryGetValue(profile, out var links) ? links : [];
            var before = mine.Count;
            change(mine);
            all[profile] = mine;
            if (mine.Count > 0 || before > 0) JsonFile.WriteBytes(paths.Links, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(all)));
            return [.. mine];
        }
    }
}

public interface IStorageService
{
    Task<MyStorage> MineAsync(CancellationToken ct = default);
    /// <summary>The whole store by folder, type and account. Administrators only.</summary>
    Task<StorageUsage> UsageAsync(bool refresh, CancellationToken ct = default);
}

public sealed class StorageService(IApiService api) : IStorageService
{
    public Task<MyStorage> MineAsync(CancellationToken ct = default) => api.GetAsync<MyStorage>("/api/storage/me", ct: ct);
    public Task<StorageUsage> UsageAsync(bool refresh, CancellationToken ct = default) =>
        api.GetAsync<StorageUsage>("/api/storage/usage", refresh ? new Dictionary<string, string?> { ["refresh"] = "1" } : null, ct);
}

public interface IAccountService
{
    Task ChangePasswordAsync(string current, string next, CancellationToken ct = default);
    Task<TwoFactorOverview> TwoFactorAsync(CancellationToken ct = default);
    /// <param name="action">phone, disable or recovery.</param>
    Task<TwoFactorStage> StartAsync(string action, string currentPassword, string? phone, bool useRecoveryCode, CancellationToken ct = default);
    Task<TwoFactorStage> ResendAsync(CancellationToken ct = default);
    Task<TwoFactorStage> ConfirmAsync(string code, bool isRecoveryCode, CancellationToken ct = default);
    Task CancelAsync(CancellationToken ct = default);
}

public sealed class AccountService(IApiService api) : IAccountService
{
    public Task ChangePasswordAsync(string current, string next, CancellationToken ct = default) =>
        api.SendAsync<OperationResult>(HttpMethod.Post, "/api/users/me/password", new { currentPassword = current, newPassword = next }, ct: ct);

    public Task<TwoFactorOverview> TwoFactorAsync(CancellationToken ct = default) => api.GetAsync<TwoFactorOverview>("/api/users/me/two-factor", ct: ct);

    public Task<TwoFactorStage> StartAsync(string action, string currentPassword, string? phone, bool useRecoveryCode, CancellationToken ct = default)
    {
        var body = new Dictionary<string, string> { ["action"] = action, ["currentPassword"] = currentPassword };
        if (phone is not null) body["phone"] = phone;
        if (useRecoveryCode) body["method"] = "recovery";
        return api.SendAsync<TwoFactorStage>(HttpMethod.Post, "/api/users/me/two-factor/start", body, ct: ct);
    }

    public Task<TwoFactorStage> ResendAsync(CancellationToken ct = default) =>
        api.SendAsync<TwoFactorStage>(HttpMethod.Post, "/api/users/me/two-factor/resend", ct: ct);

    public Task<TwoFactorStage> ConfirmAsync(string code, bool isRecoveryCode, CancellationToken ct = default) =>
        api.SendAsync<TwoFactorStage>(HttpMethod.Post, "/api/users/me/two-factor/confirm",
            new Dictionary<string, string> { [isRecoveryCode ? "recoveryCode" : "code"] = code.Trim() }, ct: ct);

    public Task CancelAsync(CancellationToken ct = default) =>
        api.SendAsync<JsonElement>(HttpMethod.Post, "/api/users/me/two-factor/cancel", ct: ct);
}

/// <summary>Accounts and the audit trail. The server refuses these to anyone but an administrator.</summary>
public interface IAdminService
{
    Task<IReadOnlyList<Account>> UsersAsync(CancellationToken ct = default);
    Task CreateUserAsync(string username, string password, string role, CancellationToken ct = default);
    Task UpdateUserAsync(int id, string? role = null, bool? isActive = null, string? password = null, CancellationToken ct = default);
    Task DeleteUserAsync(int id, CancellationToken ct = default);
    Task ResetTwoFactorAsync(int id, string currentPassword, CancellationToken ct = default);
    Task<IReadOnlyList<SecurityEvent>> EventsAsync(int limit, CancellationToken ct = default);
}

public sealed class AdminService(IApiService api) : IAdminService
{
    public async Task<IReadOnlyList<Account>> UsersAsync(CancellationToken ct = default) =>
        await api.GetAsync<List<Account>>("/api/users", ct: ct).ConfigureAwait(false);

    public Task CreateUserAsync(string username, string password, string role, CancellationToken ct = default) =>
        api.SendAsync<JsonElement>(HttpMethod.Post, "/api/users", new { username, password, role }, ct: ct);

    public Task UpdateUserAsync(int id, string? role = null, bool? isActive = null, string? password = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>();
        if (role is not null) body["role"] = role;
        if (isActive is { } active) body["isActive"] = active;
        if (password is not null) body["password"] = password;
        return api.SendAsync<JsonElement>(HttpMethod.Patch, $"/api/users/{id}", body, ct: ct);
    }

    public Task DeleteUserAsync(int id, CancellationToken ct = default) => api.SendAsync<JsonElement>(HttpMethod.Delete, $"/api/users/{id}", ct: ct);

    public Task ResetTwoFactorAsync(int id, string currentPassword, CancellationToken ct = default) =>
        api.SendAsync<JsonElement>(HttpMethod.Delete, $"/api/users/{id}/two-factor", new { currentPassword }, ct: ct);

    public async Task<IReadOnlyList<SecurityEvent>> EventsAsync(int limit, CancellationToken ct = default) =>
        await api.GetAsync<List<SecurityEvent>>("/api/security/events", new Dictionary<string, string?> { ["limit"] = limit.ToString() }, ct).ConfigureAwait(false);
}

public sealed record RecentFile(string Path, string Name, long Size, DateTimeOffset Modified, DateTimeOffset OpenedAt)
{
    public FileEntry ToEntry() => new() { Path = Path, Name = Name, Size = Size, Modified = Modified };
}

/// <summary>Files opened or transferred with this app, per saved server. CloudHub itself keeps no such history.</summary>
public interface IRecentService
{
    event Action? Changed;
    IReadOnlyList<RecentFile> List();
    void Add(FileEntry entry);
    void Remove(string path);
    void Clear();
}

public sealed class RecentService(AppPaths paths, IAuthenticationService auth, TimeProvider? time = null) : IRecentService
{
    private const int Limit = 100;
    private readonly Lock _lock = new();
    private Dictionary<string, List<RecentFile>>? _all;

    public event Action? Changed;

    public IReadOnlyList<RecentFile> List() { lock (_lock) return [.. Mine()]; }

    public void Add(FileEntry entry)
    {
        if (entry.IsDirectory) return;
        Change(mine =>
        {
            mine.RemoveAll(r => r.Path == entry.Path);
            mine.Insert(0, new RecentFile(entry.Path, entry.Name, entry.Size, entry.Modified, (time ?? TimeProvider.System).GetUtcNow()));
            if (mine.Count > Limit) mine.RemoveRange(Limit, mine.Count - Limit);
        });
    }

    public void Remove(string path) => Change(mine => mine.RemoveAll(r => VirtualPath.IsSameOrUnder(r.Path, path)));
    public void Clear() => Change(mine => mine.Clear());

    private List<RecentFile> Mine()
    {
        _all ??= JsonFile.Read<Dictionary<string, List<RecentFile>>>(paths.Recent) ?? [];
        var id = auth.Profile?.Id ?? "";
        return _all.TryGetValue(id, out var mine) ? mine : _all[id] = [];
    }

    private void Change(Action<List<RecentFile>> change)
    {
        lock (_lock)
        {
            change(Mine());
            JsonFile.Write(paths.Recent, _all!);
        }
        Changed?.Invoke();
    }
}
