# Updates an existing package in place with the attached Unity Mono runtime, which replaces the
# BepInEx-based Unity Mono setup, and removes the BepInEx Mono loader archives and plugins it shipped.
# Every replaced or removed file is first copied under -BackupRoot. Runs on Windows PowerShell 5.1 or PowerShell 7.
param(
    [string]$PackageRoot = (Join-Path $PSScriptRoot '..\artifacts\current'),
    [string]$BackupRoot = (Join-Path $PSScriptRoot '..\artifacts\previous-main-before-mono-attach-20261101'),
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$package = [IO.Path]::GetFullPath($PackageRoot)
$backup = [IO.Path]::GetFullPath($BackupRoot)
$build = Join-Path $projectRoot '.cache\mono-attach-delivery'
$hostRoot = Join-Path $package 'launcher\resources\host'
# Only apps running from this package hold its files; a process whose path cannot be read is treated as running from it.
$running = @(Get-Process -Name 'Trainer Launcher', 'Trainer Maker', 'TrainerStudio', 'TrainerStudio.MakerHost', 'TrainerStudio.LauncherHost' -ErrorAction SilentlyContinue |
    Where-Object { -not $_.Path -or $_.Path.StartsWith($package + '\', [StringComparison]::OrdinalIgnoreCase) })
if ($running.Count -gt 0) { throw 'Close Trainer Maker and Trainer Launcher before updating the package.' }
function Relative([string]$Path) { $Path.Substring($package.Length).TrimStart('\') }
function Save([string]$Target) {
    $saved = Join-Path $backup (Relative $Target)
    if ((Test-Path -LiteralPath $Target) -and !(Test-Path -LiteralPath $saved)) {
        New-Item -ItemType Directory -Force -Path (Split-Path $saved) | Out-Null
        Copy-Item -LiteralPath $Target -Destination $saved -Recurse
    }
}
function Replace-File([string]$Source, [string]$Target) {
    Save $Target
    New-Item -ItemType Directory -Force -Path (Split-Path $Target) | Out-Null
    Copy-Item -LiteralPath $Source -Destination $Target -Force
    Relative $Target
}
function Publish([string]$Project, [string]$Runtime, [string]$Output) {
    & dotnet publish (Join-Path $projectRoot $Project) -c $Configuration -r $Runtime --self-contained true -o $Output -p:PublishSingleFile=false -v:quiet -nologo
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $Project ($Runtime)" }
}

# Build exactly what is shipped.
if (Test-Path -LiteralPath $build) { Remove-Item -LiteralPath $build -Recurse -Force }
& (Join-Path $projectRoot 'scripts\Prepare-MonoRuntimeAttach.ps1') -Destination (Join-Path $build 'attach') -Configuration $Configuration | Out-Null
Publish 'src\TrainerStudio.TrainerWorker\TrainerStudio.TrainerWorker.csproj' 'win-x64' (Join-Path $build 'memory')
Publish 'src\TrainerStudio.TrainerWorker\TrainerStudio.TrainerWorker.csproj' 'win-x86' (Join-Path $build 'memory-x86')
Publish 'src\TrainerStudio.MakerHost\TrainerStudio.MakerHost.csproj' 'win-x64' (Join-Path $build 'maker-host')
Publish 'src\TrainerStudio.App\TrainerStudio.App.csproj' 'win-x64' (Join-Path $build 'app')

$changed = New-Object System.Collections.Generic.List[string]
$removed = New-Object System.Collections.Generic.List[string]
$targets = @(
    @{ Source = 'memory'; Destinations = @((Join-Path $package 'workers\memory'), (Join-Path $hostRoot 'workers\memory')); Names = @('TrainerStudio.TrainerWorker.dll', 'TrainerStudio.TrainerWorker.pdb') },
    @{ Source = 'memory-x86'; Destinations = @((Join-Path $package 'workers\memory-x86'), (Join-Path $hostRoot 'workers\memory-x86')); Names = @('TrainerStudio.TrainerWorker.dll', 'TrainerStudio.TrainerWorker.pdb') },
    @{ Source = 'maker-host'; Destinations = @($hostRoot); Names = @('TrainerStudio.MakerHost.dll', 'TrainerStudio.MakerHost.pdb') },
    @{ Source = 'app'; Destinations = @($package); Names = @('TrainerStudio.dll', 'TrainerStudio.pdb') }
)
$unexpected = New-Object System.Collections.Generic.List[string]
foreach ($target in $targets) {
    $output = Join-Path $build $target.Source
    foreach ($destination in $target.Destinations) {
        foreach ($name in $target.Names) { $changed.Add((Replace-File (Join-Path $output $name) (Join-Path $destination $name))) }
        # Anything else that differs means the package lags the source in other ways: report it, never ship it here.
        foreach ($file in Get-ChildItem -LiteralPath $output -File) {
            $shipped = Join-Path $destination $file.Name
            if ($target.Names -notcontains $file.Name -and (Test-Path -LiteralPath $shipped) -and (Get-FileHash -LiteralPath $shipped).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
                $unexpected.Add((Relative $shipped))
            }
        }
    }
}

# The attached Mono runtime, and removal of the BepInEx Mono loader archives and plugins.
$bepinexMono = @('providers\UnityMono5', 'providers\UnityMono6', 'components\bepinex-mono-791.zip', 'components\bepinex-mono-5.4.23.6.zip', 'components\mono-791', 'components\mono-5.4.23.6')
foreach ($root in $package, $hostRoot) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $build 'attach') -File -Recurse) {
        $relativeFile = $file.FullName.Substring((Join-Path $build 'attach').Length + 1)
        $changed.Add((Replace-File $file.FullName (Join-Path $root "helper-runtime\attach\UnityMono\$relativeFile")))
    }
    foreach ($item in $bepinexMono) {
        $path = Join-Path $root "helper-runtime\$item"
        if (Test-Path -LiteralPath $path) { Save $path; Remove-Item -LiteralPath $path -Recurse -Force; $removed.Add((Relative $path)) }
    }
    $inventory = Join-Path $root 'helper-runtime\components\components.json'
    if (Test-Path -LiteralPath $inventory) {
        # Windows PowerShell 5.1 does not enumerate a parsed JSON array through the pipeline.
        $parsed = ConvertFrom-Json -InputObject (Get-Content -LiteralPath $inventory -Raw)
        $entries = @($parsed)
        $kept = @($entries | Where-Object { $_.Name -notlike 'mono-*' })
        if ($kept.Count -ne $entries.Count) {
            Save $inventory
            [IO.File]::WriteAllText($inventory, (ConvertTo-Json -InputObject $kept -Depth 3), (New-Object Text.UTF8Encoding $false))
            $changed.Add((Relative $inventory))
        }
    }
}

# Electron Maker UI.
$asar = Join-Path $package 'launcher\resources\app.asar'
Save $asar
& node (Join-Path $projectRoot 'scripts\patch-app-asar.cjs') $asar 'maker/maker.js'
if ($LASTEXITCODE -ne 0) { throw 'app.asar update failed.' }
$changed.Add((Relative $asar))

# Portable trainer runtime: the bundled player uses the same workers and helper runtime.
$portable = Join-Path $package 'builder-resources\portable'
$archive = Join-Path $portable 'player-runtime.zip'
$templatePath = Join-Path $portable 'template.json'
Save $archive; Save $templatePath
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$entries = @{}
foreach ($worker in 'memory', 'memory-x86') { $entries["resources/host/workers/$worker/TrainerStudio.TrainerWorker.dll"] = Join-Path $build "$worker\TrainerStudio.TrainerWorker.dll" }
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $build 'attach') -File -Recurse) {
    $relativeFile = $file.FullName.Substring((Join-Path $build 'attach').Length + 1).Replace('\','/')
    $entries["resources/host/helper-runtime/attach/UnityMono/$relativeFile"] = $file.FullName
}
$obsolete = @('resources/host/helper-runtime/providers/UnityMono5/', 'resources/host/helper-runtime/providers/UnityMono6/', 'resources/host/helper-runtime/components/bepinex-mono-',
    'resources/host/helper-runtime/components/mono-791/', 'resources/host/helper-runtime/components/mono-5.4.23.6/')
$zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Update)
try {
    foreach ($entry in @($zip.Entries)) {
        foreach ($prefix in $obsolete) { if ($entry.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { $removed.Add('player-runtime.zip:' + $entry.FullName); $entry.Delete(); break } }
    }
    foreach ($entry in $entries.Keys) {
        $existing = $zip.GetEntry($entry)
        if ($existing) { $existing.Delete() }
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $entries[$entry], $entry, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
    $inventory = $zip.GetEntry('resources/host/helper-runtime/components/components.json')
    if ($inventory) {
        $reader = New-Object IO.StreamReader($inventory.Open())
        try { $json = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $parsed = ConvertFrom-Json -InputObject $json
        $kept = @(@($parsed) | Where-Object { $_.Name -notlike 'mono-*' })
        $inventory.Delete()
        $writer = New-Object IO.StreamWriter($zip.CreateEntry('resources/host/helper-runtime/components/components.json', [IO.Compression.CompressionLevel]::Optimal).Open(), (New-Object Text.UTF8Encoding $false))
        try { $writer.Write((ConvertTo-Json -InputObject $kept -Depth 3)) } finally { $writer.Dispose() }
    }
}
finally { $zip.Dispose() }
$changed.Add((Relative $archive))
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
    $retained = Join-Path $portable "symbols\source\TrainerStudio.TrainerWorker\$($file.Name)"
    if (!(Test-Path -LiteralPath $retained) -or (Get-FileHash -LiteralPath $retained).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) { $changed.Add((Replace-File $file.FullName $retained)) }
}
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $portable 'symbols\source\TrainerStudio.App\Services') -File) {
    $current = Join-Path $projectRoot "src\TrainerStudio.App\Services\$($file.Name)"
    if ((Test-Path -LiteralPath $current) -and (Get-FileHash -LiteralPath $current).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) { $changed.Add((Replace-File $current $file.FullName)) }
}
$report = @{ package = $package; backup = $backup; changed = @($changed | Sort-Object -Unique); removed = @($removed | Sort-Object -Unique); notShippedDifferences = @($unexpected | Sort-Object -Unique); runtimeSha256 = $template.runtimeSha256 }
$report | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $backup 'delivery.json') -Encoding utf8
Write-Output "Updated $(@($changed | Sort-Object -Unique).Count) package files and removed $(@($removed | Sort-Object -Unique).Count) BepInEx Mono items. Backups and report: $backup"
if ($unexpected.Count -gt 0) { Write-Output "Other shipped files differ from this source and were left unchanged: $(@($unexpected | Sort-Object -Unique) -join ', ')" }
