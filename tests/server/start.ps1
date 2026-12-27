<#
.SYNOPSIS
  Starts a CloudHub server that can be thrown away, to test CloudHub Desktop against.

.DESCRIPTION
  Copies a checkout of CloudHub 2, gives the copy a database server and a file store of its own, makes test
  accounts, and starts it at http://127.0.0.1:8900. The same installation also runs at port 8901, where text
  messages are "sent" to a file, so that signing in with a code can be tested.

  Nothing outside the work folder is touched: not the checkout, not a database that is already running, and no
  other CloudHub installation. Needs PHP 8.2 or later and MySQL or MariaDB, as programs only.

.EXAMPLE
  pwsh tests/server/start.ps1 -Source ..\Cloudhub-2
  pwsh tests/server/start.ps1 -Stop
#>
param(
    # A checkout of github.com/TippieNL/Cloudhub-2.
    [string] $Source,
    [string] $Folder = (Join-Path ([IO.Path]::GetTempPath()) 'cloudhub-test-server'),
    # How many small files to put in the folder "Many", to try long lists.
    [int] $Many = 3000,
    [switch] $Stop
)
$ErrorActionPreference = 'Stop'
$pids = Join-Path $Folder 'pids.txt'

function Stop-Server {
    if (-not (Test-Path $pids)) { return }
    # Only processes this script started, and only while they are still the same programs.
    foreach ($line in Get-Content $pids) {
        $id, $name = $line -split ' ', 2
        Get-Process -Id $id -ErrorAction SilentlyContinue | Where-Object ProcessName -eq $name | Stop-Process -Force
    }
    Start-Sleep -Milliseconds 800
    Remove-Item $pids
}

function Find-Program([string[]] $names, [string[]] $places) {
    foreach ($n in $names) { if ($found = Get-Command $n -CommandType Application -ErrorAction SilentlyContinue) { return @($found)[0].Source } }
    foreach ($p in $places) { if ($found = Get-Item $p -ErrorAction SilentlyContinue) { return @($found)[-1].FullName } }
    throw "Not found: $($names -join ' or '). Install it, or put its folder in PATH."
}

function Start-Kept([string] $file, [string[]] $arguments, [string] $log, [string] $in = $Folder) {
    $window = if ($IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{} }
    $p = Start-Process -FilePath $file -ArgumentList $arguments -WorkingDirectory $in -RedirectStandardOutput "$log.out" -RedirectStandardError "$log.err" -PassThru @window
    "$($p.Id) $($p.ProcessName)" | Add-Content $pids
    $p
}

Stop-Server
if ($Stop) { 'Stopped.'; return }
if (-not $Source) { throw 'Give the folder of a CloudHub 2 checkout with -Source.' }
if (-not (Test-Path (Join-Path $Source 'database/schema.sql'))) { throw "$Source is not a CloudHub 2 checkout." }
$Source = (Resolve-Path $Source).Path

# ---- A clean folder ----
$mark = Join-Path $Folder 'made-by-start.ps1'
if (Test-Path $Folder) {
    if (-not (Test-Path $mark)) { throw "$Folder exists and was not made by this script. Choose another with -Folder." }
    Remove-Item $Folder -Recurse -Force
}
New-Item -ItemType Directory $Folder, "$Folder/logs", "$Folder/server" | Out-Null
Set-Content $mark 'This folder is deleted at every start.'
Get-ChildItem $Source -Force | Where-Object Name -notin '.git', 'android', 'dist', '.env', 'storage', 'logs' | Copy-Item -Destination "$Folder/server" -Recurse
New-Item -ItemType Directory "$Folder/server/storage/files", "$Folder/server/logs" -Force | Out-Null

