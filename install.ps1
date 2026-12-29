#Requires -Version 5.1
<#
.SYNOPSIS
Installs sk and seiko-mcp (Seiko) from GitHub Releases.

.DESCRIPTION
Downloads the NativeAOT sk.exe and seiko-mcp.exe for this Windows
architecture, verifies them against SHA256SUMS, and installs them into the
user profile by default.

.PARAMETER Version
Install a specific version, for example v0.1.0.

.PARAMETER Dir
Install directory. Defaults to %LOCALAPPDATA%\Seiko\bin.

.PARAMETER ModifyPath
Append the install directory to the user PATH.

.PARAMETER DryRun
Resolve the release and checksum without installing.

.PARAMETER BaseUrl
Use a custom release asset base URL (advanced).
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$Dir,
    [switch]$ModifyPath,
    [switch]$DryRun,
    [string]$BaseUrl
)

$ErrorActionPreference = "Stop"
$Repo = "Hosihikari/Seiko"

function Fail([string]$Message) {
    Write-Error "sk-install: $Message"
    exit 1
}

function Assert-InstalledBinary([string]$Path, [string]$ExpectedHash, [string]$Label) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "$Label was not installed at $Path"
    }
    $actualHash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $ExpectedHash) {
        throw "$Label at $Path does not match the verified archive"
    }
}

if ($env:OS -ne "Windows_NT") {
    Fail "this script is for Windows; use install.sh on Linux or macOS"
}

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$arch = if ($env:PROCESSOR_ARCHITECTURE -eq "ARM64" -or $env:PROCESSOR_ARCHITEW6432 -eq "ARM64") {
    "ARM64"
} elseif ($env:PROCESSOR_ARCHITECTURE -eq "AMD64" -or $env:PROCESSOR_ARCHITEW6432 -eq "AMD64") {
    "AMD64"
} elseif ($env:PROCESSOR_ARCHITECTURE -eq "x86") {
    if ([Environment]::Is64BitOperatingSystem) { "AMD64" } else { "x86" }
} else {
    Fail "unsupported Windows architecture: $env:PROCESSOR_ARCHITECTURE"
}

$rid = switch ($arch) {
    "ARM64" { "win-arm64" }
    "AMD64" { "win-x64" }
    "x86" { "win-x86" }
}

if (-not $Dir) {
    $Dir = Join-Path $env:LOCALAPPDATA "Seiko\bin"
}
try {
    $Dir = [System.IO.Path]::GetFullPath($Dir)
} catch {
    Fail "invalid install directory: $Dir"
}

if ($BaseUrl -and -not $Version) {
    Fail "--BaseUrl requires -Version"
}

if (-not $Version) {
    $release = Invoke-RestMethod `
        -Uri "https://api.github.com/repos/$Repo/releases/latest" `
        -Headers @{ "User-Agent" = "seiko-install"; "Accept" = "application/vnd.github+json" }
    $tag = $release.tag_name
} elseif ($Version.StartsWith("v")) {
    $tag = $Version
} else {
    $tag = "v$Version"
}

if ($tag -notmatch '^v\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    Fail "invalid version tag: $tag"
}
$versionNumber = $tag.Substring(1)

if (-not $BaseUrl) {
    $BaseUrl = "https://github.com/$Repo/releases/download/$tag"
}
$BaseUrl = $BaseUrl.TrimEnd("/")

$asset = "sk-$versionNumber-$rid.zip"
$assetUrl = "$BaseUrl/$asset"
$sumsUrl = "$BaseUrl/SHA256SUMS"
$target = Join-Path $Dir "sk.exe"
$mcpTarget = Join-Path $Dir "seiko-mcp.exe"

