<#
.SYNOPSIS
    Builds NotPad for Windows and packages it with Inno Setup.

.DESCRIPTION
    Generates the icon set, builds, tests, publishes a self-contained single-file win-x64
    executable into artifacts/win-x64, then compiles build/installer/NotPad.iss into
    artifacts/NotPad-<version>-setup.exe.

    Every step fails the script on a non-zero exit code. There is deliberately no silent skip
    anywhere: a build script that quietly produces half its output is worse than one that stops.

    If Inno Setup is not installed the script stops with instructions. Pass -InstallInnoSetup to
    have it installed through winget at a pinned version: downloading and installing third-party
    software, with both the source agreement and the package EULA accepted on the operator's
    behalf, is not something a build script should do because nobody said no.

.PARAMETER Version
    Overrides the version read from Directory.Build.props.

.PARAMETER SkipTests
    Skips the test run. For iterating on packaging only.

.PARAMETER InstallInnoSetup
    Allows the script to install Inno Setup through winget when it is not already present.

.EXAMPLE
    pwsh build/build-windows.ps1
    pwsh build/build-windows.ps1 -Version 1.2.3 -SkipTests
    pwsh build/build-windows.ps1 -InstallInnoSetup
#>
[CmdletBinding()]
param(
    [string] $Version,
    [switch] $SkipTests,
    [switch] $InstallInnoSetup
)

# The stable-release "essentials" build: ffmpeg and ffprobe with the common codecs, about 30 MB
# zipped. Replaced by editing this one line.
$FFMPEG_DOWNLOAD_URL = 'https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip'
$FFMPEG_DOWNLOAD_ATTEMPTS = 5
$FFMPEG_RETRY_PAUSE_SECONDS = 20


Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Pinned rather than floating. An unpinned install pulls whatever the community repository has
# today, which is how a build machine and a developer machine quietly end up compiling the
# installer with different tooling.
$INNO_SETUP_VERSION = '6.5.4'

$repoRoot = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $repoRoot 'artifacts'
$publishDir = Join-Path $artifacts 'win-x64'
$assetsDir = Join-Path $repoRoot 'src/NotPad/Assets'
$issPath = Join-Path $PSScriptRoot 'installer/NotPad.iss'

function Invoke-Step {
    param([string] $Name, [scriptblock] $Body)

    Write-Host ''
    Write-Host "==> $Name" -ForegroundColor Cyan
    & $Body
    if ($LASTEXITCODE -ne 0) {
        throw "$Name failed with exit code $LASTEXITCODE."
    }
}

function Get-ProjectVersion {
    if ($Version) { return $Version }

    $propsPath = Join-Path $repoRoot 'Directory.Build.props'
    if (-not (Test-Path $propsPath)) {
        throw "Directory.Build.props was not found at $propsPath and no -Version was given."
    }

    $match = Select-String -Path $propsPath -Pattern '<Version>([^<]+)</Version>' | Select-Object -First 1
    if (-not $match) {
        throw "No <Version> element in Directory.Build.props and no -Version was given."
    }

    return $match.Matches[0].Groups[1].Value.Trim()
}

function Find-Iscc {
    # winget installs Inno Setup per-user (under LocalAppData) unless run elevated, so that
    # location has to be probed alongside the machine-wide ones or the install step loops.
    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6/ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs/Inno Setup 6/ISCC.exe')
    )

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) { return $candidate }
    }

    $onPath = Get-Command 'ISCC' -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }

    return $null
}

$resolvedVersion = Get-ProjectVersion
Write-Host "NotPad $resolvedVersion - Windows build" -ForegroundColor Green
Write-Host "Repository: $repoRoot"

