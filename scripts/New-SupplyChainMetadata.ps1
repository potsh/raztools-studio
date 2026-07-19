[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'StageA.Common.ps1')

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$outputPath = [System.IO.Path]::GetFullPath($OutputDir)
$repoRootWithSeparator = $repoRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
$namespace = 'https://spdx.org/spdxdocs/raztools-studio-'
if ($outputPath.StartsWith($repoRootWithSeparator, [System.StringComparison]::OrdinalIgnoreCase) -or [string]::Equals($outputPath, $repoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDir must be outside the repository.'
}
if (Test-Path -LiteralPath $outputPath) { throw 'OutputDir must not already exist. This script never replaces or removes an existing target.' }
$buildId = [System.Guid]::NewGuid().ToString('N')
$markerName = '.raztools-stage-a-metadata.json'
$stagingPath = "$outputPath.raztools-stage-a-metadata-$buildId"

function Test-InvocationStagingDirectory {
    if (-not (Test-Path -LiteralPath (Join-Path $stagingPath $markerName) -PathType Leaf)) { return $false }
    try {
        $marker = Get-Content -LiteralPath (Join-Path $stagingPath $markerName) -Raw | ConvertFrom-Json
        return $marker.buildId -eq $buildId -and $marker.repoRoot -ceq $repoRoot -and $marker.outputPath -ceq $outputPath
    } catch { return $false }
}

function Assert-CleanWorktree {
    $status = @(& git -C $repoRoot status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -ne 0) { throw 'Unable to determine Git worktree status.' }
    if ($status.Count -gt 0) {
        throw 'Git worktree must be clean, including untracked files, before creating supply-chain artifacts.'
    }
}

function New-UnverifiedEvidence {
    param([string]$Reason)

    return [ordered]@{
        sourceType = 'unverified-package'
        source = $Reason
        licenseDeclared = 'NOASSERTION'
        noticeStatus = 'NOT VERIFIED'
    }
}

function Read-ZipEntryText {
    param(
        [System.IO.Compression.ZipArchive]$Archive,
        [string]$EntryName
    )

    $entry = @($Archive.Entries | Where-Object { [string]::Equals($_.FullName, $EntryName, [System.StringComparison]::Ordinal) })
    if ($entry.Count -ne 1) { throw "Package archive does not contain exactly one '$EntryName' entry." }
    $reader = [System.IO.StreamReader]::new($entry[0].Open(), [System.Text.UTF8Encoding]::new($false), $true)
    try { return $reader.ReadToEnd() }
    finally { $reader.Dispose() }
}

function Get-VerifiedPackageArchive {
    param([System.Collections.IDictionary]$Package)

    $packageRoot = Join-Path (Join-Path $temporaryPackagesRoot $Package.id.ToLowerInvariant()) $Package.version.ToLowerInvariant()
    return Open-VerifiedNuGetPackageArchive -PackageRoot $packageRoot -PackageId $Package.id -Version $Package.version -ContentHash $Package.contentHash
}

Assert-CleanWorktree
$forkCommit = (& git -C $repoRoot rev-parse HEAD).Trim()
$documentNamespace = $namespace + $forkCommit
$commitTimestamp = (& git -C $repoRoot show -s --format=%cI HEAD).Trim()
$created = [System.DateTimeOffset]::Parse($commitTimestamp, [System.Globalization.CultureInfo]::InvariantCulture).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
$projectPath = Join-Path $repoRoot 'AssetStudio.CLI\AssetStudio.CLI.csproj'
$temporaryPackagesRoot = Join-Path ([System.IO.Path]::GetTempPath()) "raztools-supply-chain-packages-$([System.Guid]::NewGuid().ToString('N'))"
$script:extractedLicenses = [System.Collections.Generic.List[object]]::new()
$script:packageEvidence = @{}

try {
    New-Item -ItemType Directory -Path $stagingPath -ErrorAction Stop | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $stagingPath $markerName), ([ordered]@{ buildId = $buildId; repoRoot = $repoRoot; outputPath = $outputPath } | ConvertTo-Json) + "`n", [System.Text.UTF8Encoding]::new($false))
    $deliveryPath = Join-Path $stagingPath 'delivery'
    New-Item -ItemType Directory -Path $deliveryPath -ErrorAction Stop | Out-Null
    New-Item -ItemType Directory -Path $temporaryPackagesRoot -ErrorAction Stop | Out-Null
    & dotnet restore $projectPath --locked-mode --no-cache --force --packages $temporaryPackagesRoot
    if ($LASTEXITCODE -ne 0) { throw 'Fresh locked restore for supply-chain evidence failed.' }

    $lockFiles = @(
        'AssetStudio.CLI',
        'AssetStudio.Utility',
        'AssetStudio',
        'AssetStudio.PInvoke',
        'AssetStudio.FBXWrapper' |
        ForEach-Object { Get-Item -LiteralPath (Join-Path $repoRoot "$_\packages.lock.json") -ErrorAction Stop }
    )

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

    function Get-LicenseEvidence {
        param([System.Collections.IDictionary]$Package)

        $packageKey = "$($Package.id)|$($Package.version)"
        if ($script:packageEvidence.ContainsKey($packageKey)) { return $script:packageEvidence[$packageKey] }

        $archive = $null
        try {
            $archive = Get-VerifiedPackageArchive -Package $Package
            $nuspecEntries = @($archive.Entries | Where-Object { $_.FullName.EndsWith('.nuspec', [System.StringComparison]::OrdinalIgnoreCase) -and $_.FullName.IndexOf('/') -lt 0 })
            if ($nuspecEntries.Count -ne 1) { throw 'Verified package archive does not contain exactly one root nuspec.' }
            [xml]$nuspecXml = Read-ZipEntryText -Archive $archive -EntryName $nuspecEntries[0].FullName
            $metadata = $nuspecXml.SelectSingleNode('/*[local-name()="package"]/*[local-name()="metadata"]')
            if ($null -eq $metadata) { throw 'Package nuspec has no metadata element.' }
            $license = $metadata.SelectSingleNode('./*[local-name()="license"]')
            if ($null -ne $license -and -not [string]::IsNullOrWhiteSpace($license.InnerText)) {
                if ($license.type -eq 'expression') {
                    $script:packageEvidence[$packageKey] = [ordered]@{ sourceType = 'verified-nupkg-nuspec-expression'; source = $license.InnerText.Trim(); licenseDeclared = $license.InnerText.Trim(); noticeStatus = 'DECLARED EXPRESSION; NOT INDEPENDENTLY VERIFIED' }
                    return $script:packageEvidence[$packageKey]
                }
                if ($license.type -eq 'file') {
                    $licenseEntryName = $license.InnerText.Trim().Replace('\', '/')
                    if ($licenseEntryName.StartsWith('/') -or @($licenseEntryName.Split('/') | Where-Object { $_ -eq '' -or $_ -eq '.' -or $_ -eq '..' }).Count -gt 0) {
                        throw 'Package nuspec license file path is invalid.'
                    }
                    $licenseText = Read-ZipEntryText -Archive $archive -EntryName $licenseEntryName
                    $licenseId = "LicenseRef-NuGet-$($Package.id)-$($Package.version)" -replace '[^A-Za-z0-9.-]', '-'
                    [void]$script:extractedLicenses.Add([ordered]@{
                        licenseId = $licenseId
                        extractedText = $licenseText
                        name = $licenseEntryName
                        comment = "Verified package archive license entry SHA256: $([System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([System.Text.UTF8Encoding]::new($false).GetBytes($licenseText))).ToLowerInvariant())"
                    })
                    $script:packageEvidence[$packageKey] = [ordered]@{ sourceType = 'verified-nupkg-license-file'; source = $licenseEntryName; licenseDeclared = $licenseId; noticeStatus = 'LOCAL LICENSE FILE CAPTURED FROM VERIFIED ARCHIVE' }
                    return $script:packageEvidence[$packageKey]
                }
            }

            $licenseUrl = $metadata.SelectSingleNode('./*[local-name()="licenseUrl"]')
            if ($null -ne $licenseUrl -and -not [string]::IsNullOrWhiteSpace($licenseUrl.InnerText)) {
                $script:packageEvidence[$packageKey] = [ordered]@{ sourceType = 'verified-nupkg-nuspec-license-url'; source = $licenseUrl.InnerText.Trim(); licenseDeclared = 'NOASSERTION'; noticeStatus = 'LICENSE URL METADATA ONLY; NOT VERIFIED' }
                return $script:packageEvidence[$packageKey]
            }
            $script:packageEvidence[$packageKey] = New-UnverifiedEvidence -Reason 'No license evidence in verified package nuspec.'
            return $script:packageEvidence[$packageKey]
        }
        catch {
            $script:packageEvidence[$packageKey] = New-UnverifiedEvidence -Reason $_.Exception.Message
            return $script:packageEvidence[$packageKey]
        }
        finally {
            if ($null -ne $archive) { $archive.Dispose() }
        }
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

    [System.IO.File]::WriteAllText((Join-Path $deliveryPath 'managed-dependencies.spdx.json'), ($sbom | ConvertTo-Json -Depth 8) + "`n", [System.Text.UTF8Encoding]::new($false))

    $notice = @(
        '# Third-party notices status',
        '',
        'This file is a package inventory, not a license notice.',
        'Package evidence comes only from a fresh, temporary NuGet packages directory populated by dotnet restore --locked-mode --no-cache --force.',
        'Before reading a package nuspec or license file from its nupkg ZIP, the script verifies .nupkg.metadata contentHash against packages.lock.json and independently verifies the raw nupkg SHA512 against its sidecar.',
        'A broken package evidence chain produces NOASSERTION / NOT VERIFIED. A declared expression or URL remains source metadata, not independent verification.',
        'Every package still requires redistribution-obligation review before a distributable notice bundle is claimed complete.',
        '',
        '| Package | Version | NuGet lock-file content hash | License source | Declared license | License status |',
        '| --- | --- | --- | --- | --- | --- |'
    )
    foreach ($package in $orderedPackages) {
        $evidence = Get-LicenseEvidence -Package $package
        $source = if ([string]::IsNullOrWhiteSpace($evidence.source)) { $evidence.sourceType } else { "$($evidence.sourceType): $($evidence.source)" }
        $notice += "| $($package.id) | $($package.version) | $($package.contentHash) | $source | $($evidence.licenseDeclared) | $($evidence.noticeStatus) |"
    }
    [System.IO.File]::WriteAllText((Join-Path $deliveryPath 'THIRD_PARTY_NOTICES.md'), ($notice -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))
    if (-not (Test-InvocationStagingDirectory)) { throw 'Staging ownership marker no longer matches this invocation.' }
    if (Test-Path -LiteralPath $outputPath) { throw 'OutputDir was created while metadata was being generated; refusing to replace it.' }
    [System.IO.Directory]::Move($deliveryPath, $outputPath)
    Remove-Item -LiteralPath $stagingPath -Recurse -Force
    Write-Host "Wrote supply-chain metadata to $outputPath"
}
finally {
    if (Test-Path -LiteralPath $temporaryPackagesRoot) {
        try { Remove-Item -LiteralPath $temporaryPackagesRoot -Recurse -Force }
        catch { Write-Warning "Failed to clean this invocation's temporary package directory: $temporaryPackagesRoot" }
    }
    if ((Test-Path -LiteralPath $stagingPath) -and (Test-InvocationStagingDirectory)) {
        try { Remove-Item -LiteralPath $stagingPath -Recurse -Force }
        catch { Write-Warning "Failed to clean this invocation's staging directory: $stagingPath" }
    }
}
