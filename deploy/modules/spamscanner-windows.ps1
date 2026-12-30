#Requires -RunAsAdministrator
# Optional module: Spam Scanner (https://github.com/spamscanner/spamscanner), as its own background task on
# this computer.
#
#   .\spamscanner-windows.ps1            install, or update to the version this script names
#   .\spamscanner-windows.ps1 -Latest    install or update to the newest release, checked against the SHA-256
#                                        GitHub publishes for it
#   .\spamscanner-windows.ps1 -Remove    switch it off and uninstall
#   -NoServerChange leaves the mail server's settings alone (used when it is run from the administration pages).
#
# Spam Scanner is not part of this project and is under the Business Source License 1.1: you may use it, but
# not to offer spam detection to others as a commercial service. Read its licence before installing.
[CmdletBinding()]
param(
    [switch]$Remove,
    # Also ask Cloudflare's filtering DNS about the names in links (sends them those names).
    [switch]$CloudflareLookups,
    [switch]$Latest,
    [switch]$NoServerChange
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$version = '7.0.32'
$sha256 = 'aab7ea433a3263e113b0f74cefbeeb2dd7b293a54f945b4ccbbf1ea7d373e5b0'
$folder = "$env:ProgramFiles\RJLP-Mail-Server-Modules\SpamScanner"
$program = "$folder\spamscanner.exe"
$task = 'RJLP-Mail Spam Scanner'
$port = 7832
$mailService = 'RJLPMailServer'
# What it has learned, and the secret the mail server must show it.
$data = "$env:ProgramData\RJLP-Mail-Server-Modules\SpamScanner"
$model = "$data\model.json"
$state = "$env:ProgramFiles\RJLP-Mail-Server-Modules\Helper\state"
$tokenFile = "$state\spamscanner.token"

function Set-ServerModule($action) {
    if ($NoServerChange) { return }
    $service = Get-CimInstance Win32_Service -Filter "Name='$mailService'"
    if (-not $service -or $service.PathName -notmatch '^"(?<exe>[^"]+)"\s+--config\s+"(?<config>[^"]+)"') {
        Write-Warning "The mail server is not installed as a service here. Run: rjlp-mail-server module $action spamscanner"
        return
    }
    $exe = $Matches.exe
    & $exe --config $Matches.config module $action spamscanner | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not $action the module in the mail server. A newer version of the mail server is needed." }
    if ((Get-Service $mailService).Status -eq 'Running') { Restart-Service $mailService }
}

function Test-Scanner {
    try { (Invoke-RestMethod "http://127.0.0.1:$port/health" -TimeoutSec 3).ok } catch { $false }
}

function Stop-Scanner {
    if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) { Unregister-ScheduledTask -TaskName $task -Confirm:$false }
    foreach ($process in Get-Process spamscanner -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $program }) {
        # Ending the task may have it closing already, and Windows answers Kill then with "Access is denied".
        try { $process.Kill() } catch { }
        if (-not $process.WaitForExit(30000)) { throw "Spam Scanner (process $($process.Id)) could not be stopped." }
    }
}

if ($Remove) {
    # The server stops asking first.
    Set-ServerModule disable
    Stop-Scanner
    if (Test-Path $program) { Remove-Item $folder -Recurse -Force }
    if (Test-Path $data) { Remove-Item $data -Recurse -Force }
    if (Test-Path $tokenFile) { Remove-Item $tokenFile -Force }
    Write-Host 'Spam Scanner has been removed and switched off.'
    return
}

# One installed some other way is used as it is.
if (-not (Test-Path $program) -and (Test-Scanner)) {
    Write-Host "Spam Scanner already answers on port $port; leaving it as it is and switching it on."
    Set-ServerModule enable
    return
}
if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64') { Write-Warning 'Only an x64 build is published; it may run slowly or not at all here.' }

