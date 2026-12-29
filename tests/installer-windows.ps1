#Requires -Version 5.1
<#
.SYNOPSIS
Exercises install.ps1 against a synthetic release, with literal install
directories and temp directories containing PowerShell wildcard characters.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$installer = Join-Path $root "install.ps1"
$hostExe = (Get-Process -Id $PID).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("seiko-installer-test-" + [guid]::NewGuid().ToString("N"))

function Fail([string]$Message) {
    throw "installer-windows: $Message"
}

function Assert([bool]$Condition, [string]$Message) {
    if (-not $Condition) {
        Fail $Message
    }
}

function Assert-Content([string]$Path, [string]$Expected, [string]$Context) {
    Assert (Test-Path -LiteralPath $Path -PathType Leaf) "${Context}: missing $Path"
    $actual = [IO.File]::ReadAllText($Path)
    Assert ($actual -eq $Expected) "${Context}: expected '$Expected', got '$actual' in $Path"
}

function Assert-NoInstallerLeftovers([string]$Dir, [string]$Context) {
    $leftovers = @(
        Get-ChildItem -LiteralPath $Dir -Force -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '^\.(sk|seiko-mcp)\.(tmp|bak)\.' } |
            ForEach-Object { $_.Name }
    )
    Assert ($leftovers.Count -eq 0) "${Context}: leftover temp/backup files: $($leftovers -join ', ')"
}

function New-AssetSet([string]$Directory, [string]$Label) {
    $stage = Join-Path $work ("stage-" + $Label)
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $stage "sk.exe"), "sk-$Label")
    [IO.File]::WriteAllText((Join-Path $stage "seiko-mcp.exe"), "mcp-$Label")
    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    $zip = Join-Path $Directory "sk-0.0.0-win-x64.zip"
    if (Test-Path -LiteralPath $zip) {
        Remove-Item -LiteralPath $zip -Force
    }
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip)
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText(
        (Join-Path $Directory "SHA256SUMS"),
        "$hash  sk-0.0.0-win-x64.zip`n"
    )
}

$wrapper = @'
function Invoke-WebRequest {
    param([string]$Uri, [string]$OutFile, [switch]$UseBasicParsing)
    $name = [IO.Path]::GetFileName(([Uri]$Uri).AbsolutePath)
    Copy-Item -LiteralPath (Join-Path $env:SK_TEST_ASSETS $name) -Destination $OutFile -Force
}

if ($env:SK_TEST_FAIL_TYPE) {
    function Move-Item {
        param([string]$LiteralPath, [string]$Destination, [switch]$Force)
        if ($env:SK_TEST_FAIL_TYPE -eq "noop") {
            return
        }
        if (
            $env:SK_TEST_FAIL_TYPE -eq "mcp" -and
            $LiteralPath -and
            $LiteralPath.Contains(".seiko-mcp.tmp.")
        ) {
            throw "simulated seiko-mcp move failure"
        }
        Microsoft.PowerShell.Management\Move-Item `
            -LiteralPath $LiteralPath -Destination $Destination -Force
    }
}

& $env:SK_TEST_INSTALLER -Version v0.0.0 -BaseUrl http://127.0.0.1:1 -Dir $env:SK_TEST_DIR
'@

function Invoke-Installer(
    [string]$Dir,
    [string]$Assets,
    [string]$FailType = "",
    [string]$Temp = ""
) {
    $variables = @{
        SK_TEST_INSTALLER = $installer
        SK_TEST_DIR = $Dir
        SK_TEST_ASSETS = $Assets
        SK_TEST_FAIL_TYPE = $FailType
    }
    if ($Temp) {
        $variables["TEMP"] = $Temp
        $variables["TMP"] = $Temp
    }

    $previous = @{}
    foreach ($name in $variables.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name, "Process")
        [Environment]::SetEnvironmentVariable($name, $variables[$name], "Process")
    }
    try {
        $previousErrorAction = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        try {
            $lines = & $hostExe -NoProfile -NonInteractive -File $wrapperPath 2>&1
            $code = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $previousErrorAction
        }
        $text = (@($lines) | ForEach-Object { "$_" }) -join "`n"
        return [pscustomobject]@{ ExitCode = $code; Output = $text }
    } finally {
        foreach ($name in $variables.Keys) {
            [Environment]::SetEnvironmentVariable($name, $previous[$name], "Process")
        }
    }
}

