using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CloudHub.Core.Tests;

/// <summary>
/// A CloudHub server in memory, answering as the real one was seen to answer: session cookie, CSRF,
/// roles, error envelope, resumable uploads, range requests. <see cref="Fault"/> breaks things on purpose.
/// </summary>
public sealed class FakeCloudHub
{
    public sealed record Entry(byte[] Bytes, DateTimeOffset Modified);
    public sealed class Session { public string? User; public string Csrf = Guid.NewGuid().ToString("N"); public string? Pending; }
    public sealed class Upload { public string Name = "", Folder = "", Conflict = "", Owner = ""; public long Size; public MemoryStream Data = new(); }
    public sealed record Seen(string Method, string Route, IReadOnlyDictionary<string, string> Query, HttpRequestHeaders Headers, string Body, bool HadSession);

    public readonly Lock Gate = new();
    public readonly Dictionary<string, (string Password, string Role, string? Code)> Users = new()
    {
        ["admin"] = ("admin-pass-1234", "admin", null), ["editor"] = ("editor-pass-1234", "editor", null),
        ["viewer"] = ("viewer-pass-1234", "viewer", null), ["phone"] = ("phone-pass-1234", "editor", "123456"),
    };
    public readonly Dictionary<string, Entry> Files = [];
    public readonly HashSet<string> Folders = ["/"];
    public readonly Dictionary<string, Session> Sessions = [];
    public readonly Dictionary<string, Upload> Uploads = [];
    public readonly HashSet<string> Favorites = [];
    public readonly List<Seen> Log = [];
    public int ChunkBytes = 1 << 20;
    public int Logins, FailedLogins;
    public bool SecureCookie;
    /// <summary>Return an answer, or throw, in place of the server's own. Null lets it answer. Runs before it.</summary>
    public Func<Seen, HttpResponseMessage?>? Fault;
    /// <summary>Same, but after the server did the work: the answer gets lost.</summary>
    public Func<Seen, HttpResponseMessage, HttpResponseMessage>? After;

