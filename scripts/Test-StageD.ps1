[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
dotnet restore (Join-Path $repoRoot 'AssetStudio.sln') --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Stage D locked restore failed.' }
dotnet test (Join-Path $repoRoot 'AssetStudio.StageD.Tests\AssetStudio.StageD.Tests.csproj') --no-restore --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw 'Stage D tests failed.' }
Write-Host 'Stage D selection contract tests passed.'
