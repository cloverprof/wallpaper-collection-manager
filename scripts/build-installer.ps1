<#
.SYNOPSIS
    Builds WallArchivist self-contained Release win-x64 payload and compiles WallArchivist-Setup-<version>-win-x64.exe via Inno Setup 6.
.DESCRIPTION
    - Keeps the existing portable .zip release workflow 100% intact (and optionally produces the portable .zip + .sha256 alongside Setup.exe).
    - Preserves native wall_glass.dll if present in native\WallGlass\bin\win-x64 or passed via -WallGlassPath.
    - Detects Inno Setup 6 (ISCC.exe) and ChineseSimplified.isl automatically so compilation never fails if the Chinese .isl file is absent.
    - If ISCC.exe is not installed, prints the exact 1-line winget install command without installing system-wide bloat automatically.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1 -OutputDir "$env:TEMP\WallArchivist-Out" -BuildPortableZip
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Version = "",
    [string]$OutputDir = "",
    [string]$StagingDir = "",
    [string]$DotnetPath = "",
    [string]$IsccPath = "",
    [string]$WallGlassPath = "",
    [switch]$BuildPortableZip,
    [switch]$SkipPublish,
    [switch]$PortableOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$CsprojPath = Join-Path $RepoRoot "WallArchivist\WallArchivist.csproj"
$IssPath = Join-Path $RepoRoot "installer\WallArchivist.iss"
$IconPath = Join-Path $RepoRoot "WallArchivist\Assets\Icons\WallArchivist.ico"
$LicensePath = Join-Path $RepoRoot "LICENSE"

if (-not (Test-Path $CsprojPath)) {
    throw "WallArchivist.csproj not found at: $CsprojPath"
}
if (-not (Test-Path $IssPath)) {
    throw "Inno Setup script not found at: $IssPath"
}

# 1. Resolve version from csproj if omitted
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csproj = Get-Content -Path $CsprojPath -Encoding UTF8
    $verElem = $csproj.SelectSingleNode("//PropertyGroup/Version")
    $verNode = if ($verElem) { $verElem.InnerText } else { "" }
    if ([string]::IsNullOrWhiteSpace($verNode)) {
        throw "Could not read <Version> from $CsprojPath"
    }
    $Version = $verNode.Trim()
}
$CleanVersion = $Version.TrimStart('v', 'V')
$numericMatch = [regex]::Match($CleanVersion, '^(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?')
$NumericVersion = if ($numericMatch.Success) {
    $rev = if ($numericMatch.Groups[4].Success) { $numericMatch.Groups[4].Value } else { "0" }
    "$($numericMatch.Groups[1].Value).$($numericMatch.Groups[2].Value).$($numericMatch.Groups[3].Value).$rev"
} else {
    "0.0.0.0"
}