foreach ($path in @($target, $mcpTarget)) {
    if (Test-Path -LiteralPath $path -PathType Container) {
        Fail "install target is a directory: $path"
    }
}

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("seiko-install-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $sumsFile = Join-Path $tmp "SHA256SUMS"
    Invoke-WebRequest -Uri $sumsUrl -OutFile $sumsFile -UseBasicParsing
    $expected = Get-Content -LiteralPath $sumsFile | ForEach-Object {
        $parts = $_ -split '\s+', 2
        if ($parts.Count -eq 2 -and ($parts[1] -eq $asset -or $parts[1] -eq "*$asset")) {
            $parts[0]
        }
    } | Select-Object -First 1
    if (-not $expected) {
        Fail "SHA256SUMS does not contain $asset"
    }

    if ($DryRun) {
        Write-Output "version: $versionNumber"
        Write-Output "rid: $rid"
        Write-Output "asset: $asset"
        Write-Output "url: $assetUrl"
        Write-Output "target: $target"
        Write-Output "mcp-target: $mcpTarget"
        Write-Output "sha256: $expected"
        exit 0
    }

    $archive = Join-Path $tmp $asset
    Invoke-WebRequest -Uri $assetUrl -OutFile $archive -UseBasicParsing
    $actual = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected.ToLowerInvariant()) {
        Fail "checksum mismatch for $asset"
    }

    $extract = Join-Path $tmp "extract"
    Expand-Archive -LiteralPath $archive -DestinationPath $extract -Force
    $binary = Join-Path $extract "sk.exe"
    if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) {
        Fail "archive does not contain sk.exe"
    }
    $mcpBinary = Join-Path $extract "seiko-mcp.exe"
    if (-not (Test-Path -LiteralPath $mcpBinary -PathType Leaf)) {
        Fail "archive does not contain seiko-mcp.exe"
    }
    $skHash = (Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash.ToLowerInvariant()
    $mcpHash = (Get-FileHash -LiteralPath $mcpBinary -Algorithm SHA256).Hash.ToLowerInvariant()

    New-Item -ItemType Directory -Path $Dir -Force | Out-Null
    $skTmp = Join-Path $Dir (".sk.tmp." + $PID + ".exe")
    $mcpTmp = Join-Path $Dir (".seiko-mcp.tmp." + $PID + ".exe")
    $skBackup = Join-Path $Dir (".sk.bak." + $PID + ".exe")
    $mcpBackup = Join-Path $Dir (".seiko-mcp.bak." + $PID + ".exe")
    $hadSk = Test-Path -LiteralPath $target -PathType Leaf
    $hadMcp = Test-Path -LiteralPath $mcpTarget -PathType Leaf

    try {
        Copy-Item -LiteralPath $binary -Destination $skTmp -Force
        Copy-Item -LiteralPath $mcpBinary -Destination $mcpTmp -Force
        if ($hadSk) {
            Copy-Item -LiteralPath $target -Destination $skBackup -Force
        }
        if ($hadMcp) {
            Copy-Item -LiteralPath $mcpTarget -Destination $mcpBackup -Force
        }

        Move-Item -LiteralPath $skTmp -Destination $target -Force
        Move-Item -LiteralPath $mcpTmp -Destination $mcpTarget -Force
        Assert-InstalledBinary $target $skHash "sk"
        Assert-InstalledBinary $mcpTarget $mcpHash "seiko-mcp"

        Write-Output "installed sk $versionNumber ($rid) to $target"
        Write-Output "installed seiko-mcp $versionNumber ($rid) to $mcpTarget"
    }
    catch {
        $installError = $_
        try {
            if ($hadSk) {
                if (Test-Path -LiteralPath $skBackup -PathType Leaf) {
                    Move-Item -LiteralPath $skBackup -Destination $target -Force
                }
            } else {
                Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
            }
            if ($hadMcp) {
                if (Test-Path -LiteralPath $mcpBackup -PathType Leaf) {
                    Move-Item -LiteralPath $mcpBackup -Destination $mcpTarget -Force
                }
            } else {
                Remove-Item -LiteralPath $mcpTarget -Force -ErrorAction SilentlyContinue
            }
        }
        catch {
            Write-Warning "sk-install: failed to restore previous binaries: $_"
        }
        throw $installError
    }
    finally {
        Remove-Item -LiteralPath $skTmp, $mcpTmp, $skBackup, $mcpBackup -Force -ErrorAction SilentlyContinue
    }

    $pathEntries = [Environment]::GetEnvironmentVariable("Path", "User") -split ";"
    if ($pathEntries -notcontains $Dir) {
        if ($ModifyPath) {
            $newPath = (@($pathEntries | Where-Object { $_ }) + $Dir) -join ";"
            [Environment]::SetEnvironmentVariable("Path", $newPath, "User")
            Write-Output "updated the user PATH; restart the terminal"
        } else {
            Write-Output "add this directory to PATH if needed:"
            Write-Output "  $Dir"
        }
    }
} finally {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
