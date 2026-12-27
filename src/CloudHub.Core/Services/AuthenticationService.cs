using CloudHub.Core.Abstractions;
using CloudHub.Core.Models;

namespace CloudHub.Core.Services;

public enum SignInState { SignedOut, NeedsCode, SignedIn }

public interface IAuthenticationService
{
    SignInState State { get; }
    ServerProfile? Profile { get; }
    User? User { get; }
    /// <summary>What the server is waiting for, while <see cref="State"/> is NeedsCode.</summary>
    SecondStep? SecondStep { get; }
    event Action? Changed;
    /// <summary>The session ended and could not be renewed without the person.</summary>
    event Action? Expired;

    /// <summary>Check that an address is a CloudHub server, and settle on its exact form.</summary>
    Task<Uri> FindServerAsync(Uri address, CancellationToken ct = default);
    /// <summary>Open a saved server with its kept session or password. The state afterwards says whether the person has to do something.</summary>
    Task ResumeAsync(ServerProfile profile, CancellationToken ct = default);
    Task SignInAsync(ServerProfile profile, string password, CancellationToken ct = default);
    Task<CodeSent> SendCodeAsync(CancellationToken ct = default);
    /// <returns>How many recovery codes are left, when one was used.</returns>
    Task<int?> VerifyAsync(string code, bool isRecoveryCode, CancellationToken ct = default);
    Task CancelCodeAsync(CancellationToken ct = default);
    Task SignOutAsync(CancellationToken ct = default);
    /// <summary>Read the account again; an administrator may have changed its role.</summary>
    Task RefreshAsync(CancellationToken ct = default);
    /// <summary>Remove a saved server and everything kept for it.</summary>
    void Forget(ServerProfile profile);
    bool HasSavedPassword(ServerProfile profile);
    /// <summary>The account in use has a new password. Replaces the saved one, if one was saved.</summary>
    void UpdateSavedPassword(string password);
}

public sealed class AuthenticationService : IAuthenticationService
{
    private readonly IApiService _api;
    private readonly ICredentialStore _credentials;
    private readonly ISettingsService _settings;
    private string? _keptSession;

    public AuthenticationService(IApiService api, ICredentialStore credentials, ISettingsService settings)
    {
        (_api, _credentials, _settings) = (api, credentials, settings);
        _api.Recover = RecoverAsync;
        _api.SessionChanged += KeepSession;
    }

    public SignInState State { get; private set; }
    public ServerProfile? Profile { get; private set; }
    public User? User { get; private set; }
    public SecondStep? SecondStep { get; private set; }
    public event Action? Changed;
    public event Action? Expired;

    private static string PasswordKey(ServerProfile p) => $"CloudHub Desktop/{p.Id}/password";
    private static string SessionKey(ServerProfile p) => $"CloudHub Desktop/{p.Id}/session";

    public bool HasSavedPassword(ServerProfile profile) => !string.IsNullOrEmpty(_credentials.Read(PasswordKey(profile)));

    public void UpdateSavedPassword(string password)
    {
        if (Profile is { } profile && HasSavedPassword(profile)) _credentials.Write(PasswordKey(profile), profile.Username, password);
    }

    public async Task<Uri> FindServerAsync(Uri address, CancellationToken ct = default)
    {
        using var probe = _api.CreateProbe();
        for (var hop = 0; ; hop++)
        {
            probe.Use(address);
            try
            {
                await probe.RefreshStatusAsync(ct).ConfigureAwait(false);
                return address;
            }
            catch (ConnectionException e) when (e is { Problem: ConnectionProblem.Redirected, Location: { } to } && hop < 3)
            {
                // Followed only to the same host, and never from https down to http.
                var next = ServerAddress.Parse(to.GetLeftPart(UriPartial.Path));
                if (next is null || next == address || !next.Host.Equals(address.Host, StringComparison.OrdinalIgnoreCase)
                    || (address.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)) throw;
                address = next;
            }
        }
    }

    public async Task ResumeAsync(ServerProfile profile, CancellationToken ct = default)
    {
        var address = profile.Address ?? throw new ArgumentException("The saved server address is not valid.");
        // Announced before the connection changes, so that nothing meant for the old server reaches the new one.
        Set(SignInState.SignedOut);
        Profile = profile;
        _keptSession = _credentials.Read(SessionKey(profile));
        _api.Use(address, _keptSession);
        _settings.Update(s => s with { ActiveProfileId = profile.Id });

        var status = await _api.RefreshStatusAsync(ct).ConfigureAwait(false);
        if (status is { Authenticated: true, User: not null }) Set(SignInState.SignedIn, status.User);
        else if (status.TwoFactor is not null) Set(SignInState.NeedsCode, step: status.TwoFactor);
        else if (_credentials.Read(PasswordKey(profile)) is { Length: > 0 } password) await LoginAsync(password, ct).ConfigureAwait(false);
    }

    public async Task SignInAsync(ServerProfile profile, string password, CancellationToken ct = default)
    {
        var address = profile.Address ?? throw new ArgumentException("The server address is not valid.");
        // The same account on the same server is the same entry, with its unfinished transfers and history.
        if (_settings.Current.Profiles is var saved && saved.All(p => p.Id != profile.Id)
            && saved.FirstOrDefault(p => p.Address == address && p.Username.Equals(profile.Username, StringComparison.OrdinalIgnoreCase)) is { } known)
            profile = profile with { Id = known.Id, LastFolder = known.LastFolder, Name = profile.Name.Length > 0 ? profile.Name : known.Name };
        Set(SignInState.SignedOut);
        Profile = profile;
        _keptSession = null;
        _api.Use(address);
        await LoginAsync(password, ct).ConfigureAwait(false);

        // Only kept once the server has accepted it.
        _settings.SaveProfile(profile);
        _settings.Update(s => s with { ActiveProfileId = profile.Id });
        if (profile.RememberPassword) _credentials.Write(PasswordKey(profile), profile.Username, password);
        else _credentials.Delete(PasswordKey(profile));
        KeepSession();
    }

