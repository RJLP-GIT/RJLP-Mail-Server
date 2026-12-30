#Requires -RunAsAdministrator
# Lets the administration pages manage the scanner modules. The mail server has no administrator rights: it
# leaves a request in a folder of its own, and this script, running as SYSTEM, carries out the few things it
# knows. Nothing from the request is ever run or passed on.
#
#   .\module-helper-windows.ps1 -Install -Requests <data folder>\module-requests   (the install script does this)
#   .\module-helper-windows.ps1 -Uninstall
[CmdletBinding()]
param([switch]$Install, [switch]$Uninstall, [string]$Requests)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Under Program Files, so that only administrators can change what runs as SYSTEM or what it reports.
$home_ = "$env:ProgramFiles\RJLP-Mail-Server-Modules\Helper"
$state = "$home_\state"
$task = 'RJLP-Mail Module Helper'
$clamFolder = "$env:ProgramFiles\RJLP-Mail-Server-Modules\ClamAV"
$clamData = "$env:ProgramData\RJLP-Mail-Server-Modules\ClamAV"
$spamProgram = "$env:ProgramFiles\RJLP-Mail-Server-Modules\SpamScanner\spamscanner.exe"
$spamTask = 'RJLP-Mail Spam Scanner'

function Remove-Helper {
    if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $task -Confirm:$false
    }
}

if ($Uninstall) {
    Remove-Helper
    Remove-Item "$state\state.txt", "$state\job.txt", "$state\job.log" -Force -ErrorAction SilentlyContinue
    return
}

if ($Install) {
    if (-not $Requests -or $Requests -match '["\r\n]') { throw 'Say where requests are left with -Requests.' }
    Remove-Helper
    New-Item -ItemType Directory -Force $home_, $state | Out-Null
    if ($PSScriptRoot -ne $home_) {
        foreach ($name in 'module-helper-windows.ps1', 'clamav-windows.ps1', 'spamscanner-windows.ps1') {
            Copy-Item (Join-Path $PSScriptRoot $name) $home_ -Force
        }
    }
    $action = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" `
        -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$home_\module-helper-windows.ps1`" -Requests `"$($Requests.TrimEnd('\'))`""
    $triggers = @(
        New-ScheduledTaskTrigger -AtStartup
        New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 5) -RepetitionDuration (New-TimeSpan -Days 3650)
    )
    $account = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew `
        -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable
    Register-ScheduledTask -TaskName $task -Action $action -Trigger $triggers -Principal $account -Settings $settings `
        -Description 'Manages the scanner modules of RJLP-Mail Server when its administration pages ask.' -Force -ErrorAction Stop | Out-Null
    Start-ScheduledTask -TaskName $task -ErrorAction Stop
    return
}

if (-not $Requests) { throw 'See the top of this script for its options.' }

