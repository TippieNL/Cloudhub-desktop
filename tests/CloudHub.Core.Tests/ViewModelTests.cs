using CloudHub.Core.Abstractions;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using CloudHub.Core.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace CloudHub.Core.Tests;

/// <summary>The whole app but its windows: every view model, wired as the app wires them, with somebody pressing buttons.</summary>
public sealed class Person : IDialogs, IAdminDialogs, IFilePickers, IDesktop, INavigator, INotices, IDisposable
{
    public readonly Rig Rig = new();
    public readonly ServiceProvider Services;
    public readonly List<string> Notices = [], Confirmed = [], Opened = [];
    public readonly List<ItemFailure> Failures = [];
    public (string? Action, Func<Task>? Run) LastNotice;
    public bool Agrees = true;
    public string? Types, Picks, Clip;
    public Func<string, string?>? Checked;
    public IReadOnlyList<string> ClipFiles = [], PickedFiles = [];
    public PageKey? Page;
    public (string Path, string? Select)? Folder;
    public FileEntry? Viewed;

    public Person()
    {
        Services = new ServiceCollection().AddCloudHubCore()
            .AddSingleton<IApiService>(_ => new ApiService(Rig.Server.Handler))
            .AddSingleton(Rig.Paths).AddSingleton<ICredentialStore>(Rig.Credentials).AddSingleton<ISecretProtector, ReversingProtector>()
            .AddSingleton<IConnectivity>(Rig.Connectivity).AddSingleton<IUiDispatcher, TestDispatcher>().AddSingleton<IConflictPrompt>(Rig.Prompt)
            .AddSingleton<IDialogs>(this).AddSingleton<IAdminDialogs>(this).AddSingleton<IFilePickers>(this).AddSingleton<IDesktop>(this).AddSingleton<INavigator>(this).AddSingleton<INotices>(this)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();
    public BrowserViewModel Browser => Get<BrowserViewModel>();

    public async Task<Person> EnterAsync(string user = "editor")
    {
        var shell = Get<ShellViewModel>();
        await shell.StartAsync();
        Assert.True(shell.IsSignIn);
        var form = Get<SignInViewModel>();
        (form.Address, form.Username, form.Password) = ("192.168.1.20:8000", user, Rig.Server.Users[user].Password);
        await form.SignInCommand.ExecuteAsync(null);
        await Rig.Until(() => shell.IsReady && !Browser.IsLoading, "the browser");
        return this;
    }

    public void Select(params string[] names) => Browser.Selection = [.. Browser.Items.Where(r => names.Contains(r.Name))];
    public string[] Names => [.. Browser.Items.Select(r => r.Name)];
    public Task Shows(params string[] names) => Rig.Until(() => Names.SequenceEqual(names), $"[{string.Join(", ", names)}], still [{string.Join(", ", Names)}]", 5);

    public Task<bool> ConfirmAsync(string title, string text, string action, bool destructive) { Confirmed.Add(title); return Task.FromResult(Agrees); }
    public Task<string?> AskTextAsync(string title, string label, string initial, string action, Func<string, string?> problem, bool selectStem)
    {
        Checked = problem;
        return Task.FromResult(Types is { } t && problem(t) is null ? t : null);
    }
    public Task<string?> AskPasswordAsync(string title, string text, string action) => Task.FromResult(Types);
    public Task ShowFailuresAsync(string title, IReadOnlyList<ItemFailure> failures) { Failures.AddRange(failures); return Task.CompletedTask; }
    public Task<string?> ChooseFolderAsync(string title, string action, string start, IReadOnlyList<string> notThese) => Task.FromResult(Picks);
    public Task ShareAsync(FileEntry entry) => Task.CompletedTask;
    public Task ShowVersionsAsync(FileEntry entry) => Task.CompletedTask;
    public Task<NewAccountViewModel?> AskNewAccountAsync() => Task.FromResult<NewAccountViewModel?>(null);
    public Task<string?> AskNewPasswordAsync(string username) => Task.FromResult(Types);
    public Task<string?> AskRoleAsync(string username, string current) => Task.FromResult(Types);
    public Task<IReadOnlyList<string>> PickFilesAsync() => Task.FromResult(PickedFiles);
    public Task<string?> PickFolderAsync() => Task.FromResult(Picks);
    public Task<string?> PickSaveAsync(string suggestedName) => Task.FromResult(Picks is null ? null : Path.Combine(Picks, suggestedName))!;
    public string DownloadsFolder => Path.Combine(Rig.Folder, "Downloads");
    public bool SetClipboardText(string text) { Clip = text; return true; }
    public Task<IReadOnlyList<string>> ClipboardFilesAsync() => Task.FromResult(ClipFiles);
    public void Open(string path) => Opened.Add(path);
    public void ShowInExplorer(string path) => Opened.Add(path);
    public bool StartsWithWindows { get; set; }
    public void Go(PageKey page) => Page = page;
    public void ShowFolder(string path, string? select = null) { Folder = (path, select); _ = Browser.GoAsync(path, select); }
    public void View(IReadOnlyList<FileEntry> files, FileEntry current) { Viewed = current; Get<ViewerViewModel>().Start(files, current); }
    public void Show(string message, NoticeKind kind, string? action, Func<Task>? run) { Notices.Add(message); LastNotice = (action, run); }
    public void Dispose() { Services.Dispose(); Rig.Dispose(); }
}

public class ViewModelTests
{
    private static Person New(params string[] files)
    {
        var p = new Person();
        foreach (var f in files) p.Rig.Server.Put(f, [1, 2, 3]);
        return p;
    }

