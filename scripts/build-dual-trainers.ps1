[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$BloonsDirectory,
    [Parameter(Mandatory = $true)][string]$BarotraumaExecutable,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$RuntimeDirectory,
    [string]$DataRoot,
    [switch]$Apply
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$RuntimeDirectory) { $RuntimeDirectory = Join-Path $projectRoot 'artifacts/current' }
if (!$DataRoot) { $DataRoot = Join-Path $env:LOCALAPPDATA 'TrainerStudio' }
$absoluteWindowsPath = '^(?:[A-Za-z]:[\\/]|[\\/]{2}[^\\/]+[\\/][^\\/]+(?:[\\/]|$))'
foreach ($candidate in @($BloonsDirectory, $BarotraumaExecutable, $OutputDirectory, $RuntimeDirectory, $DataRoot)) {
    if ($candidate -notmatch $absoluteWindowsPath) { throw 'Use absolute paths for all directories and game files.' }
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
$worker = Join-Path $RuntimeDirectory 'workers/memory/TrainerStudio.TrainerWorker.exe'
$launcher = Join-Path $RuntimeDirectory 'launcher/Trainer Launcher.exe'
foreach ($file in @($worker, $launcher, $BarotraumaExecutable, (Join-Path $BloonsDirectory 'BloonsTD6.exe'))) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Required file is missing: $file" }
}
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory. Existing builds are never replaced.' }
New-Item -ItemType Directory -Path $output | Out-Null

function Invoke-Checked([string]$Executable, [string[]]$Arguments) {
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Command failed ($LASTEXITCODE): $Executable. Earlier output and any completed installation are retained for inspection." }
}
function Publish-Tool([string]$Project, [string]$Destination) {
    Invoke-Checked 'dotnet' @('publish', (Join-Path $projectRoot $Project), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-o', $Destination, '-p:PublishSingleFile=false', '-v:minimal')
}
$bloonsRoot = Join-Path $output 'BloonsTD6'
$barotraumaRoot = Join-Path $output 'Barotrauma'
$helper = Join-Path $barotraumaRoot 'runtime'
Publish-Tool 'trainers/BloonsTD6/External/BloonsTD6.External.csproj' $bloonsRoot
Publish-Tool 'trainers/Barotrauma.Extended/Tools/Barotrauma.Extended.Tools.csproj' $helper
Publish-Tool 'trainers/Barotrauma.Extended/Setup/Barotrauma.Extended.Setup.csproj' (Join-Path $barotraumaRoot 'setup')
Invoke-Checked 'dotnet' @('build', (Join-Path $projectRoot 'trainers/Barotrauma.Extended/Bridge/Barotrauma.Extended.Bridge.csproj'), '-c', 'Release', '-v:minimal')
Copy-Item -LiteralPath (Join-Path $projectRoot 'trainers/Barotrauma.Extended/Bridge/bin/Release/net8.0/Barotrauma.Extended.Bridge.dll') -Destination $helper

$spec = Join-Path $output 'bloons-specification.json'
& (Join-Path $projectRoot 'trainers/BloonsTD6/External/New-ExternalSpecification.ps1') -GameDirectory $BloonsDirectory -OutputFile $spec -Extended
$external = Join-Path $bloonsRoot 'BloonsTD6.External.exe'
$setup = Join-Path $barotraumaRoot 'setup/Barotrauma.Extended.Setup.exe'
$bloonsPreview = Join-Path $output 'bloons-preview'
$barotraumaPreview = Join-Path $output 'barotrauma-preview'
Invoke-Checked $external @('build', '--spec', $spec, '--worker', $worker, '--output', $bloonsPreview)
Invoke-Checked $setup @('--game', $BarotraumaExecutable, '--helper', $helper, '--worker', $worker, '--output', $barotraumaPreview, '--root', $DataRoot, '--separate')
$bloonsProfile = Get-Content -LiteralPath (Join-Path $bloonsPreview 'profile.json') -Raw | ConvertFrom-Json
$barotraumaProfile = Get-Content -LiteralPath (Join-Path $barotraumaPreview 'profilepreview.json') -Raw | ConvertFrom-Json
if ($bloonsProfile.controls.Count -lt 15 -or $barotraumaProfile.controls.Count -lt 15) { throw 'Each generated trainer must have at least 15 controls.' }

# Both packages must compile before either installer touches the real library.
# Their own revision checks and backups protect existing projects and custom controls.
if ($Apply) {
    $profilesFile = Join-Path $DataRoot 'profiles.json'
    if (Test-Path -LiteralPath $profilesFile -PathType Leaf) {
        Copy-Item -LiteralPath $profilesFile -Destination (Join-Path $output 'library-before.json')
    }
    Invoke-Checked $external @('build', '--spec', $spec, '--worker', $worker, '--output', (Join-Path $output 'bloons-install'), '--data-root', $DataRoot, '--publish')
    Invoke-Checked $setup @('--game', $BarotraumaExecutable, '--helper', $helper, '--worker', $worker, '--output', (Join-Path $output 'barotrauma-install'), '--root', $DataRoot, '--separate', '--apply')
}
$summary = [ordered]@{
    applied = [bool]$Apply
    dataRoot = $DataRoot
    launcher = $launcher
    runtimeFolder = $helper
    bloons = @{ name = $bloonsProfile.displayName; id = $bloonsProfile.id; controls = @($bloonsProfile.controls.name); package = Join-Path $bloonsPreview 'BloonsTD6.External.trainer.zip' }
    barotrauma = @{ name = $barotraumaProfile.displayName; id = $barotraumaProfile.id; controls = @($barotraumaProfile.controls.name); package = Join-Path $barotraumaPreview 'Barotrauma.Extended.trainer.zip' }
    verification = 'Compiled all generated scripts in unattached workers; no game was launched and no live trainer action was executed.'
}
$summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'trainers.json') -Encoding utf8
Write-Output "Prepared $($bloonsProfile.controls.Count) Bloons controls and $($barotraumaProfile.controls.Count) Barotrauma controls. Applied: $([bool]$Apply)."
Write-Output "Open $launcher. Keep the helper folder at $helper."
