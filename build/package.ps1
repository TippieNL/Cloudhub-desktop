<#
.SYNOPSIS
  Builds what people download: an installer and a portable version, both for 64-bit Windows.

.DESCRIPTION
  Needs the .NET 10 SDK and, for the installer, Inno Setup 6 (winget install JRSoftware.InnoSetup).
  The results are in artifacts/release, with a list of checksums.

.EXAMPLE
  pwsh build/package.ps1
#>
param(
    # Leave the installer out, for a PC without Inno Setup.
    [switch] $PortableOnly
)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot)
$version = ([xml](Get-Content Directory.Build.props)).Project.PropertyGroup.Version
$app = 'artifacts/app'; $release = 'artifacts/release'
foreach ($folder in $app, $release) { if (Test-Path $folder) { Remove-Item $folder -Recurse -Force } }
New-Item -ItemType Directory $release | Out-Null

dotnet publish src/CloudHub.Desktop -c Release -p:Platform=x64 -p:DebugType=none -o $app
if ($LASTEXITCODE) { throw 'The app could not be built.' }

if (-not $PortableOnly) {
    $iscc = (Get-Command iscc -ErrorAction SilentlyContinue).Source
    if (-not $iscc) { $iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe", "$env:LocalAppData\Programs\Inno Setup 6\ISCC.exe" | Where-Object { Test-Path $_ } | Select-Object -First 1 }
    if (-not $iscc) { throw 'Inno Setup 6 was not found. Install it with "winget install JRSoftware.InnoSetup", or use -PortableOnly.' }
    & $iscc /Q "/DAppVersion=$version" installer/CloudHubDesktop.iss
    if ($LASTEXITCODE) { throw 'The installer could not be made.' }
}

# The portable version is the same program with a file that tells it to keep its settings beside it.
$portable = "artifacts/CloudHubDesktop-$version-x64-portable"
if (Test-Path $portable) { Remove-Item $portable -Recurse -Force }
Copy-Item $app $portable -Recurse
Set-Content "$portable/portable.txt" "CloudHub Desktop keeps its settings in the folder ""data"" beside this file.`r`nWithout this file it keeps them in your Windows profile.`r`n`r`nPasswords are kept by Windows on this PC and don't travel along."
Compress-Archive $portable "$release/CloudHubDesktop-$version-x64-portable.zip" -CompressionLevel Optimal
Remove-Item $portable -Recurse -Force

Get-ChildItem $release -File | Get-FileHash -Algorithm SHA256 | ForEach-Object { "$($_.Hash.ToLowerInvariant())  $(Split-Path $_.Path -Leaf)" } | Set-Content "$release/SHA256SUMS.txt"
Get-ChildItem $release | Format-Table Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