    [Theory]
    [InlineData("v1.2", "v1.2.zip")]
    [InlineData("notes.txt", "notes.zip")]
    public async Task A_ZIP_is_named_after_what_is_in_it(string name, string expected)
    {
        using var p = await New("/v1.2/readme.txt", "/notes.txt").EnterAsync();
        await p.Shows("v1.2", "notes.txt");
        p.Picks = p.Rig.Folder;
        p.Select(name);
        await p.Browser.DownloadZipCommand.ExecuteAsync(null);
        await Rig.Until(() => File.Exists(Path.Combine(p.Rig.Folder, expected)), expected);
    }

    [Fact]
    public async Task Navigation_goes_forth_and_back_and_marks_where_it_came_from()
    {
        using var p = await New("/A/B/x.txt", "/A/y.txt", "/z.txt").EnterAsync();
        var b = p.Browser;
        await p.Shows("A", "z.txt");
        await b.OpenRowAsync(b.Items[0]);
        await p.Shows("B", "y.txt");
        await b.GoAsync("/A/B");
        Assert.Equal(["Files", "A", "B"], b.Crumbs.Select(c => c.Name));
        string? revealed = null;
        b.Reveal += r => revealed = r.Name;
        await b.BackCommand.ExecuteAsync(null);
        await p.Shows("B", "y.txt");
        Assert.Equal("B", revealed);
        await b.UpCommand.ExecuteAsync(null);
        Assert.Equal(("/", "A"), (b.Path, revealed));
        await b.BackCommand.ExecuteAsync(null);
        await b.ForwardCommand.ExecuteAsync(null);
        Assert.Equal("/", b.Path);
        Assert.False(b.CanGoForward);
        // Going somewhere else drops what was ahead.
        await b.BackCommand.ExecuteAsync(null);
        await b.GoAsync("/A/B");
        Assert.False(b.CanGoForward);
        Assert.Equal("/A/B", p.Get<ISettingsService>().Current.ActiveProfile!.LastFolder);
    }

