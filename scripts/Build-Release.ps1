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
$markerName = '.raztools-stage-a-output.json'
$markerId = 'raztools-studio-stage-a-build-output'
if ([string]::Equals($outputPath, [System.IO.Path]::GetPathRoot($outputPath), [System.StringComparison]::OrdinalIgnoreCase) -or
    $outputPath.StartsWith($repoRootWithSeparator, [System.StringComparison]::OrdinalIgnoreCase) -or
    [string]::Equals($outputPath, $repoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDir must be outside the repository and must not be a filesystem root.'
}
if (Test-Path -LiteralPath $outputPath) {
    throw 'OutputDir must not already exist. This script never replaces or removes an existing target.'
}

$buildId = [System.Guid]::NewGuid().ToString('N')
$stagingPath = "$outputPath.raztools-stage-a-staging-$buildId"

function Test-InvocationStagingDirectory {
    param([string]$Path)

    $markerPath = Join-Path $Path $markerName
    if (-not (Test-Path -LiteralPath $markerPath -PathType Leaf)) { return $false }
    try {
        $marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
        return $marker.schemaVersion -eq 1 -and
            $marker.markerId -eq $markerId -and
            $marker.buildId -eq $buildId -and
            $marker.repoRoot -ceq $repoRoot -and
            $marker.outputPath -ceq $outputPath
    }
    catch {
        return $false
    }
}

function Write-OutputMarker {
    param([string]$Path)

    $marker = [ordered]@{
        schemaVersion = 1
        markerId = $markerId
        buildId = $buildId
        repoRoot = $repoRoot
        outputPath = $outputPath
    }
    [System.IO.File]::WriteAllText((Join-Path $Path $markerName), ($marker | ConvertTo-Json) + "`n", [System.Text.UTF8Encoding]::new($false))
}

function Assert-CleanWorktree {
    $status = @(& git -C $repoRoot status --porcelain=v1 --untracked-files=all)
    if ($LASTEXITCODE -ne 0) { throw 'Unable to determine Git worktree status.' }
    if ($status.Count -gt 0) {
        throw 'Git worktree must be clean, including untracked files, before creating build artifacts.'
    }
}

Assert-CleanWorktree
$forkCommit = (& git -C $repoRoot rev-parse HEAD).Trim()
$sdkVersion = (& dotnet --version).Trim()
if ($sdkVersion -ne '8.0.423') {
    throw "Expected .NET SDK 8.0.423, found $sdkVersion."
}

$projectPath = Join-Path $repoRoot 'AssetStudio.CLI\AssetStudio.CLI.csproj'
$configuration = 'Release'
$framework = 'net8.0-windows'
if (Test-Path -LiteralPath $stagingPath) { throw 'Generated staging path already exists.' }
$completed = $false
try {
    New-Item -ItemType Directory -Path $stagingPath -ErrorAction Stop | Out-Null
    Write-OutputMarker -Path $stagingPath
    $workPath = Join-Path $stagingPath 'work'
    $deliveryPath = Join-Path $stagingPath 'delivery'
    $publishPath = Join-Path $deliveryPath 'publish'
    New-Item -ItemType Directory -Path $workPath -ErrorAction Stop | Out-Null
    New-Item -ItemType Directory -Path $publishPath -ErrorAction Stop | Out-Null

    & dotnet restore $projectPath --locked-mode "-p:StageABuildRoot=$workPath"
    if ($LASTEXITCODE -ne 0) { throw 'Locked restore failed.' }

    & dotnet publish $projectPath --no-restore --configuration $configuration --framework $framework --no-self-contained --output $publishPath "-p:StageABuildRoot=$workPath" -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw 'Framework-dependent publish failed.' }

    $manifestPath = Join-Path $deliveryPath 'SHA256SUMS.json'
    $files = @(Get-ChildItem -LiteralPath $publishPath -File -Recurse |
        Sort-Object { $_.FullName.Substring($publishPath.Length).TrimStart('\', '/') } |
        ForEach-Object {
            $relativePath = $_.FullName.Substring($publishPath.Length).TrimStart('\', '/').Replace('\', '/')
            [ordered]@{
                relativePath = $relativePath
                bytes = $_.Length
                sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        })

    $distributionInput = ($files | ForEach-Object { "{0}`t{1}`t{2}" -f $_.relativePath, $_.bytes, $_.sha256 }) -join "`n"
    $distributionHashBytes = [System.Text.Encoding]::UTF8.GetBytes($distributionInput + "`n")
    $distributionHash = [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($distributionHashBytes)).ToLowerInvariant()
    $manifest = [ordered]@{
        schemaVersion = 1
        forkCommit = $forkCommit
        sdkVersion = $sdkVersion
        framework = $framework
        configuration = $configuration
        files = $files
        distributionHash = $distributionHash
    }
    [System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 5) + "`n", [System.Text.UTF8Encoding]::new($false))
    if (-not (Test-InvocationStagingDirectory -Path $stagingPath)) { throw 'Staging ownership marker no longer matches this invocation.' }
    Remove-Item -LiteralPath $workPath -Recurse -Force

    if (Test-Path -LiteralPath $outputPath) {
        throw 'OutputDir was created while the build was running; refusing to replace it.'
    }
    [System.IO.Directory]::Move($deliveryPath, $outputPath)
    $completed = $true
    Remove-Item -LiteralPath $stagingPath -Recurse -Force
    Write-Host "Published to $(Join-Path $outputPath 'publish')"
    Write-Host "Manifest: $(Join-Path $outputPath 'SHA256SUMS.json')"
    Write-Host "distributionHash: $distributionHash"
}
finally {
    if (-not $completed -and (Test-Path -LiteralPath $stagingPath) -and (Test-InvocationStagingDirectory -Path $stagingPath)) {
        try {
            Remove-Item -LiteralPath $stagingPath -Recurse -Force
        }
        catch {
            Write-Warning "Failed to clean this invocation's staging directory: $stagingPath"
        }
    }
}
