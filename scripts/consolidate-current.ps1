# Brings two parts of an existing package up to the repository source without a full publish:
# the bundled trainer tools (same steps as publish.ps1) and the portable player's UI archive.
# Every replaced file is copied under -BackupRoot first. Runs on Windows PowerShell 5.1 or PowerShell 7.
param(
    [string]$PackageRoot = (Join-Path $PSScriptRoot '..\artifacts\current'),
    [string]$BackupRoot = (Join-Path $PSScriptRoot '..\artifacts\previous-main-before-consolidation-20261031'),
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$package = [IO.Path]::GetFullPath($PackageRoot)
$backup = [IO.Path]::GetFullPath($BackupRoot)
$stage = Join-Path $projectRoot '.cache\consolidation-trainers'
if (Get-Process -Name 'Trainer Launcher', 'TrainerStudio', 'TrainerStudio.MakerHost', 'TrainerStudio.LauncherHost' -ErrorAction SilentlyContinue) {
    throw 'Close Trainer Maker and Trainer Launcher before updating the package.'
}
function Publish([string]$Project, [string]$Output) {
    & dotnet publish (Join-Path $projectRoot $Project) -c $Configuration -r win-x64 --self-contained true -o $Output -p:PublishSingleFile=false -v:quiet -nologo
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $Project" }
}
function Save([string]$Target) {
    $saved = Join-Path $backup $Target.Substring($package.Length).TrimStart('\')
    if ((Test-Path -LiteralPath $Target) -and !(Test-Path -LiteralPath $saved)) {
        New-Item -ItemType Directory -Force -Path (Split-Path $saved) | Out-Null
        Copy-Item -LiteralPath $Target -Destination $saved
    }
}
$changed = New-Object System.Collections.Generic.List[string]

# 1. Bundled trainer tools, staged exactly as publish.ps1 lays them out.
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
$barotraumaSource = Join-Path $projectRoot 'trainers\Barotrauma.Extended'
$barotrauma = Join-Path $stage 'Barotrauma.Extended'
Publish 'trainers\Barotrauma.Extended\Tools\Barotrauma.Extended.Tools.csproj' (Join-Path $barotrauma 'runtime')
& dotnet build (Join-Path $barotraumaSource 'Bridge\Barotrauma.Extended.Bridge.csproj') -c $Configuration -v:quiet -nologo
if ($LASTEXITCODE -ne 0) { throw 'Barotrauma bridge build failed.' }
Copy-Item -LiteralPath (Join-Path $barotraumaSource "Bridge\bin\$Configuration\net8.0\Barotrauma.Extended.Bridge.dll") -Destination (Join-Path $barotrauma 'runtime') -Force
Publish 'trainers\Barotrauma.Extended\Setup\Barotrauma.Extended.Setup.csproj' (Join-Path $barotrauma 'setup')
Copy-Item -LiteralPath (Join-Path $barotraumaSource 'README.md'), (Join-Path $barotraumaSource 'Install.ps1') -Destination $barotrauma -Force
$btd6Source = Join-Path $projectRoot 'trainers\BloonsTD6'
$btd6 = Join-Path $stage 'BloonsTD6'
New-Item -ItemType Directory -Force -Path $btd6 | Out-Null
foreach ($name in 'README.md', 'OfflineRecovery.md', 'verified-inspection.json', 'New-InspectionSpecification.ps1', 'HelperRuntimeAcceptance.txt') { Copy-Item -LiteralPath (Join-Path $btd6Source $name) -Destination $btd6 -Force }
Publish 'trainers\BloonsTD6\Builder\BloonsTD6.Builder.csproj' (Join-Path $btd6 'Builder')
Copy-Item -LiteralPath (Join-Path $btd6Source 'Builder\README.md'), (Join-Path $btd6Source 'Builder\CHANGELOG.md') -Destination (Join-Path $btd6 'Builder') -Force
Publish 'trainers\BloonsTD6\External\BloonsTD6.External.csproj' (Join-Path $btd6 'External')
Copy-Item -LiteralPath (Join-Path $btd6Source 'External\README.md'), (Join-Path $btd6Source 'External\New-ExternalSpecification.ps1') -Destination (Join-Path $btd6 'External') -Force
Copy-Item -LiteralPath (Join-Path $btd6Source 'External\Scripts') -Destination (Join-Path $btd6 'External') -Recurse -Force
New-Item -ItemType Directory -Force -Path (Join-Path $btd6 'External\Analysis') | Out-Null
Copy-Item -LiteralPath (Join-Path $btd6Source 'External\Analysis\README.md') -Destination (Join-Path $btd6 'External\Analysis') -Force
foreach ($file in Get-ChildItem -LiteralPath $stage -Recurse -File) {
    $relative = $file.FullName.Substring($stage.Length).TrimStart('\')
    $target = Join-Path (Join-Path $package 'trainers') $relative
    if ((Test-Path -LiteralPath $target) -and (Get-FileHash -LiteralPath $target).Hash -eq (Get-FileHash -LiteralPath $file.FullName).Hash) { continue }
    Save $target
    New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $target -Force
    $changed.Add("trainers\$relative")
}

# 2. Portable player UI: rebuild only its app.asar entry from the current Launcher source.
$portable = Join-Path $package 'builder-resources\portable'
$archive = Join-Path $portable 'player-runtime.zip'
$templatePath = Join-Path $portable 'template.json'
Save $archive; Save $templatePath
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('trainer-player-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temporary | Out-Null
try {
    $asar = Join-Path $temporary 'app.asar'
    $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Read)
    try { [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('resources/app.asar'), $asar) } finally { $zip.Dispose() }
    & node (Join-Path $projectRoot 'scripts\patch-app-asar.cjs') $asar 'bridge.cjs'
    if ($LASTEXITCODE -ne 0) { throw 'Portable player archive update failed.' }
    $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Update)
    try { $zip.GetEntry('resources/app.asar').Delete(); [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $asar, 'resources/app.asar', [IO.Compression.CompressionLevel]::Optimal) | Out-Null }
    finally { $zip.Dispose() }
}
finally { Remove-Item -LiteralPath $temporary -Recurse -Force }
$template = Get-Content -LiteralPath $templatePath -Raw | ConvertFrom-Json
$template.runtimeSha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
[IO.File]::WriteAllText($templatePath, ($template | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
$changed.Add('builder-resources\portable\player-runtime.zip'); $changed.Add('builder-resources\portable\template.json')

New-Item -ItemType Directory -Force -Path $backup | Out-Null
@{ package = $package; backup = $backup; changed = @($changed) } | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $backup 'consolidation.json') -Encoding utf8
Write-Output "Updated $($changed.Count) package files. Backups and report: $backup"
