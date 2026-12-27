# CloudHub Desktop

A native Windows app for a [CloudHub 2](https://github.com/TippieNL/Cloudhub-2) file server. It works
with the server as it is: nothing has to be installed or changed there.

![A folder with pictures, as tiles](docs/images/files.png)

- **Files** like in Explorer: list and tiles, search, sort, filter, drag and drop, copy and paste, right-click menus
- **Transfers** that survive a lost connection and a restart: several at once, pause, resume, retry, name conflicts
- **Viewer** for pictures, film with subtitles, music, PDF, text and code, played from the server without downloading first
- **Favorites, share links, trash and versions**, storage overview, and user management for administrators
- **Several servers**, on the local network or over HTTPS, with two-step verification by text message
- **Windows**: notifications, progress on the taskbar, tray icon, dark and light, starts with Windows if you want

| A film with subtitles | Transfers | Dark |
|---|---|---|
| ![A film playing from the server](docs/images/film.png) | ![An upload with its speed and time left](docs/images/transfers.png) | ![The same folder as a list, in the dark theme](docs/images/dark.png) |

## Install

You need Windows 10 version 1809 or later, or Windows 11, 64-bit. Nothing else.

Download one of these from the release:

| File | For |
|---|---|
| `CloudHubDesktop-…-x64-setup.exe` | Most people. Installs for you only, without administrator rights |
| `CloudHubDesktop-…-x64-portable.zip` | A USB stick or a PC where you can't install. Unpack it and start `CloudHubDesktop.exe` |

The files are not signed, so Windows shows "Windows protected your PC" the first time. Choose
**More info**, then **Run anyway**. `SHA256SUMS.txt` lets you check the download:
`Get-FileHash .\CloudHubDesktop-…-setup.exe`.

**Updating:** run the newer installer over the old one. It stops the app, keeps your settings and
unfinished transfers, and replaces the program. For the portable version, unpack the new one over the
old folder and keep the folder `data`.

**Removing:** Windows Settings › Apps › CloudHub Desktop. It asks whether your settings and saved
passwords should go too.

## Connect

Enter the address you use for CloudHub in the browser, for example `https://files.example.com`, or
`192.168.1.20:8000` for a phone on your own network. The app warns when an
`http://` address is outside your own network, because others could then read your password and files.

With "Stay signed in" your password is kept in the Windows Credential Manager, never in a file.

## Good to know

| | |
|---|---|
| WebP, HEIC and AVIF pictures, some films | Windows does the decoding. Windows 11 has most of it; on Windows 10 the app names the free extension from the Microsoft Store that is missing |
| Interrupted downloads | Pictures, film, music, PDF and text continue where they stopped. Other files start again, because the server can't send part of them |
| Recent files | What you opened with this app on this PC. The server keeps no such list |
| Viewers | Can't make share links: the server refuses it |
| Run as administrator | Dragging into the app doesn't work then, a limit of WinUI. Copy and paste does |
| Folders | Can be dropped into the app and downloaded, but not dragged out to Explorer |

What the server supports in detail: [docs/FEATURE_MATRIX.md](docs/FEATURE_MATRIX.md).

## Keyboard

| Keys | |
|---|---|
| Ctrl+F · Ctrl+R or F5 | Search · refresh |
| Ctrl+U · Ctrl+Shift+N | Upload · new folder |
| Ctrl+A · Ctrl+C, X, V | Select all · copy, cut, paste |
| F2 · Delete · Enter | Rename · delete · open |
| Alt+Left, Right, Up | Back, forward, folder above |
| In the viewer | Left and Right for the next file, or to jump in film and music · Space plays and pauses · F full screen · Esc closes |

## Where it keeps things

Settings, the transfer list and thumbnails are in `%LocalAppData%\CloudHub Desktop`; the portable
version uses the folder `data` beside the program. If something goes wrong in the app itself, it is
written to `errors.log` there, without passwords or tokens.

## For developers

- [docs/BUILDING.md](docs/BUILDING.md): build, test and release
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md): how it is put together and why
- [docs/API_REFERENCE.md](docs/API_REFERENCE.md): the CloudHub 2 API, checked against the source and a running server
