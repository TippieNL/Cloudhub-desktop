using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text.Json;
using CloudHub.Core.Helpers;

namespace CloudHub.Core.Services;

/// <summary>A request that did not work, with a message written for the person at the keyboard.</summary>
public abstract class CloudHubException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The server answered, and refused.</summary>
public sealed class ApiException : CloudHubException
{
    public ApiException(int status, string code, string message, string? requestId = null, int? retryAfter = null, int? attemptsLeft = null, string body = "")
        : base(message) => (Status, Code, RequestId, RetryAfter, AttemptsLeft, Body) = (status, code, requestId, retryAfter, attemptsLeft, body);

    public int Status { get; }
    /// <summary>The server's stable error code, such as CONFLICT or TWO_FACTOR_REQUIRED.</summary>
    public string Code { get; }
    /// <summary>Names this request in the server's own log.</summary>
    public string? RequestId { get; }
    public int? RetryAfter { get; }
    public int? AttemptsLeft { get; }
    /// <summary>The raw answer. TWO_FACTOR_REQUIRED carries the next step in it.</summary>
    internal string Body { get; }

    public bool IsUnauthorized => Status == 401;
    public bool IsForbidden => Status == 403;
    public bool IsNotFound => Status is 404 or 410;
    public bool IsConflict => Status == 409;
    public bool IsCsrf => Status == 419;
    public bool IsOutOfSpace => Status == 507;
    /// <summary>The server is having a moment, or is behind a proxy that is; the same request may work later.</summary>
    public bool IsTransient => Status is 408 or 429 or 500 or 502 or 503 or 504;

    public static ApiException From(HttpResponseMessage response, string body)
    {
        string? code = null, message = null, requestId = null;
        int? retryAfter = null, attemptsLeft = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("requestId", out var id)) requestId = id.GetString();
                if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    code = Text(error, "code");
                    message = Text(error, "message");
                    if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
                    {
                        retryAfter = Number(details, "retryAfter");
                        attemptsLeft = Number(details, "attemptsLeft");
                    }
                }
            }
        }
        catch (JsonException) { /* a proxy's own error page, say; the status still says enough */ }
        var status = (int)response.StatusCode;
        retryAfter ??= (int?)response.Headers.RetryAfter?.Delta?.TotalSeconds;
        requestId ??= response.Headers.TryGetValues("X-Request-ID", out var ids) ? ids.FirstOrDefault() : null;
        return new ApiException(status, code ?? $"HTTP_{status}", message ?? Default(status), requestId, retryAfter, attemptsLeft, body);

        static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static int? Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : null;
    }

    private static string Default(int status) => status switch
    {
        401 => "Your session has ended. Sign in again.",
        403 => "Your account isn't allowed to do that.",
        404 => "That file or folder no longer exists.",
        409 => "Something with that name is already there.",
        413 => "That is larger than the server accepts.",
        419 => "Your session has ended. Sign in again.",
        507 => "There isn't enough space left on the server.",
        >= 500 => "The server had a problem handling that. Try again in a moment.",
        _ => $"The request failed (HTTP {status}).",
    };
}

public enum ConnectionProblem { Unreachable, TimedOut, Certificate, Redirected, NotCloudHub, Interrupted }

/// <summary>There was no usable answer at all.</summary>
public sealed class ConnectionException(ConnectionProblem problem, string message, Exception? inner = null) : CloudHubException(message, inner)
{
    public ConnectionProblem Problem { get; } = problem;
    /// <summary>Where the server pointed instead, when it redirected.</summary>
    public Uri? Location { get; init; }
    /// <summary>Whether waiting and trying again can help.</summary>
    public bool IsTransient => Problem is ConnectionProblem.Unreachable or ConnectionProblem.TimedOut or ConnectionProblem.Interrupted;

    public static ConnectionException From(Exception e, Uri? server)
    {
        var host = server?.Host ?? "the server";
        for (var inner = e; inner is not null; inner = inner.InnerException)
            if (inner is AuthenticationException)
                return new(ConnectionProblem.Certificate,
                    $"Windows doesn't trust the certificate of {host}, so nothing was sent. If this is your own server, install its certificate authority in Windows and try again.", e);
        if (e is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError })
            return new(ConnectionProblem.Unreachable, $"The name {host} could not be found. Check the address and your connection.", e);
        if (e is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
            return new(ConnectionProblem.Certificate, $"{host} could not set up a secure connection. Check whether its address starts with https:// or http://.", e);
        if (e is TimeoutException or OperationCanceledException)
            return new(ConnectionProblem.TimedOut, $"{host} did not answer in time.", e);
        if (e is IOException || e is HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded })
            return new(ConnectionProblem.Interrupted, $"The connection to {host} was interrupted.", e);
        return new(ConnectionProblem.Unreachable, $"{host} can't be reached. Check that the phone or server is on and that you're on the right network.", e);
    }
}
