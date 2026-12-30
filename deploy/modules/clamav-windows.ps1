#Requires -RunAsAdministrator
# Optional module: the ClamAV virus scanner, as its own Windows services on this computer.
#
#   .\clamav-windows.ps1            install, or update to the latest ClamAV
#   .\clamav-windows.ps1 -Remove    switch scanning off and uninstall
#   -NoServerChange leaves the mail server's settings alone (used when it is run from the administration pages).
#
# ClamAV is downloaded from its official GitHub releases and checked against the published SHA-256.
# It needs about 3 GB of memory for its signatures.
[CmdletBinding()]
param([switch]$Remove, [switch]$NoServerChange)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Windows PowerShell downloads very slowly with a progress bar
$folder = "$env:ProgramFiles\RJLP-Mail-Server-Modules\ClamAV"
$data = "$env:ProgramData\RJLP-Mail-Server-Modules\ClamAV"
$mailService = 'RJLPMailServer'

# The services that run from our folder, whatever this ClamAV version calls them.
function Get-ModuleService {
    Get-CimInstance Win32_Service | Where-Object { $_.PathName -and $_.PathName.TrimStart('"').StartsWith("$folder\", [StringComparison]::OrdinalIgnoreCase) }
}

# Tells the mail server to use the module or not, and restarts it if it is running.
function Set-ServerModule($action) {
    if ($NoServerChange) { return }
    $service = Get-CimInstance Win32_Service -Filter "Name='$mailService'"
    if (-not $service -or $service.PathName -notmatch '^"(?<exe>[^"]+)"\s+--config\s+"(?<config>[^"]+)"') {
        Write-Warning "The mail server is not installed as a service here. Run: rjlp-mail-server module $action clamav"
        return
    }
    $exe = $Matches.exe
    & $exe --config $Matches.config module $action clamav | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not $action the module in the mail server. A newer version of the mail server is needed." }
    if ((Get-Service $mailService).Status -eq 'Running') { Restart-Service $mailService }
}

function Test-Scanner {
    $client = New-Object Net.Sockets.TcpClient
    try { $client.Connect('127.0.0.1', 3310); $true } catch { $false } finally { $client.Close() }
}

function Remove-Services {
    foreach ($service in Get-ModuleService) {
        Stop-Service $service.Name -Force -ErrorAction SilentlyContinue
        sc.exe delete $service.Name | Out-Null
    }
    Get-Process clamd, freshclam -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$folder\*" } | Stop-Process -Force
}

if ($Remove) {
    # The server stops asking first, so that no mail is turned away while the scanner goes.
    Set-ServerModule disable
    if (Test-Path "$folder\clamd.exe") {
        Remove-Services
        Start-Sleep -Seconds 2
        Remove-Item $folder -Recurse -Force
    }
    if (Test-Path $data) { Remove-Item $data -Recurse -Force }
    Write-Host 'ClamAV has been removed and virus scanning switched off.'
    return
}

# A ClamAV installed some other way is used as it is.
if (-not (Test-Path "$folder\clamd.exe") -and (Test-Scanner)) {
    Write-Host 'A scanner already answers on port 3310; leaving it as it is and switching scanning on.'
    Set-ServerModule enable
    return
}

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$release = Invoke-RestMethod 'https://api.github.com/repos/Cisco-Talos/clamav/releases/latest' -Headers @{ 'User-Agent' = 'module-installer' }
$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
$asset = $release.assets | Where-Object { $_.name -like "*.win.$arch.zip" } | Select-Object -First 1
if (-not $asset -or $asset.digest -notmatch '^sha256:(?<hash>[0-9a-f]{64})$') { throw 'The latest ClamAV release has no checksummed Windows download.' }
$expected = $Matches.hash

$work = Join-Path $env:TEMP "clamav-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null
try {
    Write-Host "Downloading $($asset.name) ($([int]($asset.size / 1MB)) MB)..."
    Invoke-WebRequest $asset.browser_download_url -OutFile "$work\clamav.zip" -UseBasicParsing
    if ((Get-FileHash "$work\clamav.zip" -Algorithm SHA256).Hash -ne $expected) { throw 'The download does not match its published checksum.' }
    Expand-Archive "$work\clamav.zip" "$work\unpacked"
    $unpacked = (Get-ChildItem "$work\unpacked" -Directory | Select-Object -First 1).FullName
    if (-not (Test-Path "$unpacked\clamd.exe")) { throw 'The download does not look like ClamAV.' }

    Remove-Services
    New-Item -ItemType Directory -Force $folder, "$data\db" | Out-Null
    Copy-Item "$unpacked\*" $folder -Recurse -Force
} finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

# Only administrators and SYSTEM may change the signatures the scanner trusts.
icacls $data /inheritance:r /grant '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Could not secure $data." }

# ClamAV reads these from beside its programs. StreamMaxLength must exceed the server's largest message.
Set-Content "$folder\clamd.conf" -Encoding ascii -Value @"
TCPSocket 3310
TCPAddr 127.0.0.1
StreamMaxLength 210M
DatabaseDirectory $data\db
LogFile $data\clamd.log
LogRotate yes
"@
Set-Content "$folder\freshclam.conf" -Encoding ascii -Value @"
DatabaseDirectory $data\db
DatabaseMirror database.clamav.net
UpdateLogFile $data\freshclam.log
Checks 12
"@

Write-Host 'Downloading virus signatures (a few hundred MB)...'
& "$folder\freshclam.exe" "--config-file=$folder\freshclam.conf"
if ($LASTEXITCODE -ne 0) { throw 'The signatures could not be downloaded. Run this script again later.' }

# Only now, so that the first download does not complain about a scanner that is not yet running.
Add-Content "$folder\freshclam.conf" -Encoding ascii -Value "NotifyClamd $folder\clamd.conf"

foreach ($program in 'clamd', 'freshclam') {
    & "$folder\$program.exe" --install-service
    if ($LASTEXITCODE -ne 0) { throw "Could not install the $program service." }
}
foreach ($service in Get-ModuleService) {
    Set-Service $service.Name -StartupType Automatic
    sc.exe failure $service.Name reset= 86400 actions= restart/10000/restart/60000 | Out-Null
    Start-Service $service.Name
}

Write-Host 'Starting the scanner; loading the signatures takes a minute or two...'
$until = (Get-Date).AddMinutes(6)
while (-not (Test-Scanner)) {
    if ((Get-Date) -gt $until) { throw "The scanner did not start answering. See $data\clamd.log. Is there enough memory?" }
    Start-Sleep -Seconds 5
}
Set-ServerModule enable
Write-Host "ClamAV $($release.tag_name -replace '^clamav-') is running and mail is now scanned. Check the Health page."