    private async Task LoginAsync(string password, CancellationToken ct)
    {
        LoginResult result;
        try
        {
            result = await _api.SendAsync<LoginResult>(HttpMethod.Post, "/api/auth/login", new { username = Profile!.Username, password }, ct: ct).ConfigureAwait(false);
        }
        catch (ApiException e) when (e.Code == "TWO_FACTOR_REQUIRED")
        {
            // The password was right; this 401 is the next step rather than a refusal.
            result = System.Text.Json.JsonSerializer.Deserialize<LoginResult>(e.Body, Helpers.CloudHubJson.Options)!;
            _api.UseCsrfToken(result.CsrfToken);
            Set(SignInState.NeedsCode, step: result.TwoFactor ?? new SecondStep());
            return;
        }
        Accept(result);
    }

    private void Accept(LoginResult result)
    {
        _api.UseCsrfToken(result.CsrfToken);
        if (string.IsNullOrEmpty(_api.Session))
            throw new ConnectionException(ConnectionProblem.NotCloudHub,
                "The server accepted the password but its session cookie only works over https. Use its https:// address, or set HTTPS_ENABLED=false on the server.");
        Set(SignInState.SignedIn, result.User);
        KeepSession();
    }

    public Task<CodeSent> SendCodeAsync(CancellationToken ct = default) =>
        _api.SendAsync<CodeSent>(HttpMethod.Post, "/api/auth/two-factor/send", null, ct: ct);

    public async Task<int?> VerifyAsync(string code, bool isRecoveryCode, CancellationToken ct = default)
    {
        object body = isRecoveryCode ? new { recoveryCode = code.Trim() } : new { code = code.Trim() };
        try
        {
            var result = await _api.SendAsync<LoginResult>(HttpMethod.Post, "/api/auth/two-factor/verify", body, ct: ct).ConfigureAwait(false);
            Accept(result);
            return result.RecoveryCodesLeft;
        }
        catch (ApiException e) when (e.Code == "TWO_FACTOR_EXPIRED")
        {
            Set(SignInState.SignedOut);
            throw;
        }
    }

    public async Task CancelCodeAsync(CancellationToken ct = default)
    {
        try { await _api.SendAsync<OperationResult>(HttpMethod.Post, "/api/auth/two-factor/cancel", null, ct: ct).ConfigureAwait(false); }
        catch (CloudHubException) { /* it lapses by itself in a quarter of an hour */ }
        Set(SignInState.SignedOut);
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        if (Profile is not { } profile) return;
        try { await _api.SendAsync<OperationResult>(HttpMethod.Post, "/api/auth/logout", null, ct: ct).ConfigureAwait(false); }
        catch (CloudHubException) { /* unreachable, or signed out already: forgetting the session here is what counts */ }
        Set(SignInState.SignedOut);
        _credentials.Delete(SessionKey(profile));
        _credentials.Delete(PasswordKey(profile));
        _settings.SaveProfile((_settings.Current.Profiles.FirstOrDefault(p => p.Id == profile.Id) ?? profile) with { RememberPassword = false });
        if (profile.Address is { } address) _api.Use(address);
        _keptSession = null;
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (State != SignInState.SignedIn) return;
        var status = await _api.RefreshStatusAsync(ct).ConfigureAwait(false);
        if (status.User is not null) { if (status.User != User) Set(SignInState.SignedIn, status.User); }
        else if (!await RecoverAsync(ct).ConfigureAwait(false)) return;
    }

    public void Forget(ServerProfile profile)
    {
        _credentials.Delete(PasswordKey(profile));
        _credentials.Delete(SessionKey(profile));
        _settings.Update(s => s with
        {
            Profiles = [.. s.Profiles.Where(p => p.Id != profile.Id)],
            ActiveProfileId = s.ActiveProfileId == profile.Id ? null : s.ActiveProfileId,
        });
        if (Profile?.Id != profile.Id) return;
        Profile = null;
        Set(SignInState.SignedOut);
    }

    /// <summary>
    /// The session ended while the app was in use. Signs in again once with the saved password; a refusal
    /// is not repeated, because five of them lock the account for a quarter of an hour.
    /// </summary>
    private async Task<bool> RecoverAsync(CancellationToken ct)
    {
        if (State != SignInState.SignedIn || Profile is not { } profile) return false;
        try
        {
            if (_credentials.Read(PasswordKey(profile)) is { Length: > 0 } password)
            {
                await LoginAsync(password, ct).ConfigureAwait(false);
                if (State == SignInState.SignedIn) return true;
            }
        }
        catch (ApiException e)
        {
            if (e.Status == 401) _credentials.Delete(PasswordKey(profile));
        }
        if (State == SignInState.SignedIn) Set(SignInState.SignedOut);
        Expired?.Invoke();
        return false;
    }

    private void KeepSession()
    {
        if (Profile is not { } profile || State == SignInState.SignedOut || _api.Session is not { Length: > 0 } session || session == _keptSession) return;
        _keptSession = session;
        _credentials.Write(SessionKey(profile), profile.Username, session);
    }

    private void Set(SignInState state, User? user = null, SecondStep? step = null)
    {
        (State, User, SecondStep) = (state, user, step);
        Changed?.Invoke();
    }
}