New-Item -ItemType Directory -Path $work -Force | Out-Null
$wrapperPath = Join-Path $work "run-installer.ps1"
[IO.File]::WriteAllText($wrapperPath, $wrapper)
try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $v1 = Join-Path $work "assets-v1"
    $v2 = Join-Path $work "assets-v2"
    $v3 = Join-Path $work "assets-v3"
    New-AssetSet $v1 "v1"
    New-AssetSet $v2 "v2"
    New-AssetSet $v3 "v3"

    $dir = Join-Path $work "tools[qa]"
    $sk = Join-Path $dir "sk.exe"
    $mcp = Join-Path $dir "seiko-mcp.exe"

    $result = Invoke-Installer $dir $v1
    Assert ($result.ExitCode -eq 0) "initial install failed: $($result.Output)"
    Assert-Content $sk "sk-v1" "initial install"
    Assert-Content $mcp "mcp-v1" "initial install"
    Assert ($result.Output -match "installed sk 0\.0\.0 \(win-x64\)") "initial install did not report sk"
    Assert ($result.Output -match "installed seiko-mcp 0\.0\.0 \(win-x64\)") "initial install did not report seiko-mcp"
    Assert-NoInstallerLeftovers $dir "initial install"

    $result = Invoke-Installer $dir $v2
    Assert ($result.ExitCode -eq 0) "overwrite install failed: $($result.Output)"
    Assert-Content $sk "sk-v2" "overwrite install"
    Assert-Content $mcp "mcp-v2" "overwrite install"
    Assert-NoInstallerLeftovers $dir "overwrite install"

    $result = Invoke-Installer $dir $v3 "mcp"
    Assert ($result.ExitCode -ne 0) "mcp failure should fail the install: $($result.Output)"
    Assert-Content $sk "sk-v2" "overwrite rollback"
    Assert-Content $mcp "mcp-v2" "overwrite rollback"
    Assert ($result.Output -notmatch "installed sk 0\.0\.0") "failed install still reported success"
    Assert-NoInstallerLeftovers $dir "overwrite rollback"

    $fresh = Join-Path $work "fresh[qa]"
    $freshSk = Join-Path $fresh "sk.exe"
    $freshMcp = Join-Path $fresh "seiko-mcp.exe"
    $result = Invoke-Installer $fresh $v1 "mcp"
    Assert ($result.ExitCode -ne 0) "initial rollback failure should fail: $($result.Output)"
    Assert (-not (Test-Path -LiteralPath $freshSk)) "initial rollback left sk.exe behind"
    Assert (-not (Test-Path -LiteralPath $freshMcp)) "initial rollback left seiko-mcp.exe behind"
    Assert-NoInstallerLeftovers $fresh "initial rollback"

    $noop = Join-Path $work "verify[qa]"
    $result = Invoke-Installer $noop $v1 "noop"
    Assert ($result.ExitCode -ne 0) "silent no-op move should fail verification: $($result.Output)"
    Assert ($result.Output -notmatch "installed sk 0\.0\.0") "no-op move still reported success"
    Assert (-not (Test-Path -LiteralPath (Join-Path $noop "sk.exe"))) "no-op install left sk.exe"
    Assert-NoInstallerLeftovers $noop "no-op verification"

    foreach ($name in "sk.exe", "seiko-mcp.exe") {
        $targetDir = Join-Path $work ("check-" + $name.Replace(".", "-") + "[qa]")
        New-Item -ItemType Directory -Path (Join-Path $targetDir $name) -Force | Out-Null
        $result = Invoke-Installer $targetDir $v1
        Assert ($result.ExitCode -ne 0) "directory target $name was accepted: $($result.Output)"
        Assert ($result.Output -match "install target is a directory") "directory target $name did not explain the failure"
    }

    $bracketTemp = Join-Path $work "temp[qa]"
    New-Item -ItemType Directory -Path $bracketTemp -Force | Out-Null
    $tempDir = Join-Path $work "custom[temp]"
    $result = Invoke-Installer $tempDir $v1 "" $bracketTemp
    Assert ($result.ExitCode -eq 0) "install with bracket temp path failed: $($result.Output)"
    Assert-Content (Join-Path $tempDir "sk.exe") "sk-v1" "bracket temp install"
    Assert-Content (Join-Path $tempDir "seiko-mcp.exe") "mcp-v1" "bracket temp install"
    Assert-NoInstallerLeftovers $tempDir "bracket temp install"
    $remainingTemps = @(Get-ChildItem -LiteralPath $bracketTemp -Force -ErrorAction SilentlyContinue)
    Assert ($remainingTemps.Count -eq 0) "bracket temp directory was not cleaned: $($remainingTemps -join ', ')"

    Write-Output "installer-windows: ok"
} finally {
    if (Test-Path -LiteralPath $work) {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}
