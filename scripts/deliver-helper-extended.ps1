# Updates an existing package in place with the extended helper generator (classic Maker and MakerHost) and the
# game-side helper runtime it needs (attached Unity Mono runtime and the three runtime providers), including the
# portable player archive. Every replaced file is first copied under -BackupRoot.
# -CompareOnly builds and reports what would change without touching the package. Runs on Windows PowerShell 5.1.
param(
    [string]$PackageRoot = (Join-Path $PSScriptRoot '..\artifacts\current'),
    [string]$BackupRoot = (Join-Path $PSScriptRoot '..\artifacts\previous-main-before-helper-extended-20261111'),
    [string]$Configuration = 'Release',
    [switch]$CompareOnly
)
$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$package = [IO.Path]::GetFullPath($PackageRoot)
$backup = [IO.Path]::GetFullPath($BackupRoot)
$build = Join-Path $projectRoot '.cache\helper-extended-delivery'
$hostRoot = Join-Path $package 'launcher\resources\host'
$portable = Join-Path $package 'builder-resources\portable'
if (!(Test-Path -LiteralPath (Join-Path $package 'TrainerStudio.dll'))) { throw "Not a Trainer Studio package: $package" }
# Only apps running from this package hold its files; a process whose path cannot be read is treated as running from it.
$running = @(Get-Process -Name 'Trainer Launcher', 'Trainer Maker', 'TrainerStudio', 'TrainerStudio.MakerHost', 'TrainerStudio.LauncherHost' -ErrorAction SilentlyContinue |
    Where-Object { -not $_.Path -or $_.Path.StartsWith($package + '\', [StringComparison]::OrdinalIgnoreCase) })
if ($running.Count -gt 0 -and !$CompareOnly) { throw 'Close Trainer Maker and Trainer Launcher before updating the package.' }
function Relative([string]$Path) { $Path.Substring($package.Length).TrimStart('\') }
function Same([string]$Left, [string]$Right) { (Test-Path -LiteralPath $Right) -and (Get-FileHash -LiteralPath $Left).Hash -eq (Get-FileHash -LiteralPath $Right).Hash }
function Save([string]$Target) {
    $saved = Join-Path $backup (Relative $Target)
    if ((Test-Path -LiteralPath $Target) -and !(Test-Path -LiteralPath $saved)) {
        New-Item -ItemType Directory -Force -Path (Split-Path $saved) | Out-Null
        Copy-Item -LiteralPath $Target -Destination $saved
    }
}
$changed = New-Object System.Collections.Generic.List[string]
function Replace-File([string]$Source, [string]$Target) {
    if (Same $Source $Target) { return }
    $script:changed.Add((Relative $Target))
    if ($CompareOnly) { return }
    Save $Target
    New-Item -ItemType Directory -Force -Path (Split-Path $Target) | Out-Null
    Copy-Item -LiteralPath $Source -Destination $Target -Force
}
function Publish([string]$Project, [string]$Output) {
    & dotnet publish (Join-Path $projectRoot $Project) -c $Configuration -r win-x64 --self-contained true -o $Output -p:PublishSingleFile=false -v:quiet -nologo
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $Project" }
}

# Build exactly what is shipped.
if (Test-Path -LiteralPath $build) { Remove-Item -LiteralPath $build -Recurse -Force }
& (Join-Path $projectRoot 'scripts\Prepare-MonoRuntimeAttach.ps1') -Destination (Join-Path $build 'attach') -Configuration $Configuration | Out-Null
Publish 'src\TrainerStudio.MakerHost\TrainerStudio.MakerHost.csproj' (Join-Path $build 'maker-host')
Publish 'src\TrainerStudio.App\TrainerStudio.App.csproj' (Join-Path $build 'app')
$providers = [ordered]@{
    ClrFramework = @{ Framework = 'net48'; Files = @('TrainerStudio.HelperRuntime.ClrFramework.dll', 'TrainerStudio.HelperRuntime.dll', 'Newtonsoft.Json.dll', '0Harmony.dll') }
    Barotrauma = @{ Framework = 'net8.0'; Files = @('TrainerStudio.HelperRuntime.Barotrauma.dll', 'TrainerStudio.HelperRuntime.dll', 'Newtonsoft.Json.dll') }
    UnityIl2Cpp = @{ Framework = 'net6.0'; Files = @('TrainerStudio.HelperRuntime.UnityIl2Cpp.dll', 'TrainerStudio.HelperRuntime.dll', 'Newtonsoft.Json.dll') }
}
$components = Join-Path $projectRoot '.cache\helper-runtime-components'
foreach ($provider in $providers.Keys) {
    & dotnet build (Join-Path $projectRoot "trainers\HelperRuntime\$provider\TrainerStudio.HelperRuntime.$provider.csproj") -c $Configuration "-p:HelperRuntimeComponents=$components" -v:quiet -nologo
    if ($LASTEXITCODE -ne 0) { throw "Could not build helper runtime provider $provider" }
}

# Maker: the generator lives in the classic app and in MakerHost. Anything else that differs means the package
# lags the source in other ways: report it, never ship it here.
$unexpected = New-Object System.Collections.Generic.List[string]
$targets = @(
    @{ Source = 'maker-host'; Destination = $hostRoot; Names = @('TrainerStudio.MakerHost.dll', 'TrainerStudio.MakerHost.pdb') },
    @{ Source = 'app'; Destination = $package; Names = @('TrainerStudio.dll', 'TrainerStudio.pdb') }
)
foreach ($target in $targets) {
    $output = Join-Path $build $target.Source
    foreach ($name in $target.Names) { Replace-File (Join-Path $output $name) (Join-Path $target.Destination $name) }
    foreach ($file in Get-ChildItem -LiteralPath $output -File) {
        $shipped = Join-Path $target.Destination $file.Name
        if ($target.Names -notcontains $file.Name -and (Test-Path -LiteralPath $shipped) -and !(Same $file.FullName $shipped)) { $unexpected.Add((Relative $shipped)) }
    }
}

# Game-side runtime: the attached Unity Mono runtime and the providers a new helper carries a snapshot of.
$attach = Join-Path $build 'attach'
foreach ($root in $package, $hostRoot) {
    foreach ($file in Get-ChildItem -LiteralPath $attach -File -Recurse) {
        Replace-File $file.FullName (Join-Path $root ("helper-runtime\attach\UnityMono\" + $file.FullName.Substring($attach.Length + 1)))
    }
    foreach ($provider in $providers.Keys) {
        $output = Join-Path $projectRoot "trainers\HelperRuntime\$provider\bin\$Configuration\$($providers[$provider].Framework)"
        foreach ($name in $providers[$provider].Files) { Replace-File (Join-Path $output $name) (Join-Path $root "helper-runtime\providers\$provider\$name") }
    }
}

# Portable trainer runtime: the bundled player uses the same helper runtime.
$archive = Join-Path $portable 'player-runtime.zip'
$templatePath = Join-Path $portable 'template.json'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$entries = [ordered]@{}
foreach ($file in Get-ChildItem -LiteralPath $attach -File -Recurse) {
    $entries['resources/host/helper-runtime/attach/UnityMono/' + $file.FullName.Substring($attach.Length + 1).Replace('\', '/')] = $file.FullName
}
foreach ($provider in $providers.Keys) {
    $output = Join-Path $projectRoot "trainers\HelperRuntime\$provider\bin\$Configuration\$($providers[$provider].Framework)"
    foreach ($name in $providers[$provider].Files) { $entries["resources/host/helper-runtime/providers/$provider/$name"] = Join-Path $output $name }
}
$sha = [Security.Cryptography.SHA256]::Create()
function Hash-Stream([IO.Stream]$Stream) { try { [BitConverter]::ToString($sha.ComputeHash($Stream)).Replace('-', '') } finally { $Stream.Dispose() } }
$stale = New-Object System.Collections.Generic.List[string]
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    foreach ($entry in $entries.Keys) {
        $existing = $zip.GetEntry($entry)
        if (!$existing) { throw "The portable runtime has no entry $entry; rebuild the package instead of updating it in place." }
        if ((Hash-Stream $existing.Open()) -ne (Get-FileHash -LiteralPath $entries[$entry]).Hash) { $stale.Add($entry) }
    }
}
finally { $zip.Dispose() }
$runtimeSha = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
if ($stale.Count -gt 0) {
    $changed.Add((Relative $archive)); $changed.Add((Relative $templatePath))
    if (!$CompareOnly) {
        Save $archive; Save $templatePath
        $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Update)
        try {
            foreach ($entry in $stale) {
                $zip.GetEntry($entry).Delete()
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $entries[$entry], $entry, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
            }
        }
        finally { $zip.Dispose() }
        $runtimeSha = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
        $template = Get-Content -LiteralPath $templatePath -Raw | ConvertFrom-Json
        $template.runtimeSha256 = $runtimeSha
        [IO.File]::WriteAllText($templatePath, ($template | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
    }
}

# Builder symbols embed source checksums; keep the retained symbols and source copies in step with the shipped binaries.
Replace-File (Join-Path $build 'maker-host\TrainerStudio.MakerHost.pdb') (Join-Path $portable 'symbols\runtime\resources\host\TrainerStudio.MakerHost.pdb')
$retainedServices = Join-Path $portable 'symbols\source\TrainerStudio.App\Services'
if (Test-Path -LiteralPath $retainedServices) {
    foreach ($file in Get-ChildItem -LiteralPath $retainedServices -File) {
        $current = Join-Path $projectRoot "src\TrainerStudio.App\Services\$($file.Name)"
        if (Test-Path -LiteralPath $current) { Replace-File $current $file.FullName }
    }
    Replace-File (Join-Path $projectRoot 'src\TrainerStudio.App\Services\RuntimeHelperGenerator.Extended.cs') (Join-Path $retainedServices 'RuntimeHelperGenerator.Extended.cs')
}
$retainedMakerHost = Join-Path $portable 'symbols\source\TrainerStudio.MakerHost\TrainerStudio.MakerHost.csproj'
if (Test-Path -LiteralPath $retainedMakerHost) { Replace-File (Join-Path $projectRoot 'src\TrainerStudio.MakerHost\TrainerStudio.MakerHost.csproj') $retainedMakerHost }
foreach ($document in 'README.md', 'CHANGELOG.md') { Replace-File (Join-Path $projectRoot $document) (Join-Path $package $document) }

$report = @{ package = $package; backup = $backup; compareOnly = [bool]$CompareOnly; changed = @($changed | Sort-Object -Unique);
    portableEntries = @($stale); notShippedDifferences = @($unexpected | Sort-Object -Unique); runtimeSha256 = $runtimeSha }
if (!$CompareOnly) {
    New-Item -ItemType Directory -Force -Path $backup | Out-Null
    $report | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $backup 'delivery.json') -Encoding utf8
}
$report | ConvertTo-Json -Depth 3
