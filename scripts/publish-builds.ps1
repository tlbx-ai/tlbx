#!/usr/bin/env pwsh
[CmdletBinding()]
param(
    [ValidateSet('Release','Backfill')][string]$Mode = 'Release',
    [string]$Tag,
    [uri]$ApiBase = 'https://builds.tlbx.ai',
    [switch]$LibraryOnly
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$script:BuildRepository = 'tlbx-ai/tlbx'
$script:BuildAudience = 'https://builds.tlbx.ai'
$script:BuildPlatforms = @('linux-arm64','linux-x64','osx-arm64','osx-x64','win-x64','win-x86')
$script:MaxBuildReleaseNotesLength = 32768

function Format-BuildReleaseNotes([string]$Notes) {
    if ($null -eq $Notes) { return '' }
    if ($Notes.Length -le $script:MaxBuildReleaseNotesLength) { return $Notes }
    $notice = "[Older release notes omitted to fit HTTPS build catalog limit; see the full changelog on GitHub.]`n`n"
    $keepLength = $script:MaxBuildReleaseNotesLength - $notice.Length
    $tail = $Notes.Substring($Notes.Length - $keepLength)
    $newline = $tail.IndexOf("`n")
    if ($newline -ge 0 -and $newline -lt ($tail.Length - 1)) {
        $tail = $tail.Substring($newline + 1)
    }
    return $notice + $tail
}

function Invoke-BuildGhJson([string[]]$Arguments) {
    $output = & gh @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'GitHub release/provenance verification failed.' }
    # gh may inherit color settings from an interactive caller.
    return ([regex]::Replace(($output -join "`n"), '\x1b\[[0-?]*[ -/]*[@-~]', '') | ConvertFrom-Json -Depth 100)
}

function Get-BuildPairs($Release) {
    $releaseTag = [string]$Release.tag_name
    if ($releaseTag -cnotmatch '^v\d+\.\d+\.\d+(-dev)?$' -or
        $Release.draft -isnot [bool] -or $Release.draft -or -not $Release.published_at -or
        $Release.prerelease -isnot [bool] -or $Release.prerelease -ne $releaseTag.EndsWith('-dev')) {
        throw 'Only a public, correctly tagged GitHub release can be mirrored.'
    }
    $assets = @{}
    foreach ($asset in $Release.assets) {
        $name = [string]$asset.name
        if ($assets.ContainsKey($name) -or $asset.size -le 0 -or $asset.size -gt 1GB -or
            [string]$asset.digest -cnotmatch '^sha256:[0-9a-f]{64}$') { throw 'Duplicate, empty, oversized or undigested release asset.' }
        $assets[$name] = $asset
    }
    $known = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($installer in @('tlbx-setup-win-x64.msi','tlbx-setup-win-x86.msi','tlbx-setup-win-x64.exe','tlbx-setup-win-x86.exe','tlbx-mac-arm64.dmg','tlbx-mac-x64.dmg','tlbx-mac-arm64.pkg','tlbx-mac-x64.pkg')) {
        $null = $known.Add($installer)
    }
    $pairs = @(
        foreach ($rid in $script:BuildPlatforms) {
            $extension = if ($rid.StartsWith('win-')) { 'zip' } else { 'tar.gz' }
            $archive = "mt-$rid.$extension"; $sbom = "mt-$rid.spdx.json"
            $null = $known.Add($archive); $null = $known.Add($sbom)
            if ($assets.ContainsKey($archive) -ne $assets.ContainsKey($sbom)) { throw "Incomplete archive/SPDX pair for $rid." }
            if ($assets.ContainsKey($archive)) { [pscustomobject]@{Rid=$rid; Archive=$assets[$archive]; Sbom=$assets[$sbom]} }
        }
    )
    if ($pairs.Count -eq 0 -or @($assets.Keys | Where-Object { -not $known.Contains($_) }).Count) { throw 'Release has no complete platforms or contains unexpected assets.' }
    return $pairs
}

function Select-BuildReleases([object[]]$Releases) {
    $public = @($Releases | Where-Object {
        -not $_.draft -and $_.published_at -and $_.tag_name -cmatch '^v\d+\.\d+\.\d+(-dev)?$' -and
        $_.prerelease -is [bool] -and $_.prerelease -eq $_.tag_name.EndsWith('-dev')
    })
    foreach ($dev in @($true,$false)) {
        $public | Where-Object prerelease -eq $dev |
            Sort-Object { [version]($_.tag_name -replace '^v|\-dev$','') } -Descending | Select-Object -First 3
    }
}