    [Fact]
    public async Task Sorting_and_filtering_keep_folders_first()
    {
        using var p = New("/b 10.jpg", "/b 2.jpg", "/a.txt", "/F/x");
        p.Rig.Server.Put("/huge.mp4", new byte[500], DateTimeOffset.UtcNow);
        await p.EnterAsync();
        await p.Shows("F", "a.txt", "b 2.jpg", "b 10.jpg", "huge.mp4");
        p.Browser.SortByCommand.Execute(SortKey.Name);
        await p.Shows("F", "huge.mp4", "b 10.jpg", "b 2.jpg", "a.txt");
        p.Browser.SortByCommand.Execute(SortKey.Size);
        await p.Shows("F", "a.txt", "b 2.jpg", "b 10.jpg", "huge.mp4");
        p.Browser.Filter = KindFilter.Images;
        await p.Shows("b 2.jpg", "b 10.jpg");
        p.Browser.Filter = KindFilter.Audio;
        Assert.True(p.Browser.IsEmpty);
        Assert.Equal("Nothing of this kind", p.Browser.EmptyTitle);
        Assert.Equal(SortKey.Size, new SettingsService(p.Rig.Paths).Current.Sort);
    }

    [Fact]
    public async Task Searching_waits_for_the_typing_to_stop_and_leaves_on_an_empty_box()
    {
        using var p = await New("/A/note one.txt", "/note two.txt", "/x.txt").EnterAsync();
        p.Browser.Query = "n";
        p.Browser.Query = "no";
        p.Browser.Query = "note";
        await p.Shows("note one.txt", "note two.txt");
        Assert.Equal(1, p.Rig.Server.Count("/api/files/search"));
        Assert.True(p.Browser.IsSearching);
        Assert.False(p.Browser.CanAdd);
        Assert.Equal(["/A", "/"], p.Browser.Items.Select(r => r.Place));
        p.Browser.Query = "";
        await p.Shows("A", "note two.txt", "x.txt");
        Assert.False(p.Browser.IsSearching);
        Assert.All(p.Browser.Items, r => Assert.Equal("", r.Place));
    }

    [Fact]
    public async Task A_click_on_the_searched_folder_leaves_the_results()
    {
        using var p = await New("/A/note one.txt", "/x.txt").EnterAsync();
        p.Browser.Query = "note";
        await p.Shows("note one.txt");
        Assert.Equal(["Files", "Search results"], p.Browser.Crumbs.Select(c => c.Name));
        await p.Browser.GoAsync(p.Browser.Crumbs[0].Path);
        await p.Shows("A", "x.txt");
        Assert.Equal("", p.Browser.Query);
        Assert.Equal(["Files"], p.Browser.Crumbs.Select(c => c.Name));
    }

    [Fact]
    public async Task A_new_folder_appears_and_a_taken_name_is_refused_in_the_dialog()
    {
        using var p = await New("/A/x").EnterAsync();
        p.Types = "Fresh";
        await p.Browser.NewFolderCommand.ExecuteAsync(null);
        await p.Shows("A", "Fresh");
        Assert.Equal("That name is taken.", p.Checked!("a"));
        Assert.NotNull(p.Checked("a/b"));
    }

    [Fact]
    public async Task Renaming_says_so_when_the_server_chose_another_name()
    {
        using var p = await New("/a.txt", "/b.txt").EnterAsync();
        p.Select("a.txt");
        p.Types = "b.txt";
        await p.Browser.RenameCommand.ExecuteAsync(null);
        await p.Shows("b.txt", "b (1).txt");
        Assert.Contains("b (1).txt", p.Notices.Single());
    }

    [Fact]
    public async Task Deleting_asks_first_and_offers_to_undo()
    {
        using var p = await New("/a.txt", "/b.txt").EnterAsync();
        p.Select("a.txt", "b.txt");
        p.Agrees = false;
        await p.Browser.DeleteCommand.ExecuteAsync(null);
        Assert.Equal(2, p.Rig.Server.Files.Count);
        p.Agrees = true;
        await p.Browser.DeleteCommand.ExecuteAsync(null);
        await p.Shows();
        Assert.Equal("Undo", p.LastNotice.Action);
        p.Rig.Server.Fault = r => r.Route == "/api/trash/restore" ? FakeCloudHub.Json(new { success = true, path = "/a.txt" }) : null;
        await p.LastNotice.Run!();
        Assert.Equal(2, p.Rig.Server.Count("/api/trash/restore"));
    }

