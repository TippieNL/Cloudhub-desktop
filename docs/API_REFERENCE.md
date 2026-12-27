# CloudHub 2 API reference (as used by CloudHub Desktop)

Source of truth: `public/index.php` and `src/` in `TippieNL/Cloudhub-2` at commit `067fcf9`.
Everything marked **verified** was also exercised over HTTP against a throwaway copy of that
server (PHP 8.3, MariaDB 10.11). Nothing here is inferred from names or documentation alone.

## Addressing

Every request uses the portable front-controller form, as the web and Android clients do:

```
{base}/?route=%2Fapi%2Ffiles%2Flist&path=%2FPhotos
```

* It works with and without URL rewriting, and in a subdirectory install.
* The slash before `?` is required. Without it a web server answers 301, and following that
  redirect turns a `POST` into a `GET`. The client therefore never follows redirects on API calls.
* Paths are virtual, rooted at `/`. `..`, control characters, drive letters and the root names
  `.trash`, `.thumbnails`, `.versions` are refused.

## Session, CSRF and roles

| Topic | Behaviour |
|---|---|
| Session | Cookie `cloudhub_session`, `HttpOnly`, `SameSite=Lax`, `Secure` when the server considers itself HTTPS. No expiry, so persisting it is the client's job. |
| Lifetime | Idle 60 min, absolute 12 h by default (`SESSION_IDLE_SECONDS`, `SESSION_ABSOLUTE_SECONDS`). |
| Rotation | Every 15 min the server sends a new cookie value. The old one works for 60 s more. |
| CSRF | Header `X-CSRF-Token` on everything except `GET`, `HEAD`, `OPTIONS`. The token comes from `/api/auth/status`, `/login` and `/two-factor/verify`, and changes when the session is created or signed in. A wrong one is **419 `CSRF_FAILED`**. |
| Login | `POST /api/auth/login` needs no CSRF token. |
| Roles | `viewer` reads; `editor` also writes; `admin` also manages users, storage and the audit trail. The server re-reads role and enabled state at most once a minute. |
| Order of checks | 401 (not signed in), then 419 (CSRF), then 403 (role). |

Writes a **viewer** may still make: `download-zip`, `favorites`, `users/me/password`,
`users/me/two-factor/*`, `thumbnail/video`. Every other non-read needs `editor`.

> **Mismatch in the server's README (verified):** it says viewers can create share links.
> The guard does not exempt `/api/shares/create`, so a viewer gets 403. The desktop app hides
> sharing for viewers, matching what the server does.

## Errors

```json
{"error":{"code":"CONFLICT","message":"…","details":{}},"requestId":"9e7ae4e61d4fc8a2"}
```

| Status | Code | Client reaction |
|---|---|---|
| 400 | `BAD_REQUEST`, `INVALID_JSON` | Show the message |
| 401 | `UNAUTHORIZED` | Session ended: sign in again |
| 401 | `TWO_FACTOR_REQUIRED` | Password was right; ask for the code |
| 401 | `TWO_FACTOR_EXPIRED` | Ask for the password again |
| 403 | `FORBIDDEN` | Not permitted; never retried |
| 404 / 410 | `NOT_FOUND`, `GONE` | Item is gone |
| 409 | `CONFLICT` | Name taken, or upload offset mismatch |
| 413 | `REQUEST_TOO_LARGE` | Over a limit; permanent |
| 415 | `UNSUPPORTED_MEDIA_TYPE` | No inline preview for this file |
| 419 | `CSRF_FAILED` | Refresh the token once and retry once |
| 422 | `VALIDATION_FAILED`, `TWO_FACTOR_CODE_INVALID` | Show the message; `details.attemptsLeft` |
| 429 | `RATE_LIMITED`, `TWO_FACTOR_LOCKED`, `…_RESEND_COOLDOWN`, `…_SMS_LIMIT` | Wait; `Retry-After` / `details.retryAfter` for the two-factor ones |
| 503 | `HTTPS_REQUIRED`, `SMS_NOT_CONFIGURED`, `SMS_UNAVAILABLE`, `NOT_AVAILABLE` | Show the message |
| 507 | `INSUFFICIENT_STORAGE` | Quota or store full; permanent for this upload |

