[CmdletBinding()]
param(
    [switch]$Fast,
    [switch]$KeepOutput,
    [switch]$AllowWarnings,
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot

function Resolve-DotnetPath {
    $preferred = Join-Path $env:LOCALAPPDATA 'CodexWallpaperDock\dotnet\dotnet.exe'
    if (Test-Path $preferred) { return $preferred }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw "dotnet SDK not found in PATH or $preferred."
}

function Invoke-Step {
    param(
        [string]$Label,
        [scriptblock]$Action
    )
    Write-Host "`n==> $Label" -ForegroundColor Cyan
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $Action
    $sw.Stop()
    Write-Host "OK: $Label ($([math]::Round($sw.Elapsed.TotalSeconds, 2))s)" -ForegroundColor Green
}

$dotnet = Resolve-DotnetPath
Write-Host "Repo:   $repoRoot"
Write-Host "Dotnet: $dotnet ($(& $dotnet --version))"

Push-Location $repoRoot
try {
    Invoke-Step '1/4 Community classification pack (cross-platform CLI)' {
        & $dotnet run --project tools/WallArchivist.CommunityCli -c Release -- --validate-community community
        if ($LASTEXITCODE -ne 0) { throw "CommunityCli validation failed (exit $LASTEXITCODE)." }
    }

    Invoke-Step '2/4 ClassificationChecks (community + full regression suite)' {
        & $dotnet run --project tests/WallArchivist.ClassificationChecks -c Release -- --validate-community community
        if ($LASTEXITCODE -ne 0) { throw "ClassificationChecks community validation failed (exit $LASTEXITCODE)." }

        & $dotnet run --project tests/WallArchivist.ClassificationChecks -c Release
        if ($LASTEXITCODE -ne 0) { throw "ClassificationChecks regression suite failed (exit $LASTEXITCODE)." }
    }

    Invoke-Step '3/4 Python script tests' {
        python -m unittest discover -s tests -p "test_*.py"
        if ($LASTEXITCODE -ne 0) { throw "Python unit tests failed (exit $LASTEXITCODE)." }
    }

    if ($Fast) {
        Write-Host "`nSkipped step 4/4 win-x64 Release publish (-Fast)." -ForegroundColor Yellow
    } else {
        $isTempOut = [string]::IsNullOrWhiteSpace($OutputDir)
        $publishDir = if ($isTempOut) {
            Join-Path $env:TEMP ("WallArchivist-verify-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
        } else {
            $OutputDir
        }

        try {
            Invoke-Step "4/4 Self-contained win-x64 Release publish -> $publishDir" {
                $publishArgs = @(
                    'publish', 'WallArchivist/WallArchivist.csproj',
                    '-c', 'Release',
                    '-r', 'win-x64',
                    '--self-contained', 'true',
                    '-p:Platform=x64',
                    '-p:PublishProfile=',
                    '-p:WindowsAppSDKSelfContained=true',
                    '-p:DebugType=none',
                    '-p:DebugSymbols=false',
                    '-o', $publishDir
                )
                if (-not $AllowWarnings) {
                    $publishArgs += '-p:TreatWarningsAsErrors=true'
                }

                $outputLines = & $dotnet @publishArgs 2>&1
                $exitCode = $LASTEXITCODE
                $outputLines | ForEach-Object { Write-Host $_ }
                if ($exitCode -ne 0) {
                    throw "Release publish failed (exit $exitCode)."
                }

                $exePath = Join-Path $publishDir 'WallArchivist.exe'
                if (-not (Test-Path $exePath)) {
                    throw "Expected binary missing: $exePath"
                }

                $fileCount = (Get-ChildItem -Recurse -File $publishDir | Measure-Object).Count
                Write-Host "Published $fileCount files to $publishDir"
            }
        } finally {
            if ($isTempOut -and -not $KeepOutput -and (Test-Path $publishDir)) {
                Remove-Item -Recurse -Force $publishDir -ErrorAction SilentlyContinue
            }
        }
    }

    Write-Host "`nALL WALLARCHIVIST VERIFICATION GATES PASSED." -ForegroundColor Green
} finally {
    Pop-Location
}
