# Builds the release packages on this computer, into Releases\<version>:
# Windows (.zip), Linux x64 and ARM64 (.tar.gz), Docker (.zip), the emergency recovery program and SHA256SUMS.
# The Windows and Linux packages hold what .github\workflows\release.yml puts in them; keep the two in step.
#
#   powershell -ExecutionPolicy Bypass -File deploy\package.ps1 [-Version 1.2.0]
[CmdletBinding()]
param([string]$Version)
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src\RJLP.MailServer'
if (-not $Version) { $Version = ([xml](Get-Content (Join-Path $project 'RJLP.MailServer.csproj'))).Project.PropertyGroup.Version }
$Version = "$Version".Trim()
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$') { throw "Not a version number: '$Version'" }

# The tar that comes with Windows writes both .zip and .tar.gz.
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
if (-not (Test-Path $tar)) { throw 'This needs the tar.exe built into Windows 10 and later.' }

function Invoke-Checked([string]$program, [string[]]$arguments) {
    & $program @arguments
    if ($LASTEXITCODE -ne 0) { throw "$program $($arguments -join ' ') failed ($LASTEXITCODE)." }
}

# Linux cannot run scripts that have Windows line endings.
function Copy-UnixText([string]$from, [string]$to) {
    [IO.File]::WriteAllText($to, [IO.File]::ReadAllText($from).Replace("`r`n", "`n"))
}

