#!/usr/bin/env pwsh
# Frontend build script - handles TypeScript, bundling, asset copying, and compression
# Cross-platform: Windows, macOS, Linux
#
# IMPORTANT FOR PUBLISH BUILDS:
#   This script MUST run BEFORE 'dotnet publish' starts!
#   The csproj uses static ItemGroups for EmbeddedResource which are evaluated
#   when MSBuild loads the project. If files don't exist at that moment,
#   they won't be embedded and you'll get 404 errors.
#
#   Correct order in release scripts:
#     1. frontend-build.ps1 -Publish    <-- Creates wwwroot with compressed files
#     2. dotnet publish                  <-- Embeds existing files
#
# Usage:
#   ./frontend-build.ps1                    # Debug build (TypeScript + assets)
#   ./frontend-build.ps1 -Publish           # Publish build (+ Brotli compression)
#   ./frontend-build.ps1 -Version "1.2.3"   # With version injection

param(
    [switch]$Publish,        # Enable Brotli compression for publish builds
    [switch]$DevRelease,     # Include source maps in publish (for dev/prerelease builds)
    [switch]$SkipVerify,     # Skip npm verify/lint/typecheck gates when another job already owns them
    [switch]$StaticOnly,     # Rebuild transformed static assets without regenerating or bundling TypeScript
    [string]$Version = "dev" # Version to inject into BUILD_VERSION
)

$ErrorActionPreference = "Stop"
$WwwRoot = Join-Path $PSScriptRoot "wwwroot"
$TsSource = Join-Path $PSScriptRoot "src/ts"
$StaticSource = Join-Path $PSScriptRoot "src/static"
$MobileDeviceBridgeSource = Join-Path $PSScriptRoot "src/mobile-device-bridge"
$BundleDirectory = Join-Path $WwwRoot "js"
$EntryBundles = @("terminal.min.js", "login.min.js")
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "../..")
$NodeModulesRoot = Join-Path $PSScriptRoot "node_modules"
$vncPatch = Join-Path $PSScriptRoot "patches/@novnc+novnc+1.7.0.patch"
# Resolve the locked project-local bundler independently of the caller's directory.
$esbuildCommand = Join-Path $NodeModulesRoot $(if ($IsWindows) { ".bin/esbuild.cmd" } else { ".bin/esbuild" })
$AssetVersionPlaceholder = "__MIDTERM_ASSET_VERSION__"

# Validate before minification turns corrupted text into valid ASCII escapes.
# UTF-8 bytes read as Windows-1252 and saved again are still valid UTF-8.
$strictUtf8 = [System.Text.UTF8Encoding]::new($false, $true)
$badText = [regex]'\uFFFD|\u00C2[\u00A0\u00B7]|\u00C3\u2014|\u00E2[\u20AC\u2013\u2014\u201C\u02C6\u2020][\u0080-\u00BF\u0152\u0153\u0160\u0161\u0178\u017D\u017E\u0192\u02C6\u02DC\u2010-\u203A\u20AC]'
foreach ($root in @($TsSource, $StaticSource)) {
    foreach ($file in Get-ChildItem -LiteralPath $root -File -Recurse) {
        if ($file.Extension -notin '.ts', '.js', '.css', '.html', '.json') { continue }
        $sourceText = $strictUtf8.GetString([System.IO.File]::ReadAllBytes($file.FullName))
        $badMatch = $badText.Match($sourceText)
        if ($badMatch.Success) {
            $line = 1 + [regex]::Matches($sourceText.Substring(0, $badMatch.Index), "\n").Count
            throw "Suspected text encoding corruption in $($file.FullName) at line $line. Check the original UTF-8 source."
        }
    }
}

if ($StaticOnly -and $Publish) {
    throw "-StaticOnly is a source-dev operation and cannot be combined with -Publish."
}

if (Test-Path $WwwRoot) {
    Get-ChildItem -Path $WwwRoot -Filter "*.br" -File -Recurse | Remove-Item -Force
}

# ===========================================
# PRECHECK: Required toolchain/dependencies
# ===========================================
if (-not (Get-Command node -ErrorAction SilentlyContinue)) {
    Write-Error "Node.js is required but was not found in PATH. Install Node.js 24.x and run npm ci."
    exit 1
}

if (-not (Get-Command npm -ErrorAction SilentlyContinue)) {
    Write-Error "npm is required but was not found in PATH. Install Node.js/npm and run npm ci."
    exit 1
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Error ".NET SDK is required but was not found in PATH."
    exit 1
}

$officePackages = @('docx-preview', 'exceljs', '@meshesha/pptxjs', 'fflate')
$requiredNodeDeps = @(
    @{ Name = "typescript"; Path = Join-Path $NodeModulesRoot "typescript/lib/tsc.js" },
    @{ Name = "typescript-compiler"; Path = Join-Path $NodeModulesRoot "typescript-compiler/bin/tsc" },
    @{ Name = "eslint"; Path = Join-Path $NodeModulesRoot "eslint" },
    @{ Name = "esbuild"; Path = Join-Path $NodeModulesRoot "esbuild" },
    @{ Name = "prettier"; Path = Join-Path $NodeModulesRoot "prettier" },
    @{ Name = "openapi-typescript"; Path = Join-Path $NodeModulesRoot "openapi-typescript" },
    @{ Name = "three"; Path = Join-Path $NodeModulesRoot "three/build/three.module.js" },
    @{ Name = "pdfjs-dist"; Path = Join-Path $NodeModulesRoot "pdfjs-dist/package.json" },
    @{ Name = "swagger-ui-dist"; Path = Join-Path $NodeModulesRoot "swagger-ui-dist/package.json" }
)

