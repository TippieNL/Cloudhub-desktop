using System.Net;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;

namespace CloudHub.Core.Tests;

public class TransferTests
{
    private static Task Settled(Rig rig) => Rig.Until(() => rig.Transfers.Items.Count > 0 && rig.Transfers.Items.All(i => !i.IsUnfinished), "the transfers to finish");

    [Fact]
    public async Task Uploads_in_chunks_and_arrives_whole()
    {
        using var rig = await new Rig().SignInAsync();
        var bytes = Rig.Noise(5_300_000);
        BatchResult? batch = null;
        rig.Transfers.BatchFinished += b => batch = b;
        await rig.Transfers.UploadAsync([rig.LocalFile("film.mp4", bytes)], "/");
        await Settled(rig);
        Assert.Equal(bytes, rig.Server.Files["/film.mp4"].Bytes);
        Assert.True(rig.Server.Count("/api/uploads/chunk") >= 6);
        Assert.Equal(TransferState.Completed, rig.Transfers.Items[0].State);
        Assert.Equal("/film.mp4", rig.Transfers.Items[0].ResultPath);
        await Rig.Until(() => batch is not null);
        Assert.Equal(1, batch!.Uploaded);
    }

    [Fact]
    public async Task An_empty_file_can_be_uploaded_and_downloaded()
    {
        using var rig = await new Rig().SignInAsync();
        await rig.Transfers.UploadAsync([rig.LocalFile("empty.txt", [])], "/");
        await Settled(rig);
        Assert.Empty(rig.Server.Files["/empty.txt"].Bytes);
        await rig.Transfers.DownloadAsync(await rig.Files.ListAsync("/"), Path.Combine(rig.Folder, "down"));
        await Settled(rig);
        Assert.Equal(0, new FileInfo(Path.Combine(rig.Folder, "down", "empty.txt")).Length);
    }

    [Fact]
    public async Task An_interrupted_upload_continues_from_what_the_server_holds()
    {
        using var rig = await new Rig().SignInAsync();
        var bytes = Rig.Noise(4_000_000);
        var chunks = 0;
        // The second chunk arrives, but its answer is lost; the third never arrives.
        rig.Server.After = (r, a) => r.Route == "/api/uploads/chunk" && ++chunks == 2 ? throw new HttpRequestException("cut") : a;
        rig.Server.Fault = r => r.Route == "/api/uploads/chunk" && chunks == 2 && chunks++ > 0 ? throw new IOException("reset") : null;
        await rig.Transfers.UploadAsync([rig.LocalFile("a.bin", bytes)], "/");
        await Settled(rig);
        Assert.Equal(bytes, rig.Server.Files["/a.bin"].Bytes);
        // Nothing was sent twice: every offset is new.
        var offsets = rig.Server.Log.Where(l => l.Route == "/api/uploads/chunk").Select(l => l.Headers.GetValues("X-Upload-Offset").Single()).ToList();
        Assert.Equal(offsets.Distinct().Count() + 1, offsets.Count);
    }

    [Fact]
    public async Task An_upload_continues_after_the_app_was_closed()
    {
        using var rig = await new Rig().SignInAsync();
        var bytes = Rig.Noise(6_000_000);
        var stop = new TaskCompletionSource();
        var chunks = 0;
        rig.Server.After = (r, a) => { if (r.Route == "/api/uploads/chunk" && ++chunks == 3) stop.TrySetResult(); return a; };
        rig.Server.ChunkBytes = 300_000;
        await rig.Transfers.UploadAsync([rig.LocalFile("a.bin", bytes)], "/");
        await stop.Task;
        await rig.Transfers.ShutdownAsync();
        var sent = rig.Server.Uploads.Single().Value.Data.Length;
        Assert.InRange(sent, 1, bytes.Length - 1);

        rig.Start();
        Assert.Equal(TransferState.Held, rig.Transfers.Items.Single().State);
        await rig.Auth.ResumeAsync(rig.Settings.Current.ActiveProfile!);
        await Settled(rig);
        Assert.Equal(bytes, rig.Server.Files["/a.bin"].Bytes);
    }

    [Fact]
    public async Task A_lost_answer_to_complete_does_not_upload_the_file_twice()
    {
        using var rig = await new Rig().SignInAsync();
        var lost = false;
        rig.Server.After = (r, a) => r.Route == "/api/uploads/complete" && !lost && (lost = true) ? throw new HttpRequestException("cut") : a;
        await rig.Transfers.UploadAsync([rig.LocalFile("a.bin", Rig.Noise(100_000))], "/");
        await Settled(rig);
        Assert.Equal(["/a.bin"], rig.Server.Files.Keys);
        Assert.Equal("/a.bin", rig.Transfers.Items[0].ResultPath);
        Assert.Equal(1, rig.Server.Count("/api/uploads/chunk"));
    }