# ---- The database ----
$port = 33906
$mysqld = Find-Program 'mysqld', 'mariadbd' 'C:\Program Files\MySQL\*\bin\mysqld.exe', 'C:\Program Files\MariaDB*\bin\mariadbd.exe', '/usr/sbin/mysqld', '/usr/sbin/mariadbd'
$mysql = Find-Program 'mysql', 'mariadb' (Join-Path (Split-Path $mysqld) 'mysql.exe'), (Join-Path (Split-Path $mysqld) 'mariadb.exe')
$data = "$Folder/db"
$isMaria = (& $mysqld --version) -match 'MariaDB'
$asRoot = -not $IsWindows -and (id -u) -eq 0
$user = if ($asRoot) { '--user=root' } else { $null }
if ($isMaria) {
    $install = Find-Program 'mariadb-install-db', 'mysql_install_db' (Join-Path (Split-Path $mysqld) 'mariadb-install-db.exe')
    if ($IsWindows) { & $install "--datadir=$data" | Out-Null } else { & $install --no-defaults "--datadir=$data" --auth-root-authentication-method=normal $user *> "$Folder/logs/install.log" }
}
else { & $mysqld --no-defaults --initialize-insecure "--datadir=$data" $user *> "$Folder/logs/install.log" }
if ($LASTEXITCODE) { Get-Content "$Folder/logs/install.log" -Tail 20; throw 'The database could not be prepared.' }
$options = @('--no-defaults', "`"--datadir=$data`"", "--port=$port", '--bind-address=127.0.0.1', $user) | Where-Object { $_ }
if (-not $IsWindows) { $options += "--socket=$Folder/db.sock" }
if (-not $isMaria) { $options += '--mysqlx=OFF' }
Start-Kept $mysqld $options "$Folder/logs/db" | Out-Null
$client = @('--no-defaults', '--protocol=tcp', '--host=127.0.0.1', "--port=$port", '--user=root')
for ($i = 0; ; $i++) {
    & $mysql @client -e 'SELECT 1' *> $null
    if ($LASTEXITCODE -eq 0) { break }
    if ($i -gt 80) { Get-Content "$Folder/logs/db.err" -Tail 20; throw 'The database did not start.' }
    Start-Sleep -Milliseconds 500
}
$secret = [guid]::NewGuid().ToString('N')
& $mysql @client -e "CREATE DATABASE cloudhub_test CHARACTER SET utf8mb4; $(foreach ($at in 'localhost', '127.0.0.1') { "CREATE USER 'cloudhub'@'$at' IDENTIFIED BY '$secret'; GRANT ALL ON cloudhub_test.* TO 'cloudhub'@'$at';" })"
if ($LASTEXITCODE) { throw 'The database refused to make a user.' }
# The schema names its own database; the test one has another name.
$schema = (Get-Content (Join-Path $Source 'database/schema.sql') -Raw) -replace '(?im)^\s*(CREATE DATABASE|USE)\b[^;]*;', ''
Set-Content "$Folder/schema.sql" $schema -Encoding utf8NoBOM
Push-Location $Folder
try { & $mysql @client --default-character-set=utf8mb4 cloudhub_test -e 'source schema.sql' } finally { Pop-Location }
if ($LASTEXITCODE) { throw 'The schema could not be loaded.' }

# ---- CloudHub ----
$php = Find-Program 'php' 'C:\tools\php\php.exe', 'C:\php\php.exe'
$ini = @()
if ($IsWindows) {
    # The php.ini of whoever runs this may lack what CloudHub needs.
    $extensions = 'curl', 'exif', 'fileinfo', 'gd', 'mbstring', 'openssl', 'pdo_mysql', 'zip', 'intl' | Where-Object { Test-Path (Join-Path (Split-Path $php) "ext/php_$_.dll") }
    @("extension_dir=`"$(Join-Path (Split-Path $php) 'ext')`"") + ($extensions | ForEach-Object { "extension=$_" }) + 'memory_limit=512M' | Set-Content "$Folder/php.ini"
    $ini = @('-c', "`"$Folder/php.ini`"")
}
$settings = Get-Content "$Folder/server/.env.example" -Raw
foreach ($pair in @{ APP_URL = 'http://127.0.0.1:8900'; DB_PORT = $port; DB_NAME = 'cloudhub_test'; DB_USER = 'cloudhub'; DB_PASS = $secret; RATE_LIMIT_SECRET = [guid]::NewGuid().ToString('N')
        # Test runs sign in often, from one address.
        LOGIN_RATE_IP_ATTEMPTS = 1000; LOGIN_RATE_USER_ATTEMPTS = 100; TWO_FACTOR_SMS_IP_PER_HOUR = 1000; TWO_FACTOR_SMS_PER_HOUR = 100 }.GetEnumerator()) {
    $settings = $settings -replace "(?m)^$($pair.Key)=.*$", "$($pair.Key)=$($pair.Value)"
}
Set-Content "$Folder/server/.env" $settings -Encoding utf8NoBOM
$accounts = @{ admin = 'smoke-test-pass-123'; viewer = 'viewer-test-pass-123'; editor = 'editor-test-pass-123'; editor2 = 'editor2-test-pass-123' }
Push-Location "$Folder/server"
try {
    foreach ($name in $accounts.Keys) {
        $role = $name -replace '\d', ''
        $arguments = @($ini | ForEach-Object { $_.Trim('"') }) + @('tools/create-admin.php', $name, $role)
        $said = $accounts[$name] | & $php @arguments 2>&1
        # The tool ends with code 0 even when it failed.
        if ("$said" -notmatch 'Created') { $said; throw "The account $name could not be made." }
    }
}
finally { Pop-Location }

Copy-Item (Join-Path $PSScriptRoot 'samples/*') "$Folder/server/storage/files" -Recurse
if ($Many -gt 0) {
    $folderOfMany = New-Item -ItemType Directory "$Folder/server/storage/files/Many"
    foreach ($n in 1..$Many) { [IO.File]::WriteAllText("$folderOfMany/File $n.txt", "Number $n") }
}
# Dates of the last weeks, so that lists have something to sort.
$age = 0
Get-ChildItem "$Folder/server/storage/files" -Recurse -File | Where-Object { $_.DirectoryName -notlike '*Many' } | ForEach-Object { $_.LastWriteTime = (Get-Date).AddHours(-7 * ++$age) }

$env:PHP_CLI_SERVER_WORKERS = 4
Start-Kept $php ($ini + '-S', '127.0.0.1:8900', '-t', 'public', 'router.php') "$Folder/logs/web" "$Folder/server" | Out-Null
$env:APP_ENV = 'development'; $env:SMS_DRIVER = 'log'; $env:TWO_FACTOR_SECRET = [guid]::NewGuid().ToString('N'); $env:APP_URL = 'http://127.0.0.1:8901'
Start-Kept $php ($ini + '-S', '127.0.0.1:8901', '-t', 'public', 'router.php') "$Folder/logs/web2" "$Folder/server" | Out-Null
Remove-Item Env:PHP_CLI_SERVER_WORKERS, Env:APP_ENV, Env:SMS_DRIVER, Env:TWO_FACTOR_SECRET, Env:APP_URL
foreach ($p in 8900, 8901) {
    for ($i = 0; ; $i++) {
        try { Invoke-RestMethod "http://127.0.0.1:$p/?route=/api/auth/status" -TimeoutSec 5 | Out-Null; break }
        catch { if ($i -gt 40) { Get-Content "$Folder/logs/web*.err" -Tail 20; throw "CloudHub did not answer on port $p. $_" }; Start-Sleep -Milliseconds 300 }
    }
}

$variables = [ordered]@{ CLOUDHUB_TEST_URL = 'http://127.0.0.1:8900'; CLOUDHUB_TEST_2FA_URL = 'http://127.0.0.1:8901'; CLOUDHUB_TEST_SMS_LOG = (Join-Path $Folder 'server/logs/sms-outbox.log') }
"CloudHub runs at http://127.0.0.1:8900, and with text messages at http://127.0.0.1:8901."
'Accounts: ' + (($accounts.Keys | Sort-Object | ForEach-Object { "$_ / $($accounts[$_])" }) -join ', ')
'Set for the live and UI tests, in this window:'
foreach ($v in $variables.GetEnumerator()) {
    "  `$env:$($v.Key) = '$($v.Value)'"
    Set-Item "Env:$($v.Key)" $v.Value
    if ($env:GITHUB_ENV) { "$($v.Key)=$($v.Value)" | Add-Content $env:GITHUB_ENV }
}
