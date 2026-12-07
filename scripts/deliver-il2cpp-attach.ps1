# Updates an existing package in place with the attached IL2CPP runtime and the helper maker changes.
# Every replaced file is first copied under -BackupRoot. Runs on Windows PowerShell 5.1 or PowerShell 7.
param(
    [string]$PackageRoot = (Join-Path $PSScriptRoot '..\artifacts\current'),
    [string]$BackupRoot = (Join-Path $PSScriptRoot '..\artifacts\previous-main-before-il2cpp-attach-20261031'),
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$package = [IO.Path]::GetFullPath($PackageRoot)
$backup = [IO.Path]::GetFullPath($BackupRoot)
$build = Join-Path $projectRoot '.cache\il2cpp-attach-delivery'
$hostRoot = Join-Path $package 'launcher\resources\host'
if (Get-Process -Name 'Trainer Launcher', 'TrainerStudio', 'TrainerStudio.MakerHost', 'TrainerStudio.LauncherHost' -ErrorAction SilentlyContinue) {
    throw 'Close Trainer Maker and Trainer Launcher before updating the package.'
}
function Relative([string]$Path) { $Path.Substring($package.Length).TrimStart('\') }
function Replace-File([string]$Source, [string]$Target) {
    $relative = Relative $Target
    $saved = Join-Path $backup $relative
    if ((Test-Path -LiteralPath $Target) -and !(Test-Path -LiteralPath $saved)) {
        New-Item -ItemType Directory -Force -Path (Split-Path $saved) | Out-Null
        Copy-Item -LiteralPath $Target -Destination $saved
    }
    New-Item -ItemType Directory -Force -Path (Split-Path $Target) | Out-Null
    Copy-Item -LiteralPath $Source -Destination $Target -Force
    $relative
}
function Publish([string]$Project, [string]$Runtime, [string]$Output) {
    & dotnet publish (Join-Path $projectRoot $Project) -c $Configuration -r $Runtime --self-contained true -o $Output -p:PublishSingleFile=false -v:quiet -nologo
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $Project ($Runtime)" }
}

# Build exactly what is shipped.
& (Join-Path $projectRoot 'scripts\Prepare-Il2CppRuntimeAttach.ps1') -Destination (Join-Path $build 'attach') | Out-Null
Publish 'src\TrainerStudio.TrainerWorker\TrainerStudio.TrainerWorker.csproj' 'win-x64' (Join-Path $build 'memory')
Publish 'src\TrainerStudio.TrainerWorker\TrainerStudio.TrainerWorker.csproj' 'win-x86' (Join-Path $build 'memory-x86')
Publish 'src\TrainerStudio.MakerHost\TrainerStudio.MakerHost.csproj' 'win-x64' (Join-Path $build 'maker-host')
Publish 'src\TrainerStudio.App\TrainerStudio.App.csproj' 'win-x64' (Join-Path $build 'app')
$providers = @{ UnityIl2Cpp = 'net6.0'; Barotrauma = 'net8.0'; ClrFramework = 'net48' }
$components = Join-Path $projectRoot '.cache\helper-runtime-components'
foreach ($provider in $providers.Keys) {
    & dotnet build (Join-Path $projectRoot "trainers\HelperRuntime\$provider\TrainerStudio.HelperRuntime.$provider.csproj") -c $Configuration "-p:HelperRuntimeComponents=$components" -v:quiet -nologo
    if ($LASTEXITCODE -ne 0) { throw "Provider build failed: $provider" }
}

$changed = New-Object System.Collections.Generic.List[string]
foreach ($worker in 'memory', 'memory-x86') {
    foreach ($name in 'TrainerStudio.TrainerWorker.dll', 'TrainerStudio.TrainerWorker.pdb') {
        foreach ($root in $package, $hostRoot) { $changed.Add((Replace-File (Join-Path $build "$worker\$name") (Join-Path $root "workers\$worker\$name"))) }
    }
}
foreach ($name in 'TrainerStudio.MakerHost.dll', 'TrainerStudio.MakerHost.pdb') { $changed.Add((Replace-File (Join-Path $build "maker-host\$name") (Join-Path $hostRoot $name))) }
foreach ($name in 'TrainerStudio.dll', 'TrainerStudio.pdb') { $changed.Add((Replace-File (Join-Path $build "app\$name") (Join-Path $package $name))) }
foreach ($root in $package, $hostRoot) {
    foreach ($name in 'components.json', 'TrainerStudio.Il2CppRuntime.Native.dll') {
        $changed.Add((Replace-File (Join-Path $build "attach\$name") (Join-Path $root "helper-runtime\attach\UnityIl2Cpp\$name")))
    }
    foreach ($provider in $providers.Keys) {
        foreach ($name in "TrainerStudio.HelperRuntime.$provider.dll", 'TrainerStudio.HelperRuntime.dll') {
            $source = Join-Path $projectRoot "trainers\HelperRuntime\$provider\bin\$Configuration\$($providers[$provider])\$name"
            $changed.Add((Replace-File $source (Join-Path $root "helper-runtime\providers\$provider\$name")))
        }
    }
}

# Electron Maker UI, including the ID lookup files that previously shipped only in artifacts/id-lookup-20261030.
$asar = Join-Path $package 'launcher\resources\app.asar'
$saved = Join-Path $backup (Relative $asar)
if (!(Test-Path -LiteralPath $saved)) { New-Item -ItemType Directory -Force -Path (Split-Path $saved) | Out-Null; Copy-Item -LiteralPath $asar -Destination $saved }
& node (Join-Path $projectRoot 'scripts\patch-app-asar.cjs') $asar 'maker/maker.js' 'maker/index.html' 'maker/main.cjs' 'maker/tools-discovery.js'
if ($LASTEXITCODE -ne 0) { throw 'app.asar update failed.' }
$changed.Add((Relative $asar))

# Portable trainer runtime: the bundled player uses the same workers and helper runtime.
$portable = Join-Path $package 'builder-resources\portable'
$archive = Join-Path $portable 'player-runtime.zip'
foreach ($file in $archive, (Join-Path $portable 'template.json')) {
    $saved = Join-Path $backup (Relative $file)
    if (!(Test-Path -LiteralPath $saved)) { New-Item -ItemType Directory -Force -Path (Split-Path $saved) | Out-Null; Copy-Item -LiteralPath $file -Destination $saved }
}
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$entries = @{}
foreach ($worker in 'memory', 'memory-x86') { $entries["resources/host/workers/$worker/TrainerStudio.TrainerWorker.dll"] = Join-Path $build "$worker\TrainerStudio.TrainerWorker.dll" }
foreach ($name in 'components.json', 'TrainerStudio.Il2CppRuntime.Native.dll') { $entries["resources/host/helper-runtime/attach/UnityIl2Cpp/$name"] = Join-Path $build "attach\$name" }
foreach ($provider in $providers.Keys) {
    foreach ($name in "TrainerStudio.HelperRuntime.$provider.dll", 'TrainerStudio.HelperRuntime.dll') {
        $entries["resources/host/helper-runtime/providers/$provider/$name"] = Join-Path $projectRoot "trainers\HelperRuntime\$provider\bin\$Configuration\$($providers[$provider])\$name"
    }
}
$zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Update)
try {
    foreach ($entry in $entries.Keys) {
        $existing = $zip.GetEntry($entry)
        if ($existing) { $existing.Delete() }
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $entries[$entry], $entry, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally { $zip.Dispose() }
$changed.Add((Relative $archive))
$templatePath = Join-Path $portable 'template.json'
$template = Get-Content -LiteralPath $templatePath -Raw | ConvertFrom-Json
$template.runtimeSha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
[IO.File]::WriteAllText($templatePath, ($template | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
$changed.Add((Relative $templatePath))
foreach ($worker in 'memory', 'memory-x86') {
    $changed.Add((Replace-File (Join-Path $build "$worker\TrainerStudio.TrainerWorker.pdb") (Join-Path $portable "symbols\runtime\resources\host\workers\$worker\TrainerStudio.TrainerWorker.pdb")))
}
# Builder symbols embed source checksums; keep the retained source copies in step with the shipped binaries.
$workerSource = Join-Path $projectRoot 'src\TrainerStudio.TrainerWorker'
foreach ($file in Get-ChildItem -LiteralPath $workerSource -File | Where-Object { $_.Extension -in '.cs', '.csproj' }) {
    $changed.Add((Replace-File $file.FullName (Join-Path $portable "symbols\source\TrainerStudio.TrainerWorker\$($file.Name)")))
}
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $portable 'symbols\source\TrainerStudio.App\Services') -File) {
    $current = Join-Path $projectRoot "src\TrainerStudio.App\Services\$($file.Name)"
    if ((Test-Path -LiteralPath $current) -and (Get-FileHash -LiteralPath $current).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) { $changed.Add((Replace-File $current $file.FullName)) }
}
$report = @{ package = $package; backup = $backup; changed = @($changed | Sort-Object -Unique); runtimeSha256 = $template.runtimeSha256 }
$report | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $backup 'delivery.json') -Encoding utf8
Write-Output "Updated $(@($changed | Sort-Object -Unique).Count) package files. Backups and report: $backup"
