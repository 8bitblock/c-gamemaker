param(
    [string]$GamePath = 'C:\Program Files (x86)\Steam\steamapps\common\Terraria\Terraria.exe',
    [string]$DataRoot,
    [string]$WorkerPath,
    [switch]$PreviewOnly
)
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (-not $DataRoot) { $DataRoot = Join-Path $env:LOCALAPPDATA 'TrainerStudio' }
if (-not $WorkerPath) { $WorkerPath = Join-Path $repository 'artifacts/current/workers/memory/TrainerStudio.TrainerWorker.exe' }
foreach ($required in @($GamePath, $WorkerPath)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Required file missing: $required" }
}
foreach ($project in @('Client/Terraria.Range.Client.csproj', 'RuntimeCheck/TrainerStudio.TerrariaRange.RuntimeCheck.csproj', 'Setup/Terraria.Range.Setup.csproj')) {
    & dotnet build (Join-Path $PSScriptRoot $project) --configuration Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
}
$setup = Join-Path $PSScriptRoot 'Setup/bin/Release/net10.0-windows/Terraria.Range.Setup.exe'
$helper = Join-Path $PSScriptRoot 'Client/bin/Release/net10.0-windows/Terraria.Range.Client.dll'
$check = Join-Path $PSScriptRoot 'RuntimeCheck/bin/Release/net48/TrainerStudio.TerrariaRange.RuntimeCheck.exe'
$setupArguments = @('--game', $GamePath, '--helper', $helper, '--worker', $WorkerPath, '--root', $DataRoot, '--runtime-check', $check)
if (-not $PreviewOnly) { $setupArguments += '--apply' }
& $setup @setupArguments
if ($LASTEXITCODE -ne 0) { throw 'Range setup did not finish. Read the error above.' }