# Windows files have no "executable" mark, so the Linux archive is written from a list that gives each file its mode.
function New-LinuxArchive([string]$staging, [string]$name, [string]$archive) {
    $lines = @('#mtree', "./$name type=dir mode=0755 uid=0 gid=0")
    foreach ($item in Get-ChildItem (Join-Path $staging $name) -Recurse -Force) {
        $path = $item.FullName.Substring($staging.Length + 1).Replace('\', '/')
        $listed = $path.Replace(' ', '\040').Replace('#', '\043')
        if ($item.PSIsContainer) { $lines += "./$listed type=dir mode=0755 uid=0 gid=0"; continue }
        $mode = if ($path -like '*.sh' -or $path -eq "$name/app/rjlp-mail-server" -or $path -eq "$name/RJLP-Mail-Emergency-Recovery") { '0755' } else { '0644' }
        $lines += "./$listed type=file mode=$mode uid=0 gid=0 content=./$listed"
    }
    $list = Join-Path $staging "$name.mtree"
    [IO.File]::WriteAllText($list, ($lines -join "`n") + "`n")
    Push-Location $staging
    try { Invoke-Checked $tar @('-czf', $archive, "@$name.mtree") }
    finally { Pop-Location }
}

$output = Join-Path $root "Releases\$Version"
$staging = Join-Path ([IO.Path]::GetTempPath()) "rjlp-mail-package-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force $output, $staging | Out-Null
$staging = (Get-Item $staging).FullName

try {
    $made = @()

    foreach ($rid in 'win-x64', 'linux-x64', 'linux-arm64') {
        $name = "rjlp-mail-server-$Version-$rid"
        $folder = Join-Path $staging $name
        Write-Host "Building $name"
        Invoke-Checked 'dotnet' @('publish', $project, '-c', 'Release', '-r', $rid, '--self-contained', "-p:Version=$Version",
            '-o', (Join-Path $folder 'app'), '--nologo', '-v', 'quiet')
        New-Item -ItemType Directory -Force (Join-Path $folder 'deploy\modules') | Out-Null
        foreach ($file in 'rjlp-mail-server.example.json', 'README.md', 'TECHNICAL.md', 'LICENSE.txt', 'THIRD-PARTY-NOTICES.txt') { Copy-Item (Join-Path $root $file) $folder }

        if ($rid -eq 'win-x64') {
            Copy-Item (Join-Path $root 'deploy\install-windows.ps1') (Join-Path $folder 'deploy')
            Copy-Item (Join-Path $root 'deploy\upgrade-helper-windows.ps1') (Join-Path $folder 'deploy')
            Copy-Item (Join-Path $root 'deploy\firewall-helper-windows.ps1') (Join-Path $folder 'deploy')
            Copy-Item (Join-Path $root 'deploy\modules\*.ps1') (Join-Path $folder 'deploy\modules')
            $archive = Join-Path $output "$name.zip"
            Invoke-Checked $tar @('-a', '-cf', $archive, '-C', $staging, $name)
        }
        else {
            foreach ($file in 'install-linux.sh', 'rjlp-mail-server.service', 'upgrade-helper-linux.sh') {
                Copy-UnixText (Join-Path $root "deploy\$file") (Join-Path $folder "deploy\$file")
            }
            foreach ($script in Get-ChildItem (Join-Path $root 'deploy\modules\*.sh')) {
                Copy-UnixText $script.FullName (Join-Path $folder "deploy\modules\$($script.Name)")
            }
            $archive = Join-Path $output "$name.tar.gz"
            New-LinuxArchive $staging $name $archive
        }
        $made += $archive
    }

    # The emergency recovery program: one file each, downloaded on its own. The names must not end like the
    # server packages do, or an installed server would take one for its upgrade.
    foreach ($rid in 'win-x64', 'linux-x64', 'linux-arm64') {
        $system = @{ 'win-x64' = 'Windows'; 'linux-x64' = 'Linux'; 'linux-arm64' = 'Linux-ARM' }[$rid]
        $name = "RJLP-Mail-Emergency-Recovery-$Version-$system"
        $folder = Join-Path $staging $name
        $built = Join-Path $staging "built-$rid"
        Write-Host "Building $name"
        Invoke-Checked 'dotnet' @('publish', (Join-Path $root 'src\RJLP.MailRecovery'), '-c', 'Release', '-r', $rid, '--self-contained',
            '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:EnableCompressionInSingleFile=true',
            '-p:DebugType=none', '-p:GenerateDocumentationFile=false', "-p:Version=$Version", '-o', $built, '--nologo', '-v', 'quiet')
        New-Item -ItemType Directory -Force $folder | Out-Null
        $program = if ($rid -eq 'win-x64') { 'RJLP-Mail-Emergency-Recovery.exe' } else { 'RJLP-Mail-Emergency-Recovery' }
        Copy-Item (Join-Path $built $program) $folder
        Copy-Item (Join-Path $root 'docs\emergency-recovery.md') $folder
        foreach ($file in 'LICENSE.txt', 'THIRD-PARTY-NOTICES.txt') { Copy-Item (Join-Path $root $file) $folder }
        if ($rid -eq 'win-x64') {
            $archive = Join-Path $output "$name.zip"
            Invoke-Checked $tar @('-a', '-cf', $archive, '-C', $staging, $name)
        }
        else {
            $archive = Join-Path $output "$name.tar.gz"
            New-LinuxArchive $staging $name $archive
        }
        $made += $archive
    }

    # Docker: what "docker build" needs. Only files that belong to the project are taken, never local settings or mail.
    $name = "rjlp-mail-server-$Version-docker"
    $folder = Join-Path $staging $name
    Write-Host "Building $name"
    Push-Location $root
    try { $sources = & git -c core.quotepath=off ls-files --cached --others --exclude-standard -- src/RJLP.MailServer }
    finally { Pop-Location }
    if ($LASTEXITCODE -ne 0 -or -not $sources) { throw 'git is needed to list the source files for the Docker package.' }
    foreach ($relative in @($sources) + 'Dockerfile', '.dockerignore', 'rjlp-mail-server.example.json', 'README.md', 'TECHNICAL.md', 'LICENSE.txt', 'THIRD-PARTY-NOTICES.txt') {
        $target = Join-Path $folder $relative
        New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
        Copy-Item -LiteralPath (Join-Path $root $relative) $target
    }
    $notes = @"
RJLP-Mail Server $Version for Docker

1. Build the image, in this folder:
     docker build -t rjlp-mail-server:$Version .
2. Copy rjlp-mail-server.example.json to rjlp-mail-server.json and edit it. Set "DataDirectory": "/data",
   and "Address": "0.0.0.0" under "Admin".
3. Create the container and give it the settings:
     docker create --name rjlp-mail --restart unless-stopped -v rjlp-mail:/data -p 25:25 -p 80:80 -p 143:143 -p 443:443 -p 587:587 -p 993:993 -p 127.0.0.1:8443:8443 rjlp-mail-server:$Version
     docker cp rjlp-mail-server.json rjlp-mail:/data/rjlp-mail-server.json
     docker run --rm -u 0 -v rjlp-mail:/data --entrypoint chown rjlp-mail-server:$Version -R 1654:1654 /data
     docker start rjlp-mail
4. Open https://localhost:8443. The setup code is in /data/admin-setup-token.txt:
     docker cp rjlp-mail:/data/admin-setup-token.txt .

To upgrade: build the new image, "docker rm -f rjlp-mail", then repeat only the "docker create" and
"docker start" commands. Mail and settings stay in the "rjlp-mail" volume. Back up first.
"@
    [IO.File]::WriteAllText((Join-Path $folder 'DOCKER.txt'), $notes.Replace("`r`n", "`n"))
    $archive = Join-Path $output "$name.zip"
    Invoke-Checked $tar @('-a', '-cf', $archive, '-C', $staging, $name)
    $made += $archive

    $sums = $made | ForEach-Object { "$((Get-FileHash $_ -Algorithm SHA256).Hash.ToLowerInvariant())  $(Split-Path $_ -Leaf)" }
    [IO.File]::WriteAllText((Join-Path $output 'SHA256SUMS'), ($sums -join "`n") + "`n")

    Write-Host "`nPackages in $output"
    Get-ChildItem $output -File | ForEach-Object { '{0,8:N1} MB  {1}' -f ($_.Length / 1MB), $_.Name }
}
finally {
    Remove-Item -Recurse -Force $staging -ErrorAction SilentlyContinue
}
