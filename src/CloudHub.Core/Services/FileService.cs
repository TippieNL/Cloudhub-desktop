using CloudHub.Core.Helpers;
using CloudHub.Core.Models;

namespace CloudHub.Core.Services;

/// <summary>What became of a job on several items.</summary>
public sealed record BulkResult(int Done, IReadOnlyList<ItemFailure> Failed, bool AllTrashed = true)
{
    /// <summary>A delete: what brings each item back.</summary>
    public IReadOnlyList<TrashEntry> Trashed { get; init; } = [];
    public bool Ok => Failed.Count == 0;
}

public interface IFileService
{
    /// <summary>A folder's content changed through this app.</summary>
    event Action<string>? FolderChanged;
    void NotifyChanged(string folder);

    Task<IReadOnlyList<FileEntry>> ListAsync(string folder, CancellationToken ct = default);
    Task<SearchResult> SearchAsync(string query, string folder, CancellationToken ct = default);
    /// <summary>The server's limits and switches. Asked once per sign-in.</summary>
    Task<ServerConfig> ConfigAsync(CancellationToken ct = default);
    Task CreateFolderAsync(string path, CancellationToken ct = default);
    /// <returns>Where the item is now; the server adds a number when the name was taken.</returns>
    Task<string> RenameAsync(string path, string newName, CancellationToken ct = default);
    Task<BulkResult> MoveAsync(IReadOnlyList<string> paths, string destination, IProgress<int>? progress = null, CancellationToken ct = default);
    Task<BulkResult> CopyAsync(IReadOnlyList<string> paths, string destination, IProgress<int>? progress = null, CancellationToken ct = default);
    Task<BulkResult> DeleteAsync(IReadOnlyList<string> paths, IProgress<int>? progress = null, CancellationToken ct = default);
}

public sealed class FileService : IFileService
{
    /// <summary>The server takes 500 at once; fewer give progress to show and a place to stop.</summary>
    private const int BatchSize = 25;
    private static readonly TimeSpan LongWork = TimeSpan.FromMinutes(30);
    private readonly IApiService _api;
    private Task<ServerConfig>? _config;

    public FileService(IApiService api, IAuthenticationService auth)
    {
        _api = api;
        auth.Changed += () => _config = null;
    }

    public event Action<string>? FolderChanged;
    public void NotifyChanged(string folder) => FolderChanged?.Invoke(folder);

    public async Task<IReadOnlyList<FileEntry>> ListAsync(string folder, CancellationToken ct = default) =>
        await _api.GetAsync<List<FileEntry>>("/api/files/list", new Dictionary<string, string?> { ["path"] = folder }, ct).ConfigureAwait(false);

    public Task<SearchResult> SearchAsync(string query, string folder, CancellationToken ct = default) =>
        _api.GetAsync<SearchResult>("/api/files/search", new Dictionary<string, string?> { ["q"] = query, ["path"] = folder, ["limit"] = "500" }, ct);

    public async Task<ServerConfig> ConfigAsync(CancellationToken ct = default)
    {
        var task = _config ??= _api.GetAsync<ServerConfig>("/api/files/config");
        try { return await task.WaitAsync(ct).ConfigureAwait(false); }
        catch (CloudHubException) { if (ReferenceEquals(_config, task)) _config = null; throw; }
    }

    public async Task CreateFolderAsync(string path, CancellationToken ct = default)
    {
        await _api.SendAsync<OperationResult>(HttpMethod.Post, "/api/files/mkdir", new { path }, ct: ct).ConfigureAwait(false);
        NotifyChanged(VirtualPath.Parent(path));
    }

    public async Task<string> RenameAsync(string path, string newName, CancellationToken ct = default)
    {
        var folder = VirtualPath.Parent(path);
        var newPath = VirtualPath.Combine(folder, newName);
        var result = await _api.SendAsync<OperationResult>(HttpMethod.Post, "/api/files/rename", new { oldPath = path, newPath }, ct: ct).ConfigureAwait(false);
        NotifyChanged(folder);
        return result.Path ?? newPath;
    }

    public Task<BulkResult> MoveAsync(IReadOnlyList<string> paths, string destination, IProgress<int>? progress = null, CancellationToken ct = default) =>
        RelocateAsync("/api/files/move", paths, destination, progress, ct);

    public Task<BulkResult> CopyAsync(IReadOnlyList<string> paths, string destination, IProgress<int>? progress = null, CancellationToken ct = default) =>
        RelocateAsync("/api/files/copy", paths, destination, progress, ct);

    private async Task<BulkResult> RelocateAsync(string route, IReadOnlyList<string> paths, string destination, IProgress<int>? progress, CancellationToken ct)
    {
        var done = 0;
        var failed = new List<ItemFailure>();
        try
        {
            foreach (var batch in paths.Chunk(BatchSize))
            {
                ct.ThrowIfCancellationRequested();
                var result = await _api.SendAsync<RelocateResult>(HttpMethod.Post, route, new { paths = batch, destination }, LongWork, ct).ConfigureAwait(false);
                done += result.Completed;
                failed.AddRange(result.Failed);
                progress?.Report(done + failed.Count);
            }
        }
        finally
        {
            NotifyChanged(destination);
            foreach (var folder in paths.Select(VirtualPath.Parent).Distinct().Where(f => f != destination)) NotifyChanged(folder);
        }
        return new BulkResult(done, failed);
    }

    public async Task<BulkResult> DeleteAsync(IReadOnlyList<string> paths, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var done = 0;
        var allTrashed = true;
        var trashed = new List<TrashEntry>();
        var failed = new List<ItemFailure>();
        try
        {
            // The server deletes one item per request.
            await Parallel.ForEachAsync(paths, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct }, async (path, token) =>
            {
                ItemFailure? failure = null;
                OperationResult? result = null;
                try { result = await _api.SendAsync<OperationResult>(HttpMethod.Delete, "/api/files/delete", new { path }, LongWork, token).ConfigureAwait(false); }
                catch (ApiException e) when (e.IsNotFound) { /* gone already, which is what was asked */ }
                catch (ApiException e) when (!e.IsUnauthorized) { failure = new ItemFailure { Path = path, Message = e.Message }; }
                lock (failed)
                {
                    if (failure is not null) failed.Add(failure);
                    else
                    {
                        done++;
                        if (result is { Trashed: true, Id: { } id }) trashed.Add(new TrashEntry { Id = id, OriginalPath = path, Name = VirtualPath.NameOf(path) });
                        else if (result is not null) allTrashed = false;
                    }
                    progress?.Report(done + failed.Count);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            foreach (var folder in paths.Select(VirtualPath.Parent).Distinct()) NotifyChanged(folder);
        }
        return new BulkResult(done, failed, allTrashed) { Trashed = trashed };
    }
}