foreach ($package in $officePackages) {
    $requiredNodeDeps += @{ Name = $package; Path = Join-Path $NodeModulesRoot "$package/package.json" }
}

function Get-MissingFrontendDeps {
    param([array]$Deps)

    $missing = @()
    foreach ($dep in $Deps) {
        if (-not (Test-Path $dep.Path)) {
            $missing += $dep.Name
        }
    }
    # Existing dev installs can predate the postinstall patch at the same npm version.
    $rfb = Join-Path $NodeModulesRoot "@novnc/novnc/core/rfb.js"
    if (-not (Test-Path -LiteralPath $rfb) -or -not [IO.File]::ReadAllText($rfb).Contains('get updatesPaused()')) {
        $missing += '@novnc/novnc (patched)'
    }
    return @($missing)
}

function Get-AssetFingerprint {
    param([string[]]$Paths)

    $files = foreach ($path in $Paths) {
        if (Test-Path $path -PathType Container) {
            Get-ChildItem -Path $path -File -Recurse
        }
        elseif (Test-Path $path -PathType Leaf) {
            Get-Item $path
        }
    }

    $entries = $files |
        Sort-Object FullName -Unique |
        ForEach-Object {
            $relativePath = [System.IO.Path]::GetRelativePath($RepoRoot, $_.FullName).Replace('\', '/')
            $fileHash = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            "$relativePath|$fileHash"
        }

    if (-not $entries) {
        return "dev"
    }

    $manifest = [string]::Join("`n", $entries)
    $hash = [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($manifest))
    return [Convert]::ToHexString($hash).ToLowerInvariant().Substring(0, 12)
}

function Invoke-NpmScript {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $false)][string]$Label = $Name
    )

    Write-Host $Label -ForegroundColor Cyan
    Push-Location $PSScriptRoot
    try {
        & npm run $Name
        if ($LASTEXITCODE -ne 0) {
            Write-Error ("npm run {0} failed" -f $Name)
            exit $LASTEXITCODE
        }
    }
    finally {
        Pop-Location
    }
}

$missingDeps = @(Get-MissingFrontendDeps -Deps $requiredNodeDeps)
if ($missingDeps.Count -gt 0) {
    Write-Host ("Missing frontend npm dependencies: {0}" -f ($missingDeps -join ", ")) -ForegroundColor Yellow
    Write-Host ("Attempting automatic install: npm ci --include=dev (project dir: {0})" -f $PSScriptRoot) -ForegroundColor Cyan

    Push-Location $PSScriptRoot
    try {
        & npm ci --include=dev
    }
    finally {
        Pop-Location
    }

    if ($LASTEXITCODE -ne 0) {
        Write-Error ("Automatic dependency install failed (npm ci exit code {0})." -f $LASTEXITCODE)
        exit $LASTEXITCODE
    }

    $missingAfterInstall = @(Get-MissingFrontendDeps -Deps $requiredNodeDeps)
    if ($missingAfterInstall.Count -gt 0) {
        Write-Error ("Frontend dependencies still missing after npm ci: {0}" -f ($missingAfterInstall -join ", "))
        exit 1
    }
}

# ===========================================
# PHASE 0: Prepare wwwroot output directory
# ===========================================
if ($Publish) {
    Write-Host "Cleaning wwwroot for fresh publish build..." -ForegroundColor Cyan
    Remove-Item -Path $WwwRoot -Recurse -Force -ErrorAction SilentlyContinue
}

