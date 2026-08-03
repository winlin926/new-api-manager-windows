[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'tests\NewApiManager.Verification\NewApiManager.Verification.csproj'

if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
    throw "Verification project was not found: $project"
}

$arguments = @('run', '--project', $project, '-c', 'Release')
if ($NoRestore) {
    $arguments += '--no-restore'
}

& $Dotnet @arguments
if ($LASTEXITCODE -ne 0) {
    throw "Verification failed with exit code $LASTEXITCODE."
}
