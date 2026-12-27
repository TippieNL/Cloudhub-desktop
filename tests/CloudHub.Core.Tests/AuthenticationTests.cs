using System.Net;
using CloudHub.Core.Services;

namespace CloudHub.Core.Tests;

public class AuthenticationTests
{
    [Fact]
    public async Task Signs_in_and_sends_the_session_cookie_from_then_on()
    {
        using var rig = await new Rig().SignInAsync();
        await rig.Files.ListAsync("/");
        Assert.Equal(SignInState.SignedIn, rig.Auth.State);
        Assert.Equal("editor", rig.Auth.User!.Username);
        Assert.True(rig.Server.Log.Last().HadSession);
        Assert.Single(rig.Server.Sessions, s => s.Value.User == "editor");
    }

    [Fact]
    public async Task A_wrong_password_shows_the_servers_words_and_saves_nothing()
    {
        using var rig = new Rig();
        var e = await Assert.ThrowsAsync<ApiException>(() => rig.Auth.SignInAsync(rig.Profile(remember: true), "nope"));
        Assert.Equal("Invalid username or password", e.Message);
        Assert.Equal(SignInState.SignedOut, rig.Auth.State);
        Assert.Empty(rig.Settings.Current.Profiles);
        Assert.Empty(rig.Credentials.All);
        Assert.Equal(1, rig.Server.Logins);
    }