# Create output directories
@('', 'js', 'css', 'fonts', 'img', 'openapi', 'swagger') | ForEach-Object {
    $dir = Join-Path $WwwRoot $_
    if (-not (Test-Path $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
}

# ===========================================
# PHASE 0.5: Generate API types from OpenAPI spec
# ===========================================
$OpenApiProject = Join-Path $PSScriptRoot "..\Ai.Tlbx.Ade.OpenApi\Ai.Tlbx.Ade.OpenApi.csproj"
$OpenApiSpec = Join-Path $PSScriptRoot "openapi\openapi.json"
$GeneratedTypes = Join-Path $TsSource "api.generated.ts"
$SwaggerSource = Join-Path $StaticSource "swagger"
$SwaggerUiRoot = Join-Path $NodeModulesRoot "swagger-ui-dist"

if (-not $StaticOnly) {
Write-Host "Generating API types from OpenAPI spec..." -ForegroundColor Cyan

# Build OpenAPI project to regenerate spec
Write-Host "  Building OpenAPI project..." -ForegroundColor DarkGray
$buildOutput = & dotnet build $OpenApiProject --verbosity quiet 2>&1
if ($LASTEXITCODE -ne 0) {
    Write-Host $buildOutput -ForegroundColor Red
    Write-Error "OpenAPI project build failed"
    exit $LASTEXITCODE
}

if (-not (Test-Path $OpenApiSpec)) {
    Write-Error "OpenAPI spec not generated at $OpenApiSpec"
    exit 1
}

Write-Host "  Generating TypeScript types..." -ForegroundColor DarkGray
# Run the project-local binaries directly: npx resolves by current directory and
# silently falls back to an arbitrary cached version when this script is invoked
# from outside the web project (e.g. scripts/dev.ps1), which yields generated
# output that disagrees with the lint gate.
& node (Join-Path $NodeModulesRoot "openapi-typescript/bin/cli.js") $OpenApiSpec -o $GeneratedTypes
if ($LASTEXITCODE -ne 0) { Write-Error "openapi-typescript failed"; exit $LASTEXITCODE }

$prettierOutput = @(& node (Join-Path $NodeModulesRoot "prettier/bin/prettier.cjs") --write $GeneratedTypes 2>&1)
$prettierExitCode = $LASTEXITCODE
if ($prettierExitCode -ne 0) {
    $prettierOutput | ForEach-Object { Write-Host $_ }
    Write-Error "prettier formatting failed"
    exit $prettierExitCode
}

Write-Host "  api.generated.ts updated" -ForegroundColor DarkGray
}

$AssetVersion = Get-AssetFingerprint -Paths @(
    $TsSource,
    $vncPatch,
    $StaticSource,
    $MobileDeviceBridgeSource,
    $OpenApiSpec,
    (Join-Path $PSScriptRoot "package.json"),
    (Join-Path $PSScriptRoot "package-lock.json")
)

Write-Host "Asset fingerprint: $AssetVersion" -ForegroundColor DarkGray

# ===========================================
# PHASE 1+2: Static verification
# ===========================================
if ($StaticOnly) {
    Write-Host "Skipping TypeScript verification for static-only sync..." -ForegroundColor DarkGray
}
elseif ($Publish) {
    if ($SkipVerify) {
        Write-Host "Skipping publish TypeScript/lint/test gate..." -ForegroundColor Yellow
    }
    else {
        Invoke-NpmScript -Name "verify" -Label "Running publish TypeScript/lint/test gate..."
    }
}
else {
    Invoke-NpmScript -Name "typecheck" -Label "Running production TypeScript type-check..."
    Invoke-NpmScript -Name "lint" -Label "Running production lint..."
}

# ===========================================
# PHASE 3: Bundle with esbuild
# ===========================================
if (-not $StaticOnly) {
Write-Host "Bundling with esbuild (version: $Version, assets: $AssetVersion)..." -ForegroundColor Cyan

$mainTs = Join-Path $TsSource "main.ts"
$loginTs = Join-Path $TsSource "login.ts"
$includeSourceMap = -not $Publish
$sourcemapArg = if ($includeSourceMap) { "--sourcemap=linked" } else { $null }
# esbuild --define requires a valid JS expression. Use single quotes for the string
# literal to avoid double-quote escaping issues across PowerShell + Windows cmd.exe.
$defineVersionArg = "--define:BUILD_VERSION='$Version'"
$defineAssetVersionArg = "--define:BUILD_ASSET_VERSION='$AssetVersion'"
$esbuildArgs = @("terminal.min=$mainTs", "login.min=$loginTs", "--bundle", "--minify", "--outdir=$BundleDirectory", "--target=es2020", $defineVersionArg, $defineAssetVersionArg)
if ($sourcemapArg) { $esbuildArgs += $sourcemapArg }
& $esbuildCommand @esbuildArgs

if ($LASTEXITCODE -ne 0) {
    Write-Error "esbuild failed"
    exit $LASTEXITCODE
}

foreach ($entry in $EntryBundles) {
    $jsSize = (Get-Item -LiteralPath (Join-Path $BundleDirectory $entry)).Length
    Write-Host "  $entry ($([math]::Round($jsSize/1KB, 1)) KB)" -ForegroundColor DarkGray
}
}

# ===========================================
# PHASE 4: Copy binary assets
# ===========================================
if ($StaticOnly) {
    # Source-dev sync is an exact mirror for static-owned destinations so deletes
    # do not survive in wwwroot. Generated bundles and vendor assets stay intact.
    Get-ChildItem -Path $WwwRoot -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in @('.html', '.txt', '.json', '.webmanifest', '.svg', '.png', '.ico', '.css', '.js') } |
        Remove-Item -Force
    foreach ($ownedDir in @('css', 'fonts', 'img', 'locales')) {
        $ownedPath = Join-Path $WwwRoot $ownedDir
        if (Test-Path $ownedPath) {
            Get-ChildItem -Path $ownedPath -File -Recurse | Remove-Item -Force
        }
    }
    $jsDir = Join-Path $WwwRoot 'js'
    if (Test-Path $jsDir) {
        Get-ChildItem -Path $jsDir -Filter '*.js' -File |
            Where-Object { $_.Name -notin $EntryBundles -and $_.Name -ne 'dom-capture.min.js' } |
            Remove-Item -Force
    }
}

# Binary asset compression notes (tested 2025-01):
#   - woff2 files are already Brotli-compressed internally, so most don't benefit
#   - EXCEPT Terminus.woff2 which has 62% reduction (unoptimized metadata?)
#   - woff (older format, zlib) benefits ~49% from Brotli
#   - ico files benefit ~49% (contains BMP data, not PNG)
#   - png files don't benefit (already DEFLATE compressed)
#   - Properly optimized woff2 (CascadiaCode, JetBrains) show 0-1% reduction
#
# Files worth compressing for publish (saves ~195 KB total):
#   - Terminus.woff2: 297 KB -> 112 KB (62% reduction, 185 KB saved)
#   - midFont.woff:    15 KB ->   8 KB (49% reduction, 7 KB saved)
#   - favicon.ico:     15 KB ->   8 KB (49% reduction, 7 KB saved)

Write-Host "Copying static assets..." -ForegroundColor Cyan
Write-Host "::group::Copying static assets"

# Chrome runs the bridge locally on the user's machine even when MidTerm is remote.
# Ship it as an unpacked MV3 extension archive; Chrome itself is the only runtime dependency.
$mobileDeviceBridgeArchive = Join-Path $WwwRoot "midterm-mobile-device-bridge.zip"
if (Test-Path $MobileDeviceBridgeSource) {
    Remove-Item $mobileDeviceBridgeArchive -Force -ErrorAction SilentlyContinue
    Compress-Archive -Path (Join-Path $MobileDeviceBridgeSource "*") -DestinationPath $mobileDeviceBridgeArchive -CompressionLevel Optimal
    Write-Host "  midterm-mobile-device-bridge.zip" -ForegroundColor DarkGray
}

# Binary files that benefit from Brotli compression (publish only)
# These get both the original (debug) and .br version (publish)
$compressibleBinaries = @(
    @{ Src = "fonts/Terminus.woff2"; Dst = "fonts/Terminus.woff2" },
    @{ Src = "fonts/midFont.woff"; Dst = "fonts/midFont.woff" },
    @{ Src = "favicon/favicon.ico"; Dst = "favicon.ico" }
)

# Binary files that don't benefit from compression (already optimized)
# woff2 uses Brotli internally, png uses DEFLATE
$nonCompressibleBinaries = @(
    @{ Pattern = "fonts/*.woff2"; Dst = "fonts"; Exclude = @("Terminus.woff2") },
    @{ Pattern = "img/*.png"; Dst = "img" },
    @{ Pattern = "img/backgrounds/*.webp"; Dst = "img/backgrounds" },
    @{ Pattern = "favicon/*.png"; Dst = "" }
)

# Copy compressible binaries (always copy original, compress for publish)
foreach ($file in $compressibleBinaries) {
    $srcPath = Join-Path $StaticSource $file.Src
    $dstPath = Join-Path $WwwRoot $file.Dst
    $dstDir = Split-Path $dstPath -Parent
    if (-not (Test-Path $dstDir)) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }

    Copy-Item $srcPath -Destination $dstPath -Force
    Write-Host "  $($file.Dst)" -ForegroundColor DarkGray
}

