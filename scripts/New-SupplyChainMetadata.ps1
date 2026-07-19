[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$outputPath = [System.IO.Path]::GetFullPath($OutputDir)
$repoRootWithSeparator = $repoRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
$namespace = 'https://spdx.org/spdxdocs/raztools-studio-'
if ($outputPath.StartsWith($repoRootWithSeparator, [System.StringComparison]::OrdinalIgnoreCase) -or [string]::Equals($outputPath, $repoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDir must be outside the repository.'
}

function Assert-CleanWorktree {
    $status = @(& git -C $repoRoot status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -ne 0) { throw 'Unable to determine Git worktree status.' }
    if ($status.Count -gt 0) {
        throw 'Git worktree must be clean, including untracked files, before creating supply-chain artifacts.'
    }
}

Assert-CleanWorktree
$forkCommit = (& git -C $repoRoot rev-parse HEAD).Trim()
$documentNamespace = $namespace + $forkCommit
$commitTimestamp = (& git -C $repoRoot show -s --format=%cI HEAD).Trim()
$created = [System.DateTimeOffset]::Parse($commitTimestamp, [System.Globalization.CultureInfo]::InvariantCulture).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
New-Item -ItemType Directory -Path $outputPath -Force | Out-Null

$lockFiles = @(Get-ChildItem -LiteralPath $repoRoot -Filter packages.lock.json -File -Recurse | Sort-Object FullName)
if ($lockFiles.Count -eq 0) { throw 'No packages.lock.json files found. Run dotnet restore before generating metadata.' }

$packages = @{}
foreach ($lockFile in $lockFiles) {
    $lock = Get-Content -LiteralPath $lockFile.FullName -Raw | ConvertFrom-Json -AsHashtable
    foreach ($framework in $lock.dependencies.Keys) {
        foreach ($package in $lock.dependencies[$framework].GetEnumerator()) {
            if ($package.Value.type -eq 'Project') { continue }
            $key = "$($package.Key)|$($package.Value.resolved)"
            $packages[$key] = [ordered]@{
                id = $package.Key
                version = $package.Value.resolved
                contentHash = $package.Value.contentHash
            }
        }
    }
}

$orderedPackages = @($packages.Values | Sort-Object id, version)
$nugetPackagesRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget\packages' }
$script:extractedLicenses = [System.Collections.Generic.List[object]]::new()
$script:packageEvidence = @{}

function Get-LicenseEvidence {
    param([System.Collections.IDictionary]$Package)

    $packageKey = "$($Package.id)|$($Package.version)"
    if ($script:packageEvidence.ContainsKey($packageKey)) { return $script:packageEvidence[$packageKey] }

    $packageRoot = Join-Path (Join-Path $nugetPackagesRoot $Package.id.ToLowerInvariant()) $Package.version.ToLowerInvariant()
    $nuspec = Get-ChildItem -LiteralPath $packageRoot -Filter '*.nuspec' -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $nuspec) {
        $script:packageEvidence[$packageKey] = [ordered]@{ sourceType = 'none'; source = ''; licenseDeclared = 'NOASSERTION'; noticeStatus = 'NOT VERIFIED' }
        return $script:packageEvidence[$packageKey]
    }

    [xml]$nuspecXml = Get-Content -LiteralPath $nuspec.FullName -Raw
    $metadata = $nuspecXml.SelectSingleNode('/*[local-name()="package"]/*[local-name()="metadata"]')
    $license = $metadata.SelectSingleNode('./*[local-name()="license"]')
    if ($null -ne $license -and -not [string]::IsNullOrWhiteSpace($license.InnerText)) {
        if ($license.type -eq 'expression') {
            $script:packageEvidence[$packageKey] = [ordered]@{ sourceType = 'nuspec-expression'; source = $license.InnerText.Trim(); licenseDeclared = $license.InnerText.Trim(); noticeStatus = 'DECLARED EXPRESSION; NOT INDEPENDENTLY VERIFIED' }
            return $script:packageEvidence[$packageKey]
        }
        if ($license.type -eq 'file') {
            $candidate = [System.IO.Path]::GetFullPath((Join-Path $packageRoot $license.InnerText.Trim()))
            $packageRootWithSeparator = $packageRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
            if ($candidate.StartsWith($packageRootWithSeparator, [System.StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
                $licenseId = "LicenseRef-NuGet-$($Package.id)-$($Package.version)" -replace '[^A-Za-z0-9.-]', '-'
                $licenseText = Get-Content -LiteralPath $candidate -Raw
                [void]$script:extractedLicenses.Add([ordered]@{
                    licenseId = $licenseId
                    extractedText = $licenseText
                    name = $license.InnerText.Trim()
                    comment = "Package file SHA256: $((Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash.ToLowerInvariant())"
                })
                $script:packageEvidence[$packageKey] = [ordered]@{ sourceType = 'package-license-file'; source = $license.InnerText.Trim(); licenseDeclared = $licenseId; noticeStatus = 'LOCAL LICENSE FILE CAPTURED' }
                return $script:packageEvidence[$packageKey]
            }
        }
    }

    $licenseUrl = $metadata.SelectSingleNode('./*[local-name()="licenseUrl"]')
    if ($null -ne $licenseUrl -and -not [string]::IsNullOrWhiteSpace($licenseUrl.InnerText)) {
        $script:packageEvidence[$packageKey] = [ordered]@{ sourceType = 'nuspec-license-url'; source = $licenseUrl.InnerText.Trim(); licenseDeclared = 'NOASSERTION'; noticeStatus = 'LICENSE URL METADATA ONLY; NOT VERIFIED' }
        return $script:packageEvidence[$packageKey]
    }
    $script:packageEvidence[$packageKey] = [ordered]@{ sourceType = 'none'; source = ''; licenseDeclared = 'NOASSERTION'; noticeStatus = 'NOT VERIFIED' }
    return $script:packageEvidence[$packageKey]
}

$spdxPackages = @($orderedPackages | ForEach-Object {
    $evidence = Get-LicenseEvidence -Package $_
    [ordered]@{
        SPDXID = "SPDXRef-Package-$($_.id)-$($_.version)" -replace '[^A-Za-z0-9.-]', '-'
        name = $_.id
        versionInfo = $_.version
        downloadLocation = 'NOASSERTION'
        filesAnalyzed = $false
        licenseConcluded = 'NOASSERTION'
        licenseDeclared = $evidence.licenseDeclared
        copyrightText = 'NOASSERTION'
        externalRefs = @([ordered]@{
            referenceCategory = 'PACKAGE-MANAGER'
            referenceType = 'purl'
            referenceLocator = "pkg:nuget/$($_.id)@$($_.version)"
            comment = "NuGet lock-file content hash: $($_.contentHash)"
        })
    }
})
$sbom = [ordered]@{
    spdxVersion = 'SPDX-2.3'
    dataLicense = 'CC0-1.0'
    SPDXID = 'SPDXRef-DOCUMENT'
    name = 'raztools-studio-managed-dependencies'
    documentNamespace = $documentNamespace
    creationInfo = [ordered]@{
        creators = @('Tool: scripts/New-SupplyChainMetadata.ps1')
        created = $created
    }
    packages = $spdxPackages
}
if ($script:extractedLicenses.Count -gt 0) { $sbom.hasExtractedLicensingInfos = $script:extractedLicenses }
[System.IO.File]::WriteAllText((Join-Path $outputPath 'managed-dependencies.spdx.json'), ($sbom | ConvertTo-Json -Depth 8) + "`n", [System.Text.UTF8Encoding]::new($false))

$notice = @(
    '# Third-party notices status',
    '',
    'This file is a package inventory, not a license notice.',
    'License evidence comes only from the corresponding local NuGet package nuspec or package license file.',
    'A declared expression or URL is source metadata, not independent verification. Every package still requires redistribution-obligation review before a distributable notice bundle is claimed complete.',
    '',
    '| Package | Version | NuGet lock-file content hash | License source | Declared license | License status |',
    '| --- | --- | --- | --- | --- | --- |'
)
foreach ($package in $orderedPackages) {
    $evidence = Get-LicenseEvidence -Package $package
    $source = if ([string]::IsNullOrWhiteSpace($evidence.source)) { $evidence.sourceType } else { "$($evidence.sourceType): $($evidence.source)" }
    $notice += "| $($package.id) | $($package.version) | $($package.contentHash) | $source | $($evidence.licenseDeclared) | $($evidence.noticeStatus) |"
}
[System.IO.File]::WriteAllText((Join-Path $outputPath 'THIRD_PARTY_NOTICES.md'), ($notice -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))
Write-Host "Wrote supply-chain metadata to $outputPath"