    [Fact]
    public async Task Cut_and_paste_moves_and_copy_and_paste_copies()
    {
        using var p = await New("/a.txt", "/b.txt", "/F/x.txt").EnterAsync();
        p.Select("a.txt");
        p.Browser.CutCommand.Execute(null);
        Assert.True(p.Browser.Items.Single(r => r.Name == "a.txt").IsCut);
        await p.Browser.GoAsync("/F");
        await p.Browser.PasteCommand.ExecuteAsync(null);
        await p.Shows("a.txt", "x.txt");
        Assert.DoesNotContain("/a.txt", p.Rig.Server.Files.Keys);
        // A second paste has nothing left to move.
        await p.Browser.PasteCommand.ExecuteAsync(null);
        Assert.Equal(1, p.Rig.Server.Count("/api/files/move"));

        p.Select("x.txt");
        p.Browser.CopyCommand.Execute(null);
        await p.Browser.PasteCommand.ExecuteAsync(null);
        await p.Shows("a.txt", "x.txt", "x (1).txt");
    }

    [Fact]
    public async Task Pasting_files_from_Explorer_uploads_them()
    {
        using var p = await New().EnterAsync();
        p.ClipFiles = [p.Rig.LocalFile("from pc.txt", [7])];
        await p.Browser.PasteCommand.ExecuteAsync(null);
        await p.Shows("from pc.txt");
        Assert.Equal([7], p.Rig.Server.Files["/from pc.txt"].Bytes);
    }

    [Fact]
    public async Task A_folder_cannot_be_dropped_into_itself_and_staying_put_does_nothing()
    {
        using var p = await New("/F/G/x").EnterAsync();
        await p.Browser.DropRowsAsync(["/F"], "/F/G", copy: false);
        Assert.Contains("can't go into itself", p.Notices.Single());
        await p.Browser.DropRowsAsync(["/F"], "/", copy: false);
        Assert.Equal(0, p.Rig.Server.Count("/api/files/move"));
    }

    [Fact]
    public async Task A_viewer_sees_no_way_to_change_anything()
    {
        using var p = await New("/a.txt").EnterAsync("viewer");
        p.Select("a.txt");
        var b = p.Browser;
        Assert.All(new[] { b.RenameCommand.CanExecute(null), b.DeleteCommand.CanExecute(null), b.CutCommand.CanExecute(null), b.PasteCommand.CanExecute(null), b.UploadFilesCommand.CanExecute(null), b.ShareCommand.CanExecute(null) }, Assert.False);
        Assert.True(b.DownloadCommand.CanExecute(null));
        Assert.True(b.ToggleFavoriteCommand.CanExecute(null));
        Assert.False(p.Get<ShellViewModel>().IsAdmin);
    }

    [Fact]
    public async Task A_refusal_from_the_server_is_shown_and_not_swallowed()
    {
        using var p = await New("/a.txt").EnterAsync();
        p.Rig.Server.Users["editor"] = ("editor-pass-1234", "viewer", null);
        p.Select("a.txt");
        p.Types = "c.txt";
        await p.Browser.RenameCommand.ExecuteAsync(null);
        Assert.Equal("Editor role required", p.Notices.Single());
    }

    [Fact]
    public async Task A_folder_that_vanished_leads_back_to_its_parent()
    {
        using var p = await New("/A/B/x").EnterAsync();
        await p.Browser.GoAsync("/A/B");
        await p.Browser.GoAsync("/");
        p.Rig.Server.Folders.Remove("/A/B");
        p.Rig.Server.Files.Clear();
        await p.Browser.GoAsync("/A/B");
        await Rig.Until(() => p.Browser.Path == "/A" && !p.Browser.IsLoading);
        Assert.Contains("no longer exists", p.Notices.Single());
    }