# Copy non-compressible binaries
foreach ($spec in $nonCompressibleBinaries) {
    $pattern = Join-Path $StaticSource $spec.Pattern
    $exclude = if ($spec.ContainsKey('Exclude')) { @($spec['Exclude']) } else { @() }

    Get-ChildItem -Path $pattern -ErrorAction SilentlyContinue | Where-Object { $_.Name -notin $exclude } | ForEach-Object {
        $dstDir = if ($spec['Dst']) { Join-Path $WwwRoot $spec['Dst'] } else { $WwwRoot }
        if (-not (Test-Path $dstDir)) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }
        Copy-Item $_.FullName -Destination $dstDir -Force
        $relPath = if ($spec['Dst']) { "$($spec['Dst'])/$($_.Name)" } else { $_.Name }
        Write-Host "  $relPath" -ForegroundColor DarkGray
    }
}
Write-Host "::endgroup::"

# Compress select binary files for publish (see notes above for rationale)
if ($Publish) {
    Write-Host "Compressing select binary assets..." -ForegroundColor Cyan
    Write-Host "::group::Compressing binary assets"
    foreach ($file in $compressibleBinaries) {
        $srcPath = Join-Path $WwwRoot $file.Dst
        $dstPath = "$srcPath.br"

        $bytes = [System.IO.File]::ReadAllBytes($srcPath)
        $memStream = [System.IO.MemoryStream]::new()
        $brotli = [System.IO.Compression.BrotliStream]::new($memStream, [System.IO.Compression.CompressionLevel]::SmallestSize)
        $brotli.Write($bytes, 0, $bytes.Length)
        $brotli.Close()
        [System.IO.File]::WriteAllBytes($dstPath, $memStream.ToArray())

        $srcSize = $bytes.Length
        $dstSize = $memStream.ToArray().Length
        $reduction = [math]::Round((1 - $dstSize / $srcSize) * 100)

        Write-Host "  $($file.Dst) -> $($file.Dst).br ($srcSize -> $dstSize bytes, $reduction% reduction)" -ForegroundColor DarkGray

        # Remove original for publish (only .br embedded)
        Remove-Item $srcPath -Force
    }
    Write-Host "::endgroup::"
}