    public int Count(string route) { lock (Gate) return Log.Count(l => l.Route == route); }
    public void Put(string path, byte[] bytes, DateTimeOffset? modified = null)
    {
        lock (Gate)
        {
            Files[path] = new Entry(bytes, modified ?? new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
            for (var f = Parent(path); f != "/"; f = Parent(f)) Folders.Add(f);
        }
    }
    public void Expire() { lock (Gate) Sessions.Clear(); }

    public HttpMessageHandler Handler() => new Wire(this);

    private sealed class Wire(FakeCloudHub server) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""));
            var route = query.GetValueOrDefault("route", "/");
            var raw = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            var cookie = request.Headers.TryGetValues("Cookie", out var sent)
                ? sent.SelectMany(c => c.Split("; ")).FirstOrDefault(c => c.StartsWith("cloudhub_session="))?[17..] : null;
            var seen = new Seen(request.Method.Method, route, query, request.Headers, route == "/api/uploads/chunk" ? "" : Encoding.UTF8.GetString(raw), cookie is not null);
            HttpResponseMessage response;
            lock (server.Gate)
            {
                server.Log.Add(seen);
                if (server.Fault?.Invoke(seen) is { } instead) return instead;
                var (id, session) = server.Open(cookie);
                try { response = server.Answer(seen, raw, session, ref id); }
                catch (Refusal r) { response = r.Response; }
                if (id != cookie) response.Headers.TryAddWithoutValidation("Set-Cookie", $"cloudhub_session={id}; path=/; HttpOnly; SameSite=Lax" + (server.SecureCookie ? "; secure" : ""));
                if (server.After is { } after) response = after(seen, response);
            }
            response.RequestMessage = request;
            return response;
        }
    }

    private (string, Session) Open(string? id)
    {
        if (id is not null && Sessions.TryGetValue(id, out var known)) return (id, known);
        id = Guid.NewGuid().ToString("N");
        return (id, Sessions[id] = new Session());
    }

    private sealed class Refusal(HttpResponseMessage response) : Exception { public HttpResponseMessage Response => response; }

    public static HttpResponseMessage Error(int status, string code, string message, JsonObject? details = null) => new((HttpStatusCode)status)
    {
        Content = new StringContent(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message, ["details"] = details ?? [] }, ["requestId"] = "test" }.ToJsonString(), Encoding.UTF8, "application/json"),
    };
    private static Refusal Refuse(int status, string code, string message) => new(Error(status, code, message));
    public static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, JsonSerializerOptions.Web), Encoding.UTF8, "application/json"),
    };

    private static string Parent(string path) => path.LastIndexOf('/') is var s && s <= 0 ? "/" : path[..s];
    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static string Join(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;
    private object Row(string path) => Files.TryGetValue(path, out var f)
        ? new { name = Name(path), path, isDirectory = false, size = f.Bytes.LongLength, modified = f.Modified.ToString("yyyy-MM-ddTHH:mm:sszzz") }
        : new { name = Name(path), path, isDirectory = true, size = 0L, modified = "2026-05-01T12:00:00+00:00" };
    private bool Exists(string path) => Files.ContainsKey(path) || Folders.Contains(path);
    private string Free(string path)
    {
        if (!Exists(path)) return path;
        var (stem, ext) = (System.IO.Path.GetFileNameWithoutExtension(path), System.IO.Path.GetExtension(path));
        for (var n = 1; ; n++) if (!Exists(Join(Parent(path), $"{stem} ({n}){ext}"))) return Join(Parent(path), $"{stem} ({n}){ext}");
    }

    private HttpResponseMessage Answer(Seen r, byte[] raw, Session session, ref string id)
    {
        JsonObject Body() => JsonNode.Parse(r.Body.Length > 0 ? r.Body : "{}")!.AsObject();
        string Arg(string name) => (string?)Body()[name] ?? "";
        object? Who() => session.User is { } u ? new { id = 1, username = u, role = Users[u].Role } : null;

        if (r.Route == "/api/auth/status")
            return Json(new { authenticated = session.User is not null, user = Who(), csrfToken = session.Csrf, twoFactor = session.Pending is null ? null : Step() });
        if (r.Route == "/api/auth/login")
        {
            Logins++;
            var name = Arg("username");
            if (!Users.TryGetValue(name, out var user) || user.Password != Arg("password")) { FailedLogins++; throw Refuse(401, "UNAUTHORIZED", "Invalid username or password"); }
            Sessions.Remove(id);
            id = Guid.NewGuid().ToString("N");
            Sessions[id] = session = new Session();
            if (user.Code is not null)
            {
                session.Pending = name;
                var answer = Error(401, "TWO_FACTOR_REQUIRED", "Enter the code");
                answer.Content = new StringContent(JsonSerializer.Serialize(new { success = false, twoFactor = Step(), csrfToken = session.Csrf, error = new { code = "TWO_FACTOR_REQUIRED", message = "Enter the code" } }, JsonSerializerOptions.Web));
                return answer;
            }
            session.User = name;
            return Json(new { success = true, user = Who(), csrfToken = session.Csrf });
        }
        var write = r.Method is not ("GET" or "HEAD");
        if (r.Route.StartsWith("/api/auth/two-factor/"))
        {
            if (Token() != session.Csrf) throw Refuse(419, "CSRF_FAILED", "Invalid CSRF token");
            if (session.Pending is not { } pending) throw Refuse(401, "TWO_FACTOR_EXPIRED", "Sign in again");
            switch (r.Route[21..])
            {
                case "/send" or "send": return Json(new { sent = true, phoneEnding = "78", expiresIn = 300, resendIn = 60, codeLength = 6 });
                case "/cancel" or "cancel": session.Pending = null; return Json(new { success = true });
                default:
                    var recovery = Body().ContainsKey("recoveryCode");
                    if (recovery ? Arg("recoveryCode") != "aaaa-bbbb" : Arg("code") != Users[pending].Code)
                        return Error(422, "TWO_FACTOR_CODE_INVALID", "That code is not right.", new JsonObject { ["attemptsLeft"] = 4 });
                    session.User = pending;
                    session.Pending = null;
                    session.Csrf = Guid.NewGuid().ToString("N");
                    return Json(new { success = true, user = Who(), csrfToken = session.Csrf, recoveryCodesLeft = recovery ? 7 : (int?)null });
            }
        }
        if (session.User is null) throw Refuse(401, "UNAUTHORIZED", "Authentication required");
        if (write && Token() != session.Csrf) throw Refuse(419, "CSRF_FAILED", "Invalid CSRF token");
        var role = Users[session.User].Role;
        if (write && role == "viewer" && r.Route is not ("/api/files/download-zip" or "/api/favorites" or "/api/auth/logout")) throw Refuse(403, "FORBIDDEN", "Editor role required");
        if (role != "admin" && (r.Route is "/api/shares/list" or "/api/storage/usage" or "/api/security/events" || r.Route.StartsWith("/api/users") && !r.Route.StartsWith("/api/users/me"))) throw Refuse(403, "FORBIDDEN", "Administrator role required");
        var path = r.Query.GetValueOrDefault("path", "/");

        switch (r.Method + " " + r.Route)
        {
            case "POST /api/auth/logout": session.User = null; return Json(new { success = true });
            case "GET /api/files/config": return Json(new { readOnly = false, allowDelete = true, allowOverwrite = true, maxUploadMb = 100, chunkMb = 8, conflict = "rename" });
            case "GET /api/files/list":
                if (!Folders.Contains(path)) throw Refuse(404, "NOT_FOUND", "Directory not found");
                return Json(Folders.Where(f => f != "/" && Parent(f) == path).Concat(Files.Keys.Where(f => Parent(f) == path)).Select(Row).ToList());
            case "GET /api/files/search":
                return Json(new { query = r.Query["q"], results = Files.Keys.Where(f => Name(f).Contains(r.Query["q"], StringComparison.OrdinalIgnoreCase)).Select(Row).ToList(), truncated = false, scanned = Files.Count });
            case "POST /api/files/mkdir":
                if (Exists(Arg("path"))) throw Refuse(409, "CONFLICT", "Already exists");
                Folders.Add(Arg("path"));
                return Json(new { success = true, message = "Folder created" });
            case "POST /api/files/rename":
                var to = Free(Arg("newPath"));
                Files.Remove(Arg("oldPath"), out var moved);
                if (moved is null) throw Refuse(404, "NOT_FOUND", "File not found");
                Files[to] = moved;
                return Json(new { success = true, path = to, name = Name(to), message = "Renamed" });
            case "POST /api/files/move" or "POST /api/files/copy":
                var failed = new List<object>();
                var done = 0;
                foreach (var p in Body()["paths"]!.AsArray().Select(n => (string)n!))
                    if (!Files.TryGetValue(p, out var f)) failed.Add(new { path = p, message = "File not found" });
                    else { Files[Free(Join(Arg("destination"), Name(p)))] = f; if (r.Route.EndsWith("move")) Files.Remove(p); done++; }
                return Json(new { success = failed.Count == 0, completed = done, failed });
            case "DELETE /api/files/delete":
                if (!Files.Remove(Arg("path")) && !Folders.Remove(Arg("path"))) throw Refuse(404, "NOT_FOUND", "File not found");
                return Json(new { success = true, trashed = true, id = "t1", message = "Moved to trash" });
            case "GET /api/files/download": return Send(path, null);
            case "GET /api/files/stream" or "GET /api/files/preview":
                if (path.EndsWith(".zip") || path.EndsWith(".bin")) throw Refuse(415, "UNSUPPORTED_MEDIA_TYPE", "No preview");
                return Send(path, r.Headers);
            case "POST /api/files/download-zip":
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("PK" + r.Body)) };
            case "GET /api/favorites": return Json(new { favorites = Favorites.Where(Files.ContainsKey).Select(Row).ToList(), limit = 500 });
            case "POST /api/favorites": Favorites.Add(Arg("path")); return Json(new { success = true });
            case "DELETE /api/favorites": Favorites.Remove(Arg("path")); return Json(new { success = true });
            case "POST /api/shares/create":
                return Json(new { token = "tok" + Arg("filePath").Length, url = "http://server/s/tok/" + Name(Arg("filePath")), name = Name(Arg("filePath")), expiresAt = (string?)null });
            case "DELETE /api/shares/revoke": return Json(new { success = true });
            case "GET /api/shares/list": return Json(new[] { new { token = "a", url = "u", name = "n", filePath = "/n", createdBy = "admin" } });
            case "POST /api/uploads/init":
                var uid = Arg("uploadId");
                if (!Uploads.TryGetValue(uid, out var up))
                    Uploads[uid] = up = new Upload { Name = Arg("name"), Folder = Arg("targetPath"), Size = (long)Body()["size"]!, Conflict = Arg("conflict"), Owner = session.User };
                else if (up.Name != Arg("name") || up.Size != (long)Body()["size"]! || up.Folder != Arg("targetPath")) throw Refuse(409, "CONFLICT", "Upload id is in use");
                return Json(Status(uid, up));
            case "GET /api/uploads/status": return Json(Status(r.Query["id"], Find(r.Query["id"])));
            case "PUT /api/uploads/chunk":
                up = Find(r.Query["id"]);
                if (long.Parse(r.Headers.GetValues("X-Upload-Offset").Single()) != up.Data.Length) throw Refuse(409, "CONFLICT", $"Offset mismatch, expected {up.Data.Length}");
                if (raw.Length > ChunkBytes) throw Refuse(413, "REQUEST_TOO_LARGE", "Chunk too large");
                up.Data.Write(raw);
                return Json(Status(r.Query["id"], up));
            case "POST /api/uploads/complete":
                up = Find(Arg("id"));
                if (up.Data.Length != up.Size) throw Refuse(409, "CONFLICT", "Upload is incomplete");
                var target = Join(up.Folder, up.Name);
                if (up.Conflict != "overwrite") target = Free(target);
                Files[target] = new Entry(up.Data.ToArray(), DateTimeOffset.UtcNow);
                Uploads.Remove(Arg("id"));
                return Json(new { success = true, name = Name(target), path = target });
            case "DELETE /api/uploads/cancel": Uploads.Remove(Arg("id")); return Json(new { success = true });
            default: throw Refuse(404, "NOT_FOUND", "Not found");
        }

        string Token() => r.Headers.TryGetValues("X-CSRF-Token", out var t) ? t.First() : "";
        object Step() => new { method = "sms", phoneEnding = "78", codeLength = 6, smsAvailable = true, codeSent = false, resendIn = 0, expiresIn = 900 };
        Upload Find(string key) => Uploads.TryGetValue(key, out var u) ? u : throw Refuse(404, "NOT_FOUND", "Upload not found");
        object Status(string key, Upload u) => new { id = key, name = u.Name, size = u.Size, received = u.Data.Length, complete = u.Data.Length == u.Size, chunkBytes = ChunkBytes };
        HttpResponseMessage Send(string file, HttpRequestHeaders? ranged)
        {
            if (!Files.TryGetValue(file, out var f)) throw Refuse(404, "NOT_FOUND", "File not found");
            var modified = DateTimeOffset.FromUnixTimeSeconds(f.Modified.ToUnixTimeSeconds());
            if (ranged?.Range?.Ranges.Single() is { } range && (ranged.IfRange?.Date is null || ranged.IfRange.Date == modified))
            {
                var from = range.From ?? 0;
                // As the server does: never more than 8 MiB in one answer.
                var last = Math.Min(Math.Min(range.To ?? long.MaxValue, f.Bytes.LongLength - 1), from + (8 << 20) - 1);
                return new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(f.Bytes, (int)from, (int)(last - from + 1)) { Headers = { ContentRange = new ContentRangeHeaderValue(from, last, f.Bytes.LongLength), LastModified = modified } },
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(f.Bytes) { Headers = { LastModified = modified } } };
        }
    }

    /// <summary>An answer that breaks off after so many bytes.</summary>
    public static HttpResponseMessage CutShort(HttpResponseMessage whole, int after)
    {
        var bytes = whole.Content.ReadAsByteArrayAsync().Result;
        var cut = new HttpResponseMessage(whole.StatusCode) { Content = new StreamContent(new Breaking(bytes, after)) };
        cut.Content.Headers.ContentLength = bytes.Length;
        cut.Content.Headers.ContentRange = whole.Content.Headers.ContentRange;
        return cut;
    }

    private sealed class Breaking(byte[] bytes, int after) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> into, CancellationToken ct = default) =>
            Position >= after ? throw new HttpIOException(HttpRequestError.ResponseEnded, "cut") : base.ReadAsync(into[..(int)Math.Min(into.Length, after - Position)], ct);
    }
}