Login throttle: 5 failures per user or 20 per address in 15 minutes, then 429. An automatic
sign-in must therefore never loop.

## Authentication

| Method and route | Body → answer |
|---|---|
| `GET /api/auth/status` | → `{authenticated, user:{id,username,role}\|null, csrfToken, twoFactor?}`. Public. |
| `POST /api/auth/login` | `{username,password}` → `{success,user,csrfToken}`, or 401 with `twoFactor` and a **new** `csrfToken` |
| `POST /api/auth/two-factor/send` | → `{sent,phoneEnding,expiresIn,resendIn,codeLength}`. No SMS is sent until this is called. |
| `POST /api/auth/two-factor/verify` | `{code}` **or** `{recoveryCode}` → `{success,user,csrfToken,recoveryCodesLeft?}` |
| `POST /api/auth/two-factor/cancel` | → `{success}` |
| `POST /api/auth/logout` | → `{success}` |

`twoFactor`: `{method,phoneEnding,codeLength,smsAvailable,codeSent,resendIn,expiresIn}`.
The half-finished sign-in lapses after 15 minutes.

## Files

| Method and route | Notes |
|---|---|
| `GET /api/files/config` | `{readOnly,allowDelete,allowOverwrite,maxUploadMb,maxUploadFiles,chunkMb,retryCount,conflict,…}` |
| `GET /api/files/list?path=` | Array of rows `{name,path,isDirectory,size,modified,extension?,hasThumbnail?}`. Whole folder in one answer; no paging. |
| `GET /api/files/search?q=&path=&limit=` | Names only, case-insensitive, recursive. 2–255 characters, limit ≤ 500, stops after 20 000 entries and then says `truncated`. |
| `GET\|HEAD /api/files/download?path=` | Attachment, streamed. **Ignores `Range`: always 200 with the whole file (verified).** |
| `POST /api/files/download-zip` | `{files:[≤500 paths]}`. Files and folders. The archive is built on the server's temp disk **before the first byte is sent**. |
| `GET\|HEAD /api/files/stream?path=` | Video and audio by extension. Honours `Range`, `If-Range`, `ETag`; **at most 8 MiB per range answer**. 415 otherwise. |
| `GET\|HEAD /api/files/preview?path=` | Images, audio, PDF by detected type; text and source as `text/plain`. Same range rules. Video and anything else: 415. |
| `GET /api/files/subtitles?path=` | `{path,tracks:[{id,path,name,label,language,forced,hearingImpaired,format,size,url}]}` |
| `GET /api/files/subtitle?path=` | Always WebVTT; SRT is converted by the server. |
| `POST /api/files/mkdir` | `{path}`. The parent must exist. 409 if the name exists. |
| `POST /api/files/rename` | `{oldPath,newPath}` → `{path,name,message}`. A taken name becomes `name (2)`, so **use the returned path**. |
| `POST /api/files/move`, `/copy` | `{paths:[≤500],destination}` → `{success,completed,failed:[{path,message}]}`. Always 200, failures are per item. |
| `DELETE /api/files/delete` | `{path}`, one item → `{trashed,id?,message}`. `trashed:false` means permanently deleted. |

## Thumbnails

* `GET /api/thumbnail?path=` → WebP, longest side ≤ 300 px, cacheable for a year. Images only
  (`jpg jpeg png gif webp bmp`); a video returns 404 unless some client contributed a frame,
  which the listing announces as `hasThumbnail`.
* `POST /api/thumbnail/video` `{path,image}` contributes such a frame.

## Resumable uploads

1. `POST /api/uploads/init` `{uploadId,targetPath,name,size,conflict}` →
   `{id,name,size,received,complete,chunkBytes}`.
   `uploadId` is chosen by the client, `[A-Za-z0-9_-]{8,128}`. Calling it again with the same id
   resumes. The same id with another name, size or folder is 409.
2. `PUT /api/uploads/chunk?id=` with header `X-Upload-Offset` and the raw bytes, at most
   `chunkBytes` → the same status plus `serverMs`. The offset must equal what the server holds,
   otherwise 409.
3. `GET /api/uploads/status?id=` → the same status. 404 once completed, cancelled or expired.
4. `POST /api/uploads/complete` `{id}` → `{success,name,path}`. The name can differ from the one
   asked for.