# ===========================================
# PHASE 5: Process text assets
# ===========================================
# Text files to process (compress for publish, copy for debug)
$textExtensions = @('*.html', '*.css', '*.js', '*.txt', '*.json', '*.webmanifest', '*.svg')
$totalSaved = 0

function Process-TextFile {
    param([string]$Source, [string]$Destination, [bool]$Compress)

    $content = [System.IO.File]::ReadAllText($Source)
    $processedContent = $content.Replace($AssetVersionPlaceholder, $AssetVersion)
    $tempPath = $null

    if ($Compress) {
        $dstPath = "$Destination.br"
        $srcStream = $null
        $dstStream = $null
        $brotli = $null

        try {
            $tempPath = [System.IO.Path]::GetTempFileName()
            [System.IO.File]::WriteAllText($tempPath, $processedContent, [System.Text.Encoding]::UTF8)
            $srcStream = [System.IO.File]::OpenRead($tempPath)
            $dstStream = [System.IO.File]::Create($dstPath)
            $brotli = [System.IO.Compression.BrotliStream]::new(
                $dstStream,
                [System.IO.Compression.CompressionLevel]::SmallestSize
            )
            $srcStream.CopyTo($brotli)
            $brotli.Flush()

            $srcSize = [System.Text.Encoding]::UTF8.GetByteCount($processedContent)
            $dstSize = (Get-Item $dstPath).Length
            $reduction = [math]::Round((1 - $dstSize / $srcSize) * 100)

            return @{ Saved = ($srcSize - $dstSize); Reduction = $reduction }
        }
        finally {
            if ($null -ne $brotli) { $brotli.Dispose() }
            if ($null -ne $dstStream) { $dstStream.Dispose() }
            if ($null -ne $srcStream) { $srcStream.Dispose() }
            if ($null -ne $tempPath -and (Test-Path $tempPath)) { Remove-Item $tempPath -Force }
        }
    }
    else {
        [System.IO.File]::WriteAllText($Destination, $processedContent, [System.Text.Encoding]::UTF8)
        return @{ Saved = 0; Reduction = 0 }
    }
}

if ($Publish) {
    Write-Host "Compressing text assets with Brotli..." -ForegroundColor Cyan
    Write-Host "::group::Compressing text assets"
}

# Root-level text files (HTML, manifest, etc.) -> wwwroot/
Get-ChildItem -Path "$StaticSource\*" -Include $textExtensions | ForEach-Object {
    $dstName = $_.Name
    $dstPath = Join-Path $WwwRoot $dstName
    $result = Process-TextFile -Source $_.FullName -Destination $dstPath -Compress $Publish

    if ($Publish) {
        $totalSaved += $result.Saved
        Write-Host "  $dstName -> $dstName.br ($($result.Reduction)% reduction)" -ForegroundColor DarkGray
    }
    else {
        Write-Host "  $dstName" -ForegroundColor DarkGray
    }
}

# CSS files -> wwwroot/css/ (minified)
$cssSource = Join-Path $StaticSource "css"
Get-ChildItem -Path "$cssSource\*" -Include @('*.css') | ForEach-Object {
    $dstPath = Join-Path $WwwRoot "css/$($_.Name)"
    $srcSize = $_.Length

    # Minify with esbuild
    $null = & $esbuildCommand $_.FullName --minify --outfile=$dstPath 2>&1
    if ($LASTEXITCODE -ne 0) { Write-Error "CSS esbuild failed for $($_.Name)"; exit $LASTEXITCODE }
    $minifiedContent = [System.IO.File]::ReadAllText($dstPath).Replace($AssetVersionPlaceholder, $AssetVersion)
    [System.IO.File]::WriteAllText($dstPath, $minifiedContent, [System.Text.Encoding]::UTF8)
    $minSize = [System.Text.Encoding]::UTF8.GetByteCount($minifiedContent)

    if ($Publish) {
        # Brotli compress the minified file
        $brPath = "$dstPath.br"
        $srcStream = $null
        $dstStream = $null
        $brotli = $null
        try {
            $srcStream = [System.IO.File]::OpenRead($dstPath)
            $dstStream = [System.IO.File]::Create($brPath)
            $brotli = [System.IO.Compression.BrotliStream]::new($dstStream, [System.IO.Compression.CompressionLevel]::SmallestSize)
            $srcStream.CopyTo($brotli)
            $brotli.Flush()
        }
        finally {
            if ($null -ne $brotli) { $brotli.Dispose() }
            if ($null -ne $dstStream) { $dstStream.Dispose() }
            if ($null -ne $srcStream) { $srcStream.Dispose() }
        }
        Remove-Item $dstPath -Force
        $brSize = (Get-Item $brPath).Length
        $totalSaved += ($srcSize - $brSize)
        $reduction = [math]::Round((1 - $brSize / $srcSize) * 100)
        Write-Host "  css/$($_.Name) -> css/$($_.Name).br ($reduction% reduction)" -ForegroundColor DarkGray
    }
    else {
        Write-Host "  css/$($_.Name)" -ForegroundColor DarkGray
    }
}

