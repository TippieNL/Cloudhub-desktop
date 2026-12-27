# Architecture

CloudHub Desktop is a native WinUI 3 client for an existing CloudHub 2 server. It adds nothing to the
server and needs no change in it. What the server offers is in [API_REFERENCE.md](API_REFERENCE.md),
what the app makes of it in [FEATURE_MATRIX.md](FEATURE_MATRIX.md).

## The server, briefly

| Topic | How CloudHub 2 does it |
|---|---|
| Application | One PHP front controller (`public/index.php`) with all routes, services in `src/Services`, no framework |
| Files | Ordinary files under one storage root. The disk is the truth; the database holds no file list. |
| Database | MySQL/MariaDB: users, roles, throttling, favorites, share links, trash and version records, uploads, audit trail, SMS challenges |
| Sessions | PHP session cookie `cloudhub_session`, rotated every 15 minutes, idle 1 h, absolute 12 h |
| Protection | CSRF header on every write, role check per route, path checks in `FileService`, login throttle |
| Transfers | Chunked resumable uploads with one offset per upload; range requests on the preview and stream routes, not on download |
| Clients | Web interface, WebDAV for clients that can hold a session, and a native Android client that uses the same API |

On a phone the server has only a few PHP workers and one flash disk. That is why this app keeps
connections few, never leaves a response half read, and makes room for playback.

## Projects

```
src/CloudHub.Core       net10.0, no UI and no Windows API: runs and is tested on any system
  Abstractions/         what the platform has to provide (credentials, encryption, network, UI thread, dialogs)
  Models/               what the API sends
  Helpers/              paths, names, formatting, sorting, WebVTT
  Services/             one per area of the API, plus settings, history and previews
  Services/Transfers/   upload and download engines, the queue
  ViewModels/           everything a page shows and does, without knowing how it looks
src/CloudHub.Desktop    WinUI 3: windows, pages, controls, and the Windows side of the abstractions
tests/CloudHub.Core.Tests   unit tests with a server in memory; live tests against a disposable CloudHub
tests/CloudHub.Desktop.UiTests   works the real app with mouse and keyboard, against the same disposable server
tests/server            makes that server from a checkout of CloudHub 2
build, installer        the installer and the portable version
```

The split is what makes the logic testable: no page contains a request, a rule or a file operation,
and the core cannot reach for a window.

## Services

| Service | Responsibility |
|---|---|
| `ApiService` | The only class that sends requests. Cookie, CSRF, time-outs, errors, one repair of an expired token or session |
| `AuthenticationService` | Sign-in, two-step verification, saved servers, kept sessions, renewal |
| `FileService` | List, search, create, rename, move, copy, delete; announces which folders changed |
| `UploadService`, `DownloadService` | The protocol for one transfer |
| `TransferManager` | Queue, limits, pause and resume, conflicts, persistence, progress |
| `PreviewService` | Ranged reading, text, thumbnails and their cache, subtitles |
| `FavoritesService`, `SharingService`, `TrashService`, `VersionService` | Their part of the API |
| `StorageService`, `AccountService`, `AdminService` | Usage, own account, users and audit trail |
| `RecentService` | Local history, since the server has none |
| `SettingsService` | One JSON file, no secrets |
| `NotificationService` | Windows notifications for finished transfers (in the desktop project) |

All are singletons behind interfaces, put together in `App.xaml.cs` with
`Microsoft.Extensions.DependencyInjection`.

## Decisions

**Requests.** `/?route=…`, never followed redirects. Every failure becomes an `ApiException` (the server
refused, with its own words) or a `ConnectionException` (no usable answer, with the reason). Neither is
swallowed; what the person can't act on, such as a missing thumbnail, is shown as its absence.

**Expired sessions.** On a 401 the client asks for its status, and signs in again once with the saved
password if there is one. All requests that failed together share that one attempt, because five
failures lock the account. If the password no longer works it is deleted and the person is asked.
With two-step verification the person is always asked.

