using System.Text;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;

namespace CloudHub.Core.Tests;

public class FileTests
{
    [Fact]
    public async Task Lists_and_reads_every_field()
    {
        using var rig = await new Rig().SignInAsync("viewer");
        rig.Server.Put("/Foto's & ïé/zomer 1.jpg", new byte[1234]);
        var folder = Assert.Single(await rig.Files.ListAsync("/"));
        Assert.True(folder.IsDirectory);
        var file = Assert.Single(await rig.Files.ListAsync(folder.Path));
        Assert.Equal(("zomer 1.jpg", 1234, FileKind.Image, folder.Path), (file.Name, file.Size, file.Kind, file.ParentPath));
        Assert.Equal(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero), file.Modified);
    }

    [Fact]
    public async Task A_viewer_is_refused_by_the_server_and_told_so()
    {
        using var rig = await new Rig().SignInAsync("viewer");
        var e = await Assert.ThrowsAsync<ApiException>(() => rig.Files.CreateFolderAsync("/x"));
        Assert.True(e.IsForbidden);
        Assert.Equal("Editor role required", e.Message);
        Assert.Equal(1, rig.Server.Count("/api/files/mkdir"));
    }

    [Fact]
    public async Task Renaming_reports_the_name_the_server_chose()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Put("/a.txt", [1]);
        rig.Server.Put("/b.txt", [2]);
        Assert.Equal("/b (1).txt", await rig.Files.RenameAsync("/a.txt", "b.txt"));
    }

    [Fact]
    public async Task Moving_many_goes_in_batches_and_names_what_failed()
    {
        using var rig = await new Rig().SignInAsync();
        for (var i = 0; i < 60; i++) rig.Server.Put($"/f{i}", [1]);
        rig.Server.Folders.Add("/to");
        var changed = new List<string>();
        rig.Files.FolderChanged += changed.Add;
        var result = await rig.Files.MoveAsync([.. Enumerable.Range(0, 61).Select(i => $"/f{i}")], "/to");
        Assert.Equal((60, "/f60"), (result.Done, result.Failed.Single().Path));
        Assert.Equal(3, rig.Server.Count("/api/files/move"));
        Assert.Equal(["/to", "/"], changed);
    }

    [Fact]
    public async Task Deleting_what_is_gone_already_counts_as_done()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Put("/a", [1]);
        var result = await rig.Files.DeleteAsync(["/a", "/b"]);
        Assert.Equal((2, true), (result.Done, result.Ok));
    }

    [Fact]
    public async Task Server_faults_name_the_problem()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Fault = _ => new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway) { Content = new StringContent("<html>nginx</html>") };
        var e = await Assert.ThrowsAsync<ApiException>(() => rig.Files.ListAsync("/"));
        Assert.True(e.IsTransient);
        Assert.Contains("server had a problem", e.Message);
        rig.Server.Fault = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused");
        var c = await Assert.ThrowsAsync<ConnectionException>(() => rig.Files.ListAsync("/"));
        Assert.Equal(ConnectionProblem.Unreachable, c.Problem);
    }

    [Fact]
    public async Task An_editor_sees_the_links_made_here_and_they_are_kept_encrypted()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Put("/secret.pdf", [1]);
        SharingService Service() => new(rig.Api, rig.Auth, rig.Paths, new ReversingProtector());
        var link = await Service().CreateAsync("/secret.pdf", TimeSpan.FromDays(7));
        Assert.Contains("\"expiresInHours\":168", rig.Server.Log.Last().Body);
        Assert.Equal("/secret.pdf", (await Service().ListAsync()).Single().FilePath);
        Assert.Equal(0, rig.Server.Count("/api/shares/list"));
        Assert.DoesNotContain("secret", File.ReadAllText(rig.Paths.Links));
        await Service().RevokeAsync(link);
        Assert.Empty(await Service().ListAsync());
    }

    [Fact]
    public async Task Favorites_are_known_after_reading_them_once()
    {
        using var rig = await new Rig().SignInAsync("viewer");
        rig.Server.Put("/a.txt", [1]);
        var favorites = new FavoritesService(rig.Api, rig.Auth);
        await favorites.EnsureLoadedAsync();
        await favorites.EnsureLoadedAsync();
        Assert.Equal(1, rig.Server.Count("/api/favorites"));
        await favorites.SetAsync("/a.txt", true);
        Assert.True(favorites.IsFavorite("/a.txt"));
        Assert.Contains("/a.txt", rig.Server.Favorites);
        await favorites.SetAsync("/a.txt", false);
        Assert.False(favorites.IsFavorite("/a.txt"));
    }

    [Fact]
    public async Task Recent_files_are_kept_per_server()
    {
        using var rig = await new Rig().SignInAsync();
        var recent = new RecentService(rig.Paths, rig.Auth);
        recent.Add(new FileEntry { Path = "/a", Name = "a" });
        recent.Add(new FileEntry { Path = "/b/c", Name = "c" });
        recent.Add(new FileEntry { Path = "/a", Name = "a" });
        Assert.Equal(["/a", "/b/c"], new RecentService(rig.Paths, rig.Auth).List().Select(r => r.Path));
        recent.Remove("/b");
        Assert.Single(recent.List());
        await rig.Auth.SignInAsync(rig.Profile("viewer"), "viewer-pass-1234");
        Assert.Empty(recent.List());
    }

    [Fact]
    public async Task A_big_file_is_read_in_pieces_and_never_whole()
    {
        using var rig = await new Rig().SignInAsync();
        var bytes = Rig.Noise(40_000_000);
        rig.Server.Put("/film.mp4", bytes);
        var entry = (await rig.Files.ListAsync("/")).Single();
        using var file = new PreviewService(rig.Api, rig.Paths).Open(entry);
        var buffer = new byte[100_000];
        // The way a player starts: the head, the index at the end, and back.
        foreach (var at in new long[] { 0, 39_950_000, 50, 20_000_000 })
        {
            var n = await file.ReadAsync(at, buffer);
            Assert.True(n > 0);
            Assert.Equal(bytes.AsSpan((int)at, n).ToArray(), buffer[..n]);
        }
        Assert.InRange(file.Requests, 3, 8);
        Assert.Equal(0, await file.ReadAsync(bytes.Length, buffer));
        Assert.All(rig.Server.Log.Where(l => l.Route == "/api/files/stream"), l => Assert.NotNull(l.Headers.Range!.Ranges.Single().To));
    }

    [Fact]
    public async Task Reading_goes_on_after_an_interruption()
    {
        using var rig = await new Rig().SignInAsync();
        var bytes = Rig.Noise(900_000);
        rig.Server.Put("/song.mp3", bytes);
        var cuts = 0;
        rig.Server.After = (r, a) => r.Route == "/api/files/stream" && cuts++ == 0 ? FakeCloudHub.CutShort(a, 300_000) : a;
        using var file = new PreviewService(rig.Api, rig.Paths).Open((await rig.Files.ListAsync("/")).Single());
        var buffer = new byte[900_000];
        Assert.Equal(900_000, await file.ReadAsync(0, buffer));
        Assert.Equal(bytes, buffer);
    }

    [Fact]
    public async Task Text_is_read_up_to_a_limit()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Put("/log.txt", Encoding.UTF8.GetBytes(new string('é', 400_000)));
        var preview = await new PreviewService(rig.Api, rig.Paths).TextAsync((await rig.Files.ListAsync("/")).Single());
        Assert.True(preview.Truncated);
        Assert.Equal(new string('é', PreviewService.TextLimit / 2), preview.Text);
    }

    [Fact]
    public void Text_is_decoded_as_what_it_is()
    {
        Assert.Equal("é", PreviewService.Decode([0xC3, 0xA9]));
        Assert.Equal("é", PreviewService.Decode([0xE9]));
        Assert.Equal("é", PreviewService.Decode([0xFF, 0xFE, 0xE9, 0x00]));
        Assert.Equal("a", PreviewService.Decode([(byte)'a', 0xE2, 0x82], cut: true));
        Assert.Equal("a€", PreviewService.Decode("a€"u8));
        Assert.Equal("", PreviewService.Decode([]));
    }

    [Fact]
    public async Task Thumbnails_are_fetched_once_and_only_where_there_are_any()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Fault = r => r.Route == "/api/thumbnail" ? new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3]) } : null;
        var previews = new PreviewService(rig.Api, rig.Paths);
        var photo = new FileEntry { Path = "/a.jpg", Name = "a.jpg", Size = 5 };
        var files = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => previews.ThumbnailAsync(photo)));
        Assert.True(File.Exists(files.Distinct().Single()));
        Assert.Equal(1, rig.Server.Count("/api/thumbnail"));
        Assert.Null(await previews.ThumbnailAsync(new FileEntry { Path = "/a.mp4", Name = "a.mp4" }));
        await previews.ThumbnailAsync(photo with { Modified = DateTimeOffset.UtcNow });
        Assert.Equal(2, rig.Server.Count("/api/thumbnail"));
        previews.ClearCache();
        Assert.Equal(0, previews.CacheSize());
    }

    [Fact]
    public void Subtitles_are_read_and_found_by_time()
    {
        var cues = WebVtt.Parse("WEBVTT\n\nNOTE x\n\n1\n00:00:01.000 --> 00:00:04.000 align:start\n<i>Hello</i> &amp; welcome\nto this\n\n00:02.500 --> 00:03.000\nSecond voice\n\n01:00:00,000 --> 01:00:01,000\nLate\n");
        Assert.Equal(3, cues.Count);
        Assert.Equal("Hello & welcome\nto this", WebVtt.TextAt(cues, TimeSpan.FromSeconds(2)));
        Assert.Equal("Hello & welcome\nto this\nSecond voice", WebVtt.TextAt(cues, TimeSpan.FromSeconds(2.7)));
        Assert.Equal("", WebVtt.TextAt(cues, TimeSpan.FromSeconds(5)));
        Assert.Equal("Late", WebVtt.TextAt(cues, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Names_are_ordered_as_people_count()
    {
        string[] names = ["file 10.txt", "File 2.txt", "file.txt", "file 1.txt", "file 02.txt", "a.b.c", "README"];
        Assert.Equal(["a.b.c", "file.txt", "file 1.txt", "File 2.txt", "file 02.txt", "file 10.txt", "README"], names.Order(NaturalComparer.Instance));
    }

    [Theory]
    [InlineData("ok.txt", true)]
    [InlineData("a/b", false)]
    [InlineData("..", false)]
    [InlineData("name.", false)]
    [InlineData("what?", false)]
    [InlineData("  ", false)]
    public void Names_are_checked_before_they_are_sent(string name, bool ok) => Assert.Equal(ok, VirtualPath.ProblemWithName(name) is null);

    [Fact]
    public void Sizes_and_times_read_well()
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Equal(["1 byte", "1023 bytes", "1 KB", "1.5 MB", "12.3 GB", "120 GB"], new long[] { 1, 1023, 1024, 1572864, 13207024435, 128849018880 }.Select(Format.Bytes));
        Assert.Equal("3 minutes left", Format.Remaining(TimeSpan.FromSeconds(170)));
        Assert.Equal("1:02:03", Format.Clock(new TimeSpan(1, 2, 3)));
    }

    [Fact]
    public void Php_sends_an_empty_map_as_a_list()
    {
        var usage = System.Text.Json.JsonSerializer.Deserialize<StorageUsage>("""{"bytes":1,"byType":[]}""", CloudHubJson.Options)!;
        Assert.Empty(usage.ByType);
        usage = System.Text.Json.JsonSerializer.Deserialize<StorageUsage>("""{"byType":{"video":5}}""", CloudHubJson.Options)!;
        Assert.Equal(5, usage.ByType["video"]);
    }

    [Fact]
    public void Unreadable_settings_do_not_stop_the_app_and_are_kept()
    {
        using var rig = new Rig();
        Directory.CreateDirectory(rig.Paths.DataFolder);
        File.WriteAllText(rig.Paths.Settings, "{ broken");
        Assert.Empty(new SettingsService(rig.Paths).Current.Profiles);
        Assert.Equal("{ broken", File.ReadAllText(rig.Paths.Settings + ".unreadable"));
    }
}