Push-Location $repoRoot
try {
    Invoke-Step 'Generating icons' {
        dotnet run --project tools/IconGen -c Release -- $assetsDir
    }

    # The installer and the executable both reference these by name, so a silent failure above
    # would surface much later as a broken shortcut rather than as a build error.
    foreach ($required in @('notpad.ico', 'notpad.png')) {
        $path = Join-Path $assetsDir $required
        if (-not (Test-Path $path)) {
            throw "IconGen did not produce $required. Expected it at $path."
        }
    }

    Invoke-Step 'Building the solution' {
        dotnet build NotPad.sln -c Release
    }

    if ($SkipTests) {
        Write-Host 'Skipping tests (-SkipTests).' -ForegroundColor Yellow
    }
    else {
        Invoke-Step 'Running tests' {
            dotnet test tests/NotPad.Tests -c Release --no-build
        }
    }

    if (Test-Path $publishDir) {
        Remove-Item $publishDir -Recurse -Force
    }

    Invoke-Step 'Publishing win-x64 (self-contained, single file)' {
        dotnet publish src/NotPad -c Release -r win-x64 --self-contained true -p:Version=$resolvedVersion -o $publishDir
    }

    $exePath = Join-Path $publishDir 'NotPad.exe'
    if (-not (Test-Path $exePath)) {
        throw "The publish did not produce $exePath."
    }

    $exeSizeMb = [math]::Round((Get-Item $exePath).Length / 1MB, 1)
    Write-Host "Published $exePath ($exeSizeMb MB)" -ForegroundColor Green

    # ffmpeg is a hard requirement for recording, so it ships inside the installer. The archive is
    # fetched once into build/cache (git-ignored) and reused; only ffmpeg.exe and its licence are
    # copied out, since the application never calls ffprobe. The bundled build is GPL, which is why its licence travels with it.
    Invoke-Step 'Bundling ffmpeg' {
        $cacheDir = Join-Path $repoRoot 'build/cache'
        New-Item -ItemType Directory -Force $cacheDir | Out-Null
        $zipPath = Join-Path $cacheDir 'ffmpeg-release-essentials.zip'
        if (-not (Test-Path $zipPath)) {
            # The host answers 503 now and then when busy, so a failed download is tried again after a growing
            # pause. It lands in a temporary file first, so a broken download is never cached as the archive.
            $partPath = "$zipPath.part"
            for ($attempt = 1; ; $attempt++) {
                try {
                    Write-Host "Downloading $FFMPEG_DOWNLOAD_URL (attempt $attempt of $FFMPEG_DOWNLOAD_ATTEMPTS)"
                    Invoke-WebRequest -Uri $FFMPEG_DOWNLOAD_URL -OutFile $partPath -UseBasicParsing
                    Move-Item $partPath $zipPath -Force
                    break
                }
                catch {
                    if (Test-Path $partPath) { Remove-Item $partPath -Force }
                    if ($attempt -ge $FFMPEG_DOWNLOAD_ATTEMPTS) { throw }
                    $pause = $FFMPEG_RETRY_PAUSE_SECONDS * $attempt
                    Write-Host "Download failed: $($_.Exception.Message). Trying again in $pause s." -ForegroundColor Yellow
                    Start-Sleep -Seconds $pause
                }
            }
        }

        $extractDir = Join-Path $cacheDir 'ffmpeg-extract'
        if (Test-Path $extractDir) { Remove-Item $extractDir -Recurse -Force }
        Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

        $bin = Get-ChildItem $extractDir -Recurse -Filter ffmpeg.exe | Select-Object -First 1
        if (-not $bin) { throw "The ffmpeg archive did not contain ffmpeg.exe." }

        $target = Join-Path $publishDir 'ffmpeg'
        New-Item -ItemType Directory -Force $target | Out-Null
        Copy-Item $bin.FullName (Join-Path $target 'ffmpeg.exe') -Force
        $licence = Get-ChildItem $extractDir -Recurse -Filter 'LICENSE*' | Select-Object -First 1
        if ($licence) { Copy-Item $licence.FullName (Join-Path $target 'LICENSE-ffmpeg.txt') -Force }
        # Notices for the spell-check engine and its dictionary, next to the exe (the installer takes the whole folder).
        Copy-Item (Join-Path $repoRoot 'build/installer/THIRD-PARTY-NOTICES.txt') (Join-Path $publishDir 'THIRD-PARTY-NOTICES.txt') -Force

        # Read all of ffmpeg's output before taking the first line. Piping straight into
        # Select-Object -First 1 closes the pipe after one line, which terminates ffmpeg with a
        # broken-pipe exit code and leaves $LASTEXITCODE non-zero even though the bundle succeeded.
        $versionOutput = & (Join-Path $target 'ffmpeg.exe') -version 2>&1
        $version = $versionOutput | Select-Object -First 1
        Write-Host "Bundled: $version" -ForegroundColor Green
    }

    $iscc = Find-Iscc
    if (-not $iscc -and $InstallInnoSetup) {
        # Opt-in and version-pinned. Unattended, it silently accepted a third-party EULA on the
        # operator's behalf, from an unpinned community-repository package, outside Invoke-Step so
        # its exit code was never checked - a half-finished install then looked like "not there".
        Invoke-Step "Installing Inno Setup $INNO_SETUP_VERSION" {
            winget install -e --id JRSoftware.InnoSetup --version $INNO_SETUP_VERSION `
                --accept-source-agreements --accept-package-agreements
        }

        $iscc = Find-Iscc
    }

    if (-not $iscc) {
        Write-Error @"
Inno Setup 6 is required to build the Windows installer and was not found.
Install it from https://jrsoftware.org/isdl.php, or re-run this script with -InstallInnoSetup
to have it installed with: winget install -e --id JRSoftware.InnoSetup --version $INNO_SETUP_VERSION
"@
        exit 1
    }

    Write-Host "Using Inno Setup at $iscc"

    # A setup from an earlier version is not cleaned by the publish step, so artifacts/ otherwise
    # accumulates old installers that a release step can pick up by pattern.
    Get-ChildItem -Path $artifacts -Filter 'NotPad-*-setup.exe' -File -ErrorAction SilentlyContinue |
        Remove-Item -Force

    Invoke-Step 'Compiling the installer' {
        & $iscc "/DAppVersion=$resolvedVersion" "/DSourceDir=$publishDir" "/DOutputDir=$artifacts" $issPath
    }

    $setupPath = Join-Path $artifacts "NotPad-$resolvedVersion-setup.exe"
    if (-not (Test-Path $setupPath)) {
        throw "Inno Setup reported success but $setupPath is not there."
    }

    $setupSizeMb = [math]::Round((Get-Item $setupPath).Length / 1MB, 1)

    Write-Host ''
    Write-Host 'Done.' -ForegroundColor Green
    Write-Host "  Executable: $exePath ($exeSizeMb MB)"
    Write-Host "  Installer:  $setupPath ($setupSizeMb MB)"
    Write-Host ''
    Write-Host 'The uninstaller deliberately leaves %APPDATA%\NotPad in place: notes and'
    Write-Host 'attachments are only removed when the user deletes them from the application.'
}
finally {
    Pop-Location
}
