using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;

namespace CloudHub.Core.Services;

/// <summary>
/// The one way to the server. Adds the session cookie and CSRF token, turns failures into
/// <see cref="ApiException"/> and <see cref="ConnectionException"/>, and recovers once from an
/// expired token or session.
/// </summary>
public interface IApiService : IDisposable
{
    Uri? BaseAddress { get; }
    /// <summary>Point at a server, with an earlier session if there is one. Drops the previous session.</summary>
    void Use(Uri baseAddress, string? session = null);
    /// <summary>The session cookie to keep for next time, or null.</summary>
    string? Session { get; }
    /// <summary>The server handed out a new session cookie, which it does every 15 minutes.</summary>
    event Action? SessionChanged;
    /// <summary>Whether the last request got an answer, of whatever kind.</summary>
    bool IsReachable { get; }
    event Action? ReachableChanged;
    /// <summary>Tries to sign in again after a 401. True when the request is worth repeating.</summary>
    Func<CancellationToken, Task<bool>>? Recover { get; set; }

    Task<T> GetAsync<T>(string route, IReadOnlyDictionary<string, string?>? query = null, CancellationToken ct = default);
    /// <param name="timeout">For work that can take the server long, such as copying a film. A minute otherwise.</param>
    Task<T> SendAsync<T>(HttpMethod method, string route, object? body = null, TimeSpan? timeout = null, CancellationToken ct = default);
    /// <summary>
    /// Send a request whose answer is read as a stream; the caller disposes it. The request is built by a
    /// function because it may have to be sent twice.
    /// </summary>
    Task<HttpResponseMessage> OpenAsync(Func<HttpRequestMessage> request, TimeSpan? headerTimeout = null, CancellationToken ct = default);
    Uri UrlFor(string route, IReadOnlyDictionary<string, string?>? query = null);
    /// <summary>Ask who is signed in, and take the CSRF token that comes with it.</summary>
    Task<AuthStatus> RefreshStatusAsync(CancellationToken ct = default);
    /// <summary>Use the CSRF token of a new or changed session.</summary>
    void UseCsrfToken(string token);
    /// <summary>A separate connection, for looking at another server without disturbing the session in use.</summary>
    IApiService CreateProbe();
}

public sealed class ApiService : IApiService
{
    public const string SessionCookie = "cloudhub_session";
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(60);

    private readonly Func<HttpMessageHandler> _handler;
    private readonly SemaphoreSlim _recovering = new(1, 1);
    private Connection? _connection;

    /// <summary>What belongs to one server. Replaced whole, so a request in flight keeps the one it started with.</summary>
    private sealed class Connection(Uri baseAddress, CookieContainer cookies, HttpClient http)
    {
        public Uri BaseAddress => baseAddress;
        public CookieContainer Cookies => cookies;
        public HttpClient Http => http;
        public volatile string Csrf = "";
        /// <summary>Goes up when the session was renewed, so requests that failed together renew it only once.</summary>
        public int Generation;

        public string? Session => cookies.GetCookies(baseAddress)[SessionCookie]?.Value;

        /// <summary>
        /// Keep the cookies of an answer. A session cookie counts only when the request went out with the
        /// session in use: PHP answers a request on an ended session with a new, empty one, and when that
        /// arrives after somebody else has signed in again it must not replace the good one.
        /// </summary>
        public bool Keep(HttpResponseMessage response, string? sentWith)
        {
            if (!response.Headers.TryGetValues("Set-Cookie", out var headers)) return false;
            lock (cookies)
            {
                var changed = false;
                foreach (var header in headers)
                {
                    var isSession = header.StartsWith(SessionCookie + "=", StringComparison.Ordinal);
                    if (isSession && sentWith != Session) continue;
                    try { cookies.SetCookies(baseAddress, header); }
                    catch (CookieException) { continue; /* some proxy's malformed cookie */ }
                    changed |= isSession;
                }
                return changed;
            }
        }
    }

    public ApiService() : this(CreateHandler) { }

    /// <param name="handler">Replaces the network in tests.</param>
    public ApiService(Func<HttpMessageHandler> handler) => _handler = handler;

    private static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        // Kept by Connection, which knows which session an answer belongs to.
        UseCookies = false,
        // Following a redirect turns a POST into a GET, which the server then answers with a misleading 404.
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        // A phone has few PHP workers; more connections would only queue there.
        MaxConnectionsPerServer = 8,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    public Uri? BaseAddress => _connection?.BaseAddress;
    public event Action? SessionChanged;
    public bool IsReachable { get; private set; } = true;
    public event Action? ReachableChanged;

    private void Reached(Connection c, bool reached)
    {
        if (IsReachable == reached || !ReferenceEquals(c, _connection)) return;
        IsReachable = reached;
        ReachableChanged?.Invoke();
    }

    public Func<CancellationToken, Task<bool>>? Recover { get; set; }

    public string? Session => _connection?.Session;