# Fonts text files (OFL.txt license) -> wwwroot/fonts/
$fontsSource = Join-Path $StaticSource "fonts"
Get-ChildItem -Path "$fontsSource\*" -Include @('*.txt') | ForEach-Object {
    $dstPath = Join-Path $WwwRoot "fonts/$($_.Name)"
    $result = Process-TextFile -Source $_.FullName -Destination $dstPath -Compress $Publish

    if ($Publish) {
        $totalSaved += $result.Saved
        Write-Host "  fonts/$($_.Name) -> fonts/$($_.Name).br ($($result.Reduction)% reduction)" -ForegroundColor DarkGray
    }
    else {
        Write-Host "  fonts/$($_.Name)" -ForegroundColor DarkGray
    }
}

# Locale translation files -> wwwroot/locales/
$localesSource = Join-Path $StaticSource "locales"
if (Test-Path $localesSource) {
    $localesDir = Join-Path $WwwRoot "locales"
    if (-not (Test-Path $localesDir)) {
        New-Item -ItemType Directory -Path $localesDir -Force | Out-Null
    }
    Get-ChildItem -Path "$localesSource\*.json" | ForEach-Object {
        $dstPath = Join-Path $localesDir $_.Name
        $result = Process-TextFile -Source $_.FullName -Destination $dstPath -Compress $Publish

        if ($Publish) {
            $totalSaved += $result.Saved
            Write-Host "  locales/$($_.Name) -> locales/$($_.Name).br ($($result.Reduction)% reduction)" -ForegroundColor DarkGray
        }
        else {
            Write-Host "  locales/$($_.Name)" -ForegroundColor DarkGray
        }
    }
}

# SVG image assets -> wwwroot/img/
$imageSource = Join-Path $StaticSource "img"
if (Test-Path $imageSource) {
    $imageDir = Join-Path $WwwRoot "img"
    if (-not (Test-Path $imageDir)) {
        New-Item -ItemType Directory -Path $imageDir -Force | Out-Null
    }
    else {
        # Keep generated public SVGs as an exact mirror of src/static/img so
        # retired brand assets cannot survive indefinitely in wwwroot.
        Get-ChildItem -Path $imageDir -Filter '*.svg' -File | Remove-Item -Force
    }
    Get-ChildItem -Path "$imageSource\*.svg" | ForEach-Object {
        $dstPath = Join-Path $imageDir $_.Name
        $result = Process-TextFile -Source $_.FullName -Destination $dstPath -Compress $Publish

        if ($Publish) {
            $totalSaved += $result.Saved
            Write-Host "  img/$($_.Name) -> img/$($_.Name).br ($($result.Reduction)% reduction)" -ForegroundColor DarkGray
        }
        else {
            Write-Host "  img/$($_.Name)" -ForegroundColor DarkGray
        }
    }
}

# Additional JS files (not bundled, e.g. audio worklets) -> wwwroot/js/
$jsSource = Join-Path $StaticSource "js"
if (Test-Path $jsSource) {
    Get-ChildItem -Path "$jsSource\*" -Include @('*.js') | ForEach-Object {
        $dstPath = Join-Path $WwwRoot "js/$($_.Name)"
        $result = Process-TextFile -Source $_.FullName -Destination $dstPath -Compress $Publish

        if ($Publish) {
            $totalSaved += $result.Saved
            Write-Host "  js/$($_.Name) -> js/$($_.Name).br ($($result.Reduction)% reduction)" -ForegroundColor DarkGray
        }
        else {
            Write-Host "  js/$($_.Name)" -ForegroundColor DarkGray
        }
    }
}

# OpenAPI spec -> wwwroot/openapi/
$openApiDst = Join-Path $WwwRoot "openapi/openapi.json"
$openApiResult = Process-TextFile -Source $OpenApiSpec -Destination $openApiDst -Compress $Publish
if ($Publish) {
    $totalSaved += $openApiResult.Saved
    Write-Host "  openapi/openapi.json -> openapi/openapi.json.br ($($openApiResult.Reduction)% reduction)" -ForegroundColor DarkGray
}
else {
    Write-Host "  openapi/openapi.json" -ForegroundColor DarkGray
}

# Swagger UI assets -> wwwroot/swagger/
$swaggerTextAssets = @(
    @{ Src = Join-Path $SwaggerUiRoot "swagger-ui.css"; Dst = Join-Path $WwwRoot "swagger/swagger-ui.css"; Label = "swagger/swagger-ui.css" },
    @{ Src = Join-Path $SwaggerUiRoot "swagger-ui-bundle.js"; Dst = Join-Path $WwwRoot "swagger/swagger-ui-bundle.js"; Label = "swagger/swagger-ui-bundle.js" },
    @{ Src = Join-Path $SwaggerUiRoot "swagger-ui-standalone-preset.js"; Dst = Join-Path $WwwRoot "swagger/swagger-ui-standalone-preset.js"; Label = "swagger/swagger-ui-standalone-preset.js" },
    @{ Src = Join-Path $SwaggerSource "index.html"; Dst = Join-Path $WwwRoot "swagger/index.html"; Label = "swagger/index.html" },
    @{ Src = Join-Path $SwaggerSource "swagger-initializer.js"; Dst = Join-Path $WwwRoot "swagger/swagger-initializer.js"; Label = "swagger/swagger-initializer.js" }
)

