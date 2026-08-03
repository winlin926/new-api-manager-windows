[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$OutputPath = (Join-Path $PSScriptRoot 'publish'),
    [string]$DeploymentDirectory,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot 'NewApiManager.Wpf.csproj'
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
    throw "Project file was not found: $project"
}

try {
    & $Dotnet --version | Out-Null
}
catch {
    throw "Unable to run dotnet command '$Dotnet'. Install the .NET 10 SDK or pass -Dotnet with its executable path."
}

if ($LASTEXITCODE -ne 0) {
    throw "Unable to run dotnet command '$Dotnet'. Install the .NET 10 SDK or pass -Dotnet with its executable path."
}

$publishArguments = @(
    'publish',
    $project,
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-o', $OutputPath
)
if ($NoRestore) {
    $publishArguments += '--no-restore'
}

& $Dotnet @publishArguments
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$publishedExecutable = Join-Path $OutputPath 'NewApiManager.Wpf.exe'
if (-not (Test-Path -LiteralPath $publishedExecutable -PathType Leaf)) {
    throw "The published manager executable was not found at $publishedExecutable."
}

if (-not [string]::IsNullOrWhiteSpace($DeploymentDirectory)) {
    $targetDirectory = [System.IO.Path]::GetFullPath($DeploymentDirectory)
    New-Item -ItemType Directory -Path $targetDirectory -Force | Out-Null
    $targetExecutable = Join-Path $targetDirectory 'NewApiManager.Wpf.exe'
    Copy-Item -LiteralPath $publishedExecutable -Destination $targetExecutable -Force
    Write-Output "Copied manager executable to $targetExecutable"
}
