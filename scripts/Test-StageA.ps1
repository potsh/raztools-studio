[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'StageA.Common.ps1')

function Assert-Throws {
    param([scriptblock]$Action, [string]$Message)
    try { & $Action } catch { return }
    throw $Message
}

function New-PackageFixture {
    param([string]$Root, [string]$Payload = '<package><metadata><license type="expression">MIT</license></metadata></package>')
    $id = 'Test.Package'; $version = '1.0.0'; $stem = 'test.package.1.0.0'
    New-Item -ItemType Directory -Path $Root -Force | Out-Null
    $nupkg = Join-Path $Root "$stem.nupkg"
    $archive = [System.IO.Compression.ZipFile]::Open($nupkg, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $entry = $archive.CreateEntry('test.package.nuspec')
        $writer = [System.IO.StreamWriter]::new($entry.Open(), [System.Text.UTF8Encoding]::new($false))
        try { $writer.Write($Payload) } finally { $writer.Dispose() }
    } finally { $archive.Dispose() }
    $hash = [System.Security.Cryptography.SHA512]::HashData([System.IO.File]::ReadAllBytes($nupkg))
    $contentHash = 'sha512-lock-content-hash-not-the-archive-hash'
    [System.IO.File]::WriteAllText((Join-Path $Root '.nupkg.metadata'), "{`"contentHash`":`"$contentHash`"}", [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText((Join-Path $Root "$stem.nupkg.sha512"), [Convert]::ToBase64String($hash), [System.Text.UTF8Encoding]::new($false))
    return [ordered]@{ id = $id; version = $version; contentHash = $contentHash; nupkg = $nupkg; sidecar = (Join-Path $Root "$stem.nupkg.sha512") }
}

