[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
dotnet restore (Join-Path $repoRoot 'AssetStudio.sln') --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Stage C locked restore failed.' }
dotnet test (Join-Path $repoRoot 'AssetStudio.StageC.Tests\AssetStudio.StageC.Tests.csproj') --no-restore --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw 'Stage C tests failed.' }
Write-Host 'Stage C canonical-map contract tests passed.'