function Get-ClamService {
    Get-CimInstance Win32_Service | Where-Object { $_.PathName -and $_.PathName.TrimStart('"').StartsWith("$clamFolder\", [StringComparison]::OrdinalIgnoreCase) }
}

function Write-State {
    $lines = @('helper=1')
    $clam = @(Get-ClamService)
    $lines += "clamav.installed=$(if (Test-Path "$clamFolder\clamd.exe") { 'yes' } else { 'no' })"
    $lines += "clamav.running=$(if ($clam.Count -and -not ($clam | Where-Object State -ne 'Running')) { 'yes' } else { 'no' })"
    $lines += "spamscanner.installed=$(if (Test-Path $spamProgram) { 'yes' } else { 'no' })"
    $lines += "spamscanner.running=$(if (Get-Process spamscanner -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $spamProgram }) { 'yes' } else { 'no' })"
    $scheduled = Get-ScheduledTask -TaskName $spamTask -ErrorAction SilentlyContinue
    if ($scheduled) {
        $lines += "spamscanner.cloudflare=$(if ($scheduled.Actions[0].Arguments -match '--no-cloudflare') { 'no' } else { 'yes' })"
    }
    Set-Content "$state\state.new" -Encoding ascii -Value $lines
    Move-Item "$state\state.new" "$state\state.txt" -Force
}

function Stop-SpamScanner {
    foreach ($process in Get-Process spamscanner -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $spamProgram }) {
        # Ending the task may have it closing already, and Windows answers Kill then with "Access is denied".
        try { $process.Kill() } catch { }
        if (-not $process.WaitForExit(30000)) { throw "Spam Scanner (process $($process.Id)) could not be stopped." }
    }
}

function Set-Running($module, $verb) {
    if ($module -eq 'clamav') {
        if (-not (Test-Path "$clamFolder\clamd.exe")) { throw 'ClamAV was not installed as a module here.' }
        foreach ($service in Get-ClamService) {
            if ($verb -ne 'start') { Stop-Service $service.Name -Force }
            if ($verb -eq 'stop') { Set-Service $service.Name -StartupType Disabled }
            else { Set-Service $service.Name -StartupType Automatic; Start-Service $service.Name }
        }
    } else {
        if (-not (Test-Path $spamProgram)) { throw 'Spam Scanner was not installed as a module here.' }
        if ($verb -ne 'start') {
            # A task left enabled would be started again by its five-minute trigger.
            Disable-ScheduledTask -TaskName $spamTask -ErrorAction Stop | Out-Null
            Stop-ScheduledTask -TaskName $spamTask -ErrorAction SilentlyContinue
            Stop-SpamScanner
        }
        if ($verb -ne 'stop') {
            Enable-ScheduledTask -TaskName $spamTask -ErrorAction Stop | Out-Null
            Start-ScheduledTask -TaskName $spamTask -ErrorAction Stop
        }
    }
    'Done.'
}

# Runs a module script in its own PowerShell, adding what it says to the job's log.
function Invoke-Module($module, [string[]]$options) {
    $ErrorActionPreference = 'Continue'   # warnings and progress on the error stream are not failures
    & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass `
        -File "$home_\$module-windows.ps1" @options 2>&1 | ForEach-Object { Add-Content "$state\job.log" -Value "$_" }
    if ($LASTEXITCODE -ne 0) { throw 'The module script failed; see above.' }
}

function Invoke-Request($module, $verb) {
    switch ($verb) {
        { $_ -in 'start', 'stop', 'restart' } { Set-Running $module $verb }
        'install' { Invoke-Module $module '-NoServerChange' }
        'update' {
            if ($module -eq 'spamscanner') { Invoke-Module $module '-NoServerChange', '-Latest' }
            else { Invoke-Module $module '-NoServerChange' }
        }
        'remove' { Invoke-Module $module '-NoServerChange', '-Remove' }
        'signatures' {
            if ($module -ne 'clamav' -or -not (Test-Path "$clamFolder\freshclam.exe")) { throw 'ClamAV was not installed as a module here.' }
            $updater = @(Get-ClamService | Where-Object PathName -match 'freshclam')
            $updater | ForEach-Object { Stop-Service $_.Name -Force }
            try {
                $ErrorActionPreference = 'Continue'
                & "$clamFolder\freshclam.exe" "--config-file=$clamFolder\freshclam.conf" 2>&1 | ForEach-Object { "$_" }
                if ($LASTEXITCODE -ne 0) { throw 'The signatures could not be downloaded.' }
            } finally { $updater | ForEach-Object { Start-Service $_.Name } }
        }
        'logs' {
            if ($module -eq 'clamav') {
                foreach ($log in "$clamData\clamd.log", "$clamData\freshclam.log") {
                    if (Test-Path $log) { "== $log"; Get-Content $log -Tail 100 }
                }
            } else {
                'Spam Scanner writes no log file on Windows. Its scheduled task reports:'
                Get-ScheduledTaskInfo -TaskName $spamTask -ErrorAction Stop | Format-List LastRunTime, LastTaskResult, NextRunTime | Out-String
            }
        }
        { $_ -in 'cloudflare-on', 'cloudflare-off' } {
            if ($module -ne 'spamscanner') { throw 'This is a Spam Scanner setting.' }
            $scheduled = Get-ScheduledTask -TaskName $spamTask -ErrorAction Stop
            $arguments = $scheduled.Actions[0].Arguments -replace ' --no-cloudflare', ''
            if ($verb -eq 'cloudflare-off') { $arguments += ' --no-cloudflare' }
            $action = New-ScheduledTaskAction -Execute $spamProgram -Argument $arguments -WorkingDirectory (Split-Path $spamProgram)
            Set-ScheduledTask -TaskName $spamTask -Action $action -ErrorAction Stop | Out-Null
            Set-Running spamscanner restart
        }
    }
}

function Set-Job($text) {
    Set-Content "$state\job.new" -Encoding ascii -Value $text
    Move-Item "$state\job.new" "$state\job.txt" -Force
}

$request = Join-Path $Requests 'request'
$pattern = '^(?<id>[0-9a-f]{32}) (?<module>clamav|spamscanner) (?<verb>status|start|stop|restart|install|update|remove|signatures|logs|cloudflare-on|cloudflare-off)$'
$looked = [DateTime]::MinValue
while ($true) {
    try {
        if (Test-Path -LiteralPath $request -PathType Leaf) {
            $line = ''
            if ((Get-Item -LiteralPath $request).Length -le 200) { $line = "$(Get-Content -LiteralPath $request -TotalCount 1)" }
            Remove-Item -LiteralPath $request -Force
            if ($line -cmatch $pattern) {
                $id, $module, $verb = $Matches.id, $Matches.module, $Matches.verb
                if ($verb -ne 'status') {
                    Set-Job "$id $module $verb running"
                    Set-Content "$state\job.log" -Value $null
                    $result = 'ok'
                    try { Invoke-Request $module $verb | ForEach-Object { Add-Content "$state\job.log" -Value "$_" } }
                    catch { $result = 'failed'; Add-Content "$state\job.log" -Value "$_" }
                    Write-State
                    Set-Job "$id $module $verb $result"
                }
            }
            $looked = [DateTime]::MinValue
        }
        if (([DateTime]::UtcNow - $looked).TotalSeconds -ge 30) { Write-State; $looked = [DateTime]::UtcNow }
    } catch {
        # Never give up: the next look may work.
        Add-Content "$state\helper.log" -Value "$(Get-Date -Format s) $_" -ErrorAction SilentlyContinue
    }
    Start-Sleep -Seconds 2
}
