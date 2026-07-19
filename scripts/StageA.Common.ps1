Set-StrictMode -Version Latest

function Open-VerifiedNuGetPackageArchive {
    param(
        [Parameter(Mandatory)][string]$PackageRoot,
        [Parameter(Mandatory)][string]$PackageId,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$ContentHash
    )

    $stem = "$($PackageId.ToLowerInvariant()).$($Version.ToLowerInvariant())"
    $metadataPath = Join-Path $PackageRoot '.nupkg.metadata'
    $nupkgPath = Join-Path $PackageRoot "$stem.nupkg"
    $sidecarPath = Join-Path $PackageRoot "$stem.nupkg.sha512"
    if (-not (Test-Path -LiteralPath $metadataPath -PathType Leaf) -or -not (Test-Path -LiteralPath $nupkgPath -PathType Leaf) -or -not (Test-Path -LiteralPath $sidecarPath -PathType Leaf)) {
        throw 'The fresh restore did not provide all required package archive evidence files.'
    }
    $metadata = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json -AsHashtable
    if ([string]::IsNullOrWhiteSpace($metadata.contentHash) -or -not [string]::Equals([string]$metadata.contentHash, $ContentHash, [System.StringComparison]::Ordinal)) {
        throw 'Package metadata contentHash does not exactly match packages.lock.json.'
    }
    $actualHash = [System.Security.Cryptography.SHA512]::HashData([System.IO.File]::ReadAllBytes($nupkgPath))
    $sidecarHash = [Convert]::FromBase64String((Get-Content -LiteralPath $sidecarPath -Raw).Trim())
    if (-not [System.Security.Cryptography.CryptographicOperations]::FixedTimeEquals($actualHash, $sidecarHash)) {
        throw 'Raw .nupkg SHA512 does not match its .nupkg.sha512 sidecar.'
    }
    return [System.IO.Compression.ZipFile]::OpenRead($nupkgPath)
}
