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
    $packageFileStem = "$($Package.id.ToLowerInvariant()).$($Package.version.ToLowerInvariant())"
    $metadataPath = Join-Path $packageRoot '.nupkg.metadata'
    $nupkgPath = Join-Path $packageRoot "$packageFileStem.nupkg"
    $sha512Path = Join-Path $packageRoot "$packageFileStem.nupkg.sha512"
    if (-not (Test-Path -LiteralPath $metadataPath -PathType Leaf) -or -not (Test-Path -LiteralPath $nupkgPath -PathType Leaf) -or -not (Test-Path -LiteralPath $sha512Path -PathType Leaf)) {
        throw 'The fresh restore did not provide all required package archive evidence files.'
    }

    $metadata = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json -AsHashtable
    if ([string]::IsNullOrWhiteSpace($metadata.contentHash) -or -not [string]::Equals([string]$metadata.contentHash, [string]$Package.contentHash, [System.StringComparison]::Ordinal)) {
        throw 'Package metadata contentHash does not exactly match packages.lock.json.'
    }

    $expectedHash = [Convert]::FromBase64String((Get-Content -LiteralPath $sha512Path -Raw).Trim())
    $actualHash = [System.Security.Cryptography.SHA512]::HashData([System.IO.File]::ReadAllBytes($nupkgPath))
    if (-not [System.Security.Cryptography.CryptographicOperations]::FixedTimeEquals($actualHash, $expectedHash)) {
        throw 'Raw .nupkg SHA512 does not match its .nupkg.sha512 sidecar.'
    }
    return [System.IO.Compression.ZipFile]::OpenRead($nupkgPath)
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
    New-Item -ItemType Directory -Path $temporaryPackagesRoot -ErrorAction Stop | Out-Null
    & dotnet restore $projectPath --locked-mode --no-cache --force --packages $temporaryPackagesRoot
    if ($LASTEXITCODE -ne 0) { throw 'Fresh locked restore for supply-chain evidence failed.' }

    $lockFiles = @(Get-ChildItem -LiteralPath $repoRoot -Filter packages.lock.json -File -Recurse | Sort-Object FullName)
    if ($lockFiles.Count -eq 0) { throw 'No packages.lock.json files found.' }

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

    New-Item -ItemType Directory -Path $outputPath -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $outputPath 'managed-dependencies.spdx.json'), ($sbom | ConvertTo-Json -Depth 8) + "`n", [System.Text.UTF8Encoding]::new($false))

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
    [System.IO.File]::WriteAllText((Join-Path $outputPath 'THIRD_PARTY_NOTICES.md'), ($notice -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))
    Write-Host "Wrote supply-chain metadata to $outputPath"
}
finally {
    if (Test-Path -LiteralPath $temporaryPackagesRoot) {
        try { Remove-Item -LiteralPath $temporaryPackagesRoot -Recurse -Force }
        catch { Write-Warning "Failed to clean this invocation's temporary package directory: $temporaryPackagesRoot" }
    }
}