foreach ($asset in $swaggerTextAssets) {
    $result = Process-TextFile -Source $asset.Src -Destination $asset.Dst -Compress $Publish
    if ($Publish) {
        $totalSaved += $result.Saved
        Write-Host "  $($asset.Label) -> $($asset.Label).br ($($result.Reduction)% reduction)" -ForegroundColor DarkGray
    }
    else {
        Write-Host "  $($asset.Label)" -ForegroundColor DarkGray
    }
}

# Load desktop clients on demand. IronRDP embeds WASM as a data URL. Decode
# it locally instead of widening connect-src to allow data: fetches.
foreach ($protocol in @('rdp', 'vnc')) {
    $bundle = Join-Path $BundleDirectory "desktop-$protocol.js"
    & $esbuildCommand (Join-Path $TsSource "modules/sidebar/$protocol.ts") --bundle --format=esm --minify --target=es2022 "--outfile=$bundle"
    if ($LASTEXITCODE -ne 0) { throw "Desktop viewer bundle failed: $protocol" }
    if ($protocol -eq 'rdp') {
        $js = [IO.File]::ReadAllText($bundle)
        $inline = [regex]::new('"data:application/wasm;base64,([A-Za-z0-9+/=]+)"')
        if (!$inline.IsMatch($js)) { throw "Expected embedded IronRDP WASM" }
        [IO.File]::WriteAllText($bundle, $inline.Replace($js, 'Uint8Array.from(atob("$1"),c=>c.charCodeAt(0))'))
    }
    if ($Publish) {
        $null = Process-TextFile -Source $bundle -Destination $bundle -Compress $true
        Remove-Item -LiteralPath $bundle -Force
    }
}
$vncLicense = Join-Path $BundleDirectory 'novnc-LICENSE.txt'
$notices = foreach ($notice in @('LICENSE.txt', 'docs/LICENSE.MPL-2.0', 'docs/LICENSE.BSD-2-Clause', 'docs/LICENSE.BSD-3-Clause', 'vendor/pako/LICENSE')) {
    Get-Content -Raw -LiteralPath (Join-Path $NodeModulesRoot "@novnc/novnc/$notice")
}
$notices += "noVNC 1.7.0 source: https://github.com/novnc/noVNC/tree/v1.7.0"
$notices += "tlbx modifications to the noVNC core are available under MPL 2.0. Apply this patch to the npm package under node_modules:"
$notices += Get-Content -Raw -LiteralPath $vncPatch
[IO.File]::WriteAllText($vncLicense, ($notices -join [Environment]::NewLine))
if ($Publish) {
    $null = Process-TextFile -Source $vncLicense -Destination $vncLicense -Compress $true
    Remove-Item -LiteralPath $vncLicense -Force
}

# Mods can import('/js/three.module.js') on demand without a CDN or import map.
$threeBundle = Join-Path $BundleDirectory 'three.module.js'
$threeLicense = Get-Content -Raw (Join-Path $NodeModulesRoot 'three/LICENSE')
& $esbuildCommand (Join-Path $NodeModulesRoot 'three/build/three.module.js') --bundle --format=esm --minify --target=es2022 "--outfile=$threeBundle"
if ($LASTEXITCODE -ne 0) { throw 'Three.js module bundle failed' }
[IO.File]::WriteAllText($threeBundle, "/*! $threeLicense */`n" + [IO.File]::ReadAllText($threeBundle))
if ($Publish) {
    $null = Process-TextFile -Source $threeBundle -Destination $threeBundle -Compress $true
    Remove-Item -LiteralPath $threeBundle -Force
}


# Each sandbox loads only the renderer for the requested file type.
$officeOutput = Join-Path $WwwRoot 'js/office'
New-Item -ItemType Directory -Path $officeOutput -Force | Out-Null
foreach ($format in @('docx', 'xlsx', 'pptx')) {
    $bundle = Join-Path $officeOutput "$format.js"
    & $esbuildCommand (Join-Path $TsSource "modules/fileViewer/$format.ts") --bundle --minify --target=es2020 "--outfile=$bundle"
    if ($LASTEXITCODE -ne 0) { throw "Office viewer bundle failed: $format" }
    if ($Publish) {
        $null = Process-TextFile -Source $bundle -Destination $bundle -Compress $true
    }
}
foreach ($package in $officePackages) {
    $license = Join-Path $NodeModulesRoot "$package/LICENSE"
    $target = Join-Path $officeOutput ((Split-Path $package -Leaf) + '-LICENSE.txt')
    $null = Process-TextFile -Source $license -Destination $target -Compress $Publish
}

