# Feature matrix

Backend support for each requested feature, and what the desktop app does with it.

**Full**: the API does it. **Partial**: works with the stated limit. **Client**: done in the app,
no API needed. **No**: needs a backend change, listed at the end.

| Feature | Backend | Desktop behaviour |
|---|---|---|
| Browse, create folder, rename, move, copy | Full | Server-chosen names after a clash are shown |
| Delete | Full | One request per item; the app says "trash" or "permanently" from the server's answer |
| Bulk operations | Full | Move and copy in batches of ≤ 500; partial failures are listed per item |
| Search | Partial | Names only, ≤ 500 results and ≤ 20 000 entries walked. The app says when results are cut off |
| Sort, filter, grid and list view | Client | Natural number order ("File 2" before "File 10") |
| Favorites | Full | Files only, as the server does |
| **Recent files** | **No** | Files opened, uploaded or downloaded with *this app*, kept per profile |
| Thumbnails, images | Full | JPG, PNG, GIF, WebP, BMP. AVIF and SVG have no server thumbnail |
| Thumbnails, video | Partial | Shown when a CloudHub client already contributed a frame, else an icon |
| Resumable upload, pause, retry | Full | Survives an app restart |
| Upload conflict handling | Partial | The policy is fixed at `init`, so the app checks and asks before sending |
| Folder upload | Client | Folders are created one by one |
| Download, streamed to disk | Full | Written to a partial file, renamed when complete |
| **Resume an interrupted download** | **Partial** | Video, audio, images, PDF and text resume. Other types restart, because `/download` ignores `Range` |
| ZIP download | Partial | The server builds the archive first, so there is no progress until it starts sending |
| Folder download | Client | Folder by folder, without a ZIP and without its disk use on the server |
| Image viewer | Full | Decoding uses Windows' codecs |
| Video and audio streaming, seeking | Full | Range requests, 8 MiB each. Codec support is Windows' |
| Subtitles | Full | WebVTT from the server, drawn by the app |
| PDF and text preview | Full | Windows' own PDF renderer; the first 512 KB of long text files |
| Share links: create, expiry, revoke | Full | Editors and administrators |
| **List my share links as editor** | **No** | Administrators see all links. Editors see the ones made with this app on this PC |
| Share a folder | No | Not offered |
| Trash, restore, empty | Full | |
| Versions: list, download, restore, delete | Full | |
| Storage overview | Full | Own figures for everyone, breakdown for administrators |
| Users, roles, password reset, 2FA reset | Full | Administrators |
| Security events | Partial | The last 200; the API has no paging or filter, so filtering is local |
| Change own password, SMS 2FA, recovery codes | Full | |
| Session expiry | Full | Signs in again once if the password was saved, else asks |
| WebDAV as a network drive | No | The server only accepts its own session cookie |

## Smallest backend changes that would lift a limit

None of these has been made. Each is additive and would not break the web or Android client.

1. **Resume every download.** In the `/api/files/download` route, replace the header block and
   `readfile($f)` with the function the other routes already use:
   `serve_file_range($f, mime_type($f), 'attachment', $method);`
   Attachments are not cut to 8 MiB, so a plain request still gets the whole file. The same line
   works for `/api/files/versions/download`.
2. **Recent files.** A read-only `GET /api/files/recent?limit=` that walks with the existing
   `FileService::eachFile()` and keeps the newest N, cached like `/api/storage/usage`.
3. **An editor's own links.** Let `/api/shares/list` answer non-administrators with
   `WHERE created_by = ?` instead of 403.
4. **Viewers and sharing.** Either add `/api/shares/create` to `$writeExemptPost`, or correct the
   README. The two disagree today.

## How it was tested

Every push runs all of this in GitHub Actions, always against a CloudHub server made for the test and
thrown away afterwards:

| Test | Covers |
|---|---|
| Unit tests, with a server in memory | Sign-in, cookies, CSRF, expired sessions, two-step verification, uploads that break off, downloads, permissions, errors |
| Live tests | The same against the real PHP code and database |
| UI test, on Windows Server 2025 and Windows 11 | The real app, worked with mouse and keyboard: every page, the viewer, dragging in and out, transfers, notifications, taskbar, tray, starting with Windows, two-step verification, the rights of a viewer |
| Installer test | Installing, updating, removing, and the portable version |

**Not tested**, because no machine was at hand for it:

- Windows 10. The app is built for it and avoids what it lacks, but it has not run there. The Windows 11
  machine has an ARM processor, which runs the 64-bit Intel version through emulation.
- Sound. Build machines have no sound card, so music gets as far as its title there and nobody has heard a film.
- Dragging to and from Explorer itself, which runs with other rights on the build machines. Dragging was
  tested with another program that uses the same format.
- A real text message. The code was taken from the test server's log.
- A server on a phone, and one behind HTTPS with a public certificate.
- Two screens, and screens with a scale other than 100%.
