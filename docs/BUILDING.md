# Building and testing

## What you need

| For | Needed |
|---|---|
| Building the app | Windows 10 or 11 (64-bit) and the [.NET 10 SDK](https://dotnet.microsoft.com/download). Visual Studio is optional |
| The installer | [Inno Setup 6](https://jrsoftware.org/isinfo.php): `winget install JRSoftware.InnoSetup` |
| The unit tests | The .NET 10 SDK, on Windows, Linux or macOS |
| The live and UI tests | PHP 8.2+, MySQL or MariaDB, PowerShell 7 and a checkout of CloudHub 2 |

The core library and its tests build anywhere. The app itself only builds on Windows, because the
XAML compiler runs nowhere else.

## Build and run

```powershell
dotnet build src/CloudHub.Desktop -p:Platform=x64
dotnet run --project src/CloudHub.Desktop -p:Platform=x64
```

Set `CLOUDHUB_DESKTOP_DATA` to a folder to run it with settings of its own, next to the CloudHub
Desktop you use every day.

## Make a release

1. Change `<Version>` in `Directory.Build.props`. It is the only place with the version.
2. Run `pwsh build/package.ps1`.

`artifacts/release` then holds:

| File | What |
|---|---|
| `CloudHubDesktop-<version>-x64-setup.exe` | Installer, per user, no administrator rights needed |
| `CloudHubDesktop-<version>-x64-portable.zip` | Unpack and run; settings stay in the folder |
| `SHA256SUMS.txt` | Checksums of both |

Both contain .NET and the Windows App SDK, so the PC needs nothing else. Every push also makes them
in GitHub Actions, as the artifact `release` of the *Build* workflow.

**Why no MSIX?** Windows only installs an MSIX that is signed with a certificate the PC trusts. That
takes a paid certificate or a step with administrator rights on every PC. The installer needs neither.
Without a certificate, SmartScreen does warn the first time ("More info", then "Run anyway"). Signing
both files with `signtool` after `package.ps1` removes that.

## Tests

### Unit tests

```powershell
dotnet test tests/CloudHub.Core.Tests
```

These use a fake server in memory. The live tests are skipped unless a test server is set up.

### A CloudHub server that can be thrown away

Never point tests at the CloudHub you use: they create, rename and delete. This script makes a
separate one from a checkout, with its own database server, files and accounts:

```powershell
tests/server/start.ps1 -Source ..\Cloudhub-2     # in PowerShell 7; also sets the variables the tests look for
tests/server/start.ps1 -Stop
```

It copies the checkout to a temporary folder and leaves the checkout itself alone. The server listens
on this PC only. The live and UI tests refuse any address that is not this PC.

In the same window, `dotnet test` then includes the live tests: sign-in, two-step
verification, uploads that are interrupted and resumed, downloads, versions, trash, shares,
permissions and account management, against the real PHP code.

### UI test

```powershell
dotnet publish src/CloudHub.Desktop -c Release -p:Platform=x64 -o artifacts/app
dotnet run --project tests/CloudHub.Desktop.UiTests -c Release -- artifacts/app/CloudHubDesktop.exe pictures
```

It starts the real app, works it with mouse and keyboard, and saves a picture of every step. Keep
your hands off the PC while it runs.

GitHub Actions runs it on Windows Server 2025 and on Windows 11. The first has no WebP or AVIF
decoder, so there the thumbnails stay icons and the app explains what is missing; the second has them.

### Installer test

`tests/installer.ps1` installs, updates and removes the app, and starts the portable version. It uses the real user profile, so it only
runs on a build machine, or elsewhere with `-Force`.
