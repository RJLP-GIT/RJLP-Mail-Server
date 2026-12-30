#Requires -RunAsAdministrator
# Lets the administration pages upgrade the server. The mail server has no administrator rights: it leaves a
# release package and its checksum in a folder of its own, and this script, running as SYSTEM, unpacks it and runs
# the install script inside. That script puts the old version back if the new one does not answer.
#
# Whoever can use the administration pages as a full administrator can therefore run any program on this computer.
# Leave this out with install-windows.ps1 -NoWebUpgrade.
#
#   .\upgrade-helper-windows.ps1 -Install -Requests <data folder>\upgrade   (the install script does this)
#   .\upgrade-helper-windows.ps1 -Uninstall
[CmdletBinding()]
param([switch]$Install, [switch]$Uninstall, [string]$Requests)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Under Program Files, so that only administrators can change what runs as SYSTEM or what it reports.
$home_ = "$env:ProgramFiles\RJLP-Mail-Server-Upgrade"
$state = "$home_\state"
$work = "$home_\work"
$task = 'RJLP-Mail Upgrade Helper'

if ($Uninstall) {
    if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $task -Confirm:$false
    }
    Remove-Item "$state\helper.txt", "$state\upgrade.txt", "$state\upgrade.log" -Force -ErrorAction SilentlyContinue
    return
}

if ($Install) {
    if (-not $Requests -or $Requests -match '["\r\n]') { throw 'Say where requests are left with -Requests.' }
    New-Item -ItemType Directory -Force $home_, $state | Out-Null
    if ($PSScriptRoot -ne $home_) { Copy-Item $PSCommandPath "$home_\upgrade-helper-windows.ps1" -Force }
    Set-Content "$state\helper.txt" 'helper=1' -Encoding ascii
    # During an upgrade this is run by the very task it would replace, which must be left running.
    if ($env:RJLPMAIL_UPGRADING) { return }
    if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $task -Confirm:$false
    }
    $action = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" `
        -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$home_\upgrade-helper-windows.ps1`" -Requests `"$($Requests.TrimEnd('\'))`""
    $triggers = @(
        New-ScheduledTaskTrigger -AtStartup
        New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 5) -RepetitionDuration (New-TimeSpan -Days 3650)
    )
    $account = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew `
        -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable
    Register-ScheduledTask -TaskName $task -Action $action -Trigger $triggers -Principal $account -Settings $settings `
        -Description 'Upgrades RJLP-Mail Server when its administration pages ask.' -Force | Out-Null
    Start-ScheduledTask -TaskName $task
    return
}

if (-not $Requests) { throw 'See the top of this script for its options.' }
$request = Join-Path $Requests 'request'

function Set-Job($text) {
    Set-Content "$state\upgrade.new" -Encoding ascii -Value $text
    Move-Item "$state\upgrade.new" "$state\upgrade.txt" -Force
}

while ($true) {
    try {
        if (Test-Path -LiteralPath $request -PathType Leaf) {
            $line = ''
            if ((Get-Item -LiteralPath $request).Length -le 200) { $line = "$(Get-Content -LiteralPath $request -TotalCount 1)" }
            Remove-Item -LiteralPath $request -Force
            if ($line -cmatch '^(?<id>[0-9a-f]{32}) (?<sha>[0-9a-f]{64}) (?<version>\d+\.\d+\.\d+)$') {
                $sha, $version = $Matches.sha, $Matches.version
                Set-Job "running $version"
                Set-Content "$state\upgrade.log" "Upgrading to $version"
                $result = 'failed'
                try {
                    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
                    New-Item -ItemType Directory -Force $work | Out-Null
                    # Copied first and then checked, so what is run is what was checked.
                    Copy-Item -LiteralPath (Join-Path $Requests 'package.zip') "$work\package.zip"
                    if ((Get-FileHash "$work\package.zip" -Algorithm SHA256).Hash -ne $sha) { throw 'The package changed after it was chosen.' }
                    Expand-Archive "$work\package.zip" "$work\package"
                    $folder = Get-ChildItem "$work\package" -Directory | Select-Object -First 1
                    $env:RJLPMAIL_UPGRADING = '1'
                    $ErrorActionPreference = 'Continue'
                    & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass `
                        -File "$($folder.FullName)\deploy\install-windows.ps1" *>&1 | ForEach-Object { Add-Content "$state\upgrade.log" -Value "$_" }
                    if ($LASTEXITCODE -eq 0) { $result = 'ok' }
                } catch { Add-Content "$state\upgrade.log" -Value "$_" }
                finally {
                    $ErrorActionPreference = 'Stop'
                    $env:RJLPMAIL_UPGRADING = $null
                    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
                }
                Set-Job "$result $version"
                Remove-Item -LiteralPath (Join-Path $Requests 'package.zip') -Force -ErrorAction SilentlyContinue
                # A newer copy of this script may have been put in place; start again from it.
                if ($result -eq 'ok') { exit 0 }
            }
        }
    } catch { Add-Content "$state\helper.log" -Value "$(Get-Date -Format s) $_" -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 3
}
