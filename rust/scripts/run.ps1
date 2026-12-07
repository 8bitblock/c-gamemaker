[CmdletBinding()]
param(
    [ValidateSet('Maker', 'Trainer', 'Overlay')][string]$Mode = 'Maker',
    [string]$Runtime,
    [string]$DataRoot,
    [string]$ImportLibrary,
    [switch]$DebugBuild,
    [switch]$Rebuild
)

$ErrorActionPreference = 'Stop'
$rustRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectRoot = [IO.Path]::GetFullPath((Join-Path $rustRoot '..'))
$configuration = if ($DebugBuild) { 'debug' } else { 'release' }
$executable = Join-Path $rustRoot "target\$configuration\trainer-studio.exe"
$helper = Join-Path $rustRoot "target\$configuration\trainer-studio-helper.exe"
if ($Rebuild -or -not (Test-Path -LiteralPath $executable -PathType Leaf) -or -not (Test-Path -LiteralPath $helper -PathType Leaf)) {
    & (Join-Path $PSScriptRoot 'build.ps1') -DebugBuild:$DebugBuild
}

$applicationArguments = @('--' + $Mode.ToLowerInvariant())
if (-not $Runtime) { $Runtime = Join-Path $projectRoot 'artifacts\rust-runtime-native' }
$applicationArguments += @('--runtime', [IO.Path]::GetFullPath($Runtime))
if ($DataRoot) { $applicationArguments += @('--data-root', [IO.Path]::GetFullPath($DataRoot)) }
if ($ImportLibrary) { $applicationArguments += @('--import-library', [IO.Path]::GetFullPath($ImportLibrary)) }
& $executable @applicationArguments
