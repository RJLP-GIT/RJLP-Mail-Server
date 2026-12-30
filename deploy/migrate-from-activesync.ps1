#Requires -RunAsAdministrator
# Moves a server installed as ActiveSync-Server over to RJLP-Mail Server, once. Settings and mail are copied, not
# moved: the old folders are left as they were and the old service is only switched off.
#
#   .\migrate-from-activesync.ps1
#   .\migrate-from-activesync.ps1 -InstallDir D:\Mail\app -ConfigDir D:\Mail\config -DataDir D:\Mail\data
[CmdletBinding()]
param(
    [string]$InstallDir = "$env:ProgramFiles\RJLP-Mail-Server",
    [string]$ConfigDir = "$env:ProgramData\RJLP-Mail-Server",
    [string]$DataDir   # default the configuration folder
)
$ErrorActionPreference = 'Stop'
if (-not $DataDir) { $DataDir = $ConfigDir }
$oldService = 'ActiveSyncServer'
$service = 'RJLPMailServer'

if (-not (Get-Service $oldService -ErrorAction SilentlyContinue)) { throw 'ActiveSync-Server is not installed as a service here. Use install-windows.ps1.' }
if (Get-Service $service -ErrorAction SilentlyContinue) { throw 'RJLP-Mail Server is already installed here.' }
$command = (Get-CimInstance Win32_Service -Filter "Name='$oldService'").PathName
if ($command -notmatch '^"[^"]+\\activesync-server\.exe"\s+--config\s+"(?<config>[^"]+)"') { throw "Cannot tell where the settings are from: $command" }
$oldConfig = $Matches.config
if (-not (Test-Path $oldConfig)) { throw "There are no settings at $oldConfig." }

# The scanner modules are registered under the old names, so they are removed first and added again afterwards.
$modules = "$env:ProgramFiles\ActiveSync-Server-Modules"
if ((Test-Path "$modules\ClamAV\clamd.exe") -or (Test-Path "$modules\SpamScanner\spamscanner.exe")) {
    throw 'Remove ClamAV and Spam Scanner first (old administration pages, Settings, Modules), then run this again.'
}
$app = Join-Path (Split-Path $PSScriptRoot -Parent) 'app'
if (-not (Test-Path (Join-Path $app 'rjlp-mail-server.exe'))) { throw 'Run this from an unpacked release package.' }
foreach ($folder in @($InstallDir, $ConfigDir, $DataDir) | Select-Object -Unique) {
    if ((Test-Path $folder) -and (Get-ChildItem $folder -Force | Select-Object -First 1)) { throw "The folder $folder is not empty." }
}

$wasRunning = (Get-Service $oldService).Status -eq 'Running'
Stop-Service $oldService
try {
    New-Item -ItemType Directory -Force $InstallDir | Out-Null
    Copy-Item "$app\*" $InstallDir -Recurse -Force
    & "$InstallDir\rjlp-mail-server.exe" --config $oldConfig move $ConfigDir $DataDir
    if ($LASTEXITCODE -ne 0) { throw 'The settings and data could not be copied.' }
    $config = Join-Path $ConfigDir 'rjlp-mail-server.json'
    Move-Item (Join-Path $ConfigDir (Split-Path $oldConfig -Leaf)) $config
    $text = [IO.File]::ReadAllText($config).Replace('RJLP-GIT/ActiveSync-Server', 'RJLP-GIT/RJLP-Mail-Server')
    [IO.File]::WriteAllText($config, $text)

    & "$PSScriptRoot\install-windows.ps1" -InstallDir $InstallDir -ConfigDir $ConfigDir
    Set-Service $oldService -StartupType Disabled
    if ($wasRunning) {
        Start-Service $service
        & "$InstallDir\rjlp-mail-server.exe" --config $config health
        if ($LASTEXITCODE -ne 0) { throw 'The new server did not start answering.' }
    }
} catch {
    Stop-Service $service -Force -ErrorAction SilentlyContinue
    if (Get-Service $service -ErrorAction SilentlyContinue) { sc.exe delete $service | Out-Null }
    Set-Service $oldService -StartupType Automatic
    if ($wasRunning) { Start-Service $oldService }
    Write-Warning "The old server has been left in charge. Empty $InstallDir, $ConfigDir and $DataDir before trying again."
    throw
}

Remove-NetFirewallRule -DisplayName 'ActiveSync Server' -ErrorAction SilentlyContinue
foreach ($task in 'ActiveSync Module Helper', 'ActiveSync Upgrade Helper') {
    Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
}
Write-Host @"

Moved to RJLP-Mail Server. The old service is disabled and its folders are untouched.
Once you are satisfied: sc.exe delete $oldService, then delete the old ActiveSync-Server folders.
Take a new full backup now, and add ClamAV or Spam Scanner again under Settings, Modules.
"@