# PDF.js is bundled only into its isolated viewer, never the terminal bundle.
$pdfRoot = Join-Path $NodeModulesRoot "pdfjs-dist"
$pdfOutput = Join-Path $WwwRoot "pdf"
New-Item -ItemType Directory -Path $pdfOutput -Force | Out-Null
& $esbuildCommand (Join-Path $TsSource "pdfViewer.ts") --bundle --minify --format=esm --target=es2022 "--outfile=$pdfOutput/viewer.js"
if ($LASTEXITCODE -ne 0) { throw "PDF viewer bundle failed" }
foreach ($asset in @(
    @{ Source = Join-Path $StaticSource "pdf/index.html"; Name = "index.html" },
    @{ Source = Join-Path $StaticSource "pdf/viewer.css"; Name = "viewer.css" },
    @{ Source = Join-Path $pdfRoot "web/pdf_viewer.css"; Name = "pdf_viewer.css" },
    @{ Source = Join-Path $pdfRoot "build/pdf.worker.min.mjs"; Name = "worker.js" },
    @{ Source = Join-Path $pdfRoot "LICENSE"; Name = "LICENSE.txt" }
)) {
    $null = Process-TextFile -Source $asset.Source -Destination (Join-Path $pdfOutput $asset.Name) -Compress $Publish
}
# Preserve package paths and licenses for CMaps, fallback fonts and image decoders.
foreach ($folder in @('cmaps', 'standard_fonts', 'wasm', 'web/images')) {
    $destination = if ($folder -eq 'web/images') { Join-Path $pdfOutput 'images' } else { Join-Path $pdfOutput $folder }
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Get-ChildItem (Join-Path $pdfRoot $folder) -File | Where-Object {
        $_.Name -notin @('quickjs-eval.wasm', 'openjpeg_nowasm_fallback.js')
    } | ForEach-Object {
        $target = Join-Path $destination $(if ($_.Name -like 'LICENSE*') { $_.Name + '.txt' } else { $_.Name })
        if ($_.Extension -in @('.js', '.json', '.svg', '.txt') -or $_.Name -like 'LICENSE*') {
            $null = Process-TextFile -Source $_.FullName -Destination $target -Compress $Publish
        } else {
            Copy-Item -LiteralPath $_.FullName -Destination $target -Force
        }
    }
}
if ($Publish) {
    $null = Process-TextFile -Source (Join-Path $pdfOutput 'viewer.js') -Destination (Join-Path $pdfOutput 'viewer.js') -Compress $true
}

# DOM screenshot renderer — lazy-loaded inside the isolated preview
$captureSrc = Join-Path $NodeModulesRoot "@zumer/snapdom/dist/snapdom.mjs"
if (-not (Test-Path $captureSrc)) {
    throw "Pinned DOM screenshot renderer is missing. Run npm ci before building."
}
$dstPath = Join-Path $WwwRoot "js/dom-capture.min.js"
& $esbuildCommand $captureSrc --bundle --minify --format=iife --global-name=__tlbxDomCapture --target=es2020 "--outfile=$dstPath"
if ($LASTEXITCODE -ne 0) { throw "DOM screenshot renderer bundling failed" }
$result = Process-TextFile -Source $dstPath -Destination $dstPath -Compress $Publish
if ($Publish) {
    $totalSaved += $result.Saved
    Write-Host "  dom-capture.min.js -> dom-capture.min.js.br ($($result.Reduction)% reduction)" -ForegroundColor DarkGray
} else {
    Write-Host "  dom-capture.min.js" -ForegroundColor DarkGray
}

if ($Publish) {
    Write-Host "::endgroup::"
}

# ===========================================
# PHASE 6: Compress generated JS (publish only)
# ===========================================
if ($Publish) {
    Write-Host "Compressing generated JavaScript..." -ForegroundColor Cyan
    Write-Host "::group::Compressing generated JavaScript"

    $generatedFiles = foreach ($entry in $EntryBundles) {
        $bundle = Join-Path $BundleDirectory $entry
        $bundle
        if (Test-Path -LiteralPath "$bundle.map") { "$bundle.map" }
    }
    $generatedFiles | ForEach-Object {
        $src = $_
        $dst = "$src.br"
        $srcStream = $null
        $dstStream = $null
        $brotli = $null

        try {
            $srcStream = [System.IO.File]::OpenRead($src)
            $dstStream = [System.IO.File]::Create($dst)
            $brotli = [System.IO.Compression.BrotliStream]::new(
                $dstStream,
                [System.IO.Compression.CompressionLevel]::SmallestSize
            )
            $srcStream.CopyTo($brotli)
            $brotli.Flush()

            $srcSize = (Get-Item $src).Length
            $dstSize = (Get-Item $dst).Length
            $reduction = [math]::Round((1 - $dstSize / $srcSize) * 100)
            $totalSaved += ($srcSize - $dstSize)

            $fileName = Split-Path $src -Leaf
            Write-Host "  js/$fileName -> js/$fileName.br ($srcSize -> $dstSize bytes, $reduction% reduction)" -ForegroundColor DarkGray
        }
        finally {
            if ($null -ne $brotli) { $brotli.Dispose() }
            if ($null -ne $dstStream) { $dstStream.Dispose() }
            if ($null -ne $srcStream) { $srcStream.Dispose() }
        }
    }

    # Remove uncompressed JS files for publish (only .br embedded)
    Remove-Item -LiteralPath $generatedFiles -Force
    Write-Host "::endgroup::"

    Write-Host "  Total saved: $([math]::Round($totalSaved/1KB, 1)) KB" -ForegroundColor Green
}

Write-Host $(if ($StaticOnly) { "Static asset sync complete" } else { "Frontend build complete" }) -ForegroundColor Green