# 2. Resolve output & staging directories
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RepoRoot "artifacts\release"
}
if ([string]::IsNullOrWhiteSpace($StagingDir)) {
    $StagingDir = Join-Path $RepoRoot "artifacts\publish-$Runtime"
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path

# 3. Resolve dotnet executable
if ([string]::IsNullOrWhiteSpace($DotnetPath)) {
    $bundledDotnet = Join-Path $env:LOCALAPPDATA "CodexWallpaperDock\dotnet\dotnet.exe"
    if (Test-Path $bundledDotnet) {
        $DotnetPath = $bundledDotnet
    } else {
        $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
        if ($cmd) {
            $DotnetPath = $cmd.Source
        } else {
            throw "dotnet.exe not found. Pass -DotnetPath or install .NET 10 SDK."
        }
    }
}

Write-Host "[WallArchivist] Version: $CleanVersion ($Configuration / $Runtime)" -ForegroundColor Cyan
Write-Host "[WallArchivist] Staging: $StagingDir" -ForegroundColor Cyan
Write-Host "[WallArchivist] Output : $OutputDir" -ForegroundColor Cyan

# 4. Publish self-contained Release x64 payload
if (-not $SkipPublish) {
    if (Test-Path $StagingDir) {
        Remove-Item -Recurse -Force -Path $StagingDir
    }
    New-Item -ItemType Directory -Force -Path $StagingDir | Out-Null

    $platform = switch -Wildcard ($Runtime.ToLowerInvariant()) {
        "*x64"   { "x64" }
        "*arm64" { "ARM64" }
        "*x86"   { "x86" }
        default  { "x64" }
    }

    $publishArgs = @(
        "publish", $CsprojPath,
        "-c", $Configuration,
        "-r", $Runtime,
        "-p:Platform=$platform",
        "--self-contained", "true",
        "-p:PublishProfile=",
        "-p:WindowsAppSDKSelfContained=true",
        "-p:PublishSingleFile=false",
        "-p:DebugSymbols=false",
        "-p:DebugType=none",
        "-o", $StagingDir
    )
    Write-Host "[WallArchivist] Running: `"$DotnetPath`" $($publishArgs -join ' ')" -ForegroundColor Gray
    & $DotnetPath @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }
}

if (-not (Test-Path (Join-Path $StagingDir "WallArchivist.exe"))) {
    throw "Published payload missing WallArchivist.exe in $StagingDir"
}

# 4b. Fail-fast payload integrity assertions (never emit a stale or incomplete package)
$runtimeConfigPath = Join-Path $StagingDir "WallArchivist.runtimeconfig.json"
if (-not (Test-Path $runtimeConfigPath)) {
    throw "Published payload missing WallArchivist.runtimeconfig.json: $runtimeConfigPath"
}
$runtimeConfig = Get-Content -Path $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$runtimeOptionsProp = $runtimeConfig.PSObject.Properties["runtimeOptions"]
$configPropsObj = if ($runtimeOptionsProp -and $null -ne $runtimeOptionsProp.Value) {
    $runtimeOptionsProp.Value.PSObject.Properties["configProperties"]
} else {
    $null
}
$debuggerFlagProp = if ($configPropsObj -and $null -ne $configPropsObj.Value) {
    $configPropsObj.Value.PSObject.Properties["System.Diagnostics.Debugger.IsSupported"]
} else {
    $null
}
if (-not $debuggerFlagProp -or ($debuggerFlagProp.Value -isnot [bool]) -or $debuggerFlagProp.Value) {
    throw "Payload validation failed: WallArchivist.runtimeconfig.json must set `"System.Diagnostics.Debugger.IsSupported`": false."
}

$directMlHits = @(Get-ChildItem -Path $StagingDir -Filter "DirectML.dll" -Recurse -File -ErrorAction SilentlyContinue)
if ($directMlHits.Count -gt 0) {
    $paths = ($directMlHits | ForEach-Object { $_.FullName }) -join "; "
    throw "Payload validation failed: DirectML.dll must be trimmed from published payload, found: $paths"
}

$modelsDir = Join-Path $StagingDir "Assets\Models"
$modelFiles = if (Test-Path $modelsDir) { @(Get-ChildItem -Path $modelsDir -File) } else { @() }
if ($modelFiles.Count -ne 6) {
    $found = ($modelFiles | ForEach-Object { $_.Name }) -join ", "
    throw "Payload validation failed: Assets\Models must contain exactly 6 files, found $($modelFiles.Count) ($found)."
}

$themesDir = Join-Path $StagingDir "Assets\Themes"
$themePngs = if (Test-Path $themesDir) { @(Get-ChildItem -Path $themesDir -File -Filter "*.png") } else { @() }
if ($themePngs.Count -ne 16) {
    throw "Payload validation failed: Assets\Themes must contain exactly 16 PNG files, found $($themePngs.Count)."
}

$publishedRulesPath = Join-Path $StagingDir "Assets\ClassificationRules.json"
$communityRulesPath = Join-Path $RepoRoot "community\community-classification.json"
if (-not (Test-Path $publishedRulesPath)) {
    throw "Payload validation failed: missing Assets\ClassificationRules.json at $publishedRulesPath"
}
if (-not (Test-Path $communityRulesPath)) {
    throw "Payload validation failed: missing reference community\community-classification.json at $communityRulesPath"
}
$publishedRulesHash = (Get-FileHash -Path $publishedRulesPath -Algorithm SHA256).Hash.ToLowerInvariant()
$communityRulesHash = (Get-FileHash -Path $communityRulesPath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($publishedRulesHash -ne $communityRulesHash) {
    throw "Payload validation failed: Assets\ClassificationRules.json SHA-256 ($publishedRulesHash) does not match community\community-classification.json ($communityRulesHash)."
}

$publishedObjectPackPath = Join-Path $StagingDir "Assets\CommunityObjectPack.json"
$repoObjectPackPath = Join-Path $RepoRoot "WallArchivist\Assets\CommunityObjectPack.json"
if (-not (Test-Path $publishedObjectPackPath)) {
    throw "Payload validation failed: missing Assets\CommunityObjectPack.json at $publishedObjectPackPath"
}
if ((Get-Item -Path $publishedObjectPackPath).Length -le 0) {
    throw "Payload validation failed: Assets\CommunityObjectPack.json is empty at $publishedObjectPackPath"
}
try {
    $objectPackJson = Get-Content -Path $publishedObjectPackPath -Raw -Encoding UTF8 | ConvertFrom-Json
}
catch {
    throw "Payload validation failed: Assets\CommunityObjectPack.json is not valid JSON ($publishedObjectPackPath): $($_.Exception.Message)"
}
$objectPackFormatProp = if ($null -ne $objectPackJson) { $objectPackJson.PSObject.Properties["format"] } else { $null }
$objectPackItemsProp = if ($null -ne $objectPackJson) { $objectPackJson.PSObject.Properties["items"] } else { $null }
if (-not $objectPackFormatProp -or $objectPackFormatProp.Value -ne "wallarchivist-community-objects-v1" -or -not $objectPackItemsProp -or $null -eq $objectPackItemsProp.Value -or $objectPackItemsProp.Value -isnot [pscustomobject] -or @($objectPackItemsProp.Value.PSObject.Properties).Count -eq 0) {
    throw "Payload validation failed: Assets\CommunityObjectPack.json must contain format 'wallarchivist-community-objects-v1' and a non-empty 'items' object."
}
if (-not (Test-Path $repoObjectPackPath)) {
    throw "Payload validation failed: missing reference WallArchivist\Assets\CommunityObjectPack.json at $repoObjectPackPath"
}
$publishedObjectPackHash = (Get-FileHash -Path $publishedObjectPackPath -Algorithm SHA256).Hash.ToLowerInvariant()
$repoObjectPackHash = (Get-FileHash -Path $repoObjectPackPath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($publishedObjectPackHash -ne $repoObjectPackHash) {
    throw "Payload validation failed: Assets\CommunityObjectPack.json SHA-256 ($publishedObjectPackHash) does not match WallArchivist\Assets\CommunityObjectPack.json ($repoObjectPackHash)."
}
Write-Host "[WallArchivist] Payload checks passed (Debugger.IsSupported=false, DirectML trimmed, 6 model files, 16 theme PNGs, ClassificationRules & CommunityObjectPack SHA-256 verified)." -ForegroundColor Green

# 5. Preserve / bundle wall_glass.dll if present
$wallGlassCandidates = @()
if (-not [string]::IsNullOrWhiteSpace($WallGlassPath)) {
    $wallGlassCandidates += $WallGlassPath
}
$wallGlassCandidates += (Join-Path $RepoRoot "native\WallGlass\bin\$Runtime\wall_glass.dll")
$wallGlassCandidates += (Join-Path $StagingDir "wall_glass.dll")

$hasWallGlass = "0"
foreach ($candidate in $wallGlassCandidates) {
    if (Test-Path $candidate) {
        $destDll = Join-Path $StagingDir "wall_glass.dll"
        if ([System.IO.Path]::GetFullPath($candidate) -ne [System.IO.Path]::GetFullPath($destDll)) {
            Copy-Item -Force -Path $candidate -Destination $destDll
        }
        $noticesSrc = Join-Path $RepoRoot "native\WallGlass\NOTICES.txt"
        $noticesDest = Join-Path $StagingDir "WallGlass-NOTICES.txt"
        if ((Test-Path $noticesSrc) -and -not (Test-Path $noticesDest)) {
            Copy-Item -Force -Path $noticesSrc -Destination $noticesDest
        }
        $hasWallGlass = "1"
        Write-Host "[WallArchivist] Included wall_glass.dll from $candidate" -ForegroundColor Green
        break
    }
}
if ($hasWallGlass -eq "0") {
    Write-Host "[WallArchivist] wall_glass.dll not present in payload; installer will preserve any user-installed copy on upgrade." -ForegroundColor Yellow
}

function Write-Sha256File([string]$FilePath) {
    $hash = (Get-FileHash -Path $FilePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $name = [System.IO.Path]::GetFileName($FilePath)
    $shaPath = "$FilePath.sha256"
    [System.IO.File]::WriteAllText($shaPath, "$hash  $name`n", (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "[WallArchivist] SHA-256: $hash  $name" -ForegroundColor Gray
    return $shaPath
}

# 6. Optional portable .zip packaging (keeps existing portable release workflow 100% intact)
if ($BuildPortableZip -or $PortableOnly) {
    $zipName = "WallArchivist-$CleanVersion-$Runtime.zip"
    $zipPath = Join-Path $OutputDir $zipName
    if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
    Write-Host "[WallArchivist] Creating portable ZIP: $zipPath" -ForegroundColor Cyan
    Compress-Archive -Path (Join-Path $StagingDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
    $null = Write-Sha256File $zipPath
    if ($PortableOnly) {
        Write-Host "[WallArchivist] Portable build complete (-PortableOnly)." -ForegroundColor Green
        return
    }
}

# 7. Locate Inno Setup Compiler (ISCC.exe)
function Find-Iscc([string]$ExplicitPath) {
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        if (Test-Path $ExplicitPath) { return (Resolve-Path $ExplicitPath).Path }
        throw "Specified -IsccPath does not exist: $ExplicitPath"
    }

    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        (Join-Path $env:TEMP "InnoSetup6\tools\ISCC.exe"),
        (Join-Path $env:TEMP "InnoSetup6\ISCC.exe")
    )
    foreach ($c in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($c) -and (Test-Path $c)) {
            return (Resolve-Path $c).Path
        }
    }

    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

$resolvedIscc = Find-Iscc $IsccPath
if (-not $resolvedIscc) {
    Write-Host ""
    Write-Host "[WallArchivist] Inno Setup 6 (ISCC.exe) was not found on this machine." -ForegroundColor Yellow
    Write-Host "Install Inno Setup 6 with this 1-line command, then re-run scripts/build-installer.ps1:" -ForegroundColor Yellow
    Write-Host "  winget install --id JRSoftware.InnoSetup -e --source winget" -ForegroundColor White
    Write-Host "(Or pass -IsccPath <path\to\ISCC.exe>, or use -PortableOnly to build only the portable .zip.)" -ForegroundColor Gray
    exit 2
}

Write-Host "[WallArchivist] Using ISCC: $resolvedIscc" -ForegroundColor Cyan

# 8. Detect ChineseSimplified.isl cleanly (never fails if absent)
$isccDir = Split-Path -Parent $resolvedIscc
$chineseIslCandidates = @(
    (Join-Path $isccDir "Languages\ChineseSimplified.isl"),
    (Join-Path $RepoRoot "installer\Languages\ChineseSimplified.isl")
)
$chineseIsl = $null
foreach ($isl in $chineseIslCandidates) {
    if (Test-Path $isl) {
        $chineseIsl = (Resolve-Path $isl).Path
        break
    }
}

$isccArgs = @(
    "/DMyAppVersion=$CleanVersion",
    "/DMyAppNumericVersion=$NumericVersion",
    "/DSourceDir=$StagingDir",
    "/DOutputDir=$OutputDir",
    "/DAppIconFile=$IconPath",
    "/DLicenseFilePath=$LicensePath",
    "/DHasWallGlass=$hasWallGlass"
)
if ($chineseIsl) {
    Write-Host "[WallArchivist] Bilingual mode: ChineseSimplified + English ($chineseIsl)" -ForegroundColor Green
    $isccArgs += "/DChineseIsl=$chineseIsl"
} else {
    Write-Host "[WallArchivist] ChineseSimplified.isl not found next to ISCC.exe; compiling with English fallback cleanly." -ForegroundColor Yellow
}
$isccArgs += $IssPath

Write-Host "[WallArchivist] Compiling installer..." -ForegroundColor Cyan
& $resolvedIscc @isccArgs
if ($LASTEXITCODE -ne 0) {
    throw "ISCC.exe failed with exit code $LASTEXITCODE"
}

$setupExe = Join-Path $OutputDir "WallArchivist-Setup-$CleanVersion-$Runtime.exe"
if (-not (Test-Path $setupExe)) {
    throw "Expected installer output not found: $setupExe"
}

$null = Write-Sha256File $setupExe
$sizeMb = [Math]::Round((Get-Item $setupExe).Length / 1MB, 2)
Write-Host "[WallArchivist] Installer ready: $setupExe ($sizeMb MB)" -ForegroundColor Green
