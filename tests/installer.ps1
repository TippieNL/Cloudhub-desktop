<#
.SYNOPSIS
  Installs, updates and removes CloudHub Desktop, starts the portable version, and checks what is left behind.

.DESCRIPTION
  Works on the real profile of whoever runs it, so only for a build machine or a virtual one.

.EXAMPLE
  pwsh tests/installer.ps1 -Setup artifacts/release/CloudHubDesktop-1.0.0-x64-setup.exe
#>
param([Parameter(Mandatory)] [string] $Setup, [string] $Portable, [switch] $Force)
$ErrorActionPreference = 'Stop'
if (-not $env:CI -and -not $Force) { throw 'This removes the CloudHub Desktop you use, with its settings. Run it on a virtual machine, or with -Force.' }
$Setup = (Resolve-Path $Setup).Path
$app = "$env:LocalAppData\Programs\CloudHub Desktop"
$exe = "$app\CloudHubDesktop.exe"
$data = "$env:LocalAppData\CloudHub Desktop"
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

function Show-Logs {
    cmdkey /list
    Get-ChildItem "$env:TEMP\Setup Log*" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1 | Get-Content -Tail 30
    if (Test-Path "$data\errors.log") { Get-Content "$data\errors.log" }
}
function Check([string] $what, [scriptblock] $test) {
    for ($i = 0; $i -lt 40; $i++) { if (& $test) { "ok      $what"; return }; Start-Sleep -Milliseconds 500 }
    Show-Logs
    throw "FAILED  $what"
}
# Not with -Wait, which would also wait for the app that an update starts again.
function Install { $p = Start-Process $Setup '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /LOG' -PassThru; if (-not $p.WaitForExit(180000)) { Show-Logs; throw 'The installer did not end.' }; if ($p.ExitCode) { Show-Logs; throw "The installer ended with code $($p.ExitCode)." } }
function Running { @(Get-Process CloudHubDesktop -ErrorAction SilentlyContinue) }

Install
Check 'the program is there' { Test-Path $exe }
Check 'it is in the Start menu' { Test-Path "$env:AppData\Microsoft\Windows\Start Menu\Programs\CloudHub Desktop.lnk" }
Check 'the version is right' { (Get-Item $exe).VersionInfo.ProductVersion -like "$(([xml](Get-Content "$PSScriptRoot/../Directory.Build.props")).Project.PropertyGroup.Version)*" }
Check 'a silent installation starts nothing' { -not (Running) }

Start-Process $exe
Check 'it starts and shows a window' { (Running).MainWindowTitle -eq 'CloudHub Desktop' }
Start-Sleep 2
Check 'without trouble' { -not (Test-Path "$data\errors.log") }
$first = (Running).Id
Start-Process $exe -Wait
Check 'a second start hands over to the first' { (Running).Count -eq 1 -and (Running).Id -eq $first }

Install
Check 'an update stops the app and starts it again' { (Running).Count -eq 1 -and (Running).Id -ne $first }
$p = Start-Process $exe '--quit' -PassThru -Wait
Check 'it stops when asked' { $p.ExitCode -eq 0 -and -not (Running) }

if (-not (Test-Path $run)) { New-Item $run | Out-Null }
Set-ItemProperty $run 'CloudHub Desktop' "`"$exe`" --background"
Start-Process cmdkey '/generic:"CloudHub Desktop/test/password" /user:test /pass:test' -Wait -NoNewWindow
Set-Content "$data\kept.txt" 'kept'
Start-Process $exe
Check 'it runs while being removed' { (Running).Count -eq 1 }
Start-Process "$app\unins000.exe" '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait
Check 'the program is gone' { -not (Test-Path $app) -and -not (Running) }
Check 'it no longer starts with Windows' { -not (Get-ItemProperty $run).'CloudHub Desktop' }
Check 'without asking, settings stay' { Test-Path "$data\kept.txt" }
Check 'and so do passwords' { cmdkey /list | Select-String 'CloudHub Desktop/test' }

Install
$p = Start-Process $exe '--forget-everything' -PassThru -Wait
Check 'settings and passwords go when asked' { $p.ExitCode -eq 0 -and -not (Test-Path $data) -and -not (cmdkey /list | Select-String 'CloudHub Desktop/') }
Start-Process "$app\unins000.exe" '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait
Check 'and the program too' { -not (Test-Path $app) }

if ($Portable) {
    $folder = "$env:TEMP\CloudHub portable"
    Expand-Archive $Portable $folder -Force
    $exe = (Get-ChildItem $folder -Recurse -Filter CloudHubDesktop.exe).FullName
    Start-Process $exe
    Check 'the portable version starts and shows a window' { (Running).MainWindowTitle -eq 'CloudHub Desktop' }
    $p = Start-Process $exe '--quit' -PassThru -Wait
    Check 'it stops when asked too' { $p.ExitCode -eq 0 -and -not (Running) }
    Check 'its settings are beside it' { Test-Path "$(Split-Path $exe)\data\settings.json" }
    Check 'and nothing is in the profile' { -not (Test-Path $data) }
    Remove-Item $folder -Recurse -Force
}