    [Fact]
    public async Task The_session_survives_a_restart_without_another_sign_in()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Start();
        await rig.Auth.ResumeAsync(rig.Settings.Current.ActiveProfile!);
        Assert.Equal(SignInState.SignedIn, rig.Auth.State);
        Assert.Equal(1, rig.Server.Logins);
        // And writing works: the CSRF token came along.
        await rig.Files.CreateFolderAsync("/New");
        Assert.Contains("/New", rig.Server.Folders);
    }

    [Fact]
    public async Task A_password_is_never_written_to_a_file()
    {
        using var rig = await new Rig().SignInAsync(remember: true);
        Assert.Contains(rig.Credentials.All.Values, c => c.Secret == "editor-pass-1234");
        foreach (var file in Directory.EnumerateFiles(rig.Folder, "*", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("editor-pass-1234", text);
            Assert.DoesNotContain(rig.Api.Session!, text);
        }
    }

    [Fact]
    public async Task An_expired_session_is_renewed_once_with_the_saved_password_and_the_request_repeated()
    {
        using var rig = await new Rig().SignInAsync(remember: true);
        rig.Server.Put("/a.txt", [1]);
        rig.Server.Expire();
        // Several at once, as a folder with thumbnails does: one new sign-in for all of them.
        var lists = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => rig.Files.ListAsync("/")));
        Assert.All(lists, l => Assert.Single(l));
        Assert.Equal(2, rig.Server.Logins);
        Assert.Equal(SignInState.SignedIn, rig.Auth.State);
    }

    [Fact]
    public async Task A_late_answer_on_the_old_session_does_not_undo_the_new_one()
    {
        using var rig = await new Rig().SignInAsync(remember: true);
        var held = new TaskCompletionSource();
        var late = new LateHandler(rig.Server.Handler(), held.Task);
        var api = new ApiService(() => late);
        var auth = new AuthenticationService(api, rig.Credentials, rig.Settings);
        await auth.ResumeAsync(rig.Settings.Current.ActiveProfile!);
        rig.Server.Expire();
        // The first request finds the session gone, but its answer, with an empty session in it, is slow.
        late.Hold = true;
        var slow = api.GetAsync<List<Models.FileEntry>>("/api/files/list");
        await Rig.Until(() => late.Holding);
        await api.GetAsync<List<Models.FileEntry>>("/api/files/list");
        var session = api.Session;
        held.SetResult();
        await slow;
        Assert.Equal(session, api.Session);
        Assert.Equal(2, rig.Server.Logins);
    }

    private sealed class LateHandler(HttpMessageHandler inner, Task release) : DelegatingHandler(inner)
    {
        public volatile bool Hold, Holding;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var hold = Hold;
            Hold = false;
            var response = await base.SendAsync(request, ct);
            if (hold) { Holding = true; await release; }
            return response;
        }
    }

    [Fact]
    public async Task An_expired_session_without_a_saved_password_asks_the_person()
    {
        using var rig = await new Rig().SignInAsync();
        var expired = 0;
        rig.Auth.Expired += () => expired++;
        rig.Server.Expire();
        var e = await Assert.ThrowsAsync<ApiException>(() => rig.Files.ListAsync("/"));
        Assert.True(e.IsUnauthorized);
        Assert.Equal(1, expired);
        Assert.Equal(SignInState.SignedOut, rig.Auth.State);
    }

    [Fact]
    public async Task A_saved_password_that_no_longer_works_is_tried_once_and_forgotten()
    {
        using var rig = await new Rig().SignInAsync(remember: true);
        rig.Server.Users["editor"] = ("changed-pass-1234", "editor", null);
        rig.Server.Expire();
        await Assert.ThrowsAsync<ApiException>(() => rig.Files.ListAsync("/"));
        await Assert.ThrowsAsync<ApiException>(() => rig.Files.ListAsync("/"));
        // Five failures lock the account, so a second attempt would be harmful.
        Assert.Equal(1, rig.Server.FailedLogins);
        Assert.False(rig.Auth.HasSavedPassword(rig.Auth.Profile!));
    }

    [Fact]
    public async Task A_stale_csrf_token_is_replaced_and_the_request_repeated()
    {
        using var rig = await new Rig().SignInAsync();
        rig.Server.Sessions.Values.Single(s => s.User == "editor").Csrf = "rotated";
        await rig.Files.CreateFolderAsync("/New");
        Assert.Contains("/New", rig.Server.Folders);
        Assert.Equal(2, rig.Server.Count("/api/files/mkdir"));
        Assert.Equal(1, rig.Server.Logins);
    }

    [Fact]
    public async Task Reading_sends_no_csrf_token()
    {
        using var rig = await new Rig().SignInAsync();
        await rig.Files.ListAsync("/");
        Assert.False(rig.Server.Log.Last().Headers.Contains("X-CSRF-Token"));
    }

    [Fact]
    public async Task Two_factor_asks_for_the_code_and_then_lets_in()
    {
        using var rig = new Rig();
        await rig.Auth.SignInAsync(rig.Profile("phone"), "phone-pass-1234");
        Assert.Equal(SignInState.NeedsCode, rig.Auth.State);
        Assert.Equal("78", rig.Auth.SecondStep!.PhoneEnding);
        Assert.True((await rig.Auth.SendCodeAsync()).Sent);

        var e = await Assert.ThrowsAsync<ApiException>(() => rig.Auth.VerifyAsync("000000", false));
        Assert.Equal(4, e.AttemptsLeft);
        Assert.Equal(SignInState.NeedsCode, rig.Auth.State);

        await rig.Auth.VerifyAsync(" 123456 ", false);
        Assert.Equal(SignInState.SignedIn, rig.Auth.State);
        await rig.Files.CreateFolderAsync("/New");

        // After a restart the kept session is enough; no second text message.
        rig.Start();
        await rig.Auth.ResumeAsync(rig.Settings.Current.ActiveProfile!);
        Assert.Equal(SignInState.SignedIn, rig.Auth.State);
    }

    [Fact]
    public async Task A_recovery_code_works_and_says_how_many_are_left()
    {
        using var rig = new Rig();
        await rig.Auth.SignInAsync(rig.Profile("phone"), "phone-pass-1234");
        Assert.Equal(7, await rig.Auth.VerifyAsync("aaaa-bbbb", true));
    }

    [Fact]
    public async Task Signing_out_forgets_session_and_password_here_even_when_the_server_is_away()
    {
        using var rig = await new Rig().SignInAsync(remember: true);
        rig.Server.Fault = _ => throw new HttpRequestException("away");
        await rig.Auth.SignOutAsync();
        Assert.Empty(rig.Credentials.All);
        Assert.Null(rig.Api.Session);
        Assert.Equal(SignInState.SignedOut, rig.Auth.State);
        Assert.False(rig.Settings.Current.Profiles.Single().RememberPassword);
    }

    [Fact]
    public async Task Switching_servers_never_takes_the_session_along()
    {
        using var rig = await new Rig().SignInAsync();
        var session = rig.Api.Session;
        await rig.Auth.SignInAsync(new ServerProfile { Url = "https://files.example.com", Username = "viewer" }, "viewer-pass-1234");
        Assert.NotEqual(session, rig.Api.Session);
        Assert.Equal(2, rig.Settings.Current.Profiles.Count);
        // And back, on the kept session of the first.
        await rig.Auth.ResumeAsync(rig.Settings.Current.Profiles[0]);
        Assert.Equal("editor", rig.Auth.User!.Username);
        Assert.Equal(2, rig.Server.Logins);
    }

    [Fact]
    public async Task Signing_in_to_a_known_account_again_does_not_add_a_second_entry()
    {
        using var rig = await new Rig().SignInAsync();
        var id = rig.Auth.Profile!.Id;
        await rig.SignInAsync();
        Assert.Equal(id, rig.Auth.Profile!.Id);
        Assert.Single(rig.Settings.Current.Profiles);
        await rig.SignInAsync("viewer");
        Assert.Equal(2, rig.Settings.Current.Profiles.Count);
    }

    [Fact]
    public async Task A_session_cookie_that_needs_https_is_explained()
    {
        using var rig = new Rig();
        rig.Server.SecureCookie = true;
        var e = await Assert.ThrowsAsync<ConnectionException>(() => rig.Auth.SignInAsync(rig.Profile(), "editor-pass-1234"));
        Assert.Contains("https", e.Message);
    }

    [Fact]
    public async Task Finding_a_server_follows_an_upgrade_to_https_on_the_same_host_only()
    {
        using var rig = new Rig();
        var target = "https://files.example.com/";
        rig.Server.Fault = _ => new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri(target) } };
        var asked = 0;
        rig.Server.Fault = r => asked++ == 0 ? new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri(target) } } : null;
        Assert.Equal(target, (await rig.Auth.FindServerAsync(new Uri("http://files.example.com/"))).AbsoluteUri);

        asked = 0;
        target = "https://evil.example.net/";
        await Assert.ThrowsAsync<ConnectionException>(() => rig.Auth.FindServerAsync(new Uri("http://files.example.com/")));
        asked = 0;
        target = "http://files.example.com/";
        await Assert.ThrowsAsync<ConnectionException>(() => rig.Auth.FindServerAsync(new Uri("https://files.example.com/")));
    }

    [Fact]
    public async Task Something_that_is_not_CloudHub_is_named_as_such()
    {
        using var rig = new Rig();
        rig.Server.Fault = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>router</html>") };
        var e = await Assert.ThrowsAsync<ConnectionException>(() => rig.Auth.FindServerAsync(new Uri("http://192.168.1.1/")));
        Assert.Equal(ConnectionProblem.NotCloudHub, e.Problem);
    }

    [Fact]
    public async Task A_bad_certificate_is_never_accepted_and_is_explained()
    {
        using var rig = new Rig();
        rig.Server.Fault = _ => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "tls", new System.Security.Authentication.AuthenticationException("untrusted root"));
        var e = await Assert.ThrowsAsync<ConnectionException>(() => rig.Auth.FindServerAsync(new Uri("https://files.example.com/")));
        Assert.Equal(ConnectionProblem.Certificate, e.Problem);
        Assert.False(e.IsTransient);
        Assert.Contains("doesn't trust", e.Message);
    }

    [Theory]
    [InlineData("192.168.1.20:8000", "http://192.168.1.20:8000/")]
    [InlineData("files.example.com", "https://files.example.com/")]
    [InlineData(" https://files.example.com/cloud/index.php?x=1 ", "https://files.example.com/cloud/")]
    [InlineData("http://user:secret@nas/", "http://nas/")]
    [InlineData("phone.local:8080", "http://phone.local:8080/")]
    [InlineData("[fe80::1]:8000", "http://[fe80::1]:8000/")]
    [InlineData("ftp://nas", null)]
    [InlineData("", null)]
    [InlineData("not a server", null)]
    public void Addresses_are_understood_as_typed(string typed, string? expected) => Assert.Equal(expected, ServerAddress.Parse(typed)?.AbsoluteUri);

    [Theory]
    [InlineData("http://files.example.com/", true)]
    [InlineData("https://files.example.com/", false)]
    [InlineData("http://192.168.1.20/", false)]
    [InlineData("http://8.8.8.8/", true)]
    [InlineData("http://172.32.0.1/", true)]
    public void A_password_in_the_clear_over_the_internet_is_noticed(string url, bool exposed) => Assert.Equal(exposed, ServerAddress.IsExposed(new Uri(url)));
}