5. `DELETE /api/uploads/cancel` `{id}` → `{success}`.

Facts that shape the client:

* `conflict` (`rename`, `overwrite`, `reject`) is fixed by the **first** `init` and only applied by
  `complete`. `reject` and a forbidden `overwrite` therefore fail after every byte was sent
  (verified), so the client checks for conflicts before it starts.
* If the answer to `complete` is lost, asking again gives 404 although the file is there
  (verified). The client then looks for the file in the target folder.
* `overwrite` keeps the replaced file as a version.
* Sessions belong to one account and are removed after 24 idle hours.
* A size of 0 is valid: `init`, then `complete` (verified).
* Quota is checked in `init` (507).

## Favorites, trash, versions

| Method and route | Notes |
|---|---|
| `GET /api/favorites` | `{favorites:[row + favoritedAt],limit}`. Files only. |
| `POST` / `DELETE /api/favorites` | `{path}`. Both are idempotent. |
| `GET /api/trash` | `{enabled,retentionDays,entries:[{id,name,originalPath,isDirectory,bytes,files,deletedAt,deletedBy}]}` |
| `POST /api/trash/restore` | `{id}` → `{path,message}`; may land beside a taken name |
| `POST /api/trash/purge` | `{id}` or `{all:true}` → `{purged,message}` |
| `GET /api/files/versions?path=` | `{enabled,retentionDays,maxPerFile,versions:[{id,name,bytes,keptAt,keptBy}]}` |
| `GET /api/files/versions/download?path=&id=` | No range support |
| `POST /api/files/versions/restore` | `{path,id}`. The current file becomes a version itself. |
| `DELETE /api/files/versions` | `{path,id}` |

Versions follow the path: renaming or moving a file leaves its history behind.

## Sharing

| Method and route | Notes |
|---|---|
| `POST /api/shares/create` | **editor**. `{filePath,expiresInHours}` (0 = never, max 8760) → `{token,url,pageUrl,name,kind,expiresAt}`. A live link with the same lifetime is reused. Files only. |
| `GET /api/shares/list` | **admin only** |
| `DELETE /api/shares/revoke` | **editor**. `{token}`. Any editor who knows the token can revoke it. |

Links use the host name of the request that created them. A link made over `http://192.168.…`
only works on that network.

## Storage, users, audit

| Method and route | Notes |
|---|---|
| `GET /api/storage/me` | Any account: own use and quota, store and disk totals, trash, versions. Cached figures. |
| `GET /api/storage/usage[&refresh=1]` | **admin**. Adds `folders[]`, `largest[]`, `byType{}`, `byUser[]`. `byType` is `[]` when empty. |
| `GET /api/users` | **admin**. `[{id,username,role,isActive,createdAt,lastLoginAt,twoFactorEnabled}]` |
| `POST /api/users` | **admin**. `{username,password≥12,role}` |
| `PATCH /api/users/{id}` | **admin**. Any of `{role,isActive,password}` |
| `DELETE /api/users/{id}` | **admin**. Not yourself, not the last administrator (409). |
| `DELETE /api/users/{id}/two-factor` | **admin**. `{currentPassword}` |
| `POST /api/users/me/password` | `{currentPassword,newPassword≥12}` |
| `GET /api/users/me/two-factor` | `{available,enabled,phoneEnding,recoveryCodesLeft,…}` |
| `POST /api/users/me/two-factor/start\|resend\|confirm\|cancel` | `start {action:phone\|disable\|recovery,currentPassword,phone?,method?}`, then `confirm {code}` or `{recoveryCode}`. New recovery codes are shown once. |
| `GET /api/security/events?limit=` | **admin**. Newest first, ≤ 200, no paging. `created_at` is UTC without a zone. |

## WebDAV

`/webdav` uses the same session cookie, CSRF header and roles. There is no Basic or Digest
authentication, so Windows cannot map it as a network drive. `Depth: infinity` is treated as 1,
`GET` ignores `Range`. The desktop app does not need it.

## Not used

`/api/files/upload` (legacy multipart), `/api/servers/*` (records only; files always live in the
local store), `/api/uploads/cleanup` (the server does it on every `init`), `/api/duplicates*`.