    [Fact]
    public async Task An_unreachable_server_shows_an_error_with_a_way_to_try_again()
    {
        using var p = await New("/A/x").EnterAsync();
        p.Rig.Server.Fault = _ => throw new HttpRequestException("away");
        await p.Browser.GoAsync("/A");
        Assert.True(p.Browser.HasError);
        Assert.False(p.Browser.ShowContent);
        Assert.False(p.Get<ShellViewModel>().IsConnected);
        p.Rig.Server.Fault = null;
        await p.Browser.RefreshCommand.ExecuteAsync(null);
        await p.Shows("x");
        Assert.True(p.Browser.ShowContent);
        Assert.True(p.Get<ShellViewModel>().IsConnected);
    }

    [Fact]
    public async Task A_session_that_ends_asks_to_sign_in_and_returns_to_the_same_folder()
    {
        using var p = await New("/A/x").EnterAsync();
        await p.Browser.GoAsync("/A");
        var shell = p.Get<ShellViewModel>();
        var profile = shell.Profile!;
        p.Rig.Credentials.All.Clear();
        p.Rig.Server.Expire();
        await p.Browser.RefreshCommand.ExecuteAsync(null);
        await Rig.Until(() => shell.IsSignIn);
        var form = p.Get<SignInViewModel>();
        Assert.Equal(("editor", true), (form.Username, form.HasError));
        form.Password = "editor-pass-1234";
        await form.SignInCommand.ExecuteAsync(null);
        await Rig.Until(() => shell.IsReady);
        Assert.Equal("/A", p.Browser.Path);
        Assert.Equal(profile.Id, shell.Profile!.Id);
        await p.Shows("x");
    }

    [Fact]
    public async Task Signing_in_with_a_code_goes_through_the_second_step()
    {
        using var p = New();
        var form = p.Get<SignInViewModel>();
        var shell = p.Get<ShellViewModel>();
        await shell.StartAsync();
        (form.Address, form.Username, form.Password) = ("192.168.1.20:8000", "phone", "phone-pass-1234");
        await form.SignInCommand.ExecuteAsync(null);
        Assert.True(form.NeedsCode);
        Assert.Equal("", form.Password);
        Assert.Contains("78", form.CodeText);
        await form.SendCodeCommand.ExecuteAsync(null);
        Assert.False(form.SendCodeCommand.CanExecute(null));
        form.Code = "999999";
        await form.VerifyCommand.ExecuteAsync(null);
        Assert.Contains("4 attempts left", form.Error);
        form.Code = "123456";
        await form.VerifyCommand.ExecuteAsync(null);
        await Rig.Until(() => shell.IsReady);
    }

    [Fact]
    public async Task Opening_files_does_what_fits_their_kind()
    {
        using var p = await New("/a.jpg", "/b.txt", "/c.docx", "/d.exe").EnterAsync();
        FileRow Row(string name) => p.Browser.Items.Single(r => r.Name == name);
        await p.Browser.OpenRowAsync(Row("a.jpg"));
        var viewer = p.Get<ViewerViewModel>();
        Assert.Equal(("a.jpg", "1 of 2"), (viewer.Title, viewer.Place));
        viewer.NextCommand.Execute(null);
        await viewer.LoadTextAsync();
        Assert.Equal(("b.txt", "\u0001\u0002\u0003"), (viewer.Title, viewer.Text));
        Assert.False(viewer.NextCommand.CanExecute(null));
        Assert.Equal(["/b.txt", "/a.jpg"], p.Get<IRecentService>().List().Select(r => r.Path));

        await p.Browser.OpenRowAsync(Row("c.docx"));
        await Rig.Until(() => p.Opened.Count == 1, "the document to open");
        Assert.EndsWith("c.docx", p.Opened[0]);
        // A program is saved, never started.
        await p.Browser.OpenRowAsync(Row("d.exe"));
        await Rig.Until(() => File.Exists(Path.Combine(p.DownloadsFolder, "d.exe")));
        await Task.Delay(100);
        Assert.Single(p.Opened);
    }