function Get-BuildSourceCommit([string]$ReleaseTag) {
    $reference = Invoke-BuildGhJson @('api', "repos/$script:BuildRepository/git/ref/tags/$ReleaseTag")
    $object = $reference.object
    for ($depth=0; $depth -lt 4; $depth++) {
        if ([string]$object.sha -cnotmatch '^[0-9a-f]{40}$') { throw 'Invalid release tag object.' }
        if ($object.type -eq 'commit') { return [string]$object.sha }
        if ($object.type -ne 'tag') { throw 'Release tag does not reference a commit.' }
        $reference = Invoke-BuildGhJson @('api', "repos/$script:BuildRepository/git/tags/$($object.sha)")
        $object = $reference.object
    }
    throw 'Release tag nesting exceeds the verification bound.'
}

function Assert-BuildAsset([string]$Path, $Asset) {
    if ((Get-Item -LiteralPath $Path).Length -ne $Asset.size -or
        ('sha256:' + (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()) -cne $Asset.digest) {
        throw "GitHub asset size/SHA256 mismatch: $($Asset.name)."
    }
}

function Save-BuildAsset($Asset, [string]$Path) {
    # The URL is constructed, never supplied by a release note or redirect config.
    $url = "https://github.com/$script:BuildRepository/releases/download/$script:CurrentBuildTag/$($Asset.name)"
    for ($attempt=1; $attempt -le 3; $attempt++) {
        try {
            Invoke-WebRequest -Uri $url -OutFile $Path -TimeoutSec 300 | Out-Null
            Assert-BuildAsset $Path $Asset
            return
        } catch {
            if ($attempt -eq 3) { throw "Release download/size/SHA256 verification failed: $($Asset.name)." }
            Start-Sleep -Seconds (2 * $attempt)
        }
    }
}

function Assert-BuildSbom([string]$Path) {
    if ((Get-Item -LiteralPath $Path).Length -gt 32MB) { throw 'SPDX asset exceeds its size limit.' }
    $sbom = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -Depth 100
    if ($sbom.spdxVersion -cne 'SPDX-2.3' -or $sbom.SPDXID -cne 'SPDXRef-DOCUMENT' -or $null -eq $sbom.packages -or @($sbom.packages).Count -eq 0) {
        throw 'Missing or invalid SPDX 2.3 document.'
    }
    return $sbom
}

function Test-ReleaseMetadataSignature {
    param(
        [Parameter(Mandatory=$true)][byte[]]$PayloadBytes,
        [Parameter(Mandatory=$true)][byte[]]$SignatureBytes,
        [Parameter(Mandatory=$true)][byte[]]$PublicKeyBytes
    )
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
    try {
        $bytesRead = 0
        $ecdsa.ImportSubjectPublicKeyInfo($PublicKeyBytes, [ref]$bytesRead)
        return $ecdsa.VerifyData(
            $PayloadBytes,
            $SignatureBytes,
            [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence)
    } finally {
        $ecdsa.Dispose()
    }
}

function Assert-SignedRelease {
    param(
        [Parameter(Mandatory=$true)][string]$ExtractDir,
        [Parameter(Mandatory=$true)][string]$ExpectedVersion,
        [Parameter(Mandatory=$true)][string]$ExpectedPlatform,
        [Parameter(Mandatory=$true)][string]$ExpectedChannel
    )
    $publicKeyBase64 = 'MHYwEAYHKoZIzj0CAQYFK4EEACIDYgAE9txOtWhrtgO7q8Hlpe7tzv8ARMHaLYpO1JFm9psIc6LyBMLgwgz0GXfL+kU7iDVK0GyE6q2nsz7AEhKfwfbQY7d+k/WKPDEvV6OzYIYStxW4v2mAKNY1XHyuOntapcb/'
    $manifestPath = Join-Path $ExtractDir 'version.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw 'Downloaded release is missing its signed version.json manifest.'
    }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    if ($manifest.signatureVersion -ne 2 -or
        [string]::IsNullOrWhiteSpace([string]$manifest.signedPayload) -or
        [string]::IsNullOrWhiteSpace([string]$manifest.metadataSignature)) {
        throw 'Downloaded release does not use the required signed manifest-v2 format.'
    }
    $payloadBytes = [Convert]::FromBase64String([string]$manifest.signedPayload)
    $signatureBytes = [Convert]::FromBase64String([string]$manifest.metadataSignature)
    $publicKeyBytes = [Convert]::FromBase64String($publicKeyBase64)
    if (-not (Test-ReleaseMetadataSignature -PayloadBytes $payloadBytes -SignatureBytes $signatureBytes -PublicKeyBytes $publicKeyBytes)) {
        throw 'Downloaded release metadata signature is invalid.'
    }
    $payload = [System.Text.Encoding]::UTF8.GetString($payloadBytes) | ConvertFrom-Json
    $expectedVersionNormalized = $ExpectedVersion.Trim().TrimStart('v', 'V')
    $payloadVersionNormalized = ([string]$payload.web).Trim().TrimStart('v', 'V')
    $metadataMatches =
        $payload.signatureVersion -eq 2 -and
        [string]$payload.web -ceq [string]$manifest.web -and
        [string]$payload.pty -ceq [string]$manifest.pty -and
        [int]$payload.protocol -eq [int]$manifest.protocol -and
        [string]$payload.minCompatiblePty -ceq [string]$manifest.minCompatiblePty -and
        [bool]$payload.webOnly -eq [bool]$manifest.webOnly -and
        [string]$payload.platform -ieq $ExpectedPlatform -and
        [string]$manifest.platform -ieq $ExpectedPlatform -and
        [string]$payload.channel -ieq $ExpectedChannel -and
        [string]$manifest.channel -ieq $ExpectedChannel -and
        $payloadVersionNormalized -ieq $expectedVersionNormalized
    if (-not $metadataMatches) {
        throw 'Downloaded release metadata does not match the selected version, channel, or platform.'
    }
    $signedChecksums = @($payload.checksums.PSObject.Properties)
    $manifestChecksums = @($manifest.checksums.PSObject.Properties)
    if ($signedChecksums.Count -eq 0 -or $signedChecksums.Count -ne $manifestChecksums.Count) {
        throw 'Downloaded release has missing or inconsistent signed checksums.'
    }
    foreach ($checksum in $signedChecksums) {
        $fileName = [string]$checksum.Name
        $expectedHash = ([string]$checksum.Value).ToLowerInvariant()
        $normalizedFileName = $fileName.Replace('\', '/')
        $segments = @($normalizedFileName.Split('/'))
        if ([string]::IsNullOrWhiteSpace($fileName) -or
            [System.IO.Path]::IsPathRooted($fileName) -or
            $segments.Count -eq 0 -or
            @($segments | Where-Object { [string]::IsNullOrWhiteSpace($_) -or $_ -in @('.', '..') }).Count -gt 0 -or
            $expectedHash -notmatch '^[0-9a-f]{64}$') {
            throw "Downloaded release contains an unsafe checksum entry: $fileName"
        }
        $manifestProperty = $manifest.checksums.PSObject.Properties[$fileName]
        if ($null -eq $manifestProperty -or ([string]$manifestProperty.Value).ToLowerInvariant() -ne $expectedHash) {
            throw "Downloaded release checksum metadata is inconsistent for $fileName."
        }
        $relativePlatformPath = $normalizedFileName.Replace('/', [System.IO.Path]::DirectorySeparatorChar)
        $filePath = [System.IO.Path]::GetFullPath((Join-Path $ExtractDir $relativePlatformPath))
        $extractRoot = [System.IO.Path]::GetFullPath($ExtractDir).TrimEnd([char[]]@('\', '/'))
        if (-not $filePath.StartsWith($extractRoot + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Downloaded release contains an unsafe checksum entry: $fileName"
        }
        if (-not (Test-Path -LiteralPath $filePath -PathType Leaf)) {
            throw "Downloaded release is missing signed file $fileName."
        }
        $actualHash = (Get-FileHash -LiteralPath $filePath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $expectedHash) {
            throw "Downloaded release checksum verification failed for $fileName."
        }
    }
}

function Assert-BuildArchive([string]$Path, [string]$ReleaseTag, [string]$Rid, [string]$ExtractDir) {
    $windows=$Rid.StartsWith('win-')
    $allowed=@('version.json','runtime-inputs.json','SHA256SUMS.txt','THIRD-PARTY-LICENSES.txt')
    $allowed += if ($windows) {
        @('tlbx.exe','tlbx-server.exe','tlbx-pty.exe','tlbx-agent.exe','tlbx-tmux.exe','mt.exe','mthost.exe','mtagenthost.exe','mttmux.exe','conpty.dll','x64/OpenConsole.exe','arm64/OpenConsole.exe','x86/OpenConsole.exe')
    } else {
        @('tlbx','tlbx-server','tlbx-pty','tlbx-agent','mt','mthost','mtagenthost','mttmux')
    }
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $null=New-Item -ItemType Directory -Path $ExtractDir
    if ($windows) {
        $archive=[IO.Compression.ZipFile]::OpenRead($Path)
        try {
            $total=0L
            foreach ($entry in $archive.Entries) {
                $name=$entry.FullName
                if ($name.EndsWith('/')) {
                    if ($name -cnotin @('x64/','arm64/','x86/') -or $entry.Length -ne 0) { throw 'Unsafe archive directory.' }
                    continue
                }
                $type=($entry.ExternalAttributes -shr 16) -band 0xF000
                $total += $entry.Length
                if ($name -cnotin $allowed -or -not $seen.Add($name) -or $entry.Length -le 0 -or
                    $total -gt 2GB -or ($name -in @('version.json','runtime-inputs.json','SHA256SUMS.txt') -and $entry.Length -gt 1MB) -or ($type -ne 0 -and $type -ne 0x8000)) { throw 'Unsafe or oversized release archive.' }
            }
        } finally { $archive.Dispose() }
        Expand-Archive -LiteralPath $Path -DestinationPath $ExtractDir
    } else {
        $stream=[IO.File]::OpenRead($Path)
        $gzip=[IO.Compression.GZipStream]::new($stream,[IO.Compression.CompressionMode]::Decompress)
        $reader=[System.Formats.Tar.TarReader]::new($gzip)
        try {
            $total=0L
            while ($entry=$reader.GetNextEntry()) {
                $name=$entry.Name -creplace '^\./',''
                if ($entry.EntryType -eq [System.Formats.Tar.TarEntryType]::Directory -and $entry.Name -in @('.','./')) { continue }
                $total += $entry.Length
                if ($entry.EntryType -notin @([System.Formats.Tar.TarEntryType]::RegularFile,[System.Formats.Tar.TarEntryType]::V7RegularFile) -or
                    $name -cnotin $allowed -or -not $seen.Add($name) -or $entry.Length -le 0 -or $total -gt 2GB -or
                    ($name -in @('version.json','runtime-inputs.json','SHA256SUMS.txt') -and $entry.Length -gt 1MB)) { throw 'Unsafe, duplicate or oversized release archive entry.' }
                $destination=[IO.File]::Create((Join-Path $ExtractDir $name))
                try { $entry.DataStream.CopyTo($destination) } finally { $destination.Dispose() }
            }
        } finally { $reader.Dispose(); $gzip.Dispose(); $stream.Dispose() }
    }
    $hasNewSet = if ($windows) {
        @('tlbx.exe','tlbx-server.exe','tlbx-pty.exe','tlbx-agent.exe','tlbx-tmux.exe') | Where-Object { -not $seen.Contains($_) }
    } else {
        @('tlbx','tlbx-server','tlbx-pty','tlbx-agent') | Where-Object { -not $seen.Contains($_) }
    }
    $hasLegacySet = if ($windows) {
        @('mt.exe','mthost.exe','mtagenthost.exe','mttmux.exe') | Where-Object { -not $seen.Contains($_) }
    } else {
        @('mt','mthost','mtagenthost') | Where-Object { -not $seen.Contains($_) }
    }
    if (@($hasNewSet).Count -gt 0 -and @($hasLegacySet).Count -gt 0) {
        throw "Release archive is missing required binaries: $($hasNewSet -join ', ')."
    }
    $channel=if ($ReleaseTag.EndsWith('-dev')) { 'dev' } else { 'stable' }
    Assert-SignedRelease -ExtractDir $ExtractDir -ExpectedVersion $ReleaseTag -ExpectedPlatform $Rid -ExpectedChannel $channel
}

function Assert-BuildProvenance([string]$ArchivePath, [string]$SbomPath, [string]$ReleaseTag, [string]$SourceCommit) {
    $common=@('--repo',$script:BuildRepository,'--signer-workflow',"$script:BuildRepository/.github/workflows/release.yml",'--source-ref',"refs/tags/$ReleaseTag",'--source-digest',$SourceCommit,'--format','json')
    $archiveProof = @(Invoke-BuildGhJson (@('attestation','verify',$ArchivePath)+$common))
    # New releases attest the copied SPDX asset as a build output. Its contents
    # remain an older scan snapshot, so do not claim a fresh archive/SBOM binding.
    # Inspect the unique archive's verified subjects. Querying a shared SPDX digest
    # separately would lose old copies behind gh's default 30-attestation limit.
    $snapshotDigest = (Get-FileHash -LiteralPath $SbomPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $subjects = @($archiveProof | Where-Object { $_.verificationResult.statement.predicateType -ceq 'https://slsa.dev/provenance/v1' } | ForEach-Object { $_.verificationResult.statement.subject })
    if (@($subjects | Where-Object { [IO.Path]::GetFileName($_.name) -ceq [IO.Path]::GetFileName($SbomPath) -and $_.digest.sha256 -ceq $snapshotDigest }).Count) { return }
    # Historical public releases carry an exact archive/SBOM predicate instead.
    $attestations=@(Invoke-BuildGhJson (@('attestation','verify',$ArchivePath)+$common+@('--predicate-type','https://spdx.dev/Document/v2.3')))
    $sbomJson=Get-Content -LiteralPath $SbomPath -Raw
    $matches=@($attestations | Where-Object {
        [System.Text.Json.Nodes.JsonNode]::DeepEquals(
            [System.Text.Json.Nodes.JsonNode]::Parse($sbomJson),
            [System.Text.Json.Nodes.JsonNode]::Parse(($_.verificationResult.statement.predicate | ConvertTo-Json -Depth 100 -Compress)))
    })
    if ($matches.Count -eq 0) { throw 'Downloaded SPDX document differs from the verified archive attestation.' }
}

function Get-BuildOidcToken {
    if (-not $env:ACTIONS_ID_TOKEN_REQUEST_URL -or -not $env:ACTIONS_ID_TOKEN_REQUEST_TOKEN) { throw 'GitHub Actions OIDC is required.' }
    $separator=if ($env:ACTIONS_ID_TOKEN_REQUEST_URL.Contains('?')) { '&' } else { '?' }
    $url=$env:ACTIONS_ID_TOKEN_REQUEST_URL+$separator+'audience='+[uri]::EscapeDataString($script:BuildAudience)
    $response=Invoke-RestMethod -Uri $url -Headers @{Authorization="Bearer $env:ACTIONS_ID_TOKEN_REQUEST_TOKEN"} -TimeoutSec 30
    if (-not $response.value) { throw 'GitHub returned no OIDC token.' }
    # GitHub consumes this control command; the token is masked before any use.
    Write-Host "::add-mask::$($response.value)"
    return [string]$response.value
}

function Invoke-BuildRequest([uri]$Base, [string]$Method, [string]$RelativePath, [string]$FilePath, [string]$Json) {
    if ($Base.DnsSafeHost -cne 'builds.tlbx.ai' -or $Base.Scheme -ne 'https' -or $Base.Port -ne 443 -or $Base.UserInfo -or $Base.Query -or $Base.Fragment -or $Base.AbsolutePath -ne '/') { throw 'Build API must use an HTTPS origin on port 443.' }
    for ($attempt=1; $attempt -le 3; $attempt++) {
        $token=$null
        try {
            $token=Get-BuildOidcToken
            $parameters=@{Uri=([uri]::new($Base,$RelativePath)); Method=$Method; Headers=@{Authorization="Bearer $token"}; TimeoutSec=300; MaximumRedirection=0}
            if ($FilePath) { $parameters.InFile=$FilePath; $parameters.ContentType='application/octet-stream' }
            else { $parameters.Body=[Text.Encoding]::UTF8.GetBytes($Json); $parameters.ContentType='application/json' }
            $null=Invoke-RestMethod @parameters
            return
        } catch {
            $status=0
            if ($_.Exception.Response -and $_.Exception.Response.StatusCode) { $status=[int]$_.Exception.Response.StatusCode }
            $retry=$status -eq 0 -or $status -in @(408,425,429) -or $status -ge 500
            if (-not $retry -or $attempt -eq 3) { throw "Build API $Method failed (HTTP $status), after $attempt attempt(s). No credentials were logged." }
            Write-Warning "Build API $Method attempt $attempt/3 failed (HTTP $status); retrying identical content."
            Start-Sleep -Seconds (2*$attempt)
        } finally { $token=$null }
    }
}

function Publish-BuildRelease($Release, [uri]$Base) {
    $pairs=@(Get-BuildPairs $Release)
    $releaseTag=[string]$Release.tag_name
    $source=Get-BuildSourceCommit $releaseTag
    if ($Mode -eq 'Release' -and $env:GITHUB_SHA -and $source -cne $env:GITHUB_SHA) { throw 'Release tag commit differs from the publishing workflow.' }
    $script:CurrentBuildTag=$releaseTag
    $root=Join-Path ([IO.Path]::GetTempPath()) ('tlbx-build-publish-'+[guid]::NewGuid().ToString('N'))
    $null=New-Item -ItemType Directory -Path $root
    try {
        $inventory=@(
            foreach ($pair in $pairs) {
                $archive=Join-Path $root $pair.Archive.name; $sbom=Join-Path $root $pair.Sbom.name
                Save-BuildAsset $pair.Archive $archive; Save-BuildAsset $pair.Sbom $sbom
                $null=Assert-BuildSbom $sbom
                $extract=Join-Path $root $pair.Rid
                Assert-BuildArchive $archive $releaseTag $pair.Rid $extract
                Remove-Item -LiteralPath $extract -Recurse -Force
                Assert-BuildProvenance $archive $sbom $releaseTag $source
                foreach ($asset in @($pair.Archive,$pair.Sbom)) { [ordered]@{name=$asset.name;sha256=$asset.digest.Substring(7);size=[long]$asset.size} }
            }
        )
        $inventory=@($inventory|Sort-Object { $_.name })
        # Publication is the final operation, after every included pair is verified.
        foreach ($asset in $inventory) {
            Invoke-BuildRequest -Base $Base -Method PUT -RelativePath "api/v1/releases/$releaseTag/assets/$($asset.name)" -FilePath (Join-Path $root $asset.name)
        }
        $payload=[ordered]@{sourceCommit=$source;releaseNotes=(Format-BuildReleaseNotes ([string]$Release.body));assets=$inventory}|ConvertTo-Json -Depth 10 -Compress
        Invoke-BuildRequest -Base $Base -Method POST -RelativePath "api/v1/releases/$releaseTag/publish" -Json $payload
        Write-Host "Published $releaseTag to the HTTPS build catalog ($($pairs.Count) verified platform pairs)."
    } finally {
        # root is an unmodified, task-created child of the OS temporary directory.
        $expected=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)+[IO.Path]::DirectorySeparatorChar+'tlbx-build-publish-'
        if (-not [IO.Path]::GetFullPath($root).StartsWith($expected,[StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe build-publisher cleanup path.' }
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}

if ($LibraryOnly) { return }
if ($Mode -eq 'Release') {
    if ($Tag -cnotmatch '^v\d+\.\d+\.\d+(-dev)?$') { throw 'An exact release tag is required.' }
    $release=Invoke-BuildGhJson @('api',"repos/$script:BuildRepository/releases/tags/$Tag")
    if ($release.tag_name -cne $Tag) { throw 'GitHub release tag mismatch.' }
    Publish-BuildRelease $release $ApiBase
} else {
    $pages=Invoke-BuildGhJson @('api',"repos/$script:BuildRepository/releases?per_page=100",'--paginate','--slurp')
    $releases=@($pages|ForEach-Object { $_ })
    $selected=@(Select-BuildReleases $releases)
    if ($selected.Count -eq 0) { throw 'No public releases are available for backfill.' }
    $failures=@()
    foreach ($release in $selected) {
        try { Publish-BuildRelease $release $ApiBase }
        catch { $failures += $release.tag_name; Write-Warning "Backfill failed for $($release.tag_name): $($_.Exception.Message)" }
    }
    if ($failures.Count) { throw "Backfill incomplete: $($failures -join ', '). Rerun the manual repair workflow after fixing the failure." }
}