    public void Use(Uri baseAddress, string? session = null)
    {
        var cookies = new CookieContainer();
        if (!string.IsNullOrEmpty(session))
            cookies.Add(baseAddress, new Cookie(SessionCookie, session, "/") { HttpOnly = true, Secure = baseAddress.Scheme == Uri.UriSchemeHttps });
        var http = new HttpClient(_handler()) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"CloudHubDesktop/{typeof(ApiService).Assembly.GetName().Version?.ToString(3) ?? "1.0"} (Windows)");
        // The old client is left to the garbage collector: a transfer may still be reading from it.
        _connection = new Connection(baseAddress, cookies, http);
    }

    private Connection Current => _connection ?? throw new InvalidOperationException("No server has been chosen yet.");

    public Uri UrlFor(string route, IReadOnlyDictionary<string, string?>? query = null) => UrlFor(Current.BaseAddress, route, query);

    private static Uri UrlFor(Uri baseAddress, string route, IReadOnlyDictionary<string, string?>? query)
    {
        var url = new StringBuilder(baseAddress.AbsoluteUri.TrimEnd('/')).Append("/?route=").Append(Uri.EscapeDataString(route));
        foreach (var (key, value) in query ?? new Dictionary<string, string?>())
            if (value is not null) url.Append('&').Append(key).Append('=').Append(Uri.EscapeDataString(value));
        return new Uri(url.ToString());
    }

    public void UseCsrfToken(string token)
    {
        if (token.Length > 0) Current.Csrf = token;
    }

    public async Task<AuthStatus> RefreshStatusAsync(CancellationToken ct = default)
    {
        var status = await SendCoreAsync<AuthStatus>(Current, HttpMethod.Get, "/api/auth/status", null, null, AnswerTimeout, ct).ConfigureAwait(false);
        UseCsrfToken(status.CsrfToken);
        return status;
    }

    public Task<T> GetAsync<T>(string route, IReadOnlyDictionary<string, string?>? query = null, CancellationToken ct = default) =>
        WithRecovery(route, c => SendCoreAsync<T>(c, HttpMethod.Get, route, query, null, AnswerTimeout, ct), ct);

    public Task<T> SendAsync<T>(HttpMethod method, string route, object? body = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
        WithRecovery(route, c => SendCoreAsync<T>(c, method, route, null, body ?? new { }, timeout ?? AnswerTimeout, ct), ct);

    public Task<HttpResponseMessage> OpenAsync(Func<HttpRequestMessage> request, TimeSpan? headerTimeout = null, CancellationToken ct = default) =>
        WithRecovery("", c => ExchangeAsync(c, request(), HttpCompletionOption.ResponseHeadersRead, headerTimeout ?? AnswerTimeout, ct), ct);

    /// <summary>
    /// Repeat a request once when what stopped it can be put right: a CSRF token that is out of date (419),
    /// or a session that has ended (401) when there is a way to sign in again.
    /// </summary>
    private async Task<T> WithRecovery<T>(string route, Func<Connection, Task<T>> attempt, CancellationToken ct)
    {
        var connection = Current;
        var generation = Volatile.Read(ref connection.Generation);
        try
        {
            return await attempt(connection).ConfigureAwait(false);
        }
        // The sign-in routes answer 401 as part of signing in; that is theirs to handle.
        catch (ApiException e) when ((e.IsCsrf || e.IsUnauthorized) && !route.StartsWith("/api/auth/", StringComparison.Ordinal))
        {
            if (!await RenewAsync(connection, generation, e.IsUnauthorized, ct).ConfigureAwait(false)) throw;
        }
        return await attempt(connection).ConfigureAwait(false);
    }

    private async Task<bool> RenewAsync(Connection connection, int generation, bool signedOut, CancellationToken ct)
    {
        await _recovering.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(connection, _connection)) return false;
            if (connection.Generation != generation) return true;
            var status = await RefreshStatusAsync(ct).ConfigureAwait(false);
            // The 401 of a session that has just rotated away sorts itself out with the new cookie.
            var ok = status.Authenticated || (Recover is { } recover && await recover(ct).ConfigureAwait(false));
            if (ok) Interlocked.Increment(ref connection.Generation);
            return ok;
        }
        finally { _recovering.Release(); }
    }

    private async Task<T> SendCoreAsync<T>(Connection c, HttpMethod method, string route, IReadOnlyDictionary<string, string?>? query, object? body, TimeSpan timeout, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, UrlFor(c.BaseAddress, route, query));
        if (body is not null)
        {
            // A known length: PHP's built-in server and some proxies mishandle chunked request bodies.
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, CloudHubJson.Options));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }
        using var response = await ExchangeAsync(c, request, HttpCompletionOption.ResponseContentRead, timeout, ct).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(stream, CloudHubJson.Options, ct).ConfigureAwait(false)
                ?? throw new JsonException("null");
        }
        catch (JsonException e)
        {
            throw new ConnectionException(ConnectionProblem.NotCloudHub, $"{c.BaseAddress.Host} answered, but not the way a CloudHub server does. Check the address.", e);
        }
    }

    private async Task<HttpResponseMessage> ExchangeAsync(Connection c, HttpRequestMessage request, HttpCompletionOption completion, TimeSpan timeout, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            request.Headers.TryAddWithoutValidation("X-CSRF-Token", c.Csrf);
        var session = c.Session;
        if (c.Cookies.GetCookieHeader(c.BaseAddress) is { Length: > 0 } cookies) request.Headers.TryAddWithoutValidation("Cookie", cookies);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        HttpResponseMessage response;
        try
        {
            response = await c.Http.SendAsync(request, completion, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            Reached(c, false);
            throw ConnectionException.From(e, c.BaseAddress);
        }
        finally { request.Dispose(); }
        Reached(c, true);

        if (c.Keep(response, session) && ReferenceEquals(c, _connection)) SessionChanged?.Invoke();
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 && status != 304)
                throw new ConnectionException(ConnectionProblem.Redirected,
                    $"{c.BaseAddress.Host} redirects to another address. Check that the server address is exactly right.")
                {
                    Location = response.Headers.Location is { } to ? new Uri(c.BaseAddress, to) : null,
                };
            string body;
            try { body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { body = ""; }
            throw ApiException.From(response, body);
        }
    }

    public IApiService CreateProbe() => new ApiService(_handler);

    public void Dispose()
    {
        _connection?.Http.Dispose();
        _recovering.Dispose();
    }
}