**The session cookie** is accepted only in answer to a request that carried the current one. PHP
answers a request on an ended session with a new empty session; arriving late, that would otherwise
replace the renewed one. (Found by a test that failed one time in four.)

**Secrets.** Password (only with "stay signed in") and session cookie are in the Windows Credential
Manager. Share links made by an editor are kept encrypted with DPAPI, since a link is a key.
The settings file holds neither. `errors.log` holds faults in the app itself, for a bug report; messages
and addresses in them never contain a password, cookie or token.

**TLS.** Windows validates certificates; there is no switch to ignore errors and no pinning. A private
certificate authority is trusted by installing it in Windows, and the error message says so.

**Uploads.** The server's count of received bytes is the only one that matters, so after any doubt the
client asks again and continues from the answer. Bodies are read from disk while they are sent. The
chunk size aims at two seconds per chunk. If the answer to `complete` is lost, the client checks
whether the upload is gone and the file is there, rather than sending it twice. A file that changed on
this PC in the meantime starts over. Name conflicts are settled before the first byte, because the
server only notices them after the last.

**Downloads** go to a `.cloudhub-part` file beside the destination and are renamed when whole. The
download route ignores ranges, so after an interruption video, audio, images, PDF and text continue
through the preview routes with `Range` and `If-Range`; anything else has to start again.

**Playback** reads one block at a time and keeps recent blocks in memory. One open response for a whole
film would be simpler, but a paused film would then occupy one of the phone's few PHP workers.

**Recent files** are a local list. The Android app does the same.

**Rights.** Buttons follow the role and the server's switches, but only as a courtesy: every request is
made as if it may be refused, and a refusal is shown.

## Windows side

| Topic | Choice |
|---|---|
| Framework | .NET 10 (LTS), Windows App SDK 2.x, referenced by component so that no AI or widget libraries are shipped |
| Packaging | Unpackaged and self-contained: nothing has to be installed first |
| Minimum | Windows 10 version 1809 (build 17763), x64. Mica needs Windows 11; Windows 10 gets acrylic |
| Media | Windows' own `MediaPlayer` on a ranged stream; PDF with `Windows.Data.Pdf` |
| Notifications | Classic toast API with a registered app id. The Windows App SDK variant reports "unsupported" in elevated processes |
| Dragging to Explorer | OLE virtual files: Explorer pulls the contents while it copies, so nothing is downloaded before the drop. Files only; a folder is saved with Download |
| The mouse while dragging out | WinUI has mouse input sent as pointer messages, which the drag and drop of Windows does not listen to: the drag would never end. For its duration `DragOut` tells the window that has captured the mouse where the mouse is |
| Tray, taskbar, startup | `Shell_NotifyIcon`, `ITaskbarList3`, the `Run` key of the current user |
| One app per settings folder | A second start hands over to the first, which comes forward. If that one is just closing, the second waits until it has gone and takes its place |
| Hiding in the tray | Only while there is an icon to bring the window back with; otherwise closing the window closes the app |
| Work for the window's thread | Goes through `DispatcherQueue.Run`, which writes a fault to `errors.log`. An exception thrown out of the queue itself ends the app without a trace |
| Closing | Settings and transfers are saved, then the process ends at once. Letting every library clean up made Windows' PDF library crash on PCs without a graphics card |

### Rights

Windows separates programs with ordinary rights from those of an administrator, and that shows in
four places. None matters on a normal PC, where Explorer and the app have the same rights:

- Run as administrator, WinUI takes no drag and drop at all
  ([microsoft-ui-xaml #7690](https://github.com/microsoft/microsoft-ui-xaml/issues/7690)).
- With fewer rights than Explorer, dragging between the two, the progress on the taskbar and the tray
  icon don't work. Build machines run Explorer as administrator, so the UI test starts the app with
  ordinary rights, and a second one as administrator for just those steps.