    [Fact]
    public async Task A_film_whose_subtitles_fail_says_so()
    {
        using var p = await New("/a.mp4").EnterAsync();
        await p.Browser.OpenRowAsync(p.Browser.Items.Single());
        p.Rig.Server.Fault = r => r.Route == "/api/files/subtitles" ? throw new HttpRequestException("away") : null;
        var viewer = p.Get<ViewerViewModel>();
        await viewer.LoadSubtitlesAsync();
        Assert.Single(p.Notices);
        Assert.False(viewer.HasSubtitles || viewer.HasError);
    }

    [Fact]
    public async Task Storage_that_cannot_be_read_is_not_shown_as_it_was()
    {
        using var p = New("/a.txt");
        var away = false;
        p.Rig.Server.Fault = r => r.Route != "/api/storage/me" ? null : away ? throw new HttpRequestException("away") : FakeCloudHub.Json(new { usedBytes = 50, quotaBytes = 100 });
        await p.EnterAsync();
        var shell = p.Get<ShellViewModel>();
        await Rig.Until(() => shell.StorageText.StartsWith("50 bytes of 100"), "the storage");
        away = true;
        // Read again after every upload.
        await p.Get<ITransferManager>().UploadAsync([p.Rig.LocalFile("b.txt", [1])], "/");
        await Rig.Until(() => shell.StorageText == "Storage unknown", "the change");
    }

    [Fact]
    public async Task Favorites_show_in_the_folder_and_on_their_page()
    {
        using var p = await New("/a.txt", "/b.txt").EnterAsync();
        p.Select("a.txt");
        await p.Browser.ToggleFavoriteCommand.ExecuteAsync(null);
        Assert.True(p.Browser.Items[0].IsFavorite);
        Assert.Equal("Remove from favorites", p.Browser.FavoriteText);
        var page = p.Get<FavoritesViewModel>();
        await page.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("a.txt", page.Items.Single().Name);
        await page.ToggleFavoriteCommand.ExecuteAsync(page.Items[0]);
        await Rig.Until(() => page.IsEmpty);
        Assert.False(p.Browser.Items[0].IsFavorite);
    }

    [Fact]
    public async Task Thousands_of_files_are_ordered_quickly_and_announced_once()
    {
        using var p = New();
        for (var i = 0; i < 10_000; i++) p.Rig.Server.Files[$"/file {i}.jpg"] = new([], DateTimeOffset.UnixEpoch);
        await p.EnterAsync();
        var announced = 0;
        p.Browser.Items.CollectionChanged += (_, _) => announced++;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        p.Browser.SortByCommand.Execute(SortKey.Name);
        Assert.Equal("file 9999.jpg", p.Browser.Items[0].Name);
        Assert.Equal(1, announced);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 1000);
        // One more file is one more row, not a new list.
        p.Rig.Server.Put("/file 10000.jpg", []);
        await p.Browser.LoadAsync(quiet: true);
        Assert.Equal((2, 10_001), (announced, p.Browser.Items.Count));
        Assert.Equal(0, p.Rig.Server.Count("/api/thumbnail"));
    }

    [Fact]
    public void Playback_continues_where_it_makes_sense()
    {
        using var rig = new Rig();
        var positions = new PlaybackPositions(rig.Paths);
        var hour = TimeSpan.FromHours(1);
        positions.Keep("p", "/f.mp4", TimeSpan.FromMinutes(20), hour);
        Assert.Equal(TimeSpan.FromMinutes(20), new PlaybackPositions(rig.Paths).Find("p", "/f.mp4"));
        Assert.Null(positions.Find("q", "/f.mp4"));
        positions.Keep("p", "/f.mp4", hour - TimeSpan.FromSeconds(5), hour);
        Assert.Null(positions.Find("p", "/f.mp4"));
        positions.Keep("p", "/f.mp4", TimeSpan.FromSeconds(3), hour);
        Assert.Null(positions.Find("p", "/f.mp4"));
    }
}
