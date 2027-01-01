#Requires -RunAsAdministrator
# Opens the port of the administration pages in the Windows Firewall when they are set to listen for other
# computers, and closes it when they are not. The mail server has no administrator rights: it writes the port, or 0,
# to a file, and this script, run as SYSTEM once a minute, adds that port to the server's own firewall rule.
# Nothing but a port number is read from the file.
#
#   .\firewall-helper-windows.ps1 -Install -Requests <data folder>\firewall-request   (the install script does this)
#   .\firewall-helper-windows.ps1 -Uninstall
[CmdletBinding()]
param([switch]$Install, [switch]$Uninstall, [string]$Requests)
$ErrorActionPreference = 'Stop'

# Under Program Files, so that only administrators can change what runs as SYSTEM or what it reports.
$home_ = "$env:ProgramFiles\RJLP-Mail-Server-Firewall"
$state = "$home_\state.txt"
$task = 'RJLP-Mail Firewall Helper'
$rule = 'RJLP-Mail Server'
$ports = 25, 80, 110, 143, 443, 587, 993, 995, 4190, 8460   # what the install script opens

if ($Install -or $Uninstall) {
    if (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $task -Confirm:$false
    }
    Remove-Item $state -Force -ErrorAction SilentlyContinue
}
if ($Uninstall) {
    # Closes the administration port again.
    if (Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue) {
        Set-NetFirewallRule -DisplayName $rule -Protocol TCP -LocalPort $ports
    }
    return
}

if ($Install) {
    if (-not $Requests -or $Requests -match '["\r\n]') { throw 'Say where the port is written with -Requests.' }
    New-Item -ItemType Directory -Force $home_ | Out-Null
    if ($PSScriptRoot -ne $home_) { Copy-Item $PSCommandPath "$home_\firewall-helper-windows.ps1" -Force }
    $action = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" `
        -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$home_\firewall-helper-windows.ps1`" -Requests `"$($Requests.TrimEnd('\'))`""
    $triggers = @(
        New-ScheduledTaskTrigger -AtStartup
        New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 1) -RepetitionDuration (New-TimeSpan -Days 3650)
    )
    $account = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 5) -MultipleInstances IgnoreNew `
        -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable
    Register-ScheduledTask -TaskName $task -Action $action -Trigger $triggers -Principal $account -Settings $settings `
        -Description 'Opens the administration port of RJLP-Mail Server in the firewall when it is set to be reached from outside.' -Force | Out-Null
    Start-ScheduledTask -TaskName $task
    return
}

if (-not $Requests) { throw 'See the top of this script for its options.' }
$request = Join-Path $Requests 'admin-port'
if (-not (Test-Path -LiteralPath $request -PathType Leaf) -or (Get-Item -LiteralPath $request).Length -gt 16) { return }
$text = "$(Get-Content -LiteralPath $request -TotalCount 1)".Trim()
if ($text -notmatch '^\d{1,5}$' -or [int]$text -gt 65535) { return }
$port = [int]$text

$existing = Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue
if (-not $existing) { return }
$wanted = @($ports) + @(if ($port -and $ports -notcontains $port) { $port }) | ForEach-Object { "$_" }
$open = @(($existing | Get-NetFirewallPortFilter).LocalPort) | ForEach-Object { "$_" }
if (Compare-Object $wanted $open) { Set-NetFirewallRule -DisplayName $rule -Protocol TCP -LocalPort $wanted }
Set-Content $state "port=$port" -Encoding ascii