    [Fact]
    public async Task An_upload_the_server_forgot_starts_again()
    {
        using var rig = await new Rig().SignInAsync();
        var bytes = Rig.Noise(3_000_000);
        var chunks = 0;
        rig.Server.Fault = r => { if (r.Route == "/api/uploads/chunk" && ++chunks == 2) rig.Server.Uploads.Clear(); return null; };
        await rig.Transfers.UploadAsync([rig.LocalFile("a.bin", bytes)], "/");
        await Settled(rig);
        Assert.Equal(bytes, rig.Server.Files["/a.bin"].Bytes);
    }

    [Fact]
    public async Task A_refusal_is_final_and_says_why()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Fault = r => r.Route == "/api/uploads/init" ? FakeCloudHub.Error(507, "INSUFFICIENT_STORAGE", "Your storage is full.") : null;
        await rig.Transfers.UploadAsync([rig.LocalFile("a.bin", [1, 2])], "/");
        await Settled(rig);
        Assert.Equal((TransferState.Failed, "Your storage is full."), (rig.Transfers.Items[0].State, rig.Transfers.Items[0].Status));
        Assert.Equal(1, rig.Server.Count("/api/uploads/init"));

        rig.Server.Fault = null;
        rig.Transfers.RetryFailed();
        await Settled(rig);
        Assert.Equal(TransferState.Completed, rig.Transfers.Items[0].State);
    }

    [Fact]
    public async Task Trying_again_ends_at_some_point()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Fault = r => r.Route.StartsWith("/api/uploads/") ? throw new HttpRequestException("away") : null;
        await rig.Transfers.UploadAsync([rig.LocalFile("a.bin", [1, 2])], "/");
        await Settled(rig);
        Assert.Equal(TransferState.Failed, rig.Transfers.Items[0].State);
        Assert.Equal(6, rig.Server.Count("/api/uploads/init"));
    }

    [Fact]
    public async Task Pausing_stops_and_resuming_continues_without_sending_again()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.ChunkBytes = 100_000;
        var bytes = Rig.Noise(3_000_000);
        var chunks = 0;
        rig.Server.After = (r, a) => { if (r.Route == "/api/uploads/chunk" && ++chunks == 4) rig.Transfers.PauseAll(); return a; };
        await rig.Transfers.UploadAsync([rig.LocalFile("a.bin", bytes)], "/");
        await Rig.Until(() => rig.Transfers.Items.Count == 1 && rig.Transfers.Items[0].State == TransferState.Paused, "the pause");
        rig.Server.After = null;
        Assert.InRange(rig.Transfers.Items[0].Percent, 1, 99);
        rig.Transfers.Resume(rig.Transfers.Items[0]);
        await Settled(rig);
        Assert.Equal(bytes, rig.Server.Files["/a.bin"].Bytes);
        Assert.InRange(rig.Server.Count("/api/uploads/chunk"), 30, 31);
    }

    [Fact]
    public async Task What_still_runs_stands_above_what_is_done()
    {
        using var rig = await new Rig().SignInAsync();
        await rig.Transfers.UploadAsync([rig.LocalFile("1.txt", [1])], "/");
        await Settled(rig);
        await rig.Transfers.UploadAsync([rig.LocalFile("2.txt", [2])], "/");
        await Settled(rig);
        rig.Server.ChunkBytes = 100_000;
        rig.Server.After = (r, a) => { if (r.Route == "/api/uploads/chunk") rig.Transfers.PauseAll(); return a; };
        await rig.Transfers.UploadAsync([rig.LocalFile("big.bin", Rig.Noise(3_000_000))], "/");
        await Rig.Until(() => rig.Transfers.Items.Any(i => i.State == TransferState.Paused), "the pause");
        Assert.Equal(["big.bin", "2.txt", "1.txt"], rig.Transfers.Items.Select(i => i.Name));
        rig.Server.After = null;
        await rig.Transfers.UploadAsync([rig.LocalFile("3.txt", [3])], "/");
        await Rig.Until(() => rig.Transfers.Items.Select(i => i.Name).SequenceEqual(["big.bin", "3.txt", "2.txt", "1.txt"]), "the third below the paused one");
    }

    [Fact]
    public async Task Cancelling_removes_the_upload_from_the_server()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.ChunkBytes = 50_000;
        var chunks = 0;
        rig.Server.After = (r, a) => { if (r.Route == "/api/uploads/chunk" && ++chunks == 3) rig.Transfers.CancelAll(); return a; };
        await rig.Transfers.UploadAsync([rig.LocalFile("a.bin", Rig.Noise(3_000_000))], "/");
        await Rig.Until(() => rig.Server.Count("/api/uploads/cancel") == 1, "the cancel");
        Assert.Empty(rig.Server.Uploads);
        Assert.Empty(rig.Server.Files);
        Assert.Equal((TransferState.Cancelled, "Cancelled"), (rig.Transfers.Items[0].State, rig.Transfers.Items[0].Status));
    }

    [Fact]
    public async Task Cancelling_tells_when_the_server_could_not_be_told()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.ChunkBytes = 50_000;
        rig.Server.Fault = r => r.Route == "/api/uploads/cancel" ? throw new HttpRequestException("away") : null;
        var chunks = 0;
        rig.Server.After = (r, a) => { if (r.Route == "/api/uploads/chunk" && ++chunks == 3) rig.Transfers.CancelAll(); return a; };
        await rig.Transfers.UploadAsync([rig.LocalFile("a.bin", Rig.Noise(3_000_000))], "/");
        await Rig.Until(() => rig.Transfers.Items[0].Status.StartsWith("Cancelled · The server"), "the message");
    }

    [Fact]
    public async Task Never_runs_more_at_once_than_allowed()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Settings.Update(s => s with { ParallelUploads = 3 });
        var most = 0;
        rig.Server.After = (_, a) => { most = Math.Max(most, rig.Server.Uploads.Count); return a; };
        await rig.Transfers.UploadAsync([.. Enumerable.Range(0, 40).Select(i => rig.LocalFile($"f{i}.bin", Rig.Noise(1000 + i, i)))], "/");
        await Settled(rig);
        Assert.Equal(40, rig.Server.Files.Count);
        Assert.InRange(most, 2, 3);
    }

    [Fact]
    public async Task A_folder_is_uploaded_with_its_structure()
    {
        using var rig = await new Rig().SignInAsync();
        rig.LocalFile("Trip/day 1/a.txt", [1]);
        rig.LocalFile("Trip/day 2/b.txt", [2]);
        rig.LocalFile("Trip/notes.txt", [3]);
        Directory.CreateDirectory(Path.Combine(rig.Folder, "local", "Trip", "empty"));
        rig.Server.Folders.Add("/Trip");
        rig.Server.Put("/Trip/notes.txt", [9]);
        rig.Prompt.Answer = _ => new ConflictAnswer(ConflictChoice.Replace, true);
        var result = await rig.Transfers.UploadAsync([Path.Combine(rig.Folder, "local", "Trip")], "/");
        await Settled(rig);
        Assert.Equal(3, result!.Queued);
        Assert.Superset(new HashSet<string> { "/Trip/day 1", "/Trip/day 2", "/Trip/empty" }, rig.Server.Folders);
        Assert.Equal([3], rig.Server.Files["/Trip/notes.txt"].Bytes);
        Assert.Equal([2], rig.Server.Files["/Trip/day 2/b.txt"].Bytes);
        Assert.Single(rig.Prompt.Asked);
    }

    [Fact]
    public async Task Conflicts_are_asked_about_before_anything_is_sent()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Put("/one.txt", [9]);
        rig.Server.Put("/TWO.txt", [9]);
        rig.Server.Put("/three.txt", [9]);
        var files = new[] { "one.txt", "two.txt", "three.txt", "four.txt" }.Select(n => rig.LocalFile(n, [1])).ToList();
        rig.Prompt.Answer = q => q.Name == "one.txt" ? new(ConflictChoice.Skip, false) : new(ConflictChoice.KeepBoth, true);
        var result = await rig.Transfers.UploadAsync(files, "/");
        await Settled(rig);
        Assert.Equal((3, 1), (result!.Queued, result.Skipped));
        // "for all" spared the third question; the first said two more were coming.
        Assert.Equal([2, 1], rig.Prompt.Asked.Select(q => q.Remaining));
        Assert.Equal([9], rig.Server.Files["/one.txt"].Bytes);
        Assert.Equal([1], rig.Server.Files["/three (1).txt"].Bytes);

        rig.Prompt.Answer = _ => null;
        Assert.Null(await rig.Transfers.UploadAsync(files, "/"));
        Assert.Equal(3, rig.Transfers.Items.Count);
    }

    [Fact]
    public async Task A_file_over_the_servers_limit_is_refused_at_once()
    {
        using var rig = await new Rig().SignInAsync();
        var path = rig.LocalFile("huge.bin", []);
        using (var f = File.OpenWrite(path)) f.SetLength(101L << 20);
        var result = await rig.Transfers.UploadAsync([path], "/");
        Assert.Equal(0, result!.Queued);
        Assert.Contains("100 MB", result.Failed.Single().Message);
        Assert.Equal(0, rig.Server.Count("/api/uploads/init"));
    }

    [Fact]
    public async Task A_file_that_changes_while_it_is_sent_is_not_passed_off_as_whole()
    {
        using var rig = await new Rig().SignInAsync();
        var path = rig.LocalFile("a.bin", Rig.Noise(2_000_000));
        rig.Server.Fault = r => { if (r.Route == "/api/uploads/chunk") File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1)); return null; };
        await rig.Transfers.UploadAsync([path], "/");
        await Settled(rig);
        Assert.Contains("changed while", rig.Transfers.Items[0].Error);
        Assert.Empty(rig.Server.Files);
        rig.Server.Fault = null;
        rig.Transfers.RetryFailed();
        await Settled(rig);
        Assert.Equal(File.ReadAllBytes(path), rig.Server.Files["/a.bin"].Bytes);
    }

    [Fact]
    public async Task Uploads_wait_for_the_person_when_the_session_ends_and_go_on_afterwards()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.ChunkBytes = 100_000;
        var bytes = Rig.Noise(2_000_000);
        var chunks = 0;
        rig.Server.Fault = r => { if (r.Route == "/api/uploads/chunk" && ++chunks == 5) rig.Server.Sessions.Clear(); return null; };
        await rig.Transfers.UploadAsync([rig.LocalFile("a.bin", bytes)], "/");
        await Rig.Until(() => rig.Transfers.Items.Count == 1 && rig.Transfers.Items[0].State == TransferState.Held, "the hold");
        await rig.Auth.SignInAsync(rig.Settings.Current.ActiveProfile!, "editor-pass-1234");
        await Settled(rig);
        Assert.Equal(bytes, rig.Server.Files["/a.bin"].Bytes);
        Assert.InRange(rig.Server.Count("/api/uploads/chunk"), 20, 22);
    }

    [Fact]
    public async Task Downloads_to_disk_with_the_servers_date_and_a_free_name()
    {
        using var rig = await new Rig().SignInAsync("viewer");
        var bytes = Rig.Noise(700_000);
        rig.Server.Put("/Docs/report.pdf", bytes);
        var down = Path.Combine(rig.Folder, "down");
        var entries = await rig.Files.ListAsync("/Docs");
        await rig.Transfers.DownloadAsync(entries, down);
        await Settled(rig);
        await rig.Transfers.DownloadAsync(entries, down);
        await Settled(rig);
        Assert.Equal(["report (1).pdf", "report.pdf"], Directory.GetFiles(down).Select(Path.GetFileName).Order());
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(down, "report (1).pdf")));
        Assert.Equal(new DateTime(2026, 5, 1, 12, 0, 0), File.GetLastWriteTimeUtc(Path.Combine(down, "report.pdf")));
    }

    [Fact]
    public async Task An_interrupted_video_download_continues_with_ranges()
    {
        using var rig = await new Rig().SignInAsync();
        var bytes = Rig.Noise(20_000_000);
        rig.Server.Put("/film.mp4", bytes);
        rig.Server.After = (r, a) => r.Route == "/api/files/download" ? FakeCloudHub.CutShort(a, 3_000_000) : a;
        await rig.Transfers.DownloadAsync(await rig.Files.ListAsync("/"), rig.Folder);
        await Settled(rig);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(rig.Folder, "film.mp4")));
        Assert.Equal(1, rig.Server.Count("/api/files/download"));
        // 17 MB left, at most 8 MiB per answer.
        Assert.Equal([3_000_000, 11_388_608, 19_777_216], rig.Server.Log.Where(l => l.Route == "/api/files/stream").Select(l => (int)l.Headers.Range!.Ranges.Single().From!));
    }

    [Fact]
    public async Task An_interrupted_download_without_range_support_starts_again()
    {
        using var rig = await new Rig().SignInAsync();
        var bytes = Rig.Noise(900_000);
        rig.Server.Put("/setup.zip", bytes);
        var tries = 0;
        rig.Server.After = (r, a) => r.Route == "/api/files/download" && ++tries < 3 ? FakeCloudHub.CutShort(a, 500_000) : a;
        await rig.Transfers.DownloadAsync(await rig.Files.ListAsync("/"), rig.Folder);
        await Settled(rig);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(rig.Folder, "setup.zip")));
        Assert.Equal(3, tries);
    }

    [Fact]
    public async Task A_file_replaced_on_the_server_halfway_is_fetched_anew_and_not_spliced()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Put("/film.mp4", Rig.Noise(2_000_000));
        var next = Rig.Noise(2_500_000, 7);
        rig.Server.After = (r, a) =>
        {
            if (r.Route != "/api/files/download" || rig.Server.Files["/film.mp4"].Bytes.Length == next.Length) return a;
            var cut = FakeCloudHub.CutShort(a, 1_000_000);
            rig.Server.Files["/film.mp4"] = new(next, DateTimeOffset.UtcNow);
            return cut;
        };
        await rig.Transfers.DownloadAsync(await rig.Files.ListAsync("/"), rig.Folder);
        await Settled(rig);
        Assert.Equal(next, File.ReadAllBytes(Path.Combine(rig.Folder, "film.mp4")));
    }

    [Fact]
    public async Task A_folder_is_downloaded_with_its_structure_and_names_Windows_accepts()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Put("/Trip/a: b?.txt", [1]);
        rig.Server.Put("/Trip/deep/CON", [2]);
        rig.Server.Put("/Trip/deep/con", [3]);
        await rig.Transfers.DownloadAsync((await rig.Files.ListAsync("/")).Where(f => f.IsDirectory).ToList(), rig.Folder);
        await Settled(rig);
        Assert.True(File.Exists(Path.Combine(rig.Folder, "Trip", "a_ b_.txt")));
        // Two names that are one to Windows.
        Assert.Equal(2, Directory.GetFiles(Path.Combine(rig.Folder, "Trip", "deep")).Length);
        Assert.True(File.Exists(Path.Combine(rig.Folder, "Trip", "deep", "_CON")));
    }

    [Fact]
    public async Task Cancelling_a_download_leaves_nothing_behind()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Put("/a.bin", Rig.Noise(900_000));
        rig.Server.After = (r, a) => { if (r.Route != "/api/files/download") return a; rig.Transfers.CancelAll(); return a; };
        var down = Path.Combine(rig.Folder, "down");
        await rig.Transfers.DownloadAsync(await rig.Files.ListAsync("/"), down);
        await Settled(rig);
        await Rig.Until(() => !Directory.Exists(down) || Directory.GetFiles(down).Length == 0, "the clean-up");
    }

    [Fact]
    public async Task A_zip_is_streamed_to_disk()
    {
        using var rig = await new Rig().SignInAsync("viewer");
        rig.Server.Put("/a.txt", [1]);
        rig.Transfers.DownloadZip(await rig.Files.ListAsync("/"), Path.Combine(rig.Folder, "all.zip"));
        await Settled(rig);
        Assert.StartsWith("PK{\"files\":[\"/a.txt\"]}", File.ReadAllText(Path.Combine(rig.Folder, "all.zip")));
        Assert.True(rig.Transfers.Items[0].Size > 0);
    }

    [Theory]
    [InlineData(1 << 20, 1 << 20, 0.5, 2 << 20)]
    [InlineData(1 << 20, 1 << 20, 10, 1 << 19)]
    [InlineData(1 << 20, 1 << 20, 2, 1 << 20)]
    [InlineData(8 << 20, 8 << 20, 0.1, 8 << 20)]
    [InlineData(1 << 20, 5000, 0.01, 1 << 20)]
    public void Chunks_grow_and_shrink_with_the_speed(int current, int sent, double seconds, int next) =>
        Assert.Equal(next, UploadService.NextChunk(current, sent, TimeSpan.FromSeconds(seconds), 8 << 20));

    [Fact]
    public async Task A_file_read_straight_from_the_server_survives_a_lost_connection_and_a_step_back()
    {
        using var rig = await new Rig().SignInAsync();
        var bytes = Rig.Noise(700_000);
        rig.Server.Put("/archive.zip", bytes);
        var cuts = 0;
        rig.Server.After = (r, a) => r.Route == "/api/files/download" && cuts++ == 0 ? FakeCloudHub.CutShort(a, 300_000) : a;
        using var reader = new DownloadReader(rig.Api, (await rig.Files.ListAsync("/")).Single());
        var got = new byte[bytes.Length];
        for (var at = 0; at < got.Length;) at += await reader.ReadAsync(at, got.AsMemory(at, Math.Min(50_000, got.Length - at)));
        Assert.Equal(bytes, got);
        Assert.Equal(2, rig.Server.Count("/api/files/download"));
        Assert.Equal(0, await reader.ReadAsync(got.Length, new byte[10]));

        var again = new byte[100];
        var n = await reader.ReadAsync(1000, again);
        Assert.Equal(bytes[1000..(1000 + n)], again[..n]);
    }
}
