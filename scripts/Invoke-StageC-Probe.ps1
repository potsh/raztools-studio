[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$CliPath,
    [Parameter(Mandatory)]
    [string]$DataRoot,
    [Parameter(Mandatory)]
    [string]$OutputDir,
    [int]$ExpectedFileCount = 124
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$cli = (Resolve-Path -LiteralPath $CliPath).Path
$data = (Resolve-Path -LiteralPath $DataRoot).Path
$output = [IO.Path]::GetFullPath($OutputDir)
$dataPrefix = $data.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (-not [string]::Equals((Split-Path -Leaf $data), 'RimWorldWin64_Data', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'DataRoot must be the RimWorldWin64_Data directory.'
}
if ((Get-Item -LiteralPath $data).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
    throw 'DataRoot cannot be a reparse point.'
}
if (Test-Path -LiteralPath $output) {
    throw 'OutputDir must not already exist.'
}
if ([string]::Equals($output, $data, [StringComparison]::OrdinalIgnoreCase) -or $output.StartsWith($dataPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDir must be outside DataRoot.'
}

function Assert-NoExistingReparseAncestor {
    param([string]$Path)

    $current = [IO.Path]::GetFullPath($Path)
    while (-not (Test-Path -LiteralPath $current)) {
        $current = Split-Path -Parent $current
        if ([string]::IsNullOrEmpty($current)) { throw 'OutputDir has no existing filesystem ancestor.' }
    }
    while (-not [string]::IsNullOrEmpty($current)) {
        $item = Get-Item -LiteralPath $current -Force
        if ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'OutputDir cannot traverse a reparse point.'
        }
        $parent = Split-Path -Parent $current
        if ($parent -eq $current) { break }
        $current = $parent
    }
}

Assert-NoExistingReparseAncestor -Path $output

$options = [IO.EnumerationOptions]@{
    RecurseSubdirectories = $true
    AttributesToSkip = [IO.FileAttributes]::ReparsePoint
    IgnoreInaccessible = $false
    MatchType = [IO.MatchType]::Simple
}

function Get-InputInventory {
    $files = @([IO.Directory]::GetFiles($data, '*', $options) | Sort-Object { [IO.Path]::GetRelativePath($data, $_).Replace('\', '/') })
    if ($files.Count -ne $ExpectedFileCount) {
        throw "Expected $ExpectedFileCount input files, found $($files.Count)."
    }
    $entries = foreach ($file in $files) {
        $item = Get-Item -LiteralPath $file
        [ordered]@{
            relativePath = [IO.Path]::GetRelativePath($data, $file).Replace('\', '/')
            bytes = $item.Length
            sha256 = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
    return [ordered]@{
        schemaVersion = 1
        rootKind = 'rimworld-data-full-tree'
        fileCount = $entries.Count
        files = @($entries)
    }
}

function Write-Inventory {
    param([string]$Name, [string]$ExpectedHash)

    $inventory = Get-InputInventory
    $path = Join-Path $output "$Name.json"
    $json = ($inventory | ConvertTo-Json -Depth 6 -Compress) + "`n"
    [IO.File]::WriteAllText($path, $json, [Text.UTF8Encoding]::new($false))
    $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $output "$Name.sha256"), "$hash`n", [Text.UTF8Encoding]::new($false))
    if ($ExpectedHash -and $hash -ne $ExpectedHash) {
        throw "Input inventory drifted after $Name."
    }
    return $hash
}

function Test-CanonicalMap {
    param([string]$Path, [bool]$RequireBothTypes)

    $document = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    if ($document.schemaVersion -ne 1 -or $null -eq $document.assets -or $document.assets.Count -eq 0) {
        throw "Canonical map has an invalid schema or no assets: $Path"
    }
    if (($document.PSObject.Properties.Name -join ',') -cne 'schemaVersion,assets') {
        throw 'Canonical document has unexpected properties or property order.'
    }
    $keys = [Collections.Generic.List[string]]::new()
    $identitySet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $textureCount = 0
    $audioCount = 0
    foreach ($asset in $document.assets) {
        if (($asset.PSObject.Properties.Name -join ',') -cne 'sourceFile,type,classId,pathId,name,container') {
            throw 'Canonical asset has unexpected properties or property order.'
        }
        if ([string]::IsNullOrWhiteSpace($asset.sourceFile) -or $asset.sourceFile.Contains('\') -or
            [IO.Path]::IsPathRooted($asset.sourceFile) -or $asset.sourceFile -eq '..' -or $asset.sourceFile.StartsWith('../', [StringComparison]::Ordinal)) {
            throw "Canonical sourceFile is unsafe: $($asset.sourceFile)"
        }
        if ($asset.type -notin @('Texture2D', 'AudioClip') -or
            (($asset.type -eq 'Texture2D' -and $asset.classId -ne 28) -or ($asset.type -eq 'AudioClip' -and $asset.classId -ne 83)) -or
            $asset.pathId -isnot [string] -or [string]::IsNullOrWhiteSpace($asset.pathId) -or
            [string]::IsNullOrWhiteSpace($asset.name) -or
            ($null -ne $asset.container -and $asset.container -isnot [string])) {
            throw 'Canonical record has an invalid type, classId, pathId, name, or container.'
        }
        if ($asset.type -eq 'Texture2D') { $textureCount++ } else { $audioCount++ }
        $identity = "$($asset.sourceFile)`u{001f}$($asset.classId)`u{001f}$($asset.pathId)"
        if (-not $identitySet.Add($identity)) { throw 'Canonical map contains duplicate identities.' }
        $keys.Add($identity)
    }
    $sorted = $keys.ToArray()
    [Array]::Sort($sorted, [StringComparer]::Ordinal)
    for ($index = 0; $index -lt $keys.Count; $index++) {
        if ($keys[$index] -cne $sorted[$index]) { throw 'Canonical map identities are not sorted.' }
    }
    if ($RequireBothTypes -and ($textureCount -eq 0 -or $audioCount -eq 0)) {
        throw 'Full canonical map must contain both Texture2D and AudioClip records.'
    }
    return [ordered]@{ assets = $keys.Count; texture2D = $textureCount; audioClip = $audioCount }
}

function Invoke-Probe {
    param([string]$Name, [string]$InputPath, [int]$ExpectedVisited, [bool]$RequireBothTypes)

    $probeRoot = Join-Path $output $Name
    $mapRoot = Join-Path $probeRoot 'map'
    $completion = Join-Path $probeRoot 'completion.json'
    $log = Join-Path $probeRoot 'cli.log'
    New-Item -ItemType Directory -Path $probeRoot | Out-Null
    $arguments = @(
        $InputPath,
        $mapRoot,
        '--game', 'Normal',
        '--map_op', 'AssetMap',
        '--canonical_map',
        '--map_name', 'rimworld-assets',
        '--completion', $completion,
        '--logger_flags', 'Info', 'Warning', 'Error'
    )
    & $cli @arguments 2>&1 | Tee-Object -FilePath $log | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Stage C probe failed: $Name" }
    if (-not (Test-Path -LiteralPath $completion -PathType Leaf)) { throw "Probe did not write completion: $Name" }
    $completionDocument = Get-Content -LiteralPath $completion -Raw | ConvertFrom-Json
    if ($completionDocument.status -ne 'success' -or $completionDocument.operation -ne 'canonical-map' -or $completionDocument.visited -ne $ExpectedVisited) {
        throw "Probe completion has unexpected status or visited count: $Name"
    }
    $map = Join-Path $mapRoot 'rimworld-assets.canonical.json'
    if (-not (Test-Path -LiteralPath $map -PathType Leaf)) { throw "Probe did not write canonical map: $Name" }
    $counts = Test-CanonicalMap -Path $map -RequireBothTypes $RequireBothTypes
    return [ordered]@{
        name = $Name
        visited = $completionDocument.visited
        valid = $completionDocument.valid
        invalid = $completionDocument.invalid
        assets = $counts.assets
        texture2D = $counts.texture2D
        audioClip = $counts.audioClip
        mapSha256 = (Get-FileHash -LiteralPath $map -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}

New-Item -ItemType Directory -Path $output | Out-Null
$baselineInventoryHash = Write-Inventory -Name 'input-inventory.before'
$results = [Collections.Generic.List[object]]::new()

$singleInput = Join-Path $data 'resources.assets'
$results.Add((Invoke-Probe -Name 'single' -InputPath $singleInput -ExpectedVisited 1 -RequireBothTypes $false))
Write-Inventory -Name 'input-inventory.after-single' -ExpectedHash $baselineInventoryHash | Out-Null

$twoInput = Join-Path $output 'two-inputs\RimWorldWin64_Data'
New-Item -ItemType Directory -Path $twoInput | Out-Null
Copy-Item -LiteralPath (Join-Path $data 'resources.assets') -Destination $twoInput
Copy-Item -LiteralPath (Join-Path $data 'globalgamemanagers.assets') -Destination $twoInput
$results.Add((Invoke-Probe -Name 'two' -InputPath $twoInput -ExpectedVisited 2 -RequireBothTypes $false))
Write-Inventory -Name 'input-inventory.after-two' -ExpectedHash $baselineInventoryHash | Out-Null

$results.Add((Invoke-Probe -Name 'full-1' -InputPath $data -ExpectedVisited $ExpectedFileCount -RequireBothTypes $true))
Write-Inventory -Name 'input-inventory.after-full-1' -ExpectedHash $baselineInventoryHash | Out-Null
$results.Add((Invoke-Probe -Name 'full-2' -InputPath $data -ExpectedVisited $ExpectedFileCount -RequireBothTypes $true))
Write-Inventory -Name 'input-inventory.after-full-2' -ExpectedHash $baselineInventoryHash | Out-Null

$full1 = $results | Where-Object name -eq 'full-1'
$full2 = $results | Where-Object name -eq 'full-2'
if ($full1.mapSha256 -ne $full2.mapSha256) {
    throw 'Full canonical map hashes differ.'
}
$summary = [ordered]@{
    schemaVersion = 1
    inputInventorySha256 = $baselineInventoryHash
    results = @($results)
}
[IO.File]::WriteAllText((Join-Path $output 'summary.json'), (($summary | ConvertTo-Json -Depth 6) + "`n"), [Text.UTF8Encoding]::new($false))
Write-Host "Stage C probes passed. full map SHA-256: $($full1.mapSha256)"