# Lookups that were asked for before stay on.
$existing = Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
if ($existing -and $existing.Actions[0].Arguments -notmatch '--no-cloudflare') { $CloudflareLookups = $true }

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
if ($Latest) {
    $release = Invoke-RestMethod 'https://api.github.com/repos/spamscanner/spamscanner/releases/latest' -Headers @{ 'User-Agent' = 'module-installer' }
    $asset = $release.assets | Where-Object { $_.name -eq 'spamscanner-win-x64.exe' } | Select-Object -First 1
    if ($release.tag_name -notmatch '^v(?<number>\d+\.\d+\.\d+)$') { throw 'The latest release is not numbered as expected.' }
    $version = $Matches.number
    if (-not $asset -or $asset.digest -notmatch '^sha256:(?<hash>[0-9a-f]{64})$') { throw 'The latest release has no checksummed Windows download.' }
    $sha256 = $Matches.hash
}

$work = Join-Path $env:TEMP "spamscanner-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null
try {
    Write-Host "Downloading Spam Scanner $version (about 100 MB)..."
    Invoke-WebRequest "https://github.com/spamscanner/spamscanner/releases/download/v$version/spamscanner-win-x64.exe" -OutFile "$work\spamscanner.exe" -UseBasicParsing
    if ((Get-FileHash "$work\spamscanner.exe" -Algorithm SHA256).Hash -ne $sha256) { throw 'The download does not match the expected checksum.' }
    Stop-Scanner
    New-Item -ItemType Directory -Force $folder | Out-Null
    Copy-Item "$work\spamscanner.exe" $program -Force
} finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

# The learned model is kept apart from the program, where the account it runs as may write.
New-Item -ItemType Directory -Force $data, $state | Out-Null
icacls $data /inheritance:r /grant '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-19:(OI)(CI)M' | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Could not secure $data." }
if (-not (Test-Path $model)) {
    # The first lesson makes a copy of the model that comes with the program.
    Set-Content "$data\seed.eml" -Encoding ascii -Value "Subject: hello", "", "hello"
    & $program learn ham "$data\seed.eml" --model $model | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'The model to learn into could not be made.' }
}
if (-not (Test-Path $tokenFile)) {
    $random = New-Object byte[] 24
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($random)
    Set-Content $tokenFile -Encoding ascii -Value (($random | ForEach-Object { $_.ToString('x2') }) -join '')
}
$token = (Get-Content $tokenFile -TotalCount 1).Trim()
$readers = @('*S-1-5-18:F', '*S-1-5-32-544:F')
if (Get-Service $mailService -ErrorAction SilentlyContinue) { $readers += "NT SERVICE\${mailService}:R" }
icacls $tokenFile /inheritance:r /grant $readers | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Could not secure $tokenFile." }

# It listens only on this computer. 200 MB covers the largest message the server can be set to accept.
$arguments = "http --port $port --max-size 209715200"
if (-not $CloudflareLookups) { $arguments += ' --no-cloudflare' }
$arguments += " --token $token --model `"$model`" --out `"$model`""
$action = New-ScheduledTaskAction -Execute $program -Argument $arguments -WorkingDirectory $folder
# Started with Windows, and looked at every five minutes so that it comes back if it ever stops.
$triggers = @(
    New-ScheduledTaskTrigger -AtStartup
    New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 5) -RepetitionDuration (New-TimeSpan -Days 3650)
)
# The least privileged built-in account.
$account = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\LOCAL SERVICE' -LogonType ServiceAccount
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable
Register-ScheduledTask -TaskName $task -Action $action -Trigger $triggers -Principal $account -Settings $settings `
    -Description 'Spam filter for RJLP-Mail Server. Installed by spamscanner-windows.ps1.' -Force -ErrorAction Stop | Out-Null
Start-ScheduledTask -TaskName $task -ErrorAction Stop

$until = (Get-Date).AddMinutes(2)
while (-not (Test-Scanner)) {
    if ((Get-Date) -gt $until) { throw "Spam Scanner did not start answering. See the task '$task' in Task Scheduler." }
    Start-Sleep -Seconds 2
}
Set-ServerModule enable
Write-Host "Spam Scanner $version is running and incoming mail is now filtered. Check the Health page."
