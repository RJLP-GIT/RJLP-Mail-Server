#Requires -RunAsAdministrator
# Installs or upgrades the server as a Windows service. SQLite is part of Windows.
# A release package brings the built program in app\; in a source checkout it is built first.
#
#   .\install-windows.ps1                                     install, or upgrade where it already is
#   .\install-windows.ps1 -InstallDir D:\Mail\app -ConfigDir D:\Mail\config -DataDir D:\Mail\data -BackupDir E:\MailUpgrades
#   .\install-windows.ps1 -Move -DataDir D:\MailData          move an existing installation (add -RemoveOld to delete the originals)
#   .\install-windows.ps1 -NoModuleControl                    do not let the administration pages manage the scanner modules
#                                                             (remembered; -ModuleControl allows it again)
#   .\install-windows.ps1 -NoFirewallControl                  do not open the administration port in the firewall when the
#                                                             pages are set to be reached from outside (remembered;
#                                                             -FirewallControl allows it again)
#   .\install-windows.ps1 -NoWebUpgrade                       do not let the administration pages upgrade the server
#                                                             (remembered; -WebUpgrade allows it again)
[CmdletBinding()]
param(
    [string]$InstallDir,   # program files; default "Program Files\RJLP-Mail-Server"
    [string]$ConfigDir,    # rjlp-mail-server.json; default "ProgramData\RJLP-Mail-Server"
    [string]$DataDir,      # mail, keys and logs; default the configuration folder
    [string]$BackupDir,    # copies kept while upgrading; '' for beside the program and in the data folder
    [switch]$Move,         # allow an existing installation to change folders
    [switch]$RemoveOld,    # after a move that answers, delete the old folders
    [switch]$NoModuleControl,
    [switch]$ModuleControl,
    [switch]$NoFirewallControl,
    [switch]$FirewallControl,
    [switch]$NoWebUpgrade,
    [switch]$WebUpgrade
)
$ErrorActionPreference = 'Stop'
$service = 'RJLPMailServer'
$repo = Split-Path $PSScriptRoot -Parent
$defaultInstall = "$env:ProgramFiles\RJLP-Mail-Server"
$defaultData = "$env:ProgramData\RJLP-Mail-Server"
$settingsKey = 'HKLM:\SOFTWARE\RJLP-Mail-Server'   # remembers -BackupDir from one upgrade to the next

