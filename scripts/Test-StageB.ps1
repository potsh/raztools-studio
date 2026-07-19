[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$temporaryRoot = Join-Path ([System.IO.Path]::GetTempPath()) "raztools-stage-b-tests-$([Guid]::NewGuid().ToString('N'))"

function Assert-NonZeroExit {
    param([string[]]$Arguments, [string]$ExpectedMessage)
    $output = & dotnet $script:cli @Arguments 2>&1 | Out-String
    if ($LASTEXITCODE -eq 0) { throw "CLI unexpectedly succeeded: $($Arguments -join ' ')" }
    if ($output -notmatch [regex]::Escape($ExpectedMessage)) { throw "CLI did not reach expected failure boundary: $ExpectedMessage`n$output" }
}

function Assert-NotFrontUnsupported {
    param([string[]]$Arguments)
    $output = & dotnet $script:cli @Arguments 2>&1 | Out-String
    if ($output -match 'Unsupported or conflicting --map_op combination') { throw "Legal map mode was rejected before processing: $($Arguments -join ' ')" }
}

try {
    dotnet restore (Join-Path $repoRoot 'AssetStudio.sln') --locked-mode
    if ($LASTEXITCODE -ne 0) { throw 'Stage B locked restore failed.' }
    dotnet test (Join-Path $repoRoot 'AssetStudio.StageB.Tests\AssetStudio.StageB.Tests.csproj') --no-restore --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw 'Stage B tests failed.' }

    $publish = Join-Path $temporaryRoot 'publish'
    dotnet publish (Join-Path $repoRoot 'AssetStudio.CLI\AssetStudio.CLI.csproj') --no-restore --configuration Release --output $publish --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw 'CLI publish failed.' }
    $script:cli = Join-Path $publish 'AssetStudio.CLI.dll'

    $argumentCompletion = Join-Path $temporaryRoot 'argument-completion.json'
    Assert-NonZeroExit @('--not-an-option', '--game', 'Normal', '--completion', $argumentCompletion, (Join-Path $temporaryRoot 'argument-input'), (Join-Path $temporaryRoot 'argument-output')) 'Unrecognized command or argument'
    if (Test-Path -LiteralPath $argumentCompletion) { throw 'Invalid arguments created a completion file.' }
    $gameCompletion = Join-Path $temporaryRoot 'game-completion.json'
    Assert-NonZeroExit @('--game', 'not-a-supported-game', '--map_op', 'AssetMap', '--completion', $gameCompletion, 'missing', 'missing-output') 'not-a-supported-game'
    if (Test-Path -LiteralPath $gameCompletion) { throw 'Invalid game created a completion file.' }

    $conflictCompletion = Join-Path $temporaryRoot 'conflict-completion.json'
    Assert-NonZeroExit @('--game', 'Normal', '--map_op', '12', '--completion', $conflictCompletion, 'missing', 'missing-output') 'Unsupported or conflicting'
    if (Test-Path -LiteralPath $conflictCompletion) { throw 'Conflicting map mode created a completion file.' }
    Assert-NotFrontUnsupported @('--game', 'Normal', '--map_op', '3', 'missing', 'missing-output')
    Assert-NotFrontUnsupported @('--game', 'Normal', '--map_op', '5', 'missing', 'missing-output')

    $output = Join-Path $temporaryRoot 'output'
    $completion = Join-Path $temporaryRoot 'completion.json'
    Assert-NonZeroExit @('--game', 'Normal', '--map_op', 'AssetMap', '--completion', $completion, (Join-Path $temporaryRoot 'missing-input'), $output) 'DirectoryNotFoundException'
    if (Test-Path -LiteralPath $completion) { throw 'I/O failure created a completion file.' }

    $singleFile = Join-Path $temporaryRoot 'single.bundle'
    [System.IO.File]::WriteAllBytes($singleFile, [byte[]](0))
    Assert-NonZeroExit @('--game', 'Normal', '--map_op', 'AssetMap', '--completion', $completion, $singleFile, $output) 'No valid Unity asset files'
    if (Test-Path -LiteralPath $completion) { throw 'Single-file failure created a completion file.' }

    $singleDirectory = Join-Path $temporaryRoot 'one-file-directory'
    New-Item -ItemType Directory -Path $singleDirectory | Out-Null
    [System.IO.File]::Copy($singleFile, (Join-Path $singleDirectory 'single.bundle'))
    Assert-NonZeroExit @('--game', 'Normal', '--map_op', 'AssetMap', '--completion', $completion, $singleDirectory, $output) 'No valid Unity asset files'
    if (Test-Path -LiteralPath $completion) { throw 'Single-directory failure created a completion file.' }

    $traversalCompletion = Join-Path $temporaryRoot 'traversal-completion.json'
    $outside = Join-Path $temporaryRoot 'outside.xml'
    Assert-NonZeroExit @('--game', 'Normal', '--map_op', 'AssetMap', '--map_name', '..\outside', '--completion', $traversalCompletion, $singleFile, $output) 'single safe file name'
    if ((Test-Path -LiteralPath $traversalCompletion) -or (Test-Path -LiteralPath $outside)) { throw 'Traversal map name wrote outside the configured output root.' }

    Write-Host 'Stage B control-flow contract tests passed.'
}
finally {
    if (Test-Path -LiteralPath $temporaryRoot) { Remove-Item -LiteralPath $temporaryRoot -Recurse -Force }
}