$temporaryRoot = Join-Path ([System.IO.Path]::GetTempPath()) "raztools-stage-a-tests-$([Guid]::NewGuid().ToString('N'))"
try {
    $buildScript = Join-Path $PSScriptRoot 'Build-Release.ps1'
    $metadataScript = Join-Path $PSScriptRoot 'New-SupplyChainMetadata.ps1'
    foreach ($script in @($buildScript, $metadataScript)) {
        $existing = Join-Path $temporaryRoot ([Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $existing | Out-Null
        Set-Content -LiteralPath (Join-Path $existing '.marker') -Value 'preserve' -NoNewline
        Assert-Throws { & $script -OutputDir $existing } "$(Split-Path $script -Leaf) accepted an existing OutputDir."
        if (-not (Test-Path -LiteralPath (Join-Path $existing '.marker'))) { throw "$(Split-Path $script -Leaf) modified an existing OutputDir." }
    }

    $cli = Get-Content -Raw (Join-Path $repoRoot 'AssetStudio.CLI\AssetStudio.CLI.csproj')
    if ($cli -match 'FBXNative\\bin|AssetStudio\.GUI\\bin|CopyExtraFiles|PublishExtraFiles') { throw 'CLI still references ignored native or GUI build outputs.' }
    if (-not $cli.Contains('AssetStudio.GUI\Libraries\x86\fmod.dll') -or -not $cli.Contains('AssetStudio.GUI\Libraries\x64\fmod.dll') -or -not $cli.Contains('<TargetPath>x86\fmod.dll</TargetPath>') -or -not $cli.Contains('<TargetPath>x64\fmod.dll</TargetPath>')) { throw 'CLI does not publish the tracked FMOD runtime required for AudioClip conversion.' }
    $buildSource = Get-Content -Raw (Join-Path $PSScriptRoot 'Build-Release.ps1')
    $propsSource = Get-Content -Raw (Join-Path $repoRoot 'Directory.Build.props')
    if (-not $buildSource.Contains('-p:StageABuildRoot=$workPath') -or -not $buildSource.Contains('-p:DebugType=None') -or -not $buildSource.Contains('-p:DebugSymbols=false') -or $buildSource -match 'BaseOutputPath=|BaseIntermediateOutputPath=') { throw 'Build script does not use the deterministic StageABuildRoot publish contract.' }
    if (-not $propsSource.Contains('StageABuildRoot') -or -not $propsSource.Contains('$(StageABuildRoot)\bin\$(MSBuildProjectName)\') -or -not $propsSource.Contains('$(StageABuildRoot)\obj\$(MSBuildProjectName)\') -or -not $propsSource.Contains('$(DefaultItemExcludes);$(MSBuildProjectDirectory)\bin\**;$(MSBuildProjectDirectory)\obj\**') -or -not $propsSource.Contains('$(PathMap);$(StageABuildRoot)=/_stagea') -or -not $propsSource.Contains('<Deterministic>true</Deterministic>') -or -not $propsSource.Contains('<ContinuousIntegrationBuild>true</ContinuousIntegrationBuild>')) { throw 'Directory.Build.props does not provide deterministic Stage A build isolation.' }
    $metadataSource = Get-Content -Raw (Join-Path $PSScriptRoot 'New-SupplyChainMetadata.ps1')
    if ($metadataSource.Contains('Get-ChildItem -LiteralPath $repoRoot -Filter packages.lock.json -File -Recurse') -or @('AssetStudio.CLI', 'AssetStudio.Utility', 'AssetStudio', 'AssetStudio.PInvoke', 'AssetStudio.FBXWrapper' | Where-Object { -not $metadataSource.Contains("'$_'") }).Count -gt 0) { throw 'SBOM lock-file selection is not restricted to the Stage A managed dependency chain.' }
    [xml]$gui = Get-Content -Raw (Join-Path $repoRoot 'AssetStudio.GUI\AssetStudio.GUI.csproj')
    $targetFramework = $gui.SelectSingleNode('/*[local-name()="Project"]/*[local-name()="PropertyGroup"]/*[local-name()="TargetFramework"]')
    $targetFrameworks = $gui.SelectSingleNode('/*[local-name()="Project"]/*[local-name()="PropertyGroup"]/*[local-name()="TargetFrameworks"]')
    if ($null -eq $targetFramework -or $targetFramework.InnerText -ne 'net8.0-windows' -or $null -ne $targetFrameworks) { throw 'GUI is not constrained to net8.0-windows.' }

    $fixture = New-PackageFixture -Root (Join-Path $temporaryRoot 'package')
    $archive = Open-VerifiedNuGetPackageArchive -PackageRoot (Join-Path $temporaryRoot 'package') -PackageId $fixture.id -Version $fixture.version -ContentHash $fixture.contentHash
    try {
        if ($archive.Entries.Count -ne 1) { throw 'Valid package fixture did not open as the expected ZIP.' }
    }
    finally { $archive.Dispose() }
    Assert-Throws { Open-VerifiedNuGetPackageArchive -PackageRoot (Join-Path $temporaryRoot 'package') -PackageId $fixture.id -Version $fixture.version -ContentHash 'sha512-invalid' } 'Bad lock contentHash was accepted.'
    [System.IO.File]::WriteAllText($fixture.sidecar, [Convert]::ToBase64String([byte[]](1,2,3)), [System.Text.UTF8Encoding]::new($false))
    Assert-Throws { Open-VerifiedNuGetPackageArchive -PackageRoot (Join-Path $temporaryRoot 'package') -PackageId $fixture.id -Version $fixture.version -ContentHash $fixture.contentHash } 'Bad SHA512 sidecar was accepted.'
    [System.IO.File]::WriteAllText($fixture.nupkg, 'not a zip', [System.Text.UTF8Encoding]::new($false))
    $hash = [System.Security.Cryptography.SHA512]::HashData([System.IO.File]::ReadAllBytes($fixture.nupkg)); $contentHash = $fixture.contentHash
    [System.IO.File]::WriteAllText((Join-Path $temporaryRoot 'package\.nupkg.metadata'), "{`"contentHash`":`"$contentHash`"}", [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText($fixture.sidecar, [Convert]::ToBase64String($hash), [System.Text.UTF8Encoding]::new($false))
    Assert-Throws { Open-VerifiedNuGetPackageArchive -PackageRoot (Join-Path $temporaryRoot 'package') -PackageId $fixture.id -Version $fixture.version -ContentHash $contentHash } 'Invalid ZIP evidence was accepted.'
    Write-Host 'Stage A regression tests passed.'
}
finally {
    if (Test-Path -LiteralPath $temporaryRoot) { Remove-Item -LiteralPath $temporaryRoot -Recurse -Force }
}