function Get-FullFolder($path) {
    if (-not $path) { return '' }
    $full = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($path))
    if ($full -eq [IO.Path]::GetPathRoot($full)) { throw "Name a folder, not a whole drive or share: $path" }
    $full.TrimEnd('\')
}
function Test-Inside($path, $folder) { $path.StartsWith("$folder\", [StringComparison]::OrdinalIgnoreCase) }

# Folders are locked down and cleared later, so a new one must be empty or already hold this program's files.
function Assert-Usable($path, [string[]]$markers, $what) {
    if ((Test-Path $path) -and (Get-ChildItem $path -Force | Select-Object -First 1) -and -not ($markers | Where-Object { Test-Path (Join-Path $path $_) })) {
        throw "The $what folder $path holds other files. Choose an empty or new folder."
    }
}

# Removes an older copy of the program, and nothing that is not one.
function Remove-ProgramCopy($path) {
    if (-not (Test-Path $path)) { return }
    if (-not (Test-Path (Join-Path $path 'rjlp-mail-server.exe'))) { throw "$path exists and is not a copy of this program. Move it away first." }
    Remove-Item $path -Recurse -Force
}

# Whether a database file is not encrypted.
function Test-PlainDatabase($file) {
    $stream = [IO.File]::Open($file, 'Open', 'Read', 'ReadWrite')
    try { $start = New-Object byte[] 15; [void]$stream.Read($start, 0, 15) } finally { $stream.Dispose() }
    [Text.Encoding]::ASCII.GetString($start) -eq 'SQLite format 3'
}

# The data folder a configuration names; relative ones are beside the file.
function Get-DataFolder($configFile) {
    $named = 'data'
    if ((Get-Content $configFile -Raw) -match '(?m)^[^/\r\n]*"DataDirectory"\s*:\s*"((?:[^"\\]|\\.)*)"') { $named = $Matches[1].Replace('\\', '\') }
    if (-not [IO.Path]::IsPathRooted($named)) { $named = Join-Path (Split-Path $configFile -Parent) $named }
    [IO.Path]::GetFullPath($named).TrimEnd('\')
}

# Only administrators and SYSTEM, and whoever else is named.
function Protect-Folder($path, [string[]]$also = @()) {
    $grants = @('*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F') + $also
    icacls $path /inheritance:r /grant $grants | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not secure $path." }
}

# A progress bar in this window, and a line that stays. An upgrade from the web pages has no window, only the line.
if ($env:RJLPMAIL_UPGRADING) { $ProgressPreference = 'SilentlyContinue' }
$steps = 7
function Show-Step($number, $text) {
    Write-Progress -Activity 'RJLP-Mail Server setup' -Status "Step $number of $($steps): $text" -PercentComplete ([int](100 * ($number - 1) / $steps))
    Write-Host "[$number/$steps] $text"
}

function Set-ServiceProgram($program, $configFile) {
    $command = "`"$program\rjlp-mail-server.exe`" --config `"$configFile`" serve"
    if (-not (Get-Service $service -ErrorAction SilentlyContinue)) {
        New-Service -Name $service -DisplayName 'RJLP-Mail Server' -StartupType Automatic -BinaryPathName $command | Out-Null
    } else {
        Get-CimInstance Win32_Service -Filter "Name='$service'" | Invoke-CimMethod -MethodName Change -Arguments @{ PathName = $command } | Out-Null
    }
    # The rule names the program, so replace one that points at an earlier location.
    Remove-NetFirewallRule -DisplayName 'RJLP-Mail Server' -ErrorAction SilentlyContinue
    New-NetFirewallRule -DisplayName 'RJLP-Mail Server' -Direction Inbound -Action Allow -Protocol TCP `
        -LocalPort 25, 80, 110, 143, 443, 587, 993, 995, 4190, 8460 -Program "$program\rjlp-mail-server.exe" | Out-Null
}

# ---- where things are now ----

$running = Get-Service $service -ErrorAction SilentlyContinue
$wasRunning = $running -and $running.Status -eq 'Running'
$oldInstall = $defaultInstall
$oldConfig = "$defaultData\rjlp-mail-server.json"
if ($running) {
    $command = (Get-CimInstance Win32_Service -Filter "Name='$service'").PathName
    if ($command -match '^"(?<program>[^"]+)\\rjlp-mail-server\.exe"\s+--config\s+"(?<config>[^"]+)"') {
        $oldInstall = $Matches.program
        $oldConfig = $Matches.config
    }
}
$askedInstall = Get-FullFolder $InstallDir
$askedConfig = Get-FullFolder $ConfigDir
$askedData = Get-FullFolder $DataDir
# Without a service there is nothing to move: settings are wherever this run says they are.
if (-not $running) {
    if ($askedConfig) { $oldConfig = "$askedConfig\rjlp-mail-server.json" } elseif ($askedData) { $oldConfig = "$askedData\rjlp-mail-server.json" }
}
$upgrade = Test-Path (Join-Path $oldInstall 'rjlp-mail-server.exe')
$existing = $running -and (Test-Path $oldConfig)
$oldConfigDir = Split-Path $oldConfig -Parent
$oldDataDir = if (Test-Path $oldConfig) { Get-DataFolder $oldConfig } else { $oldConfigDir }

# ---- where they are to be ----

$InstallDir = if ($askedInstall) { $askedInstall } elseif ($upgrade) { $oldInstall } else { $defaultInstall }
if (Test-Path $oldConfig) {
    # Settings and data that share a folder move together unless told otherwise.
    $together = $oldConfigDir -eq $oldDataDir
    $ConfigDir = if ($askedConfig) { $askedConfig } elseif ($together -and $askedData) { $askedData } else { $oldConfigDir }
    $DataDir = if ($askedData) { $askedData } elseif ($together -and $askedConfig) { $askedConfig } else { $oldDataDir }
} else {
    $ConfigDir = if ($askedConfig) { $askedConfig } elseif ($askedData) { $askedData } else { $defaultData }
    $DataDir = if ($askedData) { $askedData } else { $ConfigDir }
}
$config = if ($ConfigDir -eq $oldConfigDir) { $oldConfig } else { Join-Path $ConfigDir (Split-Path $oldConfig -Leaf) }

$movesProgram = $upgrade -and $InstallDir -ne $oldInstall
$movesConfig = (Test-Path $oldConfig) -and $ConfigDir -ne $oldConfigDir
$movesData = (Test-Path $oldConfig) -and $DataDir -ne $oldDataDir
$moving = $movesProgram -or $movesConfig -or $movesData
if ($moving -and -not $Move) {
    throw "The server is installed in $oldInstall with settings in $oldConfigDir and data in $oldDataDir. Add -Move to move it."
}
if ($Move -and -not $moving) { throw 'Nothing to move: give -InstallDir, -ConfigDir or -DataDir with a new folder, on a computer where the server is installed.' }
if ($RemoveOld -and -not $Move) { throw '-RemoveOld goes with -Move.' }

# The backup folder: as given now, or as given at an earlier upgrade.
if ($PSBoundParameters.ContainsKey('BackupDir')) { $BackupDir = Get-FullFolder $BackupDir }
else { $BackupDir = (Get-ItemProperty $settingsKey -ErrorAction SilentlyContinue).BackupDir }
$previous = if ($BackupDir) { "$BackupDir\program" } else { "$InstallDir.previous" }
$keep = if ($BackupDir) { "$BackupDir\data" } else { "$oldDataDir\before-upgrade" }
$failed = "$InstallDir.failed"

# Everything that can be checked is checked before anything is stopped or changed.
foreach ($folder in @($ConfigDir, $DataDir, $BackupDir)) {
    if ($folder -and ($folder -eq $InstallDir -or (Test-Inside $folder $InstallDir) -or ($upgrade -and (Test-Inside $folder $oldInstall)))) {
        throw "Settings, data and backups cannot be inside the program folder: $folder"
    }
}
if ((Test-Inside $InstallDir $DataDir) -or (Test-Inside $InstallDir $ConfigDir)) { throw 'The program folder cannot be inside the settings or data folder.' }
if ($movesProgram -or (-not $upgrade -and $InstallDir -ne $defaultInstall)) { Assert-Usable $InstallDir 'rjlp-mail-server.exe' 'program' }
if ($ConfigDir -ne $defaultData -and $ConfigDir -ne $oldConfigDir -and $ConfigDir -ne $oldDataDir) { Assert-Usable $ConfigDir 'rjlp-mail-server.json' 'configuration' }
if ($DataDir -ne $ConfigDir -and $DataDir -ne $oldDataDir -and $DataDir -ne $oldConfigDir) { Assert-Usable $DataDir 'mail.db' 'data' }
if ($BackupDir) {
    if ($keep -eq $ConfigDir -or $keep -eq $DataDir) { throw "Choose another backup folder; $keep is in use." }
    Assert-Usable $keep 'mail.db', 'rjlp-mail-server.json' 'data backup'
    Assert-Usable $previous 'rjlp-mail-server.exe' 'program backup'
}
if ($upgrade -and (Test-Path $oldDataDir)) {
    # The copy of the data needs room.
    $needed = (Get-ChildItem $oldDataDir -File | Measure-Object Length -Sum).Sum
    $onto = if ($BackupDir) { [IO.Path]::GetPathRoot($BackupDir) } else { [IO.Path]::GetPathRoot($oldDataDir) }
    if ($onto -match '^[A-Za-z]:' -and (New-Object IO.DriveInfo $onto).AvailableFreeSpace -lt $needed + 200MB) {
        throw "Not enough free space to keep a copy of the data before upgrading ($([int]($needed / 1MB)) MB needed)."
    }
}

Show-Step 1 'Checking this computer'
$prebuilt = Join-Path $repo 'app'
$build = -not (Test-Path (Join-Path $prebuilt 'rjlp-mail-server.exe'))
if ($build -and (-not (Get-Command dotnet -ErrorAction SilentlyContinue) -or -not ((dotnet --list-sdks) -match '^9\.'))) {
    winget install --id Microsoft.DotNet.SDK.9 --exact --accept-source-agreements --accept-package-agreements
    $env:Path += ";$env:ProgramFiles\dotnet"
}

# ---- keep what is there ----

Show-Step 2 'Stopping the service'
if ($running) { Stop-Service $service }
Show-Step 3 'Keeping a copy of the program and data'

if ($upgrade) {
    Remove-ProgramCopy $previous
    Remove-ProgramCopy $failed
    if ($BackupDir) {
        New-Item -ItemType Directory -Force $previous | Out-Null
        Protect-Folder $previous
        Copy-Item "$oldInstall\*" $previous -Recurse -Force
    } else {
        Copy-Item $oldInstall $previous -Recurse
    }
    if (Test-Path $oldDataDir) {
        # The database, settings and keys as they were. Logs, backups and shared files are left where they are.
        if (Test-Path $keep) { Remove-Item $keep -Recurse -Force }
        New-Item -ItemType Directory -Force $keep | Out-Null
        if ($BackupDir) { Protect-Folder $keep }
        Get-ChildItem $oldDataDir -File | Copy-Item -Destination $keep
        if ((Test-Path $oldConfig) -and $oldDataDir -ne $oldConfigDir) { Copy-Item $oldConfig $keep }
    }
}

# A move that keeps the settings folder rewrites the file where it is, so it is remembered as it was.
$oldSettings = if (Test-Path $oldConfig) { [IO.File]::ReadAllBytes($oldConfig) }

# Puts back what was running, after the new version or place could not be used.
function Restore-Previous {
    Stop-Service $service -Force -ErrorAction SilentlyContinue
    $stamp = Get-Date -Format 'yyyyMMddHHmmss'
    if (Test-Path $InstallDir) {
        if (Test-Path $failed) { Remove-ProgramCopy $failed }
        Rename-Item $InstallDir (Split-Path $failed -Leaf)
    }
    # A program that stayed where it was is copied back; one that was moving was never touched.
    if (-not $movesProgram) { Copy-Item $previous $InstallDir -Recurse }
    # Half-made copies of settings and data are set aside, so that the move can be tried again.
    foreach ($folder in @($ConfigDir, $DataDir) | Select-Object -Unique) {
        if ($folder -ne $oldConfigDir -and $folder -ne $oldDataDir -and (Test-Path $folder)) {
            Rename-Item $folder "$(Split-Path $folder -Leaf).failed-$stamp"
        }
    }
    if ($movesData -and -not $movesConfig) { [IO.File]::WriteAllBytes($oldConfig, $oldSettings) }
    if ($existing) { Set-ServiceProgram $oldInstall $oldConfig }
    # A database the new version encrypted cannot be read by the one before, so the copy from before goes back.
    $restored = $false
    if ((Test-Path "$keep\mail.db") -and (Test-Path "$oldDataDir\mail.db") -and (Test-PlainDatabase "$keep\mail.db") -and -not (Test-PlainDatabase "$oldDataDir\mail.db")) {
        foreach ($name in 'mail.db', 'mail.db-wal', 'mail.db-shm') {
            if (Test-Path "$oldDataDir\$name") { Rename-Item "$oldDataDir\$name" "$name.failed-$stamp" }
            if (Test-Path "$keep\$name") { Copy-Item "$keep\$name" "$oldDataDir\$name" }
        }
        $restored = $true
    }
    if ($wasRunning) { Start-Service $service }
    Write-Warning "The previous version has been put back, in $oldInstall."
    if ($restored) { Write-Warning "The mail database from before the upgrade was put back. The encrypted one is kept as $oldDataDir\mail.db.failed-$stamp." }
    else { Write-Warning "Your data was not rolled back; a copy from before is in $keep." }
}

# ---- install ----

try {
    Show-Step 4 'Copying the program files'
    if ($build) {
        dotnet publish "$repo\src\RJLP.MailServer" -c Release -r win-x64 --self-contained -o $InstallDir
        if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    } else {
        New-Item -ItemType Directory -Force $InstallDir | Out-Null
        Copy-Item "$prebuilt\*" $InstallDir -Recurse -Force
    }

    if ($movesConfig -or $movesData) {
        # The program does the copying, and rewrites the paths named in the settings.
        & "$InstallDir\rjlp-mail-server.exe" --config $oldConfig move $ConfigDir $DataDir
        if ($LASTEXITCODE -ne 0) { throw 'The settings and data could not be moved.' }
    }

    New-Item -ItemType Directory -Force $ConfigDir, $DataDir | Out-Null
    if (-not (Test-Path $config)) {
        $escaped = $DataDir.Replace('\', '\\')
        (Get-Content "$repo\rjlp-mail-server.example.json" -Raw).Replace('"DataDirectory": "data"', "`"DataDirectory`": `"$escaped`"") |
            Set-Content $config -Encoding utf8
    }

    Show-Step 5 'Setting up the service and permissions'
    Set-ServiceProgram $InstallDir $config
    # Lets the command line find the configuration, and tells people where it is.
    Set-Content (Join-Path $InstallDir 'config-location.txt') $config -Encoding utf8
    # Run as a low-privilege virtual account that can write only the settings and data folders.
    sc.exe config $service obj= "NT SERVICE\$service" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not set the service account.' }
    # Mail and keys are readable only by administrators, SYSTEM and the service.
    foreach ($folder in @($ConfigDir, $DataDir) | Select-Object -Unique) { Protect-Folder $folder "NT SERVICE\${service}:(OI)(CI)M" }
    # Outside Program Files others may be allowed to write, which must not include the service's program.
    if (-not (Test-Inside $InstallDir $env:ProgramFiles)) { Protect-Folder $InstallDir '*S-1-5-32-545:(OI)(CI)RX', "NT SERVICE\${service}:(OI)(CI)RX" }
    sc.exe failure $service reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null

    # A database from 1.x is encrypted here, where there is no time limit and errors can be seen.
    Show-Step 6 'Preparing the database'
    & "$InstallDir\rjlp-mail-server.exe" --config $config prepare | ForEach-Object {
        if ($_ -match '(\d+)%') { Write-Progress -Id 1 -Activity 'Encrypting the mail database' -PercentComplete ([Math]::Min(100, [int]$Matches[1])) }
        Write-Host $_
    }
    if ($LASTEXITCODE -ne 0) { throw 'The mail database could not be prepared for the new version.' }

    Write-Progress -Id 1 -Activity 'Encrypting the mail database' -Completed
    Show-Step 7 'Starting the server and finishing'
    if ($wasRunning) {
        # It was in use, so start the new version and make sure it answers.
        Start-Service $service
        & "$InstallDir\rjlp-mail-server.exe" --config $config health
        if ($LASTEXITCODE -ne 0) { throw 'The new version did not start answering.' }
    }
} catch {
    Write-Progress -Activity 'RJLP-Mail Server setup' -Completed
    $startupLog = Join-Path $DataDir 'logs\startup-error.log'
    if ((Test-Path $startupLog) -and (Get-Item $startupLog).LastWriteTime -gt (Get-Date).AddMinutes(-10)) {
        Write-Warning "What the new version reported: $((Get-Content $startupLog -Tail 15) -join [Environment]::NewLine)"
    }
    if ($upgrade) { Restore-Previous }
    elseif ($movesData -and -not $movesConfig) { [IO.File]::WriteAllBytes($oldConfig, $oldSettings) }
    throw
}

if ($PSBoundParameters.ContainsKey('BackupDir')) {
    if (-not (Test-Path $settingsKey)) { New-Item $settingsKey -Force | Out-Null }
    Set-ItemProperty $settingsKey -Name BackupDir -Value "$BackupDir"
}

# Shown on the health page. Empty means the usual places.
Set-Content (Join-Path $InstallDir 'backup-location.txt') "$BackupDir" -Encoding utf8

# ---- opening the administration port in the firewall ----

if ($NoFirewallControl -or $FirewallControl) {
    if (-not (Test-Path $settingsKey)) { New-Item $settingsKey -Force | Out-Null }
    Set-ItemProperty $settingsKey -Name NoFirewallControl -Value ([int][bool]$NoFirewallControl)
}
$helper = "$PSScriptRoot\firewall-helper-windows.ps1"
if (Test-Path $helper) {
    try {
        if ((Get-ItemProperty $settingsKey -ErrorAction SilentlyContinue).NoFirewallControl -eq 1) { & $helper -Uninstall }
        else { & $helper -Install -Requests "$DataDir\firewall-request" }
    } catch { Write-Warning "The administration port will not be opened in the firewall by itself: $_" }
}

# ---- managing the scanner modules from the administration pages ----

if ($NoModuleControl -or $ModuleControl) {
    if (-not (Test-Path $settingsKey)) { New-Item $settingsKey -Force | Out-Null }
    Set-ItemProperty $settingsKey -Name NoModuleControl -Value ([int][bool]$NoModuleControl)
}
$helper = "$PSScriptRoot\modules\module-helper-windows.ps1"
if (Test-Path $helper) {
    try {
        if ((Get-ItemProperty $settingsKey -ErrorAction SilentlyContinue).NoModuleControl -eq 1) { & $helper -Uninstall }
        else { & $helper -Install -Requests "$DataDir\module-requests" }
    } catch { Write-Warning "The module helper could not be set up, so modules cannot be managed from the web pages: $_" }
}

# ---- upgrading from the administration pages ----

if ($NoWebUpgrade -or $WebUpgrade) {
    if (-not (Test-Path $settingsKey)) { New-Item $settingsKey -Force | Out-Null }
    Set-ItemProperty $settingsKey -Name NoWebUpgrade -Value ([int][bool]$NoWebUpgrade)
}
$upgrader = "$PSScriptRoot\upgrade-helper-windows.ps1"
if (Test-Path $upgrader) {
    try {
        if ((Get-ItemProperty $settingsKey -ErrorAction SilentlyContinue).NoWebUpgrade -eq 1) { & $upgrader -Uninstall }
        else { & $upgrader -Install -Requests "$DataDir\upgrade" }
    } catch { Write-Warning "The upgrade helper could not be set up, so the server cannot be upgraded from the web pages: $_" }
}

# ---- after a move ----

if ($moving) {
    $old = @()
    if ($movesProgram) { $old += $oldInstall }
    if ($movesData) { $old += $oldDataDir }
    if ($movesConfig) { $old += $oldConfigDir }
    $old = ($old | Select-Object -Unique) -join ', '
    if (-not $RemoveOld) {
        Write-Host "Moved. The originals are still in $old; delete them once you are satisfied."
    } elseif (-not $wasRunning) {
        Write-Warning "The service was not running, so the originals are kept in $old."
    } else {
        if ($movesConfig -or $movesData) { & "$InstallDir\rjlp-mail-server.exe" --config $config move-cleanup $oldConfig $oldDataDir }
        if ($movesProgram -and -not (Test-Inside $ConfigDir $oldInstall) -and -not (Test-Inside $DataDir $oldInstall)) { Remove-ProgramCopy $oldInstall }
        Write-Host 'Moved, and the originals removed.'
    }
}

Write-Progress -Activity 'RJLP-Mail Server setup' -Completed
Write-Host @"

  Program:  $InstallDir
  Settings: $ConfigDir
  Data:     $DataDir
"@
if ($wasRunning) {
    if ($upgrade) { Write-Host "Upgraded and running. The previous program is kept in $previous." }
    return
}
Write-Host @"

Next:
  1. Start-Service $service
  2. On this computer open https://localhost:8443
     Setup code (first install): Get-Content "$DataDir\admin-setup-token.txt"
  3. In the web page, set the server name and domains, install a certificate and add mailboxes.
"@
